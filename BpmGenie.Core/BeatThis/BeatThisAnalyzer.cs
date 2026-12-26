// BpmGenie.Core - BPM detection of bpmGenie
// Ported from mosynthkey/beat_this_cpp (MIT License, Copyright (c) 2025 Masaki Ono / Melissa Audio)
// Original Beat This! model: CPJKU/beat_this (ISMIR 2024, Johannes Kepler University Linz)

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace bpmGenie
{
    /// <summary>
    /// BPM and beat/downbeat analyzer ported from <c>mosynthkey/beat_this_cpp</c>.
    /// Computes 128-band Slaney log-Mel spectrograms at 22050 Hz, runs the Beat This!
    /// transformer ONNX model via ONNX Runtime, and extracts beats/downbeats using either
    /// minimal peak-picking or madmom-compatible DBN (HMM + Viterbi) postprocessing.
    /// </summary>
    public sealed class BeatThisAnalyzer : IBpmAnalyzer
    {
        /// <summary>Preferred mono sample rate in Hz (22050 Hz).</summary>
        public const int DefaultSampleRate = BeatThisMelSpectrogram.SampleRate;

        // Peak level (-60 dBFS) below which audio counts as silent (matches BpmAnalyzerV2)
        private const float SilencePeak = 0.001f;

        private readonly InferenceSession _session;
        private readonly bool _ownsSession;
        private readonly object? _inferenceLock;
        private readonly BeatThisMelSpectrogram _mel;
        private readonly BeatThisDbnPostprocessor? _dbn;
        private readonly bool _useDbn;
        private bool _disposed;

        /// <inheritdoc />
        public string Name => _useDbn ? "BeatThis-DBN" : "BeatThis";

        /// <inheritdoc />
        public int SampleRate => DefaultSampleRate;

        /// <summary>Whether DBN (Viterbi) postprocessing is enabled.</summary>
        public bool UseDbn => _useDbn;

        /// <summary>Active ONNX Runtime execution provider (e.g. "DirectML" or "CPU").</summary>
        public string ExecutionProvider { get; }

        /// <summary>Creates a new <see cref="BeatThisAnalyzer"/> using the specified options.</summary>
        public BeatThisAnalyzer(BeatThisOptions? options = null)
        {
            options ??= new BeatThisOptions();
            string modelPath = !string.IsNullOrWhiteSpace(options.ModelPath)
                ? options.ModelPath
                : FindDefaultModelPath();

            if (!File.Exists(modelPath))
                throw new FileNotFoundException($"Beat This! ONNX model not found at '{modelPath}'.", modelPath);

            (_session, ExecutionProvider, _inferenceLock) = CreateSession(modelPath, options);
            _ownsSession = true;
            _mel = new BeatThisMelSpectrogram();
            _useDbn = options.UseDbn;
            if (_useDbn)
                _dbn = new BeatThisDbnPostprocessor(options.DbnConfig);
        }

        private static (InferenceSession Session, string Provider, object? Lock) CreateSession(string modelPath, BeatThisOptions options)
        {
            if (options.UseGpu && OperatingSystem.IsWindows())
            {
                try
                {
                    using var dmlOptions = new SessionOptions
                    {
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                        EnableMemoryPattern = false,
                        InterOpNumThreads = 1,
                        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                    };
                    dmlOptions.AppendExecutionProvider_DML(options.GpuDeviceId);
                    var dmlSession = new InferenceSession(modelPath, dmlOptions);
                    return (dmlSession, $"DirectML (GPU {options.GpuDeviceId})", new object());
                }
                catch
                {
                    // Fall back cleanly to CPU when no DirectML-capable GPU or DX12 access is available
                }
            }

            using var cpuOptions = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                InterOpNumThreads = Math.Max(1, options.InterOpNumThreads),
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            };
            if (options.IntraOpNumThreads > 0)
                cpuOptions.IntraOpNumThreads = options.IntraOpNumThreads;

            return (new InferenceSession(modelPath, cpuOptions), "CPU", null);
        }

        /// <summary>
        /// Creates a companion <see cref="BeatThisAnalyzer"/> sharing the same underlying
        /// ONNX Runtime session (e.g., to compare Minimal and DBN postprocessing without
        /// loading the 83 MB model twice). The caller must keep the parent analyzer alive
        /// while the companion is in use.
        /// </summary>
        public BeatThisAnalyzer CreateCompanion(bool useDbn, BeatThisDbnConfig? dbnConfig = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new BeatThisAnalyzer(_session, ExecutionProvider, _inferenceLock, _mel, useDbn, dbnConfig);
        }

        private BeatThisAnalyzer(
            InferenceSession sharedSession,
            string executionProvider,
            object? inferenceLock,
            BeatThisMelSpectrogram sharedMel,
            bool useDbn,
            BeatThisDbnConfig? dbnConfig)
        {
            _session = sharedSession;
            ExecutionProvider = executionProvider;
            _inferenceLock = inferenceLock;
            _ownsSession = false;
            _mel = sharedMel;
            _useDbn = useDbn;
            if (_useDbn)
                _dbn = new BeatThisDbnPostprocessor(dbnConfig);
        }

        /// <inheritdoc />
        public BpmAnalysisResult Analyze(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (samples.Length == 0)
                return BpmAnalysisResult.Empty;

            cancellationToken.ThrowIfCancellationRequested();

            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = MathF.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak < SilencePeak)
                return BpmAnalysisResult.Empty;

            (float[] spec, int frameCount) = _mel.Compute(samples, cancellationToken);
            if (frameCount == 0)
                return BpmAnalysisResult.Empty;

            (float[] beatLogits, float[] downbeatLogits) =
                BeatThisInference.ProcessSpectrogram(_session, spec, frameCount, cancellationToken, _inferenceLock);

            return PostprocessLogits(beatLogits, downbeatLogits, cancellationToken);
        }

        /// <inheritdoc />
        public BpmAnalysisResult Analyze(ReadOnlySpan<float> samples, int sampleRate, CancellationToken cancellationToken = default)
        {
            if (sampleRate == DefaultSampleRate)
                return Analyze(samples, cancellationToken);

            float[] resampled = AudioResampler.Resample(samples, sampleRate, DefaultSampleRate);
            return Analyze(resampled, cancellationToken);
        }

        /// <summary>
        /// Runs the mel spectrogram and ONNX transformer inference once, returning raw
        /// frame-level beat and downbeat logits at 50 fps. Useful for benchmarking multiple
        /// postprocessors without re-running the neural network.
        /// </summary>
        public (float[] BeatLogits, float[] DownbeatLogits) InferLogits(
            ReadOnlySpan<float> samples,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (samples.Length == 0)
                return (Array.Empty<float>(), Array.Empty<float>());

            cancellationToken.ThrowIfCancellationRequested();

            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = MathF.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak < SilencePeak)
                return (Array.Empty<float>(), Array.Empty<float>());

            (float[] spec, int frameCount) = _mel.Compute(samples, cancellationToken);
            if (frameCount == 0)
                return (Array.Empty<float>(), Array.Empty<float>());

            return BeatThisInference.ProcessSpectrogram(_session, spec, frameCount, cancellationToken, _inferenceLock);
        }

        /// <summary>
        /// Applies this analyzer's configured postprocessor (Minimal or DBN) to raw logits
        /// returned by <see cref="InferLogits"/>.
        /// </summary>
        public BpmAnalysisResult PostprocessLogits(
            float[] beatLogits,
            float[] downbeatLogits,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (beatLogits.Length == 0)
                return BpmAnalysisResult.Empty;

            (float[] beats, float[] downbeats, int[] beatCounts) = _useDbn
                ? _dbn!.Process(beatLogits, downbeatLogits, cancellationToken)
                : BeatThisPostprocessor.Process(beatLogits, downbeatLogits);

            double bpm = EstimateBpmFromBeats(beats);
            return new BpmAnalysisResult
            {
                Bpm = bpm,
                Beats = beats,
                Downbeats = downbeats,
                BeatCounts = beatCounts
            };
        }

        /// <summary>
        /// Estimates tempo in BPM from beat timestamps in seconds.
        /// Uses the median inter-beat interval to reject outliers (missed beats, silent gaps,
        /// or stray double-triggers), then averages all inlier intervals within ±15% of the
        /// median to eliminate 50 fps (20 ms) frame quantization bias.
        /// </summary>
        public static double EstimateBpmFromBeats(IReadOnlyList<float> beats)
        {
            if (beats.Count < 2)
                return 0.0;

            var intervals = new List<double>(beats.Count - 1);
            for (int i = 1; i < beats.Count; i++)
            {
                double dt = (double)beats[i] - beats[i - 1];
                if (dt > 0.1 && dt < 3.0) // 20..600 BPM
                    intervals.Add(dt);
            }

            if (intervals.Count == 0)
                return 0.0;

            intervals.Sort();
            int n = intervals.Count;
            double median = (n & 1) == 0
                ? 0.5 * (intervals[n / 2 - 1] + intervals[n / 2])
                : intervals[n / 2];

            double lo = median * 0.85;
            double hi = median * 1.15;
            double sum = 0.0;
            int count = 0;

            for (int i = 0; i < n; i++)
            {
                double dt = intervals[i];
                if (dt >= lo && dt <= hi)
                {
                    sum += dt;
                    count++;
                }
            }

            double meanInterval = count > 0 ? sum / count : median;
            return meanInterval > 0.0 ? 60.0 / meanInterval : 0.0;
        }

        /// <summary>
        /// Searches common locations for <c>models/beat_this.onnx</c>.
        /// </summary>
        public static string FindDefaultModelPath()
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "models", "beat_this.onnx"),
                Path.Combine(baseDir, "beat_this.onnx"),
                Path.Combine(Directory.GetCurrentDirectory(), "models", "beat_this.onnx"),
                Path.Combine(Directory.GetCurrentDirectory(), "beat_this.onnx")
            ];

            foreach (string path in candidates)
            {
                if (File.Exists(path))
                    return path;
            }

            // Walk up parent directories (convenient when running from bin/Release/net10.0)
            var dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 6 && dir != null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "models", "beat_this.onnx");
                if (File.Exists(candidate))
                    return candidate;
            }

            return candidates[0];
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsSession)
                _session.Dispose();
        }
    }
}
