using System.Diagnostics;
using XXB.Windows.Audio;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal readonly record struct DanceNote(DanceDirection Direction, long OffsetTicks, bool IsSupplement = false);

internal sealed record DanceTimelineSnapshot(
    long DurationTicks,
    long PositionTicks,
    bool IsRecording,
    IReadOnlyList<DanceNote> Notes);

internal sealed class DanceSequence(bool useCompactTemplates = false)
{
    private readonly object gate = new();
    private readonly List<DanceNote> notes = [];
    private IReadOnlyList<DanceNote> notesSnapshot = Array.Empty<DanceNote>();
    private long recordingStartedAt;
    private long? recordingEndedAt;
    private long analyzedThrough = long.MinValue;
    private bool awaitingCompactRound;
    private long playbackOffsetTicks;
    private long upLeadTicks;
    private long leftLeadTicks;
    private long rightLeadTicks;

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
            awaitingCompactRound = useCompactTemplates;
            playbackOffsetTicks = 0;
            upLeadTicks = 0;
            leftLeadTicks = 0;
            rightLeadTicks = 0;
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

    internal int? CompleteCompactRound(DanceAudioRecognizer.CompactDiagnostics.RoundResult round)
    {
        lock (gate)
        {
            if (!awaitingCompactRound || round.Start != recordingStartedAt || round.Cutoff != recordingEndedAt)
                return null;

            var before = notes.Count;
            if (round.CompleteHistory)
            {
                foreach (var match in round.Supplements)
                    notes.Add(new(match.Direction, match.Onset - recordingStartedAt, IsSupplement: true));
            }
            if (notes.Count != before)
                RefreshNotesSnapshot();
            // The compact report is only emitted after the full matcher has drained to this cutoff.
            analyzedThrough = Math.Max(analyzedThrough, round.Cutoff);
            awaitingCompactRound = false;
            return notes.Count - before;
        }
    }

    internal void SetPlaybackOffset(int playbackOffsetMilliseconds)
    {
        lock (gate)
        {
            playbackOffsetTicks = MillisecondsToTicks(playbackOffsetMilliseconds);
            RefreshNotesSnapshot();
        }
    }

    internal void SetDirectionLeads(int upMilliseconds, int leftMilliseconds, int rightMilliseconds)
    {
        lock (gate)
        {
            upLeadTicks = MillisecondsToTicks(upMilliseconds);
            leftLeadTicks = MillisecondsToTicks(leftMilliseconds);
            rightLeadTicks = MillisecondsToTicks(rightMilliseconds);
            RefreshNotesSnapshot();
        }
    }

    private static long MillisecondsToTicks(int milliseconds) =>
        (long)Math.Round(milliseconds * (double)Stopwatch.Frequency / 1000);

    private long LeadTicks(DanceDirection direction) => direction switch
    {
        DanceDirection.Up => upLeadTicks,
        DanceDirection.Left => leftLeadTicks,
        DanceDirection.Right => rightLeadTicks,
        _ => 0
    };

    private void RefreshNotesSnapshot()
    {
        notesSnapshot = Array.AsReadOnly(notes.Select(note => note with
        {
            OffsetTicks = Math.Max(0, note.OffsetTicks + LeadTicks(note.Direction) + playbackOffsetTicks)
        }).OrderBy(note => note.OffsetTicks).ThenBy(note => note.IsSupplement).ToArray());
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

    private bool IsCompleteLocked =>
        !awaitingCompactRound && recordingEndedAt.HasValue && analyzedThrough >= recordingEndedAt.Value;

    internal bool IsComplete
    {
        get
        {
            lock (gate)
                return IsCompleteLocked;
        }
    }

    internal IReadOnlyList<DanceNote> GetPlaybackNotes(out bool complete)
    {
        lock (gate)
        {
            complete = IsCompleteLocked;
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
