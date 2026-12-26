// BpmGenie.Core - BPM detection of bpmGenie
// Ported from mosynthkey/beat_this_cpp Postprocessor.h/.cpp and beat_this_api.cpp (MIT License)

using System;
using System.Collections.Generic;

namespace bpmGenie
{
    /// <summary>
    /// Minimal peak-picking postprocessor for Beat This! logits.
    /// </summary>
    internal static class BeatThisPostprocessor
    {
        public const float DefaultFps = 50.0f;

        public static (float[] Beats, float[] Downbeats, int[] BeatCounts) Process(
            float[] beatLogits,
            float[] downbeatLogits,
            float fps = DefaultFps)
        {
            if (beatLogits.Length == 0 || downbeatLogits.Length == 0)
                return (Array.Empty<float>(), Array.Empty<float>(), Array.Empty<int>());

            List<int> beatFrames = ExtractPeaks(beatLogits);
            List<int> downbeatFrames = ExtractPeaks(downbeatLogits);

            beatFrames = DeduplicatePeaks(beatFrames, width: 1);
            downbeatFrames = DeduplicatePeaks(downbeatFrames, width: 1);

            float[] beatTimes = new float[beatFrames.Count];
            for (int i = 0; i < beatFrames.Count; i++)
                beatTimes[i] = beatFrames[i] / fps;

            var downbeatList = new List<float>(downbeatFrames.Count);
            for (int i = 0; i < downbeatFrames.Count; i++)
                downbeatList.Add(downbeatFrames[i] / fps);

            // Snap each downbeat to the nearest beat timestamp
            if (beatTimes.Length > 0 && downbeatList.Count > 0)
            {
                for (int i = 0; i < downbeatList.Count; i++)
                {
                    float dTime = downbeatList[i];
                    float minDiff = float.MaxValue;
                    int bestIdx = -1;
                    for (int j = 0; j < beatTimes.Length; j++)
                    {
                        float diff = MathF.Abs(beatTimes[j] - dTime);
                        if (diff < minDiff)
                        {
                            minDiff = diff;
                            bestIdx = j;
                        }
                    }

                    if (bestIdx >= 0)
                        downbeatList[i] = beatTimes[bestIdx];
                }

                downbeatList.Sort();
                var uniqueDownbeats = new List<float>(downbeatList.Count);
                for (int i = 0; i < downbeatList.Count; i++)
                {
                    if (i == 0 || downbeatList[i] != downbeatList[i - 1])
                        uniqueDownbeats.Add(downbeatList[i]);
                }
                downbeatList = uniqueDownbeats;
            }

            float[] downbeatTimes = downbeatList.ToArray();
            int[] beatCounts = CalculateBeatCounts(beatTimes, downbeatTimes);
            return (beatTimes, downbeatTimes, beatCounts);
        }

        private static List<int> ExtractPeaks(float[] logits)
        {
            const int halfKernel = 3; // kernel_size = 7
            var peaks = new List<int>();
            int n = logits.Length;

            for (int i = 0; i < n; i++)
            {
                float val = logits[i];
                if (val <= 0f) continue;

                int start = Math.Max(0, i - halfKernel);
                int end = Math.Min(n - 1, i + halfKernel);
                float maxVal = float.NegativeInfinity;
                for (int k = start; k <= end; k++)
                {
                    if (logits[k] > maxVal) maxVal = logits[k];
                }

                if (val == maxVal)
                    peaks.Add(i);
            }

            return peaks;
        }

        private static List<int> DeduplicatePeaks(List<int> peaks, int width)
        {
            var result = new List<int>();
            if (peaks.Count == 0) return result;

            double p = peaks[0];
            int c = 1;

            for (int i = 1; i < peaks.Count; i++)
            {
                int p2 = peaks[i];
                if (p2 - p <= width)
                {
                    c++;
                    p += (p2 - p) / c;
                }
                else
                {
                    result.Add((int)Math.Round(p, MidpointRounding.AwayFromZero));
                    p = p2;
                    c = 1;
                }
            }

            result.Add((int)Math.Round(p, MidpointRounding.AwayFromZero));
            return result;
        }

        /// <summary>
        /// Computes 1-based beat numbers within each bar (1 = downbeat) aligned with <paramref name="beats"/>.
        /// Mirrors <c>calculate_beat_counts</c> in <c>beat_this_api.cpp</c>.
        /// </summary>
        private static int[] CalculateBeatCounts(float[] beats, float[] downbeats)
        {
            int[] beatCounts = new int[beats.Length];
            if (beats.Length == 0 || downbeats.Length == 0)
                return beatCounts;

            var beatsSet = new HashSet<float>(beats);
            foreach (float dbTime in downbeats)
            {
                if (!beatsSet.Contains(dbTime))
                    return beatCounts;
            }

            int startCounter = 1;
            if (downbeats.Length >= 2)
            {
                int firstDbIdx = LowerBound(beats, downbeats[0]);
                int secondDbIdx = LowerBound(beats, downbeats[1]);
                int beatsInFirstMeasure = secondDbIdx - firstDbIdx;
                int pickupBeats = firstDbIdx;
                if (pickupBeats < beatsInFirstMeasure)
                    startCounter = beatsInFirstMeasure - pickupBeats;
            }

            int counter = startCounter;
            int dbIdx = 0;
            float nextDownbeat = downbeats[0];

            for (int i = 0; i < beats.Length; i++)
            {
                float beatTime = beats[i];
                if (dbIdx < downbeats.Length && MathF.Abs(beatTime - nextDownbeat) < 1e-6f)
                {
                    counter = 1;
                    dbIdx++;
                    nextDownbeat = dbIdx < downbeats.Length ? downbeats[dbIdx] : -1.0f;
                }
                else
                {
                    counter++;
                }
                beatCounts[i] = counter;
            }

            return beatCounts;
        }

        private static int LowerBound(float[] sorted, float value)
        {
            int lo = 0;
            int hi = sorted.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (sorted[mid] < value) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }
    }
}
