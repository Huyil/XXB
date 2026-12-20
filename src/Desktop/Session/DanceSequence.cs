using System.Diagnostics;
using XXB.Windows.Audio;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal readonly record struct DanceNote(DanceDirection Direction, long OffsetTicks);

internal sealed record DanceTimelineSnapshot(
    long DurationTicks,
    long PositionTicks,
    bool IsRecording,
    IReadOnlyList<DanceNote> Notes);

internal sealed class DanceSequence
{
    private readonly object gate = new();
    private readonly List<DanceNote> notes = [];
    private IReadOnlyList<DanceNote> notesSnapshot = Array.Empty<DanceNote>();
    private long recordingStartedAt;
    private long? recordingEndedAt;
    private long analyzedThrough = long.MinValue;

    internal long PlaybackStartedAt { get; private set; }
    internal bool IsRecording { get; private set; }

    internal int Count
    {
        get { lock (gate) return notes.Count; }
    }

    internal void BeginRecording(long timestamp)
    {
        lock (gate)
        {
            notes.Clear();
            notesSnapshot = Array.Empty<DanceNote>();
            recordingStartedAt = timestamp;
            recordingEndedAt = null;
            analyzedThrough = long.MinValue;
            PlaybackStartedAt = 0;
            IsRecording = true;
        }
    }

    internal bool BeginPlayback(long timestamp)
    {
        lock (gate)
        {
            if (!IsRecording || timestamp < recordingStartedAt)
                return false;
            recordingEndedAt = timestamp;
            PlaybackStartedAt = timestamp;
            IsRecording = false;
            return true;
        }
    }

    internal bool Record(DanceAudioMatch match)
    {
        lock (gate)
        {
            if ((!IsRecording && !recordingEndedAt.HasValue) ||
                match.Timestamp < recordingStartedAt ||
                recordingEndedAt.HasValue && match.Timestamp >= recordingEndedAt.Value)
                return false;
            notes.Add(new(match.Direction, match.Timestamp - recordingStartedAt));
            notesSnapshot = Array.AsReadOnly(notes.ToArray());
            return true;
        }
    }

    internal DanceTimelineSnapshot? GetTimelineSnapshot(long timestamp)
    {
        lock (gate)
        {
            if (!IsRecording && !recordingEndedAt.HasValue)
                return null;

            var duration = recordingEndedAt is { } endedAt
                ? endedAt - recordingStartedAt
                : Math.Max(0, timestamp - recordingStartedAt);
            var position = IsRecording
                ? duration
                : Math.Clamp(timestamp - PlaybackStartedAt, 0, duration);
            return new(duration, position, IsRecording, notesSnapshot);
        }
    }

    internal void AdvanceAudio(long timestamp)
    {
        lock (gate)
            analyzedThrough = Math.Max(analyzedThrough, timestamp);
    }

    internal bool IsComplete
    {
        get
        {
            lock (gate)
                return recordingEndedAt.HasValue && analyzedThrough >= recordingEndedAt.Value;
        }
    }

    internal bool TryGetNote(int index, out DanceNote note, out bool complete)
    {
        lock (gate)
        {
            note = index < notes.Count ? notes[index] : default;
            complete = recordingEndedAt.HasValue && analyzedThrough >= recordingEndedAt.Value;
            return index < notes.Count;
        }
    }
}

internal sealed class DanceCueLatch
{
    private DanceCue visibleCue;
    private long? missingSince;

    internal DanceCue Observe(DanceCue cue, long timestamp)
    {
        if (cue == DanceCue.None)
        {
            missingSince ??= timestamp;
            if (Stopwatch.GetElapsedTime(missingSince.Value, timestamp).TotalMilliseconds >= 150)
                visibleCue = DanceCue.None;
            return DanceCue.None;
        }

        missingSince = null;
        if (cue == visibleCue)
            return DanceCue.None;
        visibleCue = cue;
        return cue;
    }
}
