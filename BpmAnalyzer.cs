using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace bpmGenie
{
    /// <summary>
    /// BPM and musical key detection helper that uses ffmpeg to decode audio to raw PCM
    /// and runs <see cref="IBpmAnalyzer"/> and/or <see cref="IKeyAnalyzer"/>.
    /// </summary>
    public static class BpmAnalyzer
    {
        /// <summary>
        /// Creates the default BPM analyzer: Beat This! when <c>models/beat_this.onnx</c>
        /// is available, otherwise <see cref="BpmAnalyzerV2"/>.
        /// </summary>
        public static IBpmAnalyzer CreateDefaultAnalyzer()
        {
            string modelPath = BeatThisAnalyzer.FindDefaultModelPath();
            return File.Exists(modelPath)
                ? BpmAnalyzerFactory.Create(BpmAnalyzerKind.BeatThis, new BeatThisOptions { ModelPath = modelPath })
                : BpmAnalyzerFactory.Create(BpmAnalyzerKind.V2);
        }

        /// <summary>
        /// Creates the best available key analyzer (weighted <c>keynet + openkeyscan3</c> ensemble
        /// with semitone TTA when both models are present, or single <c>MusicalKeyCNN</c> with TTA),
        /// or returns null if no key ONNX model is found.
        /// </summary>
        public static IKeyAnalyzer? CreateDefaultKeyAnalyzer()
        {
            bool hasKeynet = File.Exists(MusicalKeyCnnAnalyzer.FindDefaultModelPath("keynet.onnx"));
            bool hasOks3 = File.Exists(MusicalKeyCnnAnalyzer.FindDefaultModelPath("openkeyscan3.onnx"));
            return (hasKeynet || hasOks3) ? MusicalKeyCnnAnalyzer.CreateBestAvailable() : null;
        }

        /// <summary>
        /// Detects the BPM (and beat grid, if supported) of an audio file using <paramref name="analyzer"/>.
        /// </summary>
        /// <exception cref="System.InvalidOperationException">ffmpeg failed or decoded no audio.</exception>
        public static async Task<BpmAnalysisResult> DetectAsync(
            IBpmAnalyzer analyzer,
            string filePath,
            CancellationToken ct,
            int? startSeconds = null,
            int? durationSeconds = null)
        {
            float[] signal = await AudioDecoder.DecodeAsync(
                filePath, ct, startSeconds, durationSeconds, analyzer.SampleRate).ConfigureAwait(false);

            // No samples means no audio stream (or a broken file), not silence; 0 would clear its tag
            if (signal.Length == 0)
                throw new System.InvalidOperationException("ffmpeg decoded no audio from this file.");

            return await Task.Run(() => analyzer.Analyze(signal, ct), ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Detects the musical key of an audio file using <paramref name="keyAnalyzer"/>.
        /// </summary>
        /// <exception cref="System.InvalidOperationException">ffmpeg failed or decoded no audio.</exception>
        public static async Task<KeyAnalysisResult> DetectKeyAsync(
            IKeyAnalyzer keyAnalyzer,
            string filePath,
            CancellationToken ct,
            int? startSeconds = null,
            int? durationSeconds = null)
        {
            float[] signal = await AudioDecoder.DecodeAsync(
                filePath, ct, startSeconds, durationSeconds, keyAnalyzer.SampleRate).ConfigureAwait(false);

            if (signal.Length == 0)
                throw new System.InvalidOperationException("ffmpeg decoded no audio from this file.");

            return await Task.Run(() => keyAnalyzer.Analyze(signal, ct), ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Detects BPM over the requested window (<paramref name="startSeconds"/> / <paramref name="durationSeconds"/>)
        /// and (optionally) musical key over either the full song (<paramref name="keyFullSong"/> = true) or the same window.
        /// Shares a single ffmpeg decode when both analyzers use the same sample rate.
        /// </summary>
        public static async Task<(BpmAnalysisResult Bpm, KeyAnalysisResult Key)> DetectBpmAndKeyAsync(
            IBpmAnalyzer bpmAnalyzer,
            IKeyAnalyzer? keyAnalyzer,
            string filePath,
            CancellationToken ct,
            int? startSeconds = null,
            int? durationSeconds = null,
            bool keyFullSong = true)
        {
            if (keyAnalyzer == null)
            {
                BpmAnalysisResult bpmOnly = await DetectAsync(bpmAnalyzer, filePath, ct, startSeconds, durationSeconds).ConfigureAwait(false);
                return (bpmOnly, KeyAnalysisResult.Empty);
            }

            if (bpmAnalyzer.SampleRate == keyAnalyzer.SampleRate)
            {
                // Single decode at shared rate (e.g. 11025 Hz for V1/V2 + MusicalKeyCNN/Chroma)
                float[] signal = await AudioDecoder.DecodeAsync(
                    filePath, ct,
                    startSeconds: keyFullSong ? null : startSeconds,
                    durationSeconds: keyFullSong ? null : durationSeconds,
                    sampleRate: keyAnalyzer.SampleRate).ConfigureAwait(false);

                if (signal.Length == 0)
                    throw new System.InvalidOperationException("ffmpeg decoded no audio from this file.");

                int offset = keyFullSong && startSeconds.HasValue
                    ? System.Math.Min(signal.Length, startSeconds.Value * bpmAnalyzer.SampleRate)
                    : 0;
                int length = keyFullSong && durationSeconds.HasValue
                    ? System.Math.Min(signal.Length - offset, durationSeconds.Value * bpmAnalyzer.SampleRate)
                    : signal.Length - offset;

                return await Task.Run(() =>
                {
                    BpmAnalysisResult bpm = bpmAnalyzer.Analyze(signal.AsSpan(offset, length), ct);
                    KeyAnalysisResult key = keyAnalyzer.Analyze(signal, ct);
                    return (bpm, key);
                }, ct).ConfigureAwait(false);
            }

            // Different sample rates (e.g. BeatThis 22050 Hz 60s window + MusicalKeyCNN 11025 Hz full song)
            float[] bpmSignal = await AudioDecoder.DecodeAsync(
                filePath, ct, startSeconds, durationSeconds, bpmAnalyzer.SampleRate).ConfigureAwait(false);
            if (bpmSignal.Length == 0)
                throw new System.InvalidOperationException("ffmpeg decoded no audio from this file.");

            float[] keySignal = await AudioDecoder.DecodeAsync(
                filePath, ct,
                startSeconds: keyFullSong ? null : startSeconds,
                durationSeconds: keyFullSong ? null : durationSeconds,
                sampleRate: keyAnalyzer.SampleRate).ConfigureAwait(false);

            return await Task.Run(() =>
            {
                BpmAnalysisResult bpm = bpmAnalyzer.Analyze(bpmSignal, ct);
                KeyAnalysisResult key = keySignal.Length > 0
                    ? keyAnalyzer.Analyze(keySignal, ct)
                    : KeyAnalysisResult.Empty;
                return (bpm, key);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Detects the BPM of an audio file using a default analyzer instance.
        /// For scanning multiple files, prefer creating one <see cref="IBpmAnalyzer"/> and calling
        /// <see cref="DetectAsync"/> so models are loaded only once.
        /// </summary>
        /// <returns>Detected BPM rounded to nearest integer, or 0 if the audio is silent or has no beat.</returns>
        /// <exception cref="System.InvalidOperationException">ffmpeg failed or decoded no audio.</exception>
        public static async Task<int> DetectBpmAsync(
            string filePath,
            CancellationToken ct,
            int? startSeconds = null,
            int? durationSeconds = null)
        {
            using IBpmAnalyzer analyzer = CreateDefaultAnalyzer();
            BpmAnalysisResult result = await DetectAsync(analyzer, filePath, ct, startSeconds, durationSeconds).ConfigureAwait(false);
            return result.RoundedBpm;
        }
    }
}
