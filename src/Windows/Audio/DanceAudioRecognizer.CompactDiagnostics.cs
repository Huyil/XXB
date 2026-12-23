using System.Collections.Concurrent;
using System.Diagnostics;

namespace XXB.Windows.Audio;

internal sealed partial class DanceAudioRecognizer
{
    internal sealed class CompactDiagnostics
    {
        private const double MinimumCompactScore = .60;
        private static readonly long HistoryTicks = Stopwatch.Frequency * 60;
        private static readonly long SameDirectionTicks = Stopwatch.Frequency * 90 / 1000;
        private static readonly long OtherDirectionTicks = Stopwatch.Frequency * 10 / 1000;
        private readonly Template[] compactTemplates =
        [
            LoadTemplate(typeof(DanceAudioRecognizer).Assembly, "DiagnosticUp.wav", DanceDirection.Up, 0),
            LoadTemplate(typeof(DanceAudioRecognizer).Assembly, "DiagnosticLeft.wav", DanceDirection.Left, 105),
            LoadTemplate(typeof(DanceAudioRecognizer).Assembly, "DiagnosticRight.wav", DanceDirection.Right, 180)
        ];
        private readonly AudioRingBuffer compactAudio = new(SampleRate / Decimation * 2);
        private readonly HighPassFilter compactFilter = new(SampleRate, HighPassFrequency);
        private readonly ConcurrentQueue<(long Start, long Cutoff)> rounds = new();
        private readonly List<DanceAudioMatch> fullMatches = [];
        private readonly List<CompactMatch> peaks = [];
        private readonly Peak[] pending = new Peak[3];
        private readonly long[] nextWindow = new long[3];
        private long deviceFrames;
        private long packetEnd;
        private long historyStartsAt = long.MinValue;
        private long lastPruneAt;

        private record struct Peak(double Before, double Score);
        internal readonly record struct CompactMatch(
            DanceDirection Direction, long Onset, long WindowStart, long WindowEnd, double Score);

        internal sealed record RoundResult(long Start, long Cutoff, bool CompleteHistory,
            int FullCount, IReadOnlyList<CompactMatch> Supplements, IReadOnlyList<CompactMatch> TransitionCandidates);

        private static long FrameTicks(int frames) =>
            (long)Math.Round(frames * (double)Stopwatch.Frequency / SampleRate);

        // The visual thread only queues completed windows. PCM, matches and reports stay on the audio thread.
        internal void EndRound(long start, long cutoff) => rounds.Enqueue((start, cutoff));

        internal void RecordFullMatch(DanceAudioMatch match) => fullMatches.Add(match);

        internal void Process(short[] samples, long timestamp)
        {
            if (samples.Length == 0 || (samples.Length & 1) != 0)
                return;
            if (packetEnd != 0 && Math.Abs(timestamp - packetEnd) > Stopwatch.Frequency / 1000)
            {
                compactAudio.Clear();
                compactFilter.Clear();
                Array.Clear(pending);
                Array.Clear(nextWindow);
                deviceFrames = 0;
            }

            for (var index = 0; index < samples.Length; index += Channels)
            {
                compactFilter.Process(samples[index] / 32768f, samples[index + 1] / 32768f,
                    out var left, out var right);
                if (deviceFrames++ % Decimation == 0)
                    compactAudio.Append(left, right, timestamp + FrameTicks(index / Channels));
            }
            packetEnd = timestamp + FrameTicks(samples.Length / Channels);

            for (var index = 0; index < compactTemplates.Length; index++)
            {
                var template = compactTemplates[index];
                var latest = compactAudio.Count - template.Length;
                while (nextWindow[index] <= latest)
                {
                    var start = nextWindow[index]++;
                    if (!compactAudio.TryGetNormalizedCorrelation(template, start, out var score))
                        continue;
                    var previous = pending[index];
                    if (start > 0 && previous.Score >= MinimumCompactScore &&
                        previous.Score >= previous.Before && previous.Score > score)
                    {
                        var windowStart = compactAudio.TimestampAt(start - 1);
                        var windowEnd = compactAudio.TimestampAt(start + template.Length - 2) + FrameTicks(Decimation);
                        peaks.Add(new(template.Direction, windowStart - template.OnsetOffsetTicks,
                            windowStart, windowEnd, previous.Score));
                    }
                    pending[index] = new(previous.Score, score);
                }
            }

            if (timestamp - lastPruneAt >= Stopwatch.Frequency)
            {
                lastPruneAt = timestamp;
                historyStartsAt = timestamp - HistoryTicks;
                fullMatches.RemoveAll(match => match.Timestamp < historyStartsAt);
                peaks.RemoveAll(match => match.Onset < historyStartsAt);
            }
        }

        internal bool TryComplete(long analyzedThrough, out RoundResult result)
        {
            if (!rounds.TryPeek(out var round) || analyzedThrough < round.Cutoff)
            {
                result = null!;
                return false;
            }
            rounds.TryDequeue(out _);
            var baseline = fullMatches.Where(match => match.Timestamp >= round.Start && match.Timestamp < round.Cutoff)
                .ToArray();
            var selected = new List<CompactMatch>();
            foreach (var peak in peaks.Where(match => match.Onset >= round.Start && match.Onset < round.Cutoff)
                         .OrderByDescending(match => match.Score).ThenBy(match => match.Onset))
            {
                if (!selected.Any(match => match.Direction == peak.Direction &&
                                           Math.Abs(match.Onset - peak.Onset) <= SameDirectionTicks))
                    selected.Add(peak);
            }

            var ordered = selected.OrderBy(match => match.Onset).ToArray();
            var supplements = ordered.Where(peak => peak.WindowEnd <= round.Cutoff &&
                !baseline.Any(match => Math.Abs(match.Timestamp - peak.Onset) <=
                    (match.Direction == peak.Direction ? SameDirectionTicks : OtherDirectionTicks))).ToArray();
            var transitionCandidates = ordered.Where(peak => peak.WindowEnd > round.Cutoff).ToArray();
            result = new(round.Start, round.Cutoff, round.Start >= historyStartsAt,
                baseline.Length, supplements, transitionCandidates);
            return true;
        }
    }
}
