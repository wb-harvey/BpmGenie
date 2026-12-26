// BpmGenie.Core - BPM detection of bpmGenie
// Ported from mosynthkey/beat_this_cpp DBNPostprocessor.h/.cpp (MIT License)
// Algorithm reference: madmom DBNDownBeatTrackingProcessor (Sebastian Böck et al., BSD 2-Clause)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace bpmGenie
{
    /// <summary>
    /// Madmom-compatible Dynamic Bayesian Network (HMM + checkpointed Viterbi) beat and downbeat
    /// postprocessor. Precomputed state spaces and transition models are immutable and thread-safe.
    /// </summary>
    internal sealed class BeatThisDbnPostprocessor
    {
        private readonly BeatThisDbnConfig _cfg;
        private readonly BarHmm[] _hmms;

        public BeatThisDbnPostprocessor(BeatThisDbnConfig? config = null)
        {
            _cfg = config ?? new BeatThisDbnConfig();
            double minInterval = 60.0 * _cfg.Fps / _cfg.MaxBpm;
            double maxInterval = 60.0 * _cfg.Fps / _cfg.MinBpm;

            _hmms = new BarHmm[_cfg.BeatsPerBar.Count];
            for (int i = 0; i < _cfg.BeatsPerBar.Count; i++)
            {
                var ss = new BarStateSpace(_cfg.BeatsPerBar[i], minInterval, maxInterval);
                var tm = new BarTransitionModel(ss, _cfg.TransitionLambda);
                var om = new RnnDownBeatObservationModel(ss, _cfg.ObservationLambda);
                _hmms[i] = new BarHmm(ss, tm, om);
            }
        }

        public (float[] Beats, float[] Downbeats, int[] BeatCounts) Process(
            float[] beatLogits,
            float[] downbeatLogits,
            CancellationToken ct)
        {
            if (beatLogits.Length == 0 || beatLogits.Length != downbeatLogits.Length)
                return (Array.Empty<float>(), Array.Empty<float>(), Array.Empty<int>());

            (double[] beatAct, double[] dbAct) = LogitsToCombinedAct(beatLogits, downbeatLogits);
            (double[] trimBeat, double[] trimDb, int first) = ThresholdActivations(beatAct, dbAct, _cfg.Threshold);

            if (trimBeat.Length == 0)
                return (Array.Empty<float>(), Array.Empty<float>(), Array.Empty<int>());

            var viterbiResults = new (uint[] Path, double LogProb)[_hmms.Length];
            for (int i = 0; i < _hmms.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                viterbiResults[i] = _hmms[i].Viterbi(trimBeat, trimDb, ct);
            }

            int best = 0;
            for (int i = 1; i < viterbiResults.Length; i++)
            {
                if (viterbiResults[i].LogProb > viterbiResults[best].LogProb)
                    best = i;
            }

            uint[] path = viterbiResults[best].Path;
            if (path.Length == 0)
                return (Array.Empty<float>(), Array.Empty<float>(), Array.Empty<int>());

            BarStateSpace ss = _hmms[best].StateSpace;
            RnnDownBeatObservationModel om = _hmms[best].ObservationModel;

            int[] beatNumbers = new int[path.Length];
            for (int i = 0; i < path.Length; i++)
                beatNumbers[i] = (int)ss.StatePositions[path[i]] + 1;

            var beats = new List<float>();
            var downbeats = new List<float>();
            var counts = new List<int>();

            if (_cfg.Correct)
            {
                bool[] beatRange = new bool[path.Length];
                bool anyBeat = false;
                for (int i = 0; i < path.Length; i++)
                {
                    bool isBeat = om.Pointers[path[i]] >= 1;
                    beatRange[i] = isBeat;
                    if (isBeat) anyBeat = true;
                }

                if (!anyBeat)
                    return (Array.Empty<float>(), Array.Empty<float>(), Array.Empty<int>());

                var edges = new List<int>();
                if (beatRange[0]) edges.Add(0);
                for (int i = 1; i < beatRange.Length; i++)
                {
                    if (beatRange[i] != beatRange[i - 1])
                        edges.Add(i);
                }
                if (beatRange[^1]) edges.Add(beatRange.Length);

                for (int k = 0; k + 1 < edges.Count; k += 2)
                {
                    int left = edges[k];
                    int right = edges[k + 1];
                    int bestPeak = left;
                    double bestVal = double.NegativeInfinity;

                    for (int i = left; i < right; i++)
                    {
                        if (trimBeat[i] > bestVal) { bestVal = trimBeat[i]; bestPeak = i; }
                        if (trimDb[i] > bestVal) { bestVal = trimDb[i]; bestPeak = i; }
                    }

                    float t = (float)((double)(bestPeak + first) / _cfg.Fps);
                    int num = beatNumbers[bestPeak];
                    beats.Add(t);
                    counts.Add(num);
                    if (num == 1) downbeats.Add(t);
                }
            }
            else
            {
                for (int i = 1; i < beatNumbers.Length; i++)
                {
                    if (beatNumbers[i] != beatNumbers[i - 1])
                    {
                        float t = (float)((double)(i + first) / _cfg.Fps);
                        int num = beatNumbers[i];
                        beats.Add(t);
                        counts.Add(num);
                        if (num == 1) downbeats.Add(t);
                    }
                }
            }

            return (beats.ToArray(), downbeats.ToArray(), counts.ToArray());
        }

        private static (double[] BeatAct, double[] DownbeatAct) LogitsToCombinedAct(
            float[] beatLogits,
            float[] downbeatLogits)
        {
            const double epsilon = 1e-5;
            int n = beatLogits.Length;
            double[] beatAct = new double[n];
            double[] dbAct = new double[n];

            for (int i = 0; i < n; i++)
            {
                double bp = 1.0 / (1.0 + Math.Exp(-beatLogits[i]));
                double dp = 1.0 / (1.0 + Math.Exp(-downbeatLogits[i]));
                bp = bp * (1.0 - epsilon) + epsilon * 0.5;
                dp = dp * (1.0 - epsilon) + epsilon * 0.5;
                beatAct[i] = Math.Max(bp - dp, epsilon * 0.5);
                dbAct[i] = dp;
            }

            return (beatAct, dbAct);
        }

        private static (double[] BeatAct, double[] DownbeatAct, int First) ThresholdActivations(
            double[] beatAct,
            double[] dbAct,
            double threshold)
        {
            int firstIdx = -1;
            int lastIdx = -1;
            for (int i = 0; i < beatAct.Length; i++)
            {
                if (beatAct[i] >= threshold || dbAct[i] >= threshold)
                {
                    if (firstIdx < 0) firstIdx = i;
                    lastIdx = i;
                }
            }

            if (firstIdx < 0)
                return (Array.Empty<double>(), Array.Empty<double>(), 0);

            int len = lastIdx - firstIdx + 1;
            double[] trimBeat = new double[len];
            double[] trimDb = new double[len];
            Array.Copy(beatAct, firstIdx, trimBeat, 0, len);
            Array.Copy(dbAct, firstIdx, trimDb, 0, len);
            return (trimBeat, trimDb, firstIdx);
        }

        private sealed class BarStateSpace
        {
            public int NumBeats { get; }
            public int NumStates { get; }
            public int NumIntervals { get; }
            public int[] Intervals { get; }
            public double[] StatePositions { get; }
            public int[] StateIntervals { get; }
            public int[][] FirstStates { get; }
            public int[][] LastStates { get; }

            public BarStateSpace(int numBeats, double minInterval, double maxInterval, int numTempi = -1)
            {
                NumBeats = numBeats;
                int imin = (int)Math.Round(minInterval, MidpointRounding.AwayFromZero);
                int imax = (int)Math.Round(maxInterval, MidpointRounding.AwayFromZero);

                var intervals = new List<int>();
                for (int i = imin; i <= imax; i++)
                    intervals.Add(i);

                if (numTempi > 0 && numTempi < intervals.Count)
                {
                    int n = numTempi;
                    double logMin = Math.Log2(minInterval);
                    double logMax = Math.Log2(maxInterval);
                    while (true)
                    {
                        var rounded = new SortedSet<int>();
                        for (int i = 0; i < n; i++)
                        {
                            double val = Math.Pow(2.0, logMin + (logMax - logMin) * i / (n - 1));
                            rounded.Add((int)Math.Round(val, MidpointRounding.AwayFromZero));
                        }
                        if (rounded.Count >= numTempi)
                        {
                            intervals = rounded.ToList();
                            break;
                        }
                        n++;
                    }
                }

                Intervals = intervals.ToArray();
                NumIntervals = Intervals.Length;

                int beatNumStates = 0;
                foreach (int iv in Intervals) beatNumStates += iv;

                int[] beatFirst = new int[NumIntervals];
                int[] beatLast = new int[NumIntervals];
                int idx = 0;
                for (int i = 0; i < NumIntervals; i++)
                {
                    beatFirst[i] = idx;
                    beatLast[i] = idx + Intervals[i] - 1;
                    idx += Intervals[i];
                }

                double[] beatPos = new double[beatNumStates];
                int[] beatIv = new int[beatNumStates];
                idx = 0;
                for (int i = 0; i < NumIntervals; i++)
                {
                    int iv = Intervals[i];
                    for (int j = 0; j < iv; j++)
                    {
                        beatPos[idx] = (double)j / iv;
                        beatIv[idx] = iv;
                        idx++;
                    }
                }

                NumStates = numBeats * beatNumStates;
                StatePositions = new double[NumStates];
                StateIntervals = new int[NumStates];
                FirstStates = new int[numBeats][];
                LastStates = new int[numBeats][];

                for (int b = 0; b < numBeats; b++)
                {
                    int offset = b * beatNumStates;
                    FirstStates[b] = new int[NumIntervals];
                    LastStates[b] = new int[NumIntervals];

                    for (int i = 0; i < beatNumStates; i++)
                    {
                        StatePositions[offset + i] = beatPos[i] + b;
                        StateIntervals[offset + i] = beatIv[i];
                    }

                    for (int i = 0; i < NumIntervals; i++)
                    {
                        FirstStates[b][i] = beatFirst[i] + offset;
                        LastStates[b][i] = beatLast[i] + offset;
                    }
                }
            }
        }

        private sealed class BarTransitionModel
        {
            // Machine epsilon for IEEE 754 double (~2.220446049250313e-16), matching C++ numeric_limits<double>::epsilon()
            private const double DoubleEpsilon = 2.2204460492503131e-16;

            public uint[] States { get; }
            public uint[] Pointers { get; }
            public double[] LogProbabilities { get; }

            public BarTransitionModel(BarStateSpace ss, double transitionLambda)
            {
                int totalStates = ss.NumStates;
                var coo = new List<(uint Dest, uint Src, double Prob)>(totalStates * 2);

                bool[] isFirst = new bool[totalStates];
                for (int b = 0; b < ss.NumBeats; b++)
                {
                    foreach (int f in ss.FirstStates[b])
                        isFirst[f] = true;
                }

                // 1. Within-beat transitions
                for (int s = 0; s < totalStates; s++)
                {
                    if (!isFirst[s])
                        coo.Add(((uint)s, (uint)(s - 1), 1.0));
                }

                // 2. Beat-boundary tempo transitions
                for (int beat = 0; beat < ss.NumBeats; beat++)
                {
                    int[] toStates = ss.FirstStates[beat];
                    int[] fromStates = ss.LastStates[(beat - 1 + ss.NumBeats) % ss.NumBeats];

                    int[] fromInt = new int[ss.NumIntervals];
                    int[] toInt = new int[ss.NumIntervals];
                    for (int i = 0; i < ss.NumIntervals; i++)
                    {
                        fromInt[i] = ss.StateIntervals[fromStates[i]];
                        toInt[i] = ss.StateIntervals[toStates[i]];
                    }

                    double[,] prob = ExponentialTransition(fromInt, toInt, transitionLambda);
                    for (int i = 0; i < ss.NumIntervals; i++)
                    {
                        for (int j = 0; j < ss.NumIntervals; j++)
                        {
                            double p = prob[i, j];
                            if (p > 0.0)
                                coo.Add(((uint)toStates[j], (uint)fromStates[i], p));
                        }
                    }
                }

                // Sort by dest ascending, then src ascending (CSR order)
                coo.Sort((a, b) =>
                {
                    int cmp = a.Dest.CompareTo(b.Dest);
                    return cmp != 0 ? cmp : a.Src.CompareTo(b.Src);
                });

                int nTrans = coo.Count;
                States = new uint[nTrans];
                LogProbabilities = new double[nTrans];
                Pointers = new uint[totalStates + 1];

                for (int k = 0; k < nTrans; k++)
                {
                    States[k] = coo[k].Src;
                    LogProbabilities[k] = Math.Log(coo[k].Prob);
                    Pointers[coo[k].Dest + 1]++;
                }

                for (int s = 0; s < totalStates; s++)
                    Pointers[s + 1] += Pointers[s];
            }

            private static double[,] ExponentialTransition(int[] fromIntervals, int[] toIntervals, double lambda)
            {
                int nf = fromIntervals.Length;
                int nt = toIntervals.Length;
                double[,] prob = new double[nf, nt];

                for (int i = 0; i < nf; i++)
                {
                    double rowSum = 0.0;
                    for (int j = 0; j < nt; j++)
                    {
                        double ratio = (double)toIntervals[j] / fromIntervals[i];
                        double p = Math.Exp(-lambda * Math.Abs(ratio - 1.0));
                        if (p <= DoubleEpsilon) p = 0.0;
                        prob[i, j] = p;
                        rowSum += p;
                    }

                    if (rowSum > 0.0)
                    {
                        for (int j = 0; j < nt; j++)
                            prob[i, j] /= rowSum;
                    }
                }

                return prob;
            }
        }

        private sealed class RnnDownBeatObservationModel
        {
            public uint[] Pointers { get; }
            public int ObservationLambda { get; }

            public RnnDownBeatObservationModel(BarStateSpace ss, int observationLambda)
            {
                ObservationLambda = observationLambda;
                double border = 1.0 / observationLambda;
                Pointers = new uint[ss.NumStates];

                for (int s = 0; s < ss.NumStates; s++)
                {
                    double pos = ss.StatePositions[s];
                    double posMod = pos % 1.0;
                    if (posMod < 0) posMod += 1.0;

                    if (pos < border)
                        Pointers[s] = 2; // downbeat
                    else if (posMod < border)
                        Pointers[s] = 1; // beat
                    else
                        Pointers[s] = 0; // no-beat
                }
            }

            public double[] ComputeLogDensitiesFlat(double[] beatAct, double[] dbAct)
            {
                int n = beatAct.Length;
                double[] ld = new double[n * 3];
                double lambdaMinus1 = ObservationLambda - 1.0;

                for (int t = 0; t < n; t++)
                {
                    double b = beatAct[t];
                    double d = dbAct[t];
                    double noBeat = (1.0 - (b + d)) / lambdaMinus1;
                    int offset = t * 3;
                    ld[offset] = Math.Log(noBeat);
                    ld[offset + 1] = Math.Log(b);
                    ld[offset + 2] = Math.Log(d);
                }

                return ld;
            }
        }

        private sealed class BarHmm
        {
            public BarStateSpace StateSpace { get; }
            public BarTransitionModel TransitionModel { get; }
            public RnnDownBeatObservationModel ObservationModel { get; }

            public BarHmm(BarStateSpace ss, BarTransitionModel tm, RnnDownBeatObservationModel om)
            {
                StateSpace = ss;
                TransitionModel = tm;
                ObservationModel = om;
            }

            public (uint[] Path, double LogProb) Viterbi(double[] beatAct, double[] dbAct, CancellationToken ct)
            {
                int tLen = beatAct.Length;
                if (tLen == 0) return (Array.Empty<uint>(), double.NegativeInfinity);

                int numStates = StateSpace.NumStates;
                uint[] tmStates = TransitionModel.States;
                uint[] tmPtr = TransitionModel.Pointers;
                double[] tmLogP = TransitionModel.LogProbabilities;
                uint[] omPtr = ObservationModel.Pointers;

                double[] logDens = ObservationModel.ComputeLogDensitiesFlat(beatAct, dbAct);
                double logInit = -Math.Log(numStates);

                int kSeg = Math.Max(1, (int)Math.Sqrt(tLen));
                int numSegs = (tLen + kSeg - 1) / kSeg;

                double[][] checkpoints = new double[numSegs][];
                checkpoints[0] = new double[numStates];
                Array.Fill(checkpoints[0], logInit);

                double[] prev = new double[numStates];
                double[] curr = new double[numStates];
                Array.Fill(prev, logInit);

                for (int t = 0; t < tLen; t++)
                {
                    if ((t & 63) == 0)
                        ct.ThrowIfCancellationRequested();

                    int densOffset = t * 3;
                    double d0 = logDens[densOffset];
                    double d1 = logDens[densOffset + 1];
                    double d2 = logDens[densOffset + 2];

                    for (int s = 0; s < numStates; s++)
                    {
                        uint pStart = tmPtr[s];
                        uint pEnd = tmPtr[s + 1];
                        double bestVal = double.NegativeInfinity;

                        for (uint ptr = pStart; ptr < pEnd; ptr++)
                        {
                            double val = prev[tmStates[ptr]] + tmLogP[ptr];
                            if (val > bestVal) bestVal = val;
                        }

                        uint omKind = omPtr[s];
                        double density = omKind == 0 ? d0 : (omKind == 1 ? d1 : d2);
                        curr[s] = bestVal + density;
                    }

                    (prev, curr) = (curr, prev);

                    int nextSeg = (t + 1) / kSeg;
                    if (nextSeg < numSegs && (t + 1) == nextSeg * kSeg)
                    {
                        checkpoints[nextSeg] = (double[])prev.Clone();
                    }
                }

                int bestState = 0;
                double bestLogP = double.NegativeInfinity;
                for (int s = 0; s < numStates; s++)
                {
                    if (prev[s] > bestLogP)
                    {
                        bestLogP = prev[s];
                        bestState = s;
                    }
                }

                if (double.IsInfinity(bestLogP))
                    return (Array.Empty<uint>(), bestLogP);

                uint[] path = new uint[tLen];
                int state = bestState;
                double[] segPrev = new double[numStates];
                double[] segCurr = new double[numStates];

                for (int seg = numSegs - 1; seg >= 0; seg--)
                {
                    ct.ThrowIfCancellationRequested();

                    int tStart = seg * kSeg;
                    int tEnd = Math.Min(tLen, (seg + 1) * kSeg);
                    int segLen = tEnd - tStart;

                    uint[] segBt = new uint[segLen * numStates];
                    Array.Copy(checkpoints[seg], segPrev, numStates);

                    for (int i = 0; i < segLen; i++)
                    {
                        int t = tStart + i;
                        int densOffset = t * 3;
                        double d0 = logDens[densOffset];
                        double d1 = logDens[densOffset + 1];
                        double d2 = logDens[densOffset + 2];
                        int btOffset = i * numStates;

                        for (int s = 0; s < numStates; s++)
                        {
                            uint pStart = tmPtr[s];
                            uint pEnd = tmPtr[s + 1];
                            double bestVal = double.NegativeInfinity;
                            uint bestPred = 0;

                            for (uint ptr = pStart; ptr < pEnd; ptr++)
                            {
                                uint ps = tmStates[ptr];
                                double val = segPrev[ps] + tmLogP[ptr];
                                if (val > bestVal)
                                {
                                    bestVal = val;
                                    bestPred = ps;
                                }
                            }

                            uint omKind = omPtr[s];
                            double density = omKind == 0 ? d0 : (omKind == 1 ? d1 : d2);
                            segCurr[s] = bestVal + density;
                            segBt[btOffset + s] = bestPred;
                        }

                        (segPrev, segCurr) = (segCurr, segPrev);
                    }

                    for (int i = segLen - 1; i >= 0; i--)
                    {
                        path[tStart + i] = (uint)state;
                        state = (int)segBt[i * numStates + state];
                    }
                }

                return (path, bestLogP);
            }
        }
    }
}
