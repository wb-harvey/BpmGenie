// BpmGenie.Core - BPM and musical key detection of bpmGenie
// Copyright (c) 2026 William Harvey
//
// Licensed under the MIT License. See LICENSE for the full text.

using System;
using System.Collections.Generic;
using System.Threading;

namespace bpmGenie
{
    /// <summary>
    /// Display and ID3v2 <c>TKEY</c> tag formatting style for detected musical keys.
    /// </summary>
    public enum KeyNotation
    {
        /// <summary>Standard ID3v2 <c>TKEY</c> notation (max 3 chars), e.g. <c>Am</c>, <c>C</c>, <c>F#m</c>, <c>Bb</c>.</summary>
        Standard,

        /// <summary>Camelot Wheel notation, e.g. <c>8A</c> (A minor), <c>8B</c> (C major).</summary>
        Camelot,

        /// <summary>Open Key notation, e.g. <c>1m</c> (A minor), <c>1d</c> (C major).</summary>
        OpenKey
    }

    /// <summary>
    /// How multiple <see cref="IKeyAnalyzer"/> predictions are combined.
    /// </summary>
    public enum KeyCombinationMode
    {
        /// <summary>Weighted average of 24-class probability distributions across all selected analyzers.</summary>
        WeightedProbability,

        /// <summary>
        /// Majority vote across selected analyzers (breaking ties by average probability),
        /// falling back to weighted probability blend when quorum is not reached.
        /// </summary>
        QuorumWithFallback,

        /// <summary>
        /// Strict quorum: returns a key only when at least <c>MinQuorum</c> analyzers agree on the same key;
        /// otherwise returns no key (<see cref="KeyAnalysisResult.HasKey"/> is false, <see cref="KeyAnalysisResult.HasQuorum"/> is false).
        /// </summary>
        StrictQuorum
    }

    /// <summary>
    /// Individual prediction produced by one participating <see cref="IKeyAnalyzer"/> in an ensemble or quorum.
    /// </summary>
    public sealed record KeyVote(string AnalyzerName, KeyAnalysisResult Result);

    /// <summary>
    /// Result of musical key detection returned by an <see cref="IKeyAnalyzer"/>.
    /// </summary>
    public sealed class KeyAnalysisResult
    {
        /// <summary>Empty result representing silence or an undetectable key.</summary>
        public static readonly KeyAnalysisResult Empty = new();

        /// <summary>True when a valid musical key (0..23) was detected.</summary>
        public bool HasKey => ClassIndex >= 0;

        /// <summary>Camelot-ordered class index (0..11 = 1A..12A minor, 12..23 = 1B..12B major), or -1 if none.</summary>
        public int ClassIndex { get; init; } = -1;

        /// <summary>Standard ID3v2 <c>TKEY</c> key string (e.g. <c>Am</c>, <c>C</c>, <c>F#m</c>), or empty.</summary>
        public string StandardKey { get; init; } = "";

        /// <summary>Human-readable key name (e.g. <c>A minor</c>, <c>C major</c>), or empty.</summary>
        public string DisplayName { get; init; } = "";

        /// <summary>Camelot Wheel code (e.g. <c>8A</c>, <c>8B</c>), or empty.</summary>
        public string Camelot { get; init; } = "";

        /// <summary>Open Key code (e.g. <c>1m</c>, <c>1d</c>), or empty.</summary>
        public string OpenKey { get; init; } = "";

        /// <summary>Softmax confidence of the top predicted key in [0, 1].</summary>
        public float Confidence { get; init; }

        /// <summary>24-class softmax probability distribution aligned with <see cref="ClassIndex"/>.</summary>
        public IReadOnlyList<float> Probabilities { get; init; } = Array.Empty<float>();

        /// <summary>Per-algorithm predictions when multiple key analyzers were run together.</summary>
        public IReadOnlyList<KeyVote> Votes { get; init; } = Array.Empty<KeyVote>();

        /// <summary>How many participating analyzers agreed on the winning key (1 for a single analyzer).</summary>
        public int AgreementCount { get; init; }

        /// <summary>Total number of participating analyzers that produced a key.</summary>
        public int TotalVotes { get; init; }

        /// <summary>
        /// True if quorum was reached (or when running a single analyzer / probability ensemble).
        /// False when quorum mode did not reach the required agreement threshold.
        /// </summary>
        public bool HasQuorum { get; init; } = true;

        /// <summary>Formats the detected key using the requested <paramref name="notation"/>, or empty string if none.</summary>
        public string Format(KeyNotation notation) => !HasKey ? "" : notation switch
        {
            KeyNotation.Standard => StandardKey,
            KeyNotation.Camelot => Camelot,
            KeyNotation.OpenKey => OpenKey,
            _ => StandardKey
        };
    }

    /// <summary>
    /// Standard interface for musical key detection algorithms in BpmGenie.Core.
    /// Implementations may hold native resources (such as an ONNX Runtime session) and should be disposed when done.
    /// Implementations are thread-safe for concurrent <see cref="Analyze(ReadOnlySpan{float}, CancellationToken)"/> calls.
    /// </summary>
    public interface IKeyAnalyzer : IDisposable
    {
        /// <summary>Short identifier for the key analyzer (e.g. <c>MusicalKeyCNN</c>).</summary>
        string Name { get; }

        /// <summary>Preferred mono PCM sample rate in Hz (e.g. 44100 for MusicalKeyCNN).</summary>
        int SampleRate { get; }

        /// <summary>
        /// Analyzes mono float PCM samples at <see cref="SampleRate"/>.
        /// </summary>
        KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default);

        /// <summary>
        /// Analyzes mono float PCM samples at <paramref name="sampleRate"/> Hz, resampling to
        /// <see cref="SampleRate"/> if needed.
        /// </summary>
        KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, int sampleRate, CancellationToken cancellationToken = default);
    }
}
