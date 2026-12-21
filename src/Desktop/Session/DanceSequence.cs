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
    private long playbackOffsetTicks;
    private long upOffsetTicks;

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
            playbackOffsetTicks = 0;
            upOffsetTicks = 0;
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
            RefreshNotesSnapshot();
            return true;
        }
    }

    internal void SetPlaybackOffsets(int playbackOffsetMilliseconds, int upOffsetMilliseconds)
    {
        lock (gate)
        {
            playbackOffsetTicks = (long)Math.Round(
                playbackOffsetMilliseconds * (double)Stopwatch.Frequency / 1000);
            upOffsetTicks = (long)Math.Round(
                upOffsetMilliseconds * (double)Stopwatch.Frequency / 1000);
            RefreshNotesSnapshot();
        }
    }

    private void RefreshNotesSnapshot()
    {
        notesSnapshot = Array.AsReadOnly(notes.Select(note => note with
        {
            OffsetTicks = Math.Max(0, note.OffsetTicks + playbackOffsetTicks +
                (note.Direction == DanceDirection.Up ? upOffsetTicks : 0))
        }).OrderBy(note => note.OffsetTicks).ToArray());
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
            if (!IsRecording && notesSnapshot.Count > 0)
                duration = Math.Max(duration, notesSnapshot[^1].OffsetTicks);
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

    internal IReadOnlyList<DanceNote> GetPlaybackNotes(out bool complete)
    {
        lock (gate)
        {
            complete = recordingEndedAt.HasValue && analyzedThrough >= recordingEndedAt.Value;
            return notesSnapshot;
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
