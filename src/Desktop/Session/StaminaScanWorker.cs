using System.Collections.Concurrent;
using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed record StaminaScanTiming(
    TimeSpan MonitoringInterval,
    TimeSpan ScanWindow,
    TimeSpan ScanInterval,
    TimeSpan RefillKeyDuration)
{
    internal static StaminaScanTiming Default { get; } = new(
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromMilliseconds(80));
}

internal sealed class StaminaScanWorker : IDisposable
{
    private const int DetectionHitThreshold = 2;
    private static readonly TimeSpan RecoveryFrameInterval = TimeSpan.FromMilliseconds(100);

    private readonly record struct RecoveryRequest(
        long AfterSequence,
        TaskCompletionSource<bool> Completion);

    private readonly CancellationTokenSource shutdown = new();
    private readonly Func<CapturedFrame?> latestFrame;
    private readonly Func<StaminaVisionOptions> getOptions;
    private readonly Func<bool> isSafeMode;
    private readonly Func<CapturedFrame, bool, bool> refill;
    private readonly Func<CapturedFrame, StaminaVisionOptions, bool> detectStamina;
    private readonly Action<bool>? onDetected;
    private readonly Action<Exception>? onError;
    private readonly StaminaScanTiming timing;
    private readonly bool onDemand;
    private readonly FishingInput input = new();
    private readonly object requestGate = new();
    private readonly ConcurrentQueue<RecoveryRequest> requests = new();
    private readonly AutoResetEvent requestAvailable = new(false);
    private readonly Thread thread;
    private int disposed;

    internal StaminaScanWorker(
        Func<CapturedFrame?> latestFrame,
        Func<StaminaVisionOptions> getOptions,
        Func<bool> isSafeMode,
        Func<CapturedFrame, bool, bool>? refill = null,
        Func<CapturedFrame, StaminaVisionOptions, bool>? detectStamina = null,
        Action<bool>? onDetected = null,
        Action<Exception>? onError = null,
        StaminaScanTiming? timing = null,
        bool onDemand = false)
    {
        this.latestFrame = latestFrame ?? throw new ArgumentNullException(nameof(latestFrame));
        this.getOptions = getOptions ?? throw new ArgumentNullException(nameof(getOptions));
        this.isSafeMode = isSafeMode ?? throw new ArgumentNullException(nameof(isSafeMode));
        this.detectStamina = detectStamina ?? FishingVision.DetectStamina;
        this.onDetected = onDetected;
        this.onError = onError;
        this.timing = timing ?? StaminaScanTiming.Default;
        this.onDemand = onDemand;
        ValidateTiming(this.timing);
        this.refill = refill ?? RefillStamina;

        thread = new Thread(WorkLoop)
        {
            IsBackground = true,
            Name = "XXB stamina monitoring"
        };
        thread.Start();
    }

    internal bool IsThreadAlive => thread.IsAlive;

    public void Dispose()
    {
        var stopWorker = false;
        lock (requestGate)
        {
            if (disposed == 0)
            {
                disposed = 1;
                shutdown.Cancel();
                requestAvailable.Set();
                stopWorker = true;
            }
        }

        thread.Join();
        if (stopWorker)
        {
            shutdown.Dispose();
            requestAvailable.Dispose();
        }
    }

    internal Task WaitForRecoveryAsync(CancellationToken cancellationToken)
    {
        if (!onDemand)
            return Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterSequence = latestFrame()?.Sequence ?? -1;
        lock (requestGate)
        {
            if (disposed != 0 || shutdown.IsCancellationRequested)
                return Task.FromCanceled(new CancellationToken(true));
            requests.Enqueue(new RecoveryRequest(afterSequence, completion));
            requestAvailable.Set();
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    private static void ValidateTiming(StaminaScanTiming value)
    {
        if (value.MonitoringInterval <= TimeSpan.Zero ||
            value.ScanWindow <= TimeSpan.Zero ||
            value.ScanInterval <= TimeSpan.Zero ||
            value.RefillKeyDuration < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    private void WorkLoop()
    {
        try
        {
            if (onDemand)
            {
                WorkOnDemandLoop();
                return;
            }

            WorkPeriodicLoop();
        }
        finally
        {
            input.ReleaseStamina();
            while (requests.TryDequeue(out var request))
                request.Completion.TrySetCanceled();
        }
    }

    private void WorkPeriodicLoop()
    {
        while (!shutdown.IsCancellationRequested)
        {
            var cycleStarted = Stopwatch.GetTimestamp();
            try
            {
                if (Scan(getOptions()) is { } hit && !shutdown.IsCancellationRequested)
                    RefillFor(hit);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                ReportError(error);
            }

            var remaining = timing.MonitoringInterval - Stopwatch.GetElapsedTime(cycleStarted);
            if (remaining > TimeSpan.Zero && shutdown.Token.WaitHandle.WaitOne(remaining))
                break;
        }
    }

    private void WorkOnDemandLoop()
    {
        WaitHandle[] waitHandles = [shutdown.Token.WaitHandle, requestAvailable];
        while (WaitHandle.WaitAny(waitHandles) == 1)
        {
            while (!shutdown.IsCancellationRequested && requests.TryDequeue(out var request))
            {
                try
                {
                    MonitorAfterChop(request.AfterSequence);
                    request.Completion.TrySetResult(true);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    request.Completion.TrySetCanceled();
                    return;
                }
                catch (Exception error)
                {
                    request.Completion.TrySetException(error);
                    ReportError(error);
                }
            }
        }
    }

    private void MonitorAfterChop(long afterSequence)
    {
        var options = getOptions();
        if (ScanAfterChop(options, afterSequence) is not { } exhausted)
            return;

        RefillFor(exhausted);
        var lastRefillAt = Stopwatch.GetTimestamp();
        var lastSequence = exhausted.Sequence;
        var healthyFrames = 0;

        while (!shutdown.IsCancellationRequested)
        {
            if (latestFrame() is { } frame && frame.Sequence != lastSequence)
            {
                lastSequence = frame.Sequence;
                if (frame.Window == exhausted.Window && frame.ProcessId == exhausted.ProcessId)
                {
                    if (detectStamina(frame, options))
                    {
                        healthyFrames = 0;
                        if (Stopwatch.GetElapsedTime(lastRefillAt) >= timing.MonitoringInterval)
                        {
                            RefillFor(frame);
                            lastRefillAt = Stopwatch.GetTimestamp();
                        }
                    }
                    else if (++healthyFrames >= DetectionHitThreshold)
                    {
                        return;
                    }
                }
                else
                {
                    healthyFrames = 0;
                }
            }

            if (shutdown.Token.WaitHandle.WaitOne(RecoveryFrameInterval))
                shutdown.Token.ThrowIfCancellationRequested();
        }

        shutdown.Token.ThrowIfCancellationRequested();
    }

    private void RefillFor(CapturedFrame hit)
    {
        var current = latestFrame();
        var sent = current is { } frame &&
            frame.Window == hit.Window && frame.ProcessId == hit.ProcessId &&
            refill(frame, isSafeMode());
        onDetected?.Invoke(sent);
    }

    private CapturedFrame? ScanAfterChop(StaminaVisionOptions options, long afterSequence)
    {
        var lastSequence = afterSequence;
        var window = nint.Zero;
        uint processId = 0;
        var exhaustedFrames = 0;
        var healthyFrames = 0;

        while (!shutdown.IsCancellationRequested)
        {
            shutdown.Token.ThrowIfCancellationRequested();
            if (latestFrame() is { } frame && frame.Window != nint.Zero && frame.ProcessId != 0)
            {
                if (frame.Window != window || frame.ProcessId != processId)
                {
                    window = frame.Window;
                    processId = frame.ProcessId;
                    lastSequence = afterSequence;
                    exhaustedFrames = 0;
                    healthyFrames = 0;
                }

                if (frame.Sequence > lastSequence)
                {
                    lastSequence = frame.Sequence;
                    if (detectStamina(frame, options))
                    {
                        healthyFrames = 0;
                        if (++exhaustedFrames >= DetectionHitThreshold)
                            return frame;
                    }
                    else
                    {
                        exhaustedFrames = 0;
                        if (++healthyFrames >= DetectionHitThreshold)
                            return null;
                    }
                }
            }

            if (shutdown.Token.WaitHandle.WaitOne(RecoveryFrameInterval))
                shutdown.Token.ThrowIfCancellationRequested();
        }

        shutdown.Token.ThrowIfCancellationRequested();
        return null;
    }

    private CapturedFrame? Scan(StaminaVisionOptions options)
    {
        var started = Stopwatch.GetTimestamp();
        var lastSequence = -1L;
        var window = nint.Zero;
        uint processId = 0;
        var hits = 0;

        while (Stopwatch.GetElapsedTime(started) < timing.ScanWindow)
        {
            shutdown.Token.ThrowIfCancellationRequested();
            if (latestFrame() is { } frame && frame.Window != nint.Zero && frame.ProcessId != 0)
            {
                if (frame.Window != window || frame.ProcessId != processId)
                {
                    window = frame.Window;
                    processId = frame.ProcessId;
                    lastSequence = -1;
                    hits = 0;
                }

                if (frame.Sequence != lastSequence)
                {
                    lastSequence = frame.Sequence;
                    if (detectStamina(frame, options) && ++hits >= DetectionHitThreshold)
                        return frame;
                }
            }

            if (shutdown.Token.WaitHandle.WaitOne(timing.ScanInterval))
                shutdown.Token.ThrowIfCancellationRequested();
        }

        return null;
    }

    private bool RefillStamina(CapturedFrame frame, bool safeMode)
    {
        if (!input.PressStamina(frame, safeMode))
            return false;

        try
        {
            return !shutdown.Token.WaitHandle.WaitOne(timing.RefillKeyDuration);
        }
        finally
        {
            input.ReleaseStamina();
        }
    }

    private void ReportError(Exception error)
    {
        try { onError?.Invoke(error); }
        catch { }
    }
}
