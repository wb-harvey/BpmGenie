// BpmGenie.Core - Musical key detection ported from a1ex90/MusicalKeyCNN (MIT License)
// Copyright (c) 2025 Alexander Sommer (original MusicalKeyCNN)
// Copyright (c) 2026 William Harvey (BpmGenie C# port)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace bpmGenie
{
    /// <summary>
    /// Musical key detector ported from <c>a1ex90/MusicalKeyCNN</c> (Korzeniowski &amp; Widmer CNN).
    /// Computes a 105-bin log-magnitude Constant-Q Transform (CQT) spectrogram and runs
    /// <c>keynet.onnx</c> via ONNX Runtime (DirectML GPU on Windows with automatic CPU fallback)
    /// to classify across all 24 major and minor keys.
    /// </summary>
    public sealed class MusicalKeyCnnAnalyzer : IKeyAnalyzer
    {
        /// <summary>Preferred mono PCM sample rate in Hz (11025 Hz; exact CQT match to 44100 Hz).</summary>
        public const int DefaultSampleRate = ConstantQTransform.SampleRate;

        // Peak level (-60 dBFS) below which audio counts as silent (matches BpmAnalyzerV2 / BeatThis)
        private const float SilencePeak = 0.001f;
        private static readonly string[] OutputNames = ["key_logits"];

        private readonly InferenceSession _session;
        private readonly bool _ownsSession;
        private readonly object? _inferenceLock;
        private readonly ConstantQTransform _cqt;
        private readonly bool _useSemitoneTta;
        private readonly bool _useTuningTta;
        private readonly string _name;
        private bool _disposed;

        /// <inheritdoc />
        public string Name => _name;

        /// <inheritdoc />
        public int SampleRate => DefaultSampleRate;

        /// <summary>Whether semitone-shift Test-Time Augmentation is enabled.</summary>
        public bool UseSemitoneTta => _useSemitoneTta;

        /// <summary>Whether ±50 cent tuning Test-Time Augmentation is enabled.</summary>
        public bool UseTuningTta => _useTuningTta;

        /// <summary>Active ONNX Runtime execution provider (e.g. "DirectML (GPU 0)" or "CPU").</summary>
        public string ExecutionProvider { get; }

        /// <summary>Creates a new <see cref="MusicalKeyCnnAnalyzer"/> using the specified options.</summary>
        public MusicalKeyCnnAnalyzer(MusicalKeyCnnOptions? options = null)
        {
            options ??= new MusicalKeyCnnOptions();
            string modelPath = !string.IsNullOrWhiteSpace(options.ModelPath)
                ? options.ModelPath
                : FindDefaultModelPath();

            if (!File.Exists(modelPath))
                throw new FileNotFoundException($"MusicalKeyCNN ONNX model not found at '{modelPath}'.", modelPath);

            (_session, ExecutionProvider, _inferenceLock) = CreateSession(modelPath, options);
            _ownsSession = true;
            _cqt = new ConstantQTransform();
            _useSemitoneTta = options.UseSemitoneTta;
            _useTuningTta = options.UseTuningTta;
            _name = FormatModelName(Path.GetFileNameWithoutExtension(modelPath), _useSemitoneTta, _useTuningTta);
        }

        /// <summary>
        /// Creates a companion <see cref="MusicalKeyCnnAnalyzer"/> sharing the same underlying
        /// ONNX Runtime session and CQT filterbank with different TTA settings.
        /// </summary>
        public MusicalKeyCnnAnalyzer CreateCompanion(bool useSemitoneTta = false, bool useTuningTta = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string baseName = _name.Replace("+TTA", "", StringComparison.Ordinal).Replace("+TuneTTA", "", StringComparison.Ordinal);
            return new MusicalKeyCnnAnalyzer(_session, ExecutionProvider, _inferenceLock, _cqt, baseName, useSemitoneTta, useTuningTta);
        }

        private MusicalKeyCnnAnalyzer(
            InferenceSession sharedSession,
            string executionProvider,
            object? inferenceLock,
            ConstantQTransform sharedCqt,
            string baseName,
            bool useSemitoneTta,
            bool useTuningTta)
        {
            _session = sharedSession;
            ExecutionProvider = executionProvider;
            _inferenceLock = inferenceLock;
            _ownsSession = false;
            _cqt = sharedCqt;
            _useSemitoneTta = useSemitoneTta;
            _useTuningTta = useTuningTta;
            _name = FormatModelName(baseName, useSemitoneTta, useTuningTta);
        }

        private static string FormatModelName(string modelStem, bool useSemitoneTta, bool useTuningTta)
        {
            string baseName = modelStem.ToLowerInvariant() switch
            {
                "keynet" => "KeyNet",
                "openkeyscan3" => "OpenKeyScan3",
                _ => modelStem
            };
            if (useSemitoneTta) baseName += "+TTA";
            if (useTuningTta) baseName += "+TuneTTA";
            return baseName;
        }

        private static (InferenceSession Session, string Provider, object? Lock) CreateSession(
            string modelPath, MusicalKeyCnnOptions options)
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
                    // Fall back cleanly to CPU when DirectML is unavailable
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

        /// <inheritdoc />
        public KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (samples.Length == 0)
                return KeyAnalysisResult.Empty;

            cancellationToken.ThrowIfCancellationRequested();

            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = MathF.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak < SilencePeak)
                return KeyAnalysisResult.Empty;

            (float[] cqtData, int timeFrames) = _cqt.Compute(samples, cancellationToken);
            return AnalyzeCqt(cqtData, timeFrames, _useSemitoneTta, _useTuningTta, cancellationToken);
        }

        /// <summary>
        /// Computes the 105-bin log-magnitude CQT spectrogram at 11025 Hz. Useful when sharing
        /// one CQT computation across multiple <see cref="MusicalKeyCnnAnalyzer"/> models or TTA configs.
        /// </summary>
        public (float[] Data, int TimeFrames) ComputeCqt(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (samples.Length == 0)
                return (Array.Empty<float>(), 0);

            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = MathF.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak < SilencePeak)
                return (Array.Empty<float>(), 0);

            return _cqt.Compute(samples, cancellationToken);
        }

        /// <summary>
        /// Runs ONNX inference (with optional semitone and/or tuning TTA) on a precomputed CQT
        /// spectrogram returned by <see cref="ComputeCqt"/>.
        /// </summary>
        public KeyAnalysisResult AnalyzeCqt(
            float[] cqtData,
            int timeFrames,
            bool useSemitoneTta,
            bool useTuningTta,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // KeyNet has 3 MaxPool2d(2) layers, so timeFrames must be >= 8
            if (cqtData.Length == 0 || timeFrames < 8)
                return KeyAnalysisResult.Empty;

            cancellationToken.ThrowIfCancellationRequested();

            int[] semitoneShifts = useSemitoneTta ? [-2, -1, 0, 1, 2] : [0];
            (int BinOffset, double Weight)[] tuningShifts = useTuningTta
                ? [(-1, 0.25), (0, 0.50), (1, 0.25)]
                : [(0, 1.0)];

            double[] accumProbs = new double[24];
            double totalWeight = 0.0;

            foreach (int semi in semitoneShifts)
            {
                foreach (var (tuneBin, weight) in tuningShifts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int totalBinShift = semi * 2 + tuneBin;
                    float[] input = totalBinShift == 0
                        ? cqtData
                        : ShiftCqtFrequencyBins(cqtData, timeFrames, totalBinShift);

                    float[] logits = RunInference(input, timeFrames);
                    if (logits.Length < 24) continue;

                    float[] probs = Softmax(logits);
                    for (int origIdx = 0; origIdx < 24; origIdx++)
                    {
                        int shiftedIdx = semi == 0 ? origIdx : MusicalKeyInfo.ShiftCamelotIndex(origIdx, semi);
                        accumProbs[origIdx] += probs[shiftedIdx] * weight;
                    }
                    totalWeight += weight;
                }
            }

            if (totalWeight <= 0.0)
                return KeyAnalysisResult.Empty;

            float[] avgProbs = new float[24];
            for (int i = 0; i < 24; i++)
                avgProbs[i] = (float)(accumProbs[i] / totalWeight);

            return BuildResultFromProbabilities(avgProbs);
        }

        private static float[] ShiftCqtFrequencyBins(float[] cqtData, int timeFrames, int binShift)
        {
            const int nBins = ConstantQTransform.NBins;
            float[] shifted = new float[nBins * timeFrames];
            for (int dstBin = 0; dstBin < nBins; dstBin++)
            {
                int srcBin = dstBin - binShift;
                if ((uint)srcBin < (uint)nBins)
                {
                    Array.Copy(cqtData, srcBin * timeFrames, shifted, dstBin * timeFrames, timeFrames);
                }
            }
            return shifted;
        }

        private static float[] Softmax(float[] logits)
        {
            float maxLogit = logits[0];
            for (int i = 1; i < 24; i++)
                if (logits[i] > maxLogit) maxLogit = logits[i];

            float[] probs = new float[24];
            double sumExp = 0.0;
            for (int i = 0; i < 24; i++)
            {
                double e = Math.Exp(logits[i] - maxLogit);
                probs[i] = (float)e;
                sumExp += e;
            }
            if (sumExp > 0.0)
            {
                float inv = (float)(1.0 / sumExp);
                for (int i = 0; i < 24; i++)
                    probs[i] *= inv;
            }
            return probs;
        }

        internal static KeyAnalysisResult BuildResultFromProbabilities(float[] probs)
        {
            int bestIdx = 0;
            float bestProb = probs[0];
            for (int i = 1; i < 24; i++)
            {
                if (probs[i] > bestProb)
                {
                    bestProb = probs[i];
                    bestIdx = i;
                }
            }

            MusicalKeyClass keyInfo = MusicalKeyInfo.Classes[bestIdx];
            return new KeyAnalysisResult
            {
                ClassIndex = bestIdx,
                StandardKey = keyInfo.StandardKey,
                DisplayName = keyInfo.DisplayName,
                Camelot = keyInfo.Camelot,
                OpenKey = keyInfo.OpenKey,
                Confidence = bestProb,
                Probabilities = probs,
                AgreementCount = 1,
                TotalVotes = 1,
                HasQuorum = true
            };
        }

        /// <inheritdoc />
        public KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, int sampleRate, CancellationToken cancellationToken = default)
        {
            if (sampleRate == DefaultSampleRate)
                return Analyze(samples, cancellationToken);

            float[] resampled = AudioResampler.Resample(samples, sampleRate, DefaultSampleRate);
            return Analyze(resampled.AsSpan(), cancellationToken);
        }

        private const int FixedChunkFrames = 299; // Matches a 60 s clip (301 - 2 frames) so 60 s and full-song chunks share one DirectML shader shape

        private float[] RunInference(float[] cqtData, int timeFrames)
        {
            // For variable-length audio on DirectML, each unique timeFrames triggers expensive
            // GPU shader recompilation (~2-6 s). Slicing longer spectrograms into fixed-size
            // 300-frame chunks keeps the input tensor shape [1, 1, 105, 300] constant and
            // averages chunk logits (matching KeyNet's global average pooling).
            if (timeFrames <= FixedChunkFrames)
            {
                return RunSingleChunk(cqtData, timeFrames);
            }

            var starts = new List<int>();
            for (int s = 0; s + FixedChunkFrames <= timeFrames; s += FixedChunkFrames)
                starts.Add(s);

            // Cover trailing frames with an overlapping full-width chunk (avoid_short_end)
            int lastStart = timeFrames - FixedChunkFrames;
            if (starts.Count == 0 || starts[^1] < lastStart)
                starts.Add(lastStart);

            double[] sumLogits = new double[24];
            float[] chunkBuf = new float[ConstantQTransform.NBins * FixedChunkFrames];
            int count = 0;

            foreach (int start in starts)
            {
                for (int bin = 0; bin < ConstantQTransform.NBins; bin++)
                {
                    Array.Copy(
                        cqtData,
                        bin * timeFrames + start,
                        chunkBuf,
                        bin * FixedChunkFrames,
                        FixedChunkFrames);
                }

                float[] chunkLogits = RunSingleChunk(chunkBuf, FixedChunkFrames);
                if (chunkLogits.Length < 24) continue;
                for (int i = 0; i < 24; i++)
                    sumLogits[i] += chunkLogits[i];
                count++;
            }

            if (count == 0) return Array.Empty<float>();
            float[] avgLogits = new float[24];
            for (int i = 0; i < 24; i++)
                avgLogits[i] = (float)(sumLogits[i] / count);
            return avgLogits;
        }

        private float[] RunSingleChunk(float[] cqtData, int timeFrames)
        {
            var tensor = new DenseTensor<float>(cqtData, [1, 1, ConstantQTransform.NBins, timeFrames]);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor("cqt_spectrogram", tensor)
            };

            if (_inferenceLock != null)
            {
                lock (_inferenceLock)
                {
                    using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results =
                        _session.Run(inputs, OutputNames);
                    return results[0].AsEnumerable<float>().ToArray();
                }
            }
            else
            {
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results =
                    _session.Run(inputs, OutputNames);
                return results[0].AsEnumerable<float>().ToArray();
            }
        }

        /// <summary>
        /// Searches common locations for a model file under <c>models/</c> (default <c>keynet.onnx</c>).
        /// </summary>
        public static string FindDefaultModelPath(string fileName = "keynet.onnx")
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "models", fileName),
                Path.Combine(baseDir, fileName),
                Path.Combine(Directory.GetCurrentDirectory(), "models", fileName),
                Path.Combine(Directory.GetCurrentDirectory(), fileName)
            ];

            foreach (string path in candidates)
            {
                if (File.Exists(path))
                    return path;
            }

            var dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 6 && dir != null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "models", fileName);
                if (File.Exists(candidate))
                    return candidate;
            }

            return candidates[0];
        }

        /// <summary>
        /// Creates the highest-accuracy available <see cref="IKeyAnalyzer"/>:
        /// weighted ensemble (<c>0.35 * keynet + 0.65 * openkeyscan3</c>) with semitone-shift TTA
        /// when both models exist, or a single <see cref="MusicalKeyCnnAnalyzer"/> with semitone TTA
        /// if only one model is present.
        /// </summary>
        public static IKeyAnalyzer CreateBestAvailable(
            bool useGpu = true,
            int gpuDeviceId = 0,
            int intraOpNumThreads = 0,
            bool useSemitoneTta = true)
        {
            string keynetPath = FindDefaultModelPath("keynet.onnx");
            string oks3Path = FindDefaultModelPath("openkeyscan3.onnx");
            bool hasKeynet = File.Exists(keynetPath);
            bool hasOks3 = File.Exists(oks3Path);

            if (hasKeynet && hasOks3)
            {
                var keynet = new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                {
                    ModelPath = keynetPath,
                    UseGpu = useGpu,
                    GpuDeviceId = gpuDeviceId,
                    IntraOpNumThreads = intraOpNumThreads,
                    UseSemitoneTta = useSemitoneTta
                });
                try
                {
                    var oks3 = new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                    {
                        ModelPath = oks3Path,
                        UseGpu = useGpu,
                        GpuDeviceId = gpuDeviceId,
                        IntraOpNumThreads = intraOpNumThreads,
                        UseSemitoneTta = useSemitoneTta
                    });
                    return new EnsembleKeyAnalyzer(
                        [keynet, oks3],
                        weights: [0.35, 0.65],
                        ownsMembers: true,
                        name: useSemitoneTta ? "MusicalKeyCNN-Ensemble+TTA" : "MusicalKeyCNN-Ensemble");
                }
                catch
                {
                    keynet.Dispose();
                    throw;
                }
            }

            if (hasOks3)
            {
                return new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                {
                    ModelPath = oks3Path,
                    UseGpu = useGpu,
                    GpuDeviceId = gpuDeviceId,
                    IntraOpNumThreads = intraOpNumThreads,
                    UseSemitoneTta = useSemitoneTta
                });
            }

            return new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
            {
                ModelPath = keynetPath,
                UseGpu = useGpu,
                GpuDeviceId = gpuDeviceId,
                IntraOpNumThreads = intraOpNumThreads,
                UseSemitoneTta = useSemitoneTta
            });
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
