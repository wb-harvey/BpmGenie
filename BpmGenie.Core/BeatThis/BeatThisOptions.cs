// BpmGenie.Core - BPM detection of bpmGenie
// Ported from mosynthkey/beat_this_cpp (MIT License, Copyright (c) 2025 Masaki Ono / Melissa Audio)
// Original model: CPJKU/beat_this (ISMIR 2024, Johannes Kepler University Linz)

using System;
using System.Collections.Generic;

namespace bpmGenie
{
    /// <summary>
    /// Configuration for the madmom-compatible DBN (Hidden Markov Model + Viterbi) postprocessor.
    /// Defaults match <c>DBNConfig</c> in <c>mosynthkey/beat_this_cpp</c>.
    /// </summary>
    public sealed class BeatThisDbnConfig
    {
        public IReadOnlyList<int> BeatsPerBar { get; init; } = new[] { 3, 4 };
        public double MinBpm { get; init; } = 55.0;
        public double MaxBpm { get; init; } = 215.0;
        public int Fps { get; init; } = 50;
        public double TransitionLambda { get; init; } = 100.0;
        public int ObservationLambda { get; init; } = 16;
        public double Threshold { get; init; } = 0.05;
        public bool Correct { get; init; } = true;
    }

    /// <summary>
    /// Options for <see cref="BeatThisAnalyzer"/>.
    /// </summary>
    public sealed class BeatThisOptions
    {
        /// <summary>
        /// Path to <c>beat_this.onnx</c>. If null or empty, <see cref="BeatThisAnalyzer.FindDefaultModelPath"/> is used.
        /// </summary>
        public string? ModelPath { get; init; }

        /// <summary>
        /// When false (default), uses minimal peak-picking postprocessing.
        /// When true, uses madmom-compatible DBN (HMM + Viterbi) tempo-constrained postprocessing.
        /// </summary>
        public bool UseDbn { get; init; } = false;

        /// <summary>
        /// DBN parameters used when <see cref="UseDbn"/> is true.
        /// </summary>
        public BeatThisDbnConfig DbnConfig { get; init; } = new();

        /// <summary>
        /// ONNX Runtime intra-op thread count per inference call (0 = ONNX Runtime default).
        /// </summary>
        public int IntraOpNumThreads { get; init; } = 0;

        /// <summary>
        /// ONNX Runtime inter-op thread count (default 1).
        /// </summary>
        public int InterOpNumThreads { get; init; } = 1;

        /// <summary>
        /// When true (default), attempts DirectML GPU acceleration on Windows and falls back
        /// automatically to CPU if DirectML is unavailable.
        /// </summary>
        public bool UseGpu { get; init; } = true;

        /// <summary>
        /// DirectML GPU adapter index (default 0).
        /// </summary>
        public int GpuDeviceId { get; init; } = 0;
    }
}
