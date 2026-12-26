// BpmGenie.Core - BPM detection of bpmGenie
// Copyright (c) 2026 William Harvey
//
// Licensed under the MIT License. See LICENSE for the full text.

using System;

namespace bpmGenie
{
    /// <summary>
    /// Built-in BPM analysis algorithms available in BpmGenie.Core.
    /// </summary>
    public enum BpmAnalyzerKind
    {
        /// <summary>bpmGenie 1.0: hand-framed FFT, complex-domain onsets, integer-lag autocorrelation.</summary>
        V1,

        /// <summary>bpmGenie 2.0: NWaves STFT, complex-domain onsets, fractional beat-period refinement.</summary>
        V2,

        /// <summary>Beat This! transformer ONNX model with minimal peak-picking postprocessing.</summary>
        BeatThis,

        /// <summary>Beat This! transformer ONNX model with madmom-compatible DBN (Viterbi) postprocessing.</summary>
        BeatThisDbn
    }

    /// <summary>
    /// Factory for creating <see cref="IBpmAnalyzer"/> instances by <see cref="BpmAnalyzerKind"/> or name.
    /// </summary>
    public static class BpmAnalyzerFactory
    {
        public static IBpmAnalyzer Create(BpmAnalyzerKind kind, BeatThisOptions? beatThisOptions = null) => kind switch
        {
            BpmAnalyzerKind.V1 => new BpmAnalyzerV1(),
            BpmAnalyzerKind.V2 => new BpmAnalyzerV2(),
            BpmAnalyzerKind.BeatThis => new BeatThisAnalyzer(WithUseDbn(beatThisOptions, useDbn: false)),
            BpmAnalyzerKind.BeatThisDbn => new BeatThisAnalyzer(WithUseDbn(beatThisOptions, useDbn: true)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown BPM analyzer kind.")
        };

        public static BpmAnalyzerKind ParseKind(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Analyzer name cannot be empty.", nameof(name));

            return name.Trim().ToLowerInvariant() switch
            {
                "v1" => BpmAnalyzerKind.V1,
                "v2" => BpmAnalyzerKind.V2,
                "beatthis" or "beat_this" or "beat-this" or "beatthis-minimal" => BpmAnalyzerKind.BeatThis,
                "beatthis-dbn" or "beatthisdbn" or "beat_this_dbn" or "dbn" => BpmAnalyzerKind.BeatThisDbn,
                _ => throw new ArgumentException($"Unknown analyzer '{name}'. Expected one of: v1, v2, beatthis, beatthis-dbn.", nameof(name))
            };
        }

        public static IBpmAnalyzer Create(string name, BeatThisOptions? beatThisOptions = null) =>
            Create(ParseKind(name), beatThisOptions);

        private static BeatThisOptions WithUseDbn(BeatThisOptions? options, bool useDbn)
        {
            if (options == null)
                return new BeatThisOptions { UseDbn = useDbn };

            return new BeatThisOptions
            {
                ModelPath = options.ModelPath,
                UseDbn = useDbn,
                DbnConfig = options.DbnConfig,
                IntraOpNumThreads = options.IntraOpNumThreads,
                InterOpNumThreads = options.InterOpNumThreads,
                UseGpu = options.UseGpu,
                GpuDeviceId = options.GpuDeviceId
            };
        }
    }
}
