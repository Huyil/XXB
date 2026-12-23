using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Windows.Audio;
using XXB.Windows.Capture;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private static readonly TimeSpan DanceCaptureFrameDelay = TimeSpan.FromMilliseconds(8);
    private static readonly TimeSpan DefaultCaptureFrameDelay = TimeSpan.FromMilliseconds(33);
    private const int DanceJudgmentDelayMilliseconds = 120;
    private const int DanceJudgmentRetryMilliseconds = 50;
    private const int DanceJudgmentTimeoutMilliseconds = 450;
    private static readonly long DanceJudgmentDelayTicks = MillisecondsToTicks(DanceJudgmentDelayMilliseconds);
    private static readonly long DanceJudgmentRetryTicks = MillisecondsToTicks(DanceJudgmentRetryMilliseconds);
    private static readonly long DanceJudgmentTimeoutTicks = MillisecondsToTicks(DanceJudgmentTimeoutMilliseconds);
    private readonly object danceKeyLock = new();
    private readonly HashSet<ushort> danceKeysDown = [];
    private DanceSequence? danceTimelineSequence;
    private int dancePerfectCount;
    private int danceGreatCount;
    private int danceWrongCount;

    public event Action? DanceJudgmentCountsChanged;
    public int DancePerfectCount => Volatile.Read(ref dancePerfectCount);
    public int DanceGreatCount => Volatile.Read(ref danceGreatCount);
    public int DanceWrongCount => Volatile.Read(ref danceWrongCount);

    private void ResetDanceJudgmentCounts()
    {
        Interlocked.Exchange(ref dancePerfectCount, 0);
        Interlocked.Exchange(ref danceGreatCount, 0);
        Interlocked.Exchange(ref danceWrongCount, 0);
    }

    private void RecordDanceJudgment(DanceJudgment judgment)
    {
        switch (judgment)
        {
            case DanceJudgment.Perfect:
                Interlocked.Increment(ref dancePerfectCount);
                break;
            case DanceJudgment.Great:
                Interlocked.Increment(ref danceGreatCount);
                break;
            case DanceJudgment.Wrong:
                Interlocked.Increment(ref danceWrongCount);
                break;
            default:
                return;
        }
        PostToUi(() =>
        {
            if (!disposed)
                DanceJudgmentCountsChanged?.Invoke();
        });
    }

    private sealed class PendingDanceJudgment(
        DanceDirection direction, long pressedAt, long offsetTicks, CapturedFrame? baselineFrame)
    {
        public DanceDirection Direction { get; } = direction;
        public long PressedAt { get; } = pressedAt;
        public long OffsetTicks { get; } = offsetTicks;
        /// <summary>按键发送前的最新画面，用来排除上一拍残留的判定文字。</summary>
        public CapturedFrame? BaselineFrame { get; } = baselineFrame;
        /// <summary>下一次按键到来前必须结束，避免把下一拍的弹窗算给本次按键。</summary>
        public long Deadline { get; set; } = long.MaxValue;
        public long NextAttemptAt { get; set; } = long.MinValue;
    }

    private static long MillisecondsToTicks(int milliseconds) =>
        Stopwatch.Frequency * milliseconds / 1000;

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
        var moduleOrigin = Stopwatch.GetTimestamp();
        var pendingLogs = new ConcurrentQueue<string>();
        var sequence = new DanceSequence();
        using var vision = new DanceVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates"));
        using var judge = new DanceJudgeVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates"));
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) =>
        {
            if (sequence.Record(match))
                pendingLogs.Enqueue(
                    $"提示音 {DanceDirectionLabel(match.Direction)} 起点 +{DanceMilliseconds(match.Timestamp - moduleOrigin)}ms");
        });
        SetDancePhase("准备预演");
        // 预演阶段缩短截屏间隔，尽量在“记住/一起跳”出现后的第一帧就检测到。
        capture.SetFrameDelay(DanceCaptureFrameDelay);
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
            await ObserveDanceAsync(vision, judge, sequence, processId, captureTask, token,
                moduleOrigin, pendingLogs).ConfigureAwait(false);
        }
        finally
        {
            source.Cancel();
            ReleaseDanceInput();
            try { await captureTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            capture.SetFrameDelay(DefaultCaptureFrameDelay);
            FlushDanceLogs(pendingLogs);
        }
    }

    private async Task ObserveDanceAsync(DanceVision vision, DanceJudgeVision judge, DanceSequence sequence,
        uint processId, Task captureTask, CancellationToken cancellationToken, long moduleOrigin,
        ConcurrentQueue<string> pendingLogs)
    {
        var latch = new DanceCueLatch();
        long lastFrame = -1;
        CancellationTokenSource? playbackSource = null;
        Task? playbackTask = null;
        var pendingJudgments = new ConcurrentQueue<PendingDanceJudgment>();
        var activeJudgments = new List<PendingDanceJudgment>();
        var slotVotes = new int[4];
        var playerSlot = -1;
        var loggedSlot = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FlushDanceLogs(pendingLogs);
                while (pendingJudgments.TryDequeue(out var incoming))
                {
                    if (activeJudgments.Count > 0)
                    {
                        var previous = activeJudgments[^1];
                        previous.Deadline = Math.Min(previous.Deadline, incoming.PressedAt);
                    }
                    activeJudgments.Add(incoming);
                }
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
                    // 优先使用画面内容时刻：PrintWindow 为调用前的请求时间，WGC 为帧呈现时间。
                    var timestamp = frame.CapturedContentTimestamp != 0
                        ? frame.CapturedContentTimestamp
                        : frame.CapturedAtTimestamp != 0
                            ? frame.CapturedAtTimestamp
                            : Stopwatch.GetTimestamp();
                    if (playerSlot < 0)
                    {
                        using var slotImage = CapturedFrameMat.Create(frame);
                        var detectedSlot = DanceJudgeVision.DetectPlayerSlot(slotImage, frame);
                        if (detectedSlot >= 0 && ++slotVotes[detectedSlot] >= 3)
                        {
                            playerSlot = detectedSlot;
                            if (loggedSlot != detectedSlot + 1)
                            {
                                loggedSlot = detectedSlot + 1;
                                pendingLogs.Enqueue($"人物位置 {loggedSlot} 号（金色数字）");
                            }
                        }
                    }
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
                        // 每轮（每首歌）开头重新按金色数字确认人物位置。
                        playerSlot = -1;
                        Array.Clear(slotVotes);
                        while (pendingJudgments.TryDequeue(out _)) { }
                        activeJudgments.Clear();
                        pendingLogs.Enqueue(
                            $"预演锚点 帧 {frame.Sequence} +{DanceMilliseconds(timestamp - moduleOrigin)}ms");
                        SetDancePhase("预演中");
                    }
                    else if (cue == DanceCue.Start && sequence.BeginPlayback(timestamp))
                    {
                        playbackSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var playbackToken = playbackSource.Token;
                        var playbackOffsetMilliseconds = DancePlaybackOffsetMilliseconds;
                        var keyPressMilliseconds = DanceKeyPressMilliseconds;
                        var keyReleaseMilliseconds = DanceKeyReleaseMilliseconds;
                        var upLeadMilliseconds = DanceUpLeadMilliseconds;
                        var leftLeadMilliseconds = DanceLeftLeadMilliseconds;
                        var rightLeadMilliseconds = DanceRightLeadMilliseconds;
                        pendingLogs.Enqueue(
                            $"正式锚点 帧 {frame.Sequence} +{DanceMilliseconds(timestamp - moduleOrigin)}ms；" +
                            $"偏移 {DanceSignedMilliseconds(playbackOffsetMilliseconds)} " +
                            $"上 {DanceSignedMilliseconds(upLeadMilliseconds)} " +
                            $"左 {DanceSignedMilliseconds(leftLeadMilliseconds)} " +
                            $"右 {DanceSignedMilliseconds(rightLeadMilliseconds)} " +
                            $"按住 {keyPressMilliseconds} 松开 {keyReleaseMilliseconds}");
                        var autoKeyEnabled = DanceAutoKeyEnabled;
                        var sendKey = SelectDanceKeySender(autoKeyEnabled,
                            (direction, up) =>
                            {
                                // 先取按键前最近一帧作基线：新弹窗相对它必须是“新出现”的。
                                var baselineFrame = LatestCapturedFrame;
                                var sentAt = Stopwatch.GetTimestamp();
                                SendDanceKey(direction, up, playbackToken);
                                if (!up)
                                {
                                    pendingJudgments.Enqueue(
                                        new PendingDanceJudgment(direction, sentAt, sentAt - timestamp, baselineFrame));
                                    pendingLogs.Enqueue(
                                        $"按键 {DanceDirectionLabel(direction)} 按下 +{DanceMilliseconds(sentAt - timestamp)}ms（相对正式锚点）");
                                }
                            });
                        playbackTask = ReplayDanceAsync(sequence,
                            sendKey, playbackToken,
                            playbackOffsetMilliseconds, keyPressMilliseconds, keyReleaseMilliseconds,
                            upLeadMilliseconds, leftLeadMilliseconds, rightLeadMilliseconds);
                        SetDancePhase("正式演出");
                    }

                    // 判定文字与按键几乎同时出现：按下后延迟取帧，并只认相对按键前基线新出现的字样，
                    // 不占用按键调度线程；多拍重叠时各自按自己的基线/截止时刻处理。
                    Mat? judgeImage = null;
                    try
                    {
                        for (var index = 0; index < activeJudgments.Count;)
                        {
                            var pendingPress = activeJudgments[index];
                            if (timestamp >= pendingPress.Deadline)
                            {
                                activeJudgments.RemoveAt(index);
                                pendingLogs.Enqueue(
                                    FormatDanceJudgment(pendingPress, DanceJudgmentObservation.None) +
                                    "（下一按键前未识别）");
                                continue;
                            }
                            var elapsed = timestamp - pendingPress.PressedAt;
                            if (elapsed < DanceJudgmentDelayTicks || timestamp < pendingPress.NextAttemptAt)
                            {
                                index++;
                                continue;
                            }
                            pendingPress.NextAttemptAt = timestamp + DanceJudgmentRetryTicks;
                            if (playerSlot < 0)
                            {
                                if (elapsed >= DanceJudgmentTimeoutTicks)
                                {
                                    activeJudgments.RemoveAt(index);
                                    pendingLogs.Enqueue(
                                        FormatDanceJudgment(pendingPress, DanceJudgmentObservation.None) +
                                        "（人物位置未知）");
                                    continue;
                                }
                                index++;
                                continue;
                            }
                            judgeImage ??= CapturedFrameMat.Create(frame);
                            var observation = judge.Observe(judgeImage, frame, playerSlot,
                                pendingPress.BaselineFrame);
                            var timedOut = elapsed >= DanceJudgmentTimeoutTicks;
                            var usedFallback = false;
                            if (observation.Judgment == DanceJudgment.None && timedOut)
                            {
                                // 超时仍没有“新出现”的字样时，回退到当前最强弹窗，
                                // 以覆盖同档连击在同位置刷新等基线无法区分的情形。
                                var currentOnly = judge.Observe(judgeImage, frame, playerSlot);
                                if (currentOnly.Judgment != DanceJudgment.None)
                                {
                                    observation = currentOnly;
                                    usedFallback = true;
                                }
                            }
                            if (observation.Judgment != DanceJudgment.None || timedOut)
                            {
                                activeJudgments.RemoveAt(index);
                                if (observation.Judgment != DanceJudgment.None)
                                    RecordDanceJudgment(observation.Judgment);
                                pendingLogs.Enqueue(FormatDanceJudgment(pendingPress, observation) +
                                    (usedFallback ? "（超时沿用当前弹窗）" : string.Empty));
                                continue;
                            }
                            index++;
                        }
                    }
                    finally
                    {
                        judgeImage?.Dispose();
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
            FlushDanceLogs(pendingLogs);
        }
    }

    private static string DanceDirectionLabel(DanceDirection direction) => direction switch
    {
        DanceDirection.Up => "上",
        DanceDirection.Left => "左",
        DanceDirection.Right => "右",
        _ => direction.ToString()
    };

    private static string DanceMilliseconds(long ticks) =>
        (ticks * 1000d / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    private static string DanceSignedMilliseconds(int milliseconds) =>
        milliseconds.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    private static string DanceSignedMilliseconds(long ticks) =>
        (ticks * 1000d / Stopwatch.Frequency).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture);

    private static string FormatDanceJudgment(PendingDanceJudgment press, DanceJudgmentObservation observation)
    {
        var tier = observation.Judgment switch
        {
            DanceJudgment.Perfect => "完美",
            DanceJudgment.Great => "优秀",
            DanceJudgment.Wrong => "错失",
            _ => "未识别"
        };
        return $"判定 {tier} {DanceDirectionLabel(press.Direction)} " +
               $"{DanceSignedMilliseconds(press.OffsetTicks)}ms" +
               $"（{observation.Score:F2}/{observation.RunnerUpScore:F2}）";
    }

    private void FlushDanceLogs(ConcurrentQueue<string> pendingLogs)
    {
        while (pendingLogs.TryDequeue(out var message))
            Log(LogLevel.Normal, "跳舞", message);
    }

    private void ClearDanceTimeline(DanceSequence sequence)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref danceTimelineSequence, null, sequence), sequence))
            PostToUi(Notify);
    }

    internal static Task ReplayDanceAsync(DanceSequence sequence,
        Action<DanceDirection, bool> sendKey, CancellationToken cancellationToken,
        int playbackOffsetMilliseconds = 0, int keyPressMilliseconds = 40,
        int keyReleaseMilliseconds = 20, int upLeadMilliseconds = 0,
        int leftLeadMilliseconds = 0, int rightLeadMilliseconds = 0)
    {
        sequence.SetPlaybackOffset(playbackOffsetMilliseconds);
        sequence.SetDirectionLeads(upLeadMilliseconds, leftLeadMilliseconds, rightLeadMilliseconds);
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
        var consumedNotes = new List<DanceNote>();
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
                    foreach (var consumed in consumedNotes)
                        pendingNotes.Remove(consumed);
                    var observedAt = Stopwatch.GetTimestamp();
                    pendingNotes.RemoveAll(note =>
                    {
                        if (!note.IsSupplement || playbackStartedAt + note.OffsetTicks > observedAt ||
                            previousNotes?.Contains(note) == true)
                            return false;
                        consumedNotes.Add(note);
                        return true;
                    });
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
                        if (pendingNotes[nextIndex].IsSupplement || pendingNotes[nextIndex].Direction != direction)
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
                if (hasNote && !note.IsSupplement)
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
                // A supplement must fit without shortening or shifting any full-template key.
                if (hasNote && note.IsSupplement && nextNoteAt <= now &&
                    (heldKeys.ContainsKey(note.Direction) || availableAt.GetValueOrDefault(note.Direction) > now ||
                     pendingNotes.Any(next => !next.IsSupplement && next.Direction == note.Direction &&
                         playbackStartedAt + next.OffsetTicks < now + pressTicks + releaseTicks)))
                {
                    consumedNotes.Add(note);
                    pendingNotes.RemoveAt(0);
                    continue;
                }
                if (hasNote && nextNoteAt <= now && !heldKeys.ContainsKey(note.Direction) &&
                    availableAt.GetValueOrDefault(note.Direction) <= now)
                {
                    sendKey(note.Direction, false);
                    var pressedAt = Stopwatch.GetTimestamp();
                    heldKeys[note.Direction] = (pressedAt, pressedAt + pressTicks, releaseTicks);
                    consumedNotes.Add(note);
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
