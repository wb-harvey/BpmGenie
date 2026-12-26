// BpmGenie.Core - Musical key detection ported from a1ex90/MusicalKeyCNN (MIT License)

namespace bpmGenie
{
    /// <summary>
    /// Options for <see cref="MusicalKeyCnnAnalyzer"/>.
    /// </summary>
    public sealed class MusicalKeyCnnOptions
    {
        /// <summary>
        /// Path to <c>keynet.onnx</c>. If null or empty, <see cref="MusicalKeyCnnAnalyzer.FindDefaultModelPath"/> is used.
        /// </summary>
        public string? ModelPath { get; init; }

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

        /// <summary>
        /// When true, applies semitone-shift Test-Time Augmentation (-2, -1, 0, +1, +2 semitones
        /// via ±2/±4 CQT bin shifts) and averages the inverse-rotated 24-class probability distributions.
        /// </summary>
        public bool UseSemitoneTta { get; init; } = false;

        /// <summary>
        /// When true, applies ±50 cent tuning Test-Time Augmentation (-1, 0, +1 CQT bin shifts,
        /// weighted 0.25 / 0.50 / 0.25) to compensate for analog tape-speed detuning.
        /// </summary>
        public bool UseTuningTta { get; init; } = false;
    }
}
