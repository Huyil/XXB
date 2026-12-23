using System.Diagnostics;
using XXB.Core.Abstractions;

namespace XXB.Core.Runtime;

public sealed class SharedCapture : IDisposable, IAsyncDisposable
{
    private static readonly CaptureResult Empty = new(null, null);
    private static readonly CaptureResult Stale = new(null, "截图没有更新");
    private static readonly TimeSpan FailedCaptureRetryDelay = TimeSpan.FromMilliseconds(500);
    private IWindowCapture capture;
    private IWindowCapture? replacement;
    private readonly TimeSpan frameAge;
    private readonly object gate = new();
    private readonly TaskCompletionSource workerStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TimeSpan frameDelay = TimeSpan.FromMilliseconds(33);
    private Snapshot latest = new(Empty, 0);
    private CapturedFrame? lastFrame;
    private CapturedFrame? lastPrimaryFrame;
    private WindowIdentity? target;
    private long publishedSequence;
    private long generation;
    private long retryAt;
    private bool disposed;

    public SharedCapture(IWindowCapture capture, TimeSpan? maximumFrameAge = null)
    {
        this.capture = capture;
        frameAge = maximumFrameAge ?? TimeSpan.FromSeconds(1);
        var worker = new Thread(CaptureLoop) { IsBackground = true, Name = "XXB screenshot capture" };
        worker.Start();
    }

    public CaptureResult Latest
    {
        get
        {
            var snapshot = Volatile.Read(ref latest);
            return snapshot.Result.Frame is not null && Stopwatch.GetElapsedTime(snapshot.Timestamp) >= frameAge
                ? Stale : snapshot.Result;
        }
    }

    public CapturedFrame? PreviewFrame
    {
        get
        {
            var result = Latest;
            if (result.Frame is { } frame)
                return result.IsFallback ? Volatile.Read(ref lastPrimaryFrame) ?? frame : frame;
            return result.RetryDelay.HasValue
                ? Volatile.Read(ref lastPrimaryFrame) ?? Volatile.Read(ref lastFrame)
                : null;
        }
    }

    public CapturedFrame? LastCapturedFrame => Volatile.Read(ref lastFrame);

    public void SetFrameDelay(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));

        lock (gate)
        {
            if (disposed || frameDelay == delay)
                return;

            frameDelay = delay;
            Monitor.PulseAll(gate);
        }
    }

    public void ReplaceCapture(IWindowCapture next)
    {
        ArgumentNullException.ThrowIfNull(next);
        IWindowCapture? unused = null;
        lock (gate)
        {
            if (disposed)
            {
                unused = next;
            }
            else if (ReferenceEquals(capture, next) || ReferenceEquals(replacement, next))
            {
                return;
            }
            else
            {
                unused = replacement;
                replacement = next;
                generation++;
                retryAt = 0;
                Volatile.Write(ref latest, new Snapshot(Empty, 0));
                Volatile.Write(ref lastFrame, null);
                Volatile.Write(ref lastPrimaryFrame, null);
                Monitor.PulseAll(gate);
            }
        }

        DisposeCapture(unused);
    }

    public void Start(WindowIdentity identity)
    {
        lock (gate)
        {
            if (disposed || target == identity)
                return;

            generation++;
            target = identity;
            retryAt = 0;
            Volatile.Write(ref latest, new Snapshot(Empty, 0));
            Volatile.Write(ref lastFrame, null);
            Volatile.Write(ref lastPrimaryFrame, null);
            Monitor.PulseAll(gate);
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            generation++;
            target = null;
            retryAt = 0;
            Volatile.Write(ref latest, new Snapshot(Empty, 0));
            Volatile.Write(ref lastFrame, null);
            Volatile.Write(ref lastPrimaryFrame, null);
            Monitor.PulseAll(gate);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            generation++;
            target = null;
            retryAt = 0;
            Volatile.Write(ref latest, new Snapshot(Empty, 0));
            Volatile.Write(ref lastFrame, null);
            Volatile.Write(ref lastPrimaryFrame, null);
            Monitor.PulseAll(gate);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return new ValueTask(workerStopped.Task);
    }

    private void CaptureLoop()
    {
        try
        {
            while (true)
            {
                IWindowCapture activeCapture;
                IWindowCapture? retired = null;
                WindowIdentity? identity;
                long captureGeneration;
                lock (gate)
                {
                    while (!disposed && target is null && replacement is null)
                        Monitor.Wait(gate);
                    if (disposed)
                        return;

                    if (replacement is { } next)
                    {
                        retired = capture;
                        capture = next;
                        replacement = null;
                    }

                    activeCapture = capture;
                    identity = target;
                    captureGeneration = generation;
                    if (identity is not null)
                    {
                        var remaining = retryAt - Stopwatch.GetTimestamp();
                        if (remaining > 0)
                        {
                            Monitor.Wait(gate, TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency));
                            identity = null;
                        }
                    }
                }

                DisposeCapture(retired);
                if (identity is null)
                    continue;

                var captureStartedAt = Stopwatch.GetTimestamp();
                CaptureResult result;
                try
                {
                    // Keep one capture in flight because synchronous backends such as PrintWindow cannot be cancelled.
                    result = activeCapture.Capture(identity);
                }
                catch (Exception error)
                {
                    result = new CaptureResult(null, error.Message);
                }

                lock (gate)
                {
                    if (disposed)
                        return;
                    if (captureGeneration != generation || target != identity)
                        continue;

                    var capturedAt = Stopwatch.GetTimestamp();
                    if (result.Frame is { } frame)
                    {
                        result = result with
                        {
                            Frame = frame with
                            {
                                Sequence = ++publishedSequence,
                                CapturedAtTimestamp = capturedAt,
                                CapturedContentTimestamp = frame.CapturedContentTimestamp != 0
                                    ? frame.CapturedContentTimestamp
                                    : captureStartedAt
                            }
                        };
                        Volatile.Write(ref lastFrame, result.Frame);
                        if (!result.IsFallback)
                            Volatile.Write(ref lastPrimaryFrame, result.Frame);
                    }

                    Volatile.Write(ref latest, new Snapshot(result, capturedAt));
                    var retryDelay = result.Frame is null
                        ? result.RetryDelay is { } requestedDelay && requestedDelay >= TimeSpan.Zero
                            ? requestedDelay
                            : FailedCaptureRetryDelay
                        : TimeSpan.Zero;
                    retryAt = result.Frame is null && retryDelay > TimeSpan.Zero
                        ? capturedAt + (long)(retryDelay.TotalSeconds * Stopwatch.Frequency)
                        : 0;
                    var remainingDelay = frameDelay - Stopwatch.GetElapsedTime(captureStartedAt);
                    Monitor.Wait(gate, result.Frame is null
                        ? retryDelay
                        : remainingDelay > TimeSpan.Zero ? remainingDelay : TimeSpan.Zero);
                }
            }
        }
        finally
        {
            IWindowCapture activeCapture;
            IWindowCapture? pendingCapture;
            lock (gate)
            {
                activeCapture = capture;
                pendingCapture = replacement;
                replacement = null;
            }

            try
            {
                DisposeCapture(activeCapture);
            }
            finally
            {
                DisposeCapture(pendingCapture);
                workerStopped.TrySetResult();
            }
        }
    }

    private static void DisposeCapture(IWindowCapture? value)
    {
        if (value is not IDisposable disposable)
            return;

        try
        {
            disposable.Dispose();
        }
        catch
        {
            // Resource cleanup must not prevent the capture worker from stopping.
        }
    }

    private sealed record Snapshot(CaptureResult Result, long Timestamp);
}
