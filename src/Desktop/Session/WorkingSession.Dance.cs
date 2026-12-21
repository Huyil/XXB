using System.Diagnostics;
using System.IO;
using XXB.Windows.Audio;
using XXB.Windows.Capture;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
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
                        var keyPressMilliseconds = DanceKeyPressMilliseconds;
                        var keyReleaseMilliseconds = DanceKeyReleaseMilliseconds;
                        var sendKey = SelectDanceKeySender(DanceAutoKeyEnabled,
                            (direction, up) => SendDanceKey(direction, up, playbackToken));
                        playbackTask = ReplayDanceAsync(sequence,
                            sendKey, playbackToken,
                            playbackOffsetMilliseconds, keyPressMilliseconds, keyReleaseMilliseconds);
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

    internal static Task ReplayDanceAsync(DanceSequence sequence,
        Action<DanceDirection, bool> sendKey, CancellationToken cancellationToken,
        int playbackOffsetMilliseconds = 0, int keyPressMilliseconds = 40,
        int keyReleaseMilliseconds = 20)
    {
        sequence.SetPlaybackOffset(playbackOffsetMilliseconds);
        return Task.Factory.StartNew(() => ReplayDance(sequence, sendKey, cancellationToken,
                keyPressMilliseconds, keyReleaseMilliseconds),
            cancellationToken, TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    internal static Action<DanceDirection, bool> SelectDanceKeySender(
        bool autoKeyEnabled, Action<DanceDirection, bool> sendKey) =>
        autoKeyEnabled ? sendKey : static (_, _) => { };

    private static void ReplayDance(DanceSequence sequence,
        Action<DanceDirection, bool> sendKey, CancellationToken cancellationToken,
        int keyPressMilliseconds, int keyReleaseMilliseconds)
    {
        using var timer = new HighResolutionTimer(cancellationToken);
        var playbackStartedAt = sequence.PlaybackStartedAt;
        var minimumPulseTicks = Math.Max(1, Stopwatch.Frequency / 1000);
        var pressTicks = Stopwatch.Frequency * Math.Clamp(keyPressMilliseconds, 10, 200) / 1000;
        var releaseTicks = Stopwatch.Frequency * Math.Clamp(keyReleaseMilliseconds, 5, 100) / 1000;
        var heldKeys = new Dictionary<DanceDirection, (long PressedAt, long ReleaseAt, long GapTicks)>();
        var availableAt = new Dictionary<DanceDirection, long>();
        IReadOnlyList<DanceNote>? previousNotes = null;
        var pendingNotes = new List<DanceNote>();
        var playedNotes = new List<DanceNote>();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var notes = sequence.GetPlaybackNotes(out var complete);
                if (!ReferenceEquals(notes, previousNotes))
                {
                    // Late matches can move ahead of other notes after direction-specific adjustment.
                    pendingNotes = notes.ToList();
                    foreach (var played in playedNotes)
                        pendingNotes.Remove(played);
                    previousNotes = notes;
                }
                var hasNote = pendingNotes.Count > 0;
                var note = hasNote ? pendingNotes[0] : default;
                if (!hasNote && heldKeys.Count == 0 && complete)
                    return;

                // Leave a visible key-up before the next occurrence, including across other directions.
                foreach (var direction in heldKeys.Keys.ToArray())
                {
                    var held = heldKeys[direction];
                    for (var nextIndex = 0; nextIndex < pendingNotes.Count; nextIndex++)
                    {
                        if (pendingNotes[nextIndex].Direction != direction)
                            continue;
                        var nextPressAt = playbackStartedAt + pendingNotes[nextIndex].OffsetTicks;
                        var gapTicks = Math.Clamp((nextPressAt - held.PressedAt) / 2,
                            minimumPulseTicks, releaseTicks);
                        var releaseAt = Math.Max(held.PressedAt + minimumPulseTicks,
                            Math.Min(held.ReleaseAt, nextPressAt - gapTicks));
                        heldKeys[direction] = (held.PressedAt, releaseAt, gapTicks);
                        break;
                    }
                }

                var nextNoteAt = hasNote ? playbackStartedAt + note.OffsetTicks : long.MaxValue;
                if (hasNote)
                {
                    nextNoteAt = Math.Max(nextNoteAt, availableAt.GetValueOrDefault(note.Direction));
                    if (heldKeys.TryGetValue(note.Direction, out var held))
                        nextNoteAt = Math.Max(nextNoteAt, held.ReleaseAt + held.GapTicks);
                }
                var nextReleaseAt = heldKeys.Count > 0
                    ? heldKeys.Values.Min(held => held.ReleaseAt) : long.MaxValue;
                var nextAt = Math.Min(nextNoteAt, nextReleaseAt);
                if (!complete)
                    nextAt = Math.Min(nextAt, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500);
                timer.WaitUntil(nextAt);

                var now = Stopwatch.GetTimestamp();
                foreach (var direction in heldKeys.Where(item => item.Value.ReleaseAt <= now)
                             .Select(item => item.Key).ToArray())
                {
                    sendKey(direction, true);
                    availableAt[direction] = Stopwatch.GetTimestamp() + heldKeys[direction].GapTicks;
                    heldKeys.Remove(direction);
                }
                if (hasNote && nextNoteAt <= now && !heldKeys.ContainsKey(note.Direction) &&
                    availableAt.GetValueOrDefault(note.Direction) <= now)
                {
                    sendKey(note.Direction, false);
                    var pressedAt = Stopwatch.GetTimestamp();
                    heldKeys[note.Direction] = (pressedAt, pressedAt + pressTicks, releaseTicks);
                    playedNotes.Add(note);
                    pendingNotes.RemoveAt(0);
                }
            }
        }
        finally
        {
            foreach (var direction in heldKeys.Keys)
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
