// BpmGenie.Core - BPM detection of bpmGenie
// Copyright (c) 2026 William Harvey
//
// Licensed under the MIT License. See LICENSE for the full text.

using System;
using System.Collections.Generic;
using System.Threading;

namespace bpmGenie
{
    /// <summary>
    /// Result of BPM and beat analysis returned by an <see cref="IBpmAnalyzer"/>.
    /// </summary>
    public sealed class BpmAnalysisResult
    {
        /// <summary>Empty result representing silence or no detectable beat.</summary>
        public static readonly BpmAnalysisResult Empty = new();

        /// <summary>Estimated tempo in BPM (fractional), or 0 if silent or no beat was detected.</summary>
        public double Bpm { get; init; }

        /// <summary>Estimated tempo rounded to the nearest whole BPM, or 0 if none.</summary>
        public int RoundedBpm => Bpm > 0 ? (int)Math.Round(Bpm) : 0;

        /// <summary>Detected beat timestamps in seconds (empty for onset-only analyzers).</summary>
        public IReadOnlyList<float> Beats { get; init; } = Array.Empty<float>();

        /// <summary>Detected downbeat timestamps in seconds (empty for onset-only analyzers).</summary>
        public IReadOnlyList<float> Downbeats { get; init; } = Array.Empty<float>();

        /// <summary>1-based beat index within each bar (1 = downbeat) aligned with <see cref="Beats"/>.</summary>
        public IReadOnlyList<int> BeatCounts { get; init; } = Array.Empty<int>();
    }

    /// <summary>
    /// Standard interface for BPM analysis algorithms in BpmGenie.Core.
    /// Implementations may hold native resources (such as an ONNX Runtime session) and should be disposed when no longer needed.
    /// Implementations are thread-safe for concurrent <see cref="Analyze(ReadOnlySpan{float}, CancellationToken)"/> calls.
    /// </summary>
    public interface IBpmAnalyzer : IDisposable
    {
        /// <summary>Short identifier for the algorithm (e.g. "V1", "V2", "BeatThis", "BeatThis-DBN").</summary>
        string Name { get; }

        /// <summary>Preferred mono PCM sample rate in Hz (e.g. 11025 for V1/V2, 22050 for BeatThis).</summary>
        int SampleRate { get; }

        /// <summary>
        /// Analyzes mono float PCM samples at <see cref="SampleRate"/>.
        /// </summary>
        BpmAnalysisResult Analyze(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default);

        /// <summary>
        /// Analyzes mono float PCM samples at <paramref name="sampleRate"/> Hz, resampling to
        /// <see cref="SampleRate"/> if needed.
        /// </summary>
        BpmAnalysisResult Analyze(ReadOnlySpan<float> samples, int sampleRate, CancellationToken cancellationToken = default);
    }
}
