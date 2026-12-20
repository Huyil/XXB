using System.Diagnostics;
using System.IO;
using XXB.Windows.Audio;
using XXB.Windows.Capture;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private const int DanceKeyPressMilliseconds = 80;
    private readonly object danceKeyLock = new();
    private readonly HashSet<ushort> danceKeysDown = [];
    private DanceSequence? danceTimelineSequence;

    public DanceTimelineSnapshot? DanceTimeline =>
        Volatile.Read(ref danceTimelineSequence)?.GetTimelineSnapshot(Stopwatch.GetTimestamp());

    private async Task RunDanceAsync(CancellationToken cancellationToken)
    {
        if (!ProcessLoopbackCapture.IsSupported)
            throw new PlatformNotSupportedException("进程音频捕获需要 Windows 10 Build 19041 或更高版本。");
        if (!WindowGeometry.TryResolveWindow(TargetIdentity, out _, out var processId))
            throw new InvalidOperationException("无法解析所选游戏窗口的进程。");

        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = source.Token;
        var sequence = new DanceSequence();
        using var vision = new DanceVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates"));
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) => sequence.Record(match));
        SetDancePhase("准备预演");
        var captureTask = Task.Run(() =>
        {
            ProcessLoopbackCapture.Run(processId, token, (samples, timestamp) =>
            {
                recognizer.Process(samples, timestamp);
                sequence.AdvanceAudio(recognizer.AnalyzedThroughTimestamp);
            }, timestamp =>
            {
                recognizer.AdvanceSilence(timestamp);
                sequence.AdvanceAudio(recognizer.AnalyzedThroughTimestamp);
            });
        }, CancellationToken.None);

        try
        {
            await ObserveDanceAsync(vision, sequence, processId, captureTask, token).ConfigureAwait(false);
        }
        finally
        {
            source.Cancel();
            ReleaseDanceInput();
            try { await captureTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private async Task ObserveDanceAsync(DanceVision vision, DanceSequence sequence, uint processId,
        Task captureTask, CancellationToken cancellationToken)
    {
        var latch = new DanceCueLatch();
        long lastFrame = -1;
        CancellationTokenSource? playbackSource = null;
        Task? playbackTask = null;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (captureTask.IsCompleted)
                {
                    await captureTask.ConfigureAwait(false);
                    throw new InvalidOperationException("游戏音频捕获已结束。");
                }
                if (playbackTask is { IsCompleted: true })
                {
                    await playbackTask.ConfigureAwait(false);
                    playbackTask = null;
                    playbackSource!.Dispose();
                    playbackSource = null;
                    SetDancePhase("准备预演");
                }

                if (LatestCapturedFrame is { } frame && frame.Sequence != lastFrame)
                {
                    lastFrame = frame.Sequence;
                    if (frame.ProcessId != processId)
                        throw new InvalidOperationException("游戏窗口进程已变化，请重新启动跳舞。");
                    var timestamp = frame.CapturedAtTimestamp != 0
                        ? frame.CapturedAtTimestamp : Stopwatch.GetTimestamp();
                    var cue = latch.Observe(vision.Observe(frame, cancellationToken), timestamp);
                    if (cue == DanceCue.Remember)
                    {
                        if (playbackSource is not null)
                        {
                            playbackSource.Cancel();
                            try { await playbackTask!.ConfigureAwait(false); }
                            catch (OperationCanceledException) when (playbackSource.IsCancellationRequested) { }
                            playbackSource.Dispose();
                            playbackSource = null;
                            playbackTask = null;
                        }
                        sequence.BeginRecording(timestamp);
                        Volatile.Write(ref danceTimelineSequence, sequence);
                        SetDancePhase("预演中");
                    }
                    else if (cue == DanceCue.Start && sequence.BeginPlayback(timestamp))
                    {
                        playbackSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var playbackToken = playbackSource.Token;
                        var playbackOffsetMilliseconds = DancePlaybackOffsetMilliseconds;
                        playbackTask = Task.Run(() => ReplayDanceAsync(sequence,
                            (direction, up) => SendDanceKey(direction, up, playbackToken), playbackToken,
                            playbackOffsetMilliseconds),
                            CancellationToken.None);
                        SetDancePhase("正式演出");
                    }
                }
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ClearDanceTimeline(sequence);
            if (playbackSource is not null)
            {
                playbackSource.Cancel();
                try { await playbackTask!.ConfigureAwait(false); }
                catch (OperationCanceledException) when (playbackSource.IsCancellationRequested) { }
                finally { playbackSource.Dispose(); }
            }
        }
    }

    private void ClearDanceTimeline(DanceSequence sequence)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref danceTimelineSequence, null, sequence), sequence))
            PostToUi(Notify);
    }

    internal static async Task ReplayDanceAsync(DanceSequence sequence,
        Action<DanceDirection, bool> sendKey, CancellationToken cancellationToken,
        int playbackOffsetMilliseconds = 0)
    {
        var playbackStartedAt = sequence.PlaybackStartedAt +
            (long)Math.Round(playbackOffsetMilliseconds * (double)Stopwatch.Frequency / 1000);
        var releases = new Dictionary<DanceDirection, long>();
        var index = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hasNote = sequence.TryGetNote(index, out var note, out var complete);
                if (!hasNote && releases.Count == 0 && complete)
                    return;

                var nextNoteAt = hasNote ? playbackStartedAt + note.OffsetTicks : long.MaxValue;
                var nextReleaseAt = releases.Count > 0 ? releases.Values.Min() : long.MaxValue;
                var nextAt = Math.Min(nextNoteAt, nextReleaseAt);
                var now = Stopwatch.GetTimestamp();
                if (nextAt == long.MaxValue)
                {
                    await Task.Delay(2, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var remaining = (nextAt - now) * 1000d / Stopwatch.Frequency;
                if (remaining > 2)
                {
                    await Task.Delay((int)Math.Clamp(remaining - 2, 1, 10), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }
                while (Stopwatch.GetTimestamp() < nextAt)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Thread.SpinWait(32);
                }

                now = Stopwatch.GetTimestamp();
                foreach (var direction in releases.Where(item => item.Value <= now)
                             .Select(item => item.Key).ToArray())
                {
                    sendKey(direction, true);
                    releases.Remove(direction);
                }
                if (hasNote && nextNoteAt <= now)
                {
                    if (releases.ContainsKey(note.Direction))
                        sendKey(note.Direction, true);
                    sendKey(note.Direction, false);
                    releases[note.Direction] = Stopwatch.GetTimestamp() +
                        Stopwatch.Frequency * DanceKeyPressMilliseconds / 1000;
                    index++;
                }
            }
        }
        finally
        {
            foreach (var direction in releases.Keys)
                sendKey(direction, true);
        }
    }

    private void SendDanceKey(DanceDirection direction, bool up, CancellationToken cancellationToken)
    {
        var scanCode = direction switch
        {
            DanceDirection.Up => (ushort)0x11,
            DanceDirection.Left => (ushort)0x1E,
            DanceDirection.Right => (ushort)0x20,
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };
        lock (danceKeyLock)
        {
            if (up)
            {
                if (danceKeysDown.Contains(scanCode) && FishingInput.SendKey(scanCode, up: true))
                    danceKeysDown.Remove(scanCode);
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (SafeMode || LatestCapturedFrame is not { } frame || !FishingInput.IsForeground(frame))
                throw new InvalidOperationException("正式跳舞时游戏窗口需保持前台，且安全模式需关闭。");
            if (!FishingInput.SendKey(scanCode, up: false))
                throw new InvalidOperationException("跳舞按键发送失败。");
            danceKeysDown.Add(scanCode);
        }
    }

    private void ReleaseDanceInput()
    {
        lock (danceKeyLock)
            ReleaseDanceInputLocked();
    }

    private void ReleaseDanceInputLocked()
    {
        foreach (var scanCode in danceKeysDown.ToArray())
            if (FishingInput.SendKey(scanCode, up: true))
                danceKeysDown.Remove(scanCode);
    }

    private void SetDancePhase(string phase) =>
        PostToUi(() =>
        {
            if (!disposed && running.ContainsKey(ModuleId.Dance))
                SetPhase(ModuleId.Dance, phase);
        });
}
