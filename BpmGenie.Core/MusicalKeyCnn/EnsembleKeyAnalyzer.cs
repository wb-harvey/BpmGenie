// BpmGenie.Core - Musical key detection ensemble & quorum combiner
// Copyright (c) 2026 William Harvey
//
// Licensed under the MIT License. See LICENSE for the full text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace bpmGenie
{
    /// <summary>
    /// Combines multiple <see cref="IKeyAnalyzer"/> instances using either weighted probability
    /// averaging (<see cref="KeyCombinationMode.WeightedProbability"/>) or quorum voting
    /// (<see cref="KeyCombinationMode.QuorumWithFallback"/> / <see cref="KeyCombinationMode.StrictQuorum"/>),
    /// preserving every individual algorithm's vote in <see cref="KeyAnalysisResult.Votes"/>.
    /// Shares a single CQT computation across all <see cref="MusicalKeyCnnAnalyzer"/> and
    /// <see cref="ChromaKeyAnalyzer"/> members.
    /// </summary>
    public sealed class EnsembleKeyAnalyzer : IKeyAnalyzer
    {
        private readonly IKeyAnalyzer[] _members;
        private readonly double[] _weights;
        private readonly bool _ownsMembers;
        private readonly KeyCombinationMode _mode;
        private readonly int _minQuorum;
        private bool _disposed;

        public string Name { get; }
        public int SampleRate { get; }
        public KeyCombinationMode Mode => _mode;
        public int MinQuorum => _minQuorum;
        public IReadOnlyList<IKeyAnalyzer> Members => _members;

        /// <summary>Execution provider summary of member ONNX analyzers.</summary>
        public string ExecutionProvider =>
            _members.OfType<MusicalKeyCnnAnalyzer>().FirstOrDefault()?.ExecutionProvider ?? "CPU";

        public EnsembleKeyAnalyzer(
            IReadOnlyList<IKeyAnalyzer> members,
            IReadOnlyList<double>? weights = null,
            bool ownsMembers = true,
            string? name = null,
            KeyCombinationMode mode = KeyCombinationMode.WeightedProbability,
            int minQuorum = 0)
        {
            if (members == null || members.Count == 0)
                throw new ArgumentException("Ensemble requires at least one key analyzer.", nameof(members));

            _members = members.ToArray();
            _weights = weights != null
                ? weights.ToArray()
                : Enumerable.Repeat(1.0, _members.Length).ToArray();
            if (_weights.Length != _members.Length)
                throw new ArgumentException("Weights count must match members count.", nameof(weights));

            _ownsMembers = ownsMembers;
            _mode = mode;
            // Default quorum: strict majority (e.g. 2 of 2, 2 of 3, 3 of 4, 3 of 5)
            int defaultQuorum = _members.Length <= 1 ? 1 : (_members.Length / 2) + 1;
            _minQuorum = minQuorum > 0 ? Math.Clamp(minQuorum, 1, _members.Length) : defaultQuorum;
            SampleRate = _members.Max(m => m.SampleRate);
            Name = name ?? BuildDefaultName(_members, _mode, _minQuorum);
        }

        private static string BuildDefaultName(IKeyAnalyzer[] members, KeyCombinationMode mode, int minQuorum)
        {
            string joined = string.Join("+", members.Select(m => m.Name));
            return mode switch
            {
                KeyCombinationMode.StrictQuorum => $"Quorum({minQuorum}/{members.Length}: {joined})",
                KeyCombinationMode.QuorumWithFallback => $"QuorumFB({minQuorum}/{members.Length}: {joined})",
                _ => $"Ensemble({joined})"
            };
        }

        public KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default) =>
            Analyze(samples, SampleRate, cancellationToken);

        public KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, int sampleRate, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (samples.Length == 0)
                return KeyAnalysisResult.Empty;

            var results = new KeyAnalysisResult[_members.Length];

            // Fast path: share a single 11025 Hz CQT computation across all CQT-based members
            bool anyCqtMember = _members.Any(m => m is MusicalKeyCnnAnalyzer or ChromaKeyAnalyzer);
            float[]? sharedCqt = null;
            int sharedFrames = 0;

            if (anyCqtMember)
            {
                ReadOnlySpan<float> sig11k = sampleRate == ConstantQTransform.SampleRate
                    ? samples
                    : AudioResampler.Resample(samples, sampleRate, ConstantQTransform.SampleRate);

                MusicalKeyCnnAnalyzer? cnnFirst = _members.OfType<MusicalKeyCnnAnalyzer>().FirstOrDefault();
                if (cnnFirst != null)
                {
                    (sharedCqt, sharedFrames) = cnnFirst.ComputeCqt(sig11k, cancellationToken);
                }
                else
                {
                    var cqt = new ConstantQTransform();
                    (sharedCqt, sharedFrames) = cqt.Compute(sig11k, cancellationToken);
                }
            }

            for (int i = 0; i < _members.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IKeyAnalyzer member = _members[i];

                if (member is MusicalKeyCnnAnalyzer cnn && sharedCqt != null)
                {
                    results[i] = cnn.AnalyzeCqt(sharedCqt, sharedFrames, cnn.UseSemitoneTta, cnn.UseTuningTta, cancellationToken);
                }
                else if (member is ChromaKeyAnalyzer && sharedCqt != null)
                {
                    results[i] = ChromaKeyAnalyzer.AnalyzeCqt(sharedCqt, sharedFrames);
                }
                else
                {
                    results[i] = member.Analyze(samples, sampleRate, cancellationToken);
                }
            }

            var votes = new KeyVote[_members.Length];
            for (int i = 0; i < _members.Length; i++)
                votes[i] = new KeyVote(_members[i].Name, results[i]);

            return Combine(votes, _weights, _mode, _minQuorum);
        }

        /// <summary>
        /// Combines precomputed <see cref="KeyAnalysisResult"/> probability distributions using
        /// weighted probability averaging.
        /// </summary>
        public static KeyAnalysisResult Combine(IReadOnlyList<KeyAnalysisResult> results, IReadOnlyList<double>? weights = null)
        {
            var votes = new KeyVote[results.Count];
            for (int i = 0; i < results.Count; i++)
                votes[i] = new KeyVote($"Member{i + 1}", results[i]);
            return Combine(votes, weights, KeyCombinationMode.WeightedProbability, minQuorum: 1);
        }

        /// <summary>
        /// Combines labeled per-algorithm <see cref="KeyVote"/> predictions according to
        /// <paramref name="mode"/> and <paramref name="minQuorum"/>, preserving every individual vote.
        /// </summary>
        public static KeyAnalysisResult Combine(
            IReadOnlyList<KeyVote> votes,
            IReadOnlyList<double>? weights = null,
            KeyCombinationMode mode = KeyCombinationMode.WeightedProbability,
            int minQuorum = 0)
        {
            if (votes.Count == 0)
                return KeyAnalysisResult.Empty;

            double[] accum = new double[24];
            double totalWeight = 0.0;
            int[] voteCounts = new int[24];
            int totalValidVotes = 0;

            for (int m = 0; m < votes.Count; m++)
            {
                KeyAnalysisResult r = votes[m].Result;
                if (!r.HasKey) continue;

                totalValidVotes++;
                voteCounts[r.ClassIndex]++;

                double w = weights != null && m < weights.Count ? weights[m] : 1.0;
                if (r.Probabilities.Count >= 24)
                {
                    for (int i = 0; i < 24; i++)
                        accum[i] += r.Probabilities[i] * w;
                }
                else
                {
                    accum[r.ClassIndex] += w;
                }
                totalWeight += w;
            }

            if (totalValidVotes == 0 || totalWeight <= 0.0)
                return KeyAnalysisResult.Empty;

            float[] avgProbs = new float[24];
            int probBestIdx = 0;
            float probBestVal = -1f;
            for (int i = 0; i < 24; i++)
            {
                avgProbs[i] = (float)(accum[i] / totalWeight);
                if (avgProbs[i] > probBestVal)
                {
                    probBestVal = avgProbs[i];
                    probBestIdx = i;
                }
            }

            // Determine top vote-getter (tie-broken by weighted average probability)
            int required = minQuorum > 0 ? minQuorum : (totalValidVotes <= 1 ? 1 : (totalValidVotes / 2) + 1);
            int voteBestIdx = probBestIdx;
            int maxVotes = 0;
            for (int i = 0; i < 24; i++)
            {
                if (voteCounts[i] > maxVotes || (voteCounts[i] == maxVotes && voteCounts[i] > 0 && avgProbs[i] > avgProbs[voteBestIdx]))
                {
                    maxVotes = voteCounts[i];
                    voteBestIdx = i;
                }
            }

            bool quorumMet = maxVotes >= required;

            if (mode == KeyCombinationMode.StrictQuorum && !quorumMet)
            {
                return new KeyAnalysisResult
                {
                    ClassIndex = -1,
                    Probabilities = avgProbs,
                    Votes = votes.ToArray(),
                    AgreementCount = maxVotes,
                    TotalVotes = totalValidVotes,
                    HasQuorum = false
                };
            }

            int chosenIdx = mode switch
            {
                KeyCombinationMode.WeightedProbability => probBestIdx,
                KeyCombinationMode.QuorumWithFallback => quorumMet ? voteBestIdx : probBestIdx,
                KeyCombinationMode.StrictQuorum => voteBestIdx,
                _ => probBestIdx
            };

            MusicalKeyClass keyInfo = MusicalKeyInfo.Classes[chosenIdx];
            return new KeyAnalysisResult
            {
                ClassIndex = chosenIdx,
                StandardKey = keyInfo.StandardKey,
                DisplayName = keyInfo.DisplayName,
                Camelot = keyInfo.Camelot,
                OpenKey = keyInfo.OpenKey,
                Confidence = avgProbs[chosenIdx],
                Probabilities = avgProbs,
                Votes = votes.ToArray(),
                AgreementCount = voteCounts[chosenIdx],
                TotalVotes = totalValidVotes,
                HasQuorum = mode == KeyCombinationMode.WeightedProbability || quorumMet
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsMembers)
            {
                foreach (var m in _members)
                    m.Dispose();
            }
        }
    }
}
