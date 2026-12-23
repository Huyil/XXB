using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;

namespace XXB.Windows.Audio;

internal enum DanceDirection
{
    Up,
    Left,
    Right
}

internal readonly record struct DanceAudioMatch(
    DanceDirection Direction,
    long Timestamp,
    double Score);

internal sealed partial class DanceAudioRecognizer
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int Decimation = 4;
    private const int EarlyDetectionMilliseconds = 30;
    private const double HighPassFrequency = 900;
    private const double MinimumScore = 0.57;
    private const double MinimumClassMargin = 0.08;
    private const double MinimumWindowEnergyPerSample = 0.0015 * 0.0015;
    private const double MinimumEarlyScore = 0.90;
    private const double MinimumEarlyClassMargin = 0.25;
    private const int DuplicateWindowMilliseconds = 10;
    private const int EarlyTemplateLength =
        SampleRate / Decimation * EarlyDetectionMilliseconds / 1000;
    private readonly Action<DanceDirection>? onMatch;
    private readonly Action<DanceAudioMatch>? onRecordedMatch;
    private readonly Template[] templates;
    private readonly AudioRingBuffer audio;
    private readonly int longestTemplateLength;
    private readonly long maximumOnsetOffsetTicks;
    private readonly int silencePaddingFrames;
    private readonly PriorityQueue<DanceAudioMatch, long> recordedMatches = new();
    private readonly long[] nextStart;
    private readonly long[] lastEarlyMatch = [long.MinValue, long.MinValue, long.MinValue];
    private readonly Queue<long> earlyMatchStarts = new();
    private readonly long[] lastMatch = [long.MinValue, long.MinValue, long.MinValue];
    private readonly HighPassFilter highPass = new(SampleRate, HighPassFrequency);
    private long nextEarlyStart;
    private long inputFrames;
    private long nextRecordedStart;
    private long pendingWindowStart;
    private long previousPacketEnd;
    private bool silencePadded;
    private RecordedCandidate? pendingRecordedMatch;

    private readonly record struct RecordedCandidate(
        DanceDirection Direction, Template Template, long Start, double Score);

    private DanceAudioRecognizer()
    {
        templates = LoadTemplates();
        longestTemplateLength = templates.Max(template => template.Length);
        maximumOnsetOffsetTicks = templates.Max(template => template.OnsetOffsetTicks);
        silencePaddingFrames = longestTemplateLength * Decimation +
            SampleRate * DuplicateWindowMilliseconds * 2 / 1000 +
            (int)Math.Ceiling(maximumOnsetOffsetTicks * (double)SampleRate / Stopwatch.Frequency);
        audio = new AudioRingBuffer(longestTemplateLength + SampleRate / Decimation * 2);
        nextStart = new long[templates.Length];
    }

    internal DanceAudioRecognizer(Action<DanceDirection> onMatch) : this() =>
        this.onMatch = onMatch;

    internal DanceAudioRecognizer(Action<DanceAudioMatch> onRecordedMatch) : this() =>
        this.onRecordedMatch = onRecordedMatch;

    internal long AnalyzedThroughTimestamp { get; private set; } = long.MinValue;

    internal void AdvanceSilence(long timestamp)
    {
        if (onRecordedMatch is null || timestamp - previousPacketEnd < Stopwatch.Frequency / 3)
            return;

        if (previousPacketEnd != 0 && !silencePadded)
        {
            // Native packets are drained before filling a gap, so only the final cue needs padding.
            var realPacketEnd = previousPacketEnd;
            Process(new short[silencePaddingFrames * Channels], realPacketEnd);
            previousPacketEnd = realPacketEnd;
            silencePadded = true;
        }
        AdvanceRecordedMatches(timestamp - Stopwatch.Frequency / 20 - maximumOnsetOffsetTicks);
    }

    internal void Process(short[] samples) =>
        Process(samples, Stopwatch.GetTimestamp() -
            (long)Math.Round(samples.Length / (double)Channels / SampleRate * Stopwatch.Frequency));

    internal void Process(short[] samples, long packetTimestamp)
    {
        if (samples.Length == 0 || (samples.Length & 1) != 0)
            return;

        var gap = packetTimestamp - previousPacketEnd;
        if (onRecordedMatch is not null && previousPacketEnd != 0 && !silencePadded &&
            gap > Stopwatch.Frequency / 1000)
        {
            // Process-loopback streams may omit silent packets between two cues.
            var missingFrames = (int)Math.Min(silencePaddingFrames,
                Math.Round(gap * (double)SampleRate / Stopwatch.Frequency));
            Process(new short[missingFrames * Channels], previousPacketEnd);
        }
        silencePadded = false;
        if (onRecordedMatch is not null && previousPacketEnd != 0 &&
            Math.Abs(packetTimestamp - previousPacketEnd) > Stopwatch.Frequency / 20)
        {
            audio.Clear();
            highPass.Clear();
            inputFrames = 0;
            nextRecordedStart = 0;
            pendingRecordedMatch = null;
            recordedMatches.Clear();
        }
        previousPacketEnd = packetTimestamp +
            (long)Math.Round(samples.Length / (double)Channels / SampleRate * Stopwatch.Frequency);

        for (var index = 0; index < samples.Length; index += Channels)
        {
            highPass.Process(samples[index] / 32768f, samples[index + 1] / 32768f,
                out var left, out var right);
            if (inputFrames++ % Decimation == 0)
                audio.Append(left, right, packetTimestamp +
                    (long)Math.Round(index / (double)Channels / SampleRate * Stopwatch.Frequency));
        }

        if (onRecordedMatch is not null)
            DetectRecordedMatches();
        else
            DetectMatches();
    }

    private void DetectRecordedMatches()
    {
        var duplicateWindow = SampleRate / Decimation * DuplicateWindowMilliseconds / 1000;
        var latestStart = audio.Count - longestTemplateLength;
        while (nextRecordedStart <= latestStart)
        {
            var start = nextRecordedStart++;
            if (pendingRecordedMatch.HasValue && start - pendingWindowStart >= duplicateWindow)
                PublishRecordedMatch();

            var scores = MatchScores.Empty;
            foreach (var template in templates)
                if (audio.TryGetNormalizedCorrelation(template, start, out var score))
                    scores = scores.With(template, score);

            var winner = scores.Winner;
            if (winner.Score.Template is null)
                continue;
            var direction = winner.Direction;
            var bestScore = winner.Score.Score;
            var runnerUp = winner.RunnerUp;
            if (bestScore < MinimumScore || bestScore - runnerUp < MinimumClassMargin)
                continue;

            if (!pendingRecordedMatch.HasValue)
            {
                pendingWindowStart = start;
                pendingRecordedMatch = new(direction, winner.Score.Template, start, bestScore);
            }
            else if (bestScore > pendingRecordedMatch.Value.Score)
            {
                pendingWindowStart = start;
                pendingRecordedMatch = new(direction, winner.Score.Template, start, bestScore);
            }
        }

        if (nextRecordedStart > duplicateWindow)
            AdvanceRecordedMatches(audio.TimestampAt(nextRecordedStart - duplicateWindow - 1) -
                maximumOnsetOffsetTicks);
    }

    private void PublishRecordedMatch()
    {
        var match = pendingRecordedMatch!.Value;
        pendingRecordedMatch = null;
        var timestamp = audio.TimestampAt(match.Start) - match.Template.OnsetOffsetTicks;
        recordedMatches.Enqueue(new(match.Direction, timestamp, match.Score), timestamp);
    }

    private void AdvanceRecordedMatches(long timestamp)
    {
        while (recordedMatches.TryPeek(out var match, out var matchTimestamp) && matchTimestamp <= timestamp)
        {
            recordedMatches.Dequeue();
            onRecordedMatch!(match);
        }
        AnalyzedThroughTimestamp = Math.Max(AnalyzedThroughTimestamp, timestamp);
    }

    private void DetectMatches()
    {
        var duplicateWindow = SampleRate / Decimation * DuplicateWindowMilliseconds / 1000;
        DetectEarlyMatches(duplicateWindow);

        Dictionary<long, MatchScores>? scoresByStart = null;
        for (var templateIndex = 0; templateIndex < templates.Length; templateIndex++)
        {
            var template = templates[templateIndex];
            var latestStart = audio.Count - template.Length;
            while (nextStart[templateIndex] <= latestStart)
            {
                var start = nextStart[templateIndex]++;
                if (HasEarlyMatchNear(start, duplicateWindow))
                    continue;
                if (!audio.TryGetNormalizedCorrelation(template, start, out var score))
                    continue;

                scoresByStart ??= [];
                if (!scoresByStart.TryGetValue(start, out var scores))
                    scores = MatchScores.Empty;
                scores = scores.With(template, score);
                scoresByStart[start] = scores;
            }
        }

        if (scoresByStart is not null)
        {
            foreach (var entry in scoresByStart.OrderBy(entry => entry.Key))
            {
                var winner = entry.Value.Winner;
                if (winner.Score.Template is null)
                    continue;
                var direction = winner.Direction;
                var score = winner.Score.Score;
                var runnerUp = winner.RunnerUp;
                if (score < MinimumScore || score - runnerUp < MinimumClassMargin)
                    continue;

                var directionIndex = (int)direction;
                var previousMatch = lastMatch[directionIndex];
                if (previousMatch != long.MinValue && entry.Key - previousMatch < duplicateWindow)
                    continue;

                lastMatch[directionIndex] = entry.Key;
                onMatch!(direction);
            }
        }

        PruneEarlyMatchStarts(duplicateWindow);
    }

    private void DetectEarlyMatches(int duplicateWindow)
    {
        var latestStart = audio.Count - EarlyTemplateLength;
        while (nextEarlyStart <= latestStart)
        {
            var start = nextEarlyStart++;
            var scores = MatchScores.Empty;
            foreach (var template in templates)
            {
                if (audio.TryGetNormalizedCorrelation(
                        template, start, EarlyTemplateLength, template.EarlyEnergy, out var templateScore))
                    scores = scores.With(template, templateScore);
            }

            var winner = scores.Winner;
            if (winner.Score.Template is null)
                continue;
            var direction = winner.Direction;
            var score = winner.Score.Score;
            var runnerUp = winner.RunnerUp;
            if (score < MinimumEarlyScore || score - runnerUp < MinimumEarlyClassMargin)
                continue;

            var directionIndex = (int)direction;
            var previousMatch = lastEarlyMatch[directionIndex];
            if (previousMatch != long.MinValue && start - previousMatch < duplicateWindow)
                continue;

            lastEarlyMatch[directionIndex] = start;
            earlyMatchStarts.Enqueue(start);
            onMatch!(direction);
        }
    }

    private bool HasEarlyMatchNear(long start, int duplicateWindow)
    {
        var earliest = start - duplicateWindow;
        var latest = start + duplicateWindow;
        foreach (var earlyStart in earlyMatchStarts)
        {
            if (earlyStart > latest)
                return false;
            if (earlyStart >= earliest)
                return true;
        }

        return false;
    }

    private void PruneEarlyMatchStarts(int duplicateWindow)
    {
        var oldestUnmatchedStart = audio.Count - longestTemplateLength - duplicateWindow;
        while (earlyMatchStarts.Count > 0 && earlyMatchStarts.Peek() < oldestUnmatchedStart)
            earlyMatchStarts.Dequeue();
    }

    private static Template[] LoadTemplates()
    {
        var assembly = typeof(DanceAudioRecognizer).Assembly;
        var templates = new List<Template>();
        AddMultiTemplates(templates, assembly, DanceDirection.Up, 0);
        AddMultiTemplates(templates, assembly, DanceDirection.Left, 0);
        AddMultiTemplates(templates, assembly, DanceDirection.Right, 0);
        return templates.ToArray();

        static void AddMultiTemplates(
            List<Template> templates, Assembly assembly, DanceDirection direction,
            int onsetOffsetMilliseconds)
        {
            var name = direction.ToString();
            for (var index = 1; index <= 5; index++)
                templates.Add(LoadTemplate(assembly, $"DanceMulti{name}{index:00}.wav",
                    direction, onsetOffsetMilliseconds));
        }
    }

    private static Template LoadTemplate(Assembly assembly, string fileName, DanceDirection direction,
        int onsetOffsetMilliseconds)
    {
        var resourceName = assembly.GetManifestResourceNames().SingleOrDefault(name =>
            name.EndsWith($".Audio.Templates.{fileName}", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"内置音频模板缺失：{fileName}");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"无法读取内置音频模板：{fileName}");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var (data, channels, sampleRate, bitsPerSample, formatTag) = ReadWave(buffer.ToArray());
        if (formatTag != 1 || channels != Channels || sampleRate != SampleRate || bitsPerSample != 16 ||
            data.Length % (Channels * sizeof(short)) != 0)
            throw new InvalidDataException($"音频模板格式无效：{fileName}");

        var frameCount = data.Length / (Channels * sizeof(short));
        var leftSamples = new List<float>((frameCount + Decimation - 1) / Decimation);
        var rightSamples = new List<float>(leftSamples.Capacity);
        var filter = new HighPassFilter(SampleRate, HighPassFrequency);
        for (var frame = 0; frame < frameCount; frame++)
        {
            var byteOffset = frame * Channels * sizeof(short);
            filter.Process(
                BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(byteOffset, sizeof(short))) / 32768f,
                BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(byteOffset + sizeof(short), sizeof(short))) / 32768f,
                out var filteredLeft, out var filteredRight);
            if (frame % Decimation == 0)
            {
                leftSamples.Add(filteredLeft);
                rightSamples.Add(filteredRight);
            }
        }

        var templateLeft = leftSamples.ToArray();
        var templateRight = rightSamples.ToArray();
        var energy = Energy(templateLeft) + Energy(templateRight);
        if (templateLeft.Length < EarlyTemplateLength || energy < 1e-6)
            throw new InvalidDataException($"音频模板过短或静音：{fileName}");
        var earlyEnergy = Energy(templateLeft.AsSpan(0, EarlyTemplateLength)) +
                          Energy(templateRight.AsSpan(0, EarlyTemplateLength));
        return new Template(direction, templateLeft, templateRight, energy, earlyEnergy,
            Stopwatch.Frequency * onsetOffsetMilliseconds / 1000);
    }

    private static (byte[] Data, ushort Channels, uint SampleRate, ushort BitsPerSample, ushort FormatTag)
        ReadWave(byte[] wave)
    {
        if (wave.Length < 12 ||
            !wave.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !wave.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("内置音频模板不是 RIFF/WAVE 文件。");

        ushort channels = 0;
        ushort bitsPerSample = 0;
        ushort formatTag = 0;
        uint sampleRate = 0;
        byte[]? data = null;
        var offset = 12;
        while (offset + 8 <= wave.Length)
        {
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(offset + 4, 4));
            var chunkStart = offset + 8;
            var chunkEnd = (long)chunkStart + chunkSize;
            if (chunkEnd > wave.Length)
                throw new InvalidDataException("内置音频模板的 WAVE 区块超出文件范围。");

            if (wave.AsSpan(offset, 4).SequenceEqual("fmt "u8))
            {
                if (chunkSize < 16)
                    throw new InvalidDataException("内置音频模板的格式区块长度不足。");
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(chunkStart, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(chunkStart + 2, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(chunkStart + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(chunkStart + 14, 2));
            }
            else if (wave.AsSpan(offset, 4).SequenceEqual("data"u8))
            {
                data = wave.AsSpan(chunkStart, checked((int)chunkSize)).ToArray();
            }

            offset = checked((int)chunkEnd) + (int)(chunkSize & 1);
        }

        return data is null
            ? throw new InvalidDataException("内置音频模板缺少音频数据区块。")
            : (data, channels, sampleRate, bitsPerSample, formatTag);
    }

    private static double Energy(ReadOnlySpan<float> samples)
    {
        double energy = 0;
        foreach (var sample in samples)
            energy += sample * sample;
        return energy;
    }

    private sealed record Template(
        DanceDirection Direction,
        float[] Left,
        float[] Right,
        double Energy,
        double EarlyEnergy,
        long OnsetOffsetTicks)
    {
        public int Length => Left.Length;
    }

    private readonly record struct DirectionScore(double Score, Template? Template)
    {
        public static DirectionScore Empty => new(0, null);
    }

    private readonly record struct MatchScores(
        DirectionScore Up, DirectionScore Left, DirectionScore Right)
    {
        public static MatchScores Empty =>
            new(DirectionScore.Empty, DirectionScore.Empty, DirectionScore.Empty);

        public MatchScores With(Template template, double score)
        {
            var candidate = new DirectionScore(score, template);
            return template.Direction switch
            {
                DanceDirection.Up => candidate.Score > Up.Score ? this with { Up = candidate } : this,
                DanceDirection.Left => candidate.Score > Left.Score ? this with { Left = candidate } : this,
                DanceDirection.Right => candidate.Score > Right.Score ? this with { Right = candidate } : this,
                _ => this
            };
        }

        public (DanceDirection Direction, DirectionScore Score, double RunnerUp) Winner
        {
            get
            {
                var first = (Direction: DanceDirection.Up, Score: Up);
                var second = (Direction: DanceDirection.Left, Score: Left);
                var third = (Direction: DanceDirection.Right, Score: Right);
                if (first.Score.Score < second.Score.Score)
                    (first, second) = (second, first);
                if (second.Score.Score < third.Score.Score)
                    (second, third) = (third, second);
                if (first.Score.Score < second.Score.Score)
                    (first, second) = (second, first);
                return (first.Direction, first.Score, second.Score.Score);
            }
        }
    }

    private sealed class AudioRingBuffer(int capacity)
    {
        private readonly float[] left = new float[capacity];
        private readonly float[] right = new float[capacity];
        private readonly double[] energyPrefix = new double[capacity + 1];
        private readonly long[] timestamps = new long[capacity];
        private double totalEnergy;

        public long Count { get; private set; }

        public long TimestampAt(long index) => timestamps[(int)(index % capacity)];

        public void Clear()
        {
            Count = 0;
            totalEnergy = 0;
            Array.Clear(energyPrefix);
        }

        public void Append(float leftSample, float rightSample, long timestamp)
        {
            var slot = (int)(Count % capacity);
            left[slot] = leftSample;
            right[slot] = rightSample;
            timestamps[slot] = timestamp;
            totalEnergy += leftSample * leftSample + rightSample * rightSample;
            energyPrefix[(int)((Count + 1) % energyPrefix.Length)] = totalEnergy;
            Count++;
        }

        public bool TryGetNormalizedCorrelation(Template template, long start, out double score)
            => TryGetNormalizedCorrelation(template, start, template.Length, template.Energy, out score);

        public bool TryGetNormalizedCorrelation(
            Template template,
            long start,
            int length,
            double templateEnergy,
            out double score,
            int templateOffset = 0)
        {
            score = 0;
            if (length <= 0 || templateOffset < 0 || templateOffset > template.Length - length ||
                start < Math.Max(0, Count - capacity) || start + length > Count)
                return false;

            var end = start + length;
            var inputEnergy = energyPrefix[(int)(end % energyPrefix.Length)] -
                              energyPrefix[(int)(start % energyPrefix.Length)];
            if (inputEnergy < length * MinimumWindowEnergyPerSample)
                return true;

            var slot = (int)(start % capacity);
            var firstLength = Math.Min(length, capacity - slot);
            var dot =
                Dot(template.Left.AsSpan(templateOffset, firstLength), left.AsSpan(slot, firstLength)) +
                Dot(template.Right.AsSpan(templateOffset, firstLength), right.AsSpan(slot, firstLength));
            var remaining = length - firstLength;
            if (remaining > 0)
            {
                dot += Dot(template.Left.AsSpan(templateOffset + firstLength, remaining), left.AsSpan(0, remaining));
                dot += Dot(template.Right.AsSpan(templateOffset + firstLength, remaining), right.AsSpan(0, remaining));
            }

            score = Math.Clamp(dot / Math.Sqrt(templateEnergy * inputEnergy), -1, 1);
            return true;
        }

        private static double Dot(ReadOnlySpan<float> first, ReadOnlySpan<float> second)
        {
            var vectorWidth = Vector<float>.Count;
            var vectorSum = Vector<float>.Zero;
            var index = 0;
            for (; index <= first.Length - vectorWidth; index += vectorWidth)
                vectorSum += new Vector<float>(first.Slice(index, vectorWidth)) *
                             new Vector<float>(second.Slice(index, vectorWidth));

            double sum = 0;
            for (var lane = 0; lane < vectorWidth; lane++)
                sum += vectorSum[lane];
            for (; index < first.Length; index++)
                sum += first[index] * second[index];
            return sum;
        }
    }

    private sealed class HighPassFilter
    {
        private readonly double b0;
        private readonly double b1;
        private readonly double b2;
        private readonly double a1;
        private readonly double a2;
        private double leftZ1;
        private double leftZ2;
        private double rightZ1;
        private double rightZ2;

        public HighPassFilter(double sampleRate, double cutoff)
        {
            var k = Math.Tan(Math.PI * cutoff / sampleRate);
            var scale = 1 / (1 + Math.Sqrt(2) * k + k * k);
            b0 = scale;
            b1 = -2 * scale;
            b2 = scale;
            a1 = 2 * (k * k - 1) * scale;
            a2 = (1 - Math.Sqrt(2) * k + k * k) * scale;
        }

        public void Process(float leftInput, float rightInput, out float leftOutput, out float rightOutput)
        {
            leftOutput = (float)Filter(leftInput, ref leftZ1, ref leftZ2);
            rightOutput = (float)Filter(rightInput, ref rightZ1, ref rightZ2);
        }

        public void Clear()
        {
            leftZ1 = leftZ2 = rightZ1 = rightZ2 = 0;
        }

        private double Filter(float input, ref double z1, ref double z2)
        {
            var output = b0 * input + z1;
            z1 = b1 * input - a1 * output + z2;
            z2 = b2 * input - a2 * output;
            return output;
        }
    }
}
