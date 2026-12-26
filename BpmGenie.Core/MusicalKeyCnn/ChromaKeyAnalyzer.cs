// BpmGenie.Core - Clean-room DSP Chromagram + Key Profile analyzer (MIT License)
// Copyright (c) 2026 William Harvey
//
// Uses Temperley (1999) / Shaath (2011) tonal key profiles correlated against a
// tuning-compensated 12-pitch-class chromagram folded from our 105-bin Constant-Q Transform.

using System;
using System.Threading;

namespace bpmGenie
{
    /// <summary>
    /// Lightweight, zero-ML DSP key detector (MIT): folds the 105-bin log-magnitude CQT
    /// into a tuning-compensated 12-pitch-class chromagram and correlates against major/minor
    /// tonal profiles (Temperley / Shaath). Runs in ~15 ms on CPU and provides an independent
    /// non-neural voter for quorum detection alongside ONNX CNN models.
    /// </summary>
    public sealed class ChromaKeyAnalyzer : IKeyAnalyzer
    {
        public const int DefaultSampleRate = ConstantQTransform.SampleRate;
        private const float SilencePeak = 0.001f;

        // Shaath (2011) pop/electronic major & minor key profiles (starting on tonic = index 0)
        private static readonly double[] MajorProfile = [6.6, 2.0, 3.5, 2.3, 4.6, 4.0, 2.5, 5.2, 2.4, 3.7, 2.3, 3.4];
        private static readonly double[] MinorProfile = [6.5, 2.7, 3.5, 5.4, 2.6, 3.5, 2.5, 5.2, 4.0, 2.7, 4.3, 3.2];

        // Map pitch class (0=C, 1=C#/Db, 2=D, 3=Eb, 4=E, 5=F, 6=F#, 7=G, 8=Ab, 9=A, 10=Bb, 11=B)
        // to MusicalKeyInfo Camelot class indices (minor 0..11, major 12..23)
        private static readonly int[] MinorPitchToClass = [4, 11, 6, 1, 8, 3, 10, 5, 0, 7, 2, 9];
        private static readonly int[] MajorPitchToClass = [19, 14, 21, 16, 23, 18, 13, 20, 15, 22, 17, 12];

        private static readonly double[] BinMidi = BuildBinMidiTable();

        private readonly ConstantQTransform _cqt = new();

        public string Name => "Chroma (DSP)";
        public int SampleRate => DefaultSampleRate;

        public KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default)
        {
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
            return AnalyzeCqt(cqtData, timeFrames);
        }

        public KeyAnalysisResult Analyze(ReadOnlySpan<float> samples, int sampleRate, CancellationToken cancellationToken = default)
        {
            if (sampleRate == DefaultSampleRate)
                return Analyze(samples, cancellationToken);

            float[] resampled = AudioResampler.Resample(samples, sampleRate, DefaultSampleRate);
            return Analyze(resampled.AsSpan(), cancellationToken);
        }

        /// <summary>
        /// Runs chromagram + key-profile correlation directly on a precomputed CQT spectrogram
        /// (shared with <see cref="MusicalKeyCnnAnalyzer"/> inside ensembles/quorums).
        /// </summary>
        internal static KeyAnalysisResult AnalyzeCqt(float[] cqtData, int timeFrames)
        {
            if (cqtData.Length == 0 || timeFrames <= 0)
                return KeyAnalysisResult.Empty;

            const int nBins = ConstantQTransform.NBins;

            // 1. Average linear-ish magnitude per CQT bin across time
            double[] meanBinMag = new double[nBins];
            for (int k = 0; k < nBins; k++)
            {
                int rowOffset = k * timeFrames;
                double sum = 0.0;
                for (int t = 0; t < timeFrames; t++)
                {
                    // Undo log1p to recover CQT magnitude
                    sum += Math.Exp(cqtData[rowOffset + t]) - 1.0;
                }
                meanBinMag[k] = sum / timeFrames;
            }

            // 2. Estimate global tuning deviation in [-0.5, +0.5) semitones via circular mean
            double sinSum = 0.0;
            double cosSum = 0.0;
            for (int k = 0; k < nBins; k++)
            {
                double frac = BinMidi[k] - Math.Round(BinMidi[k]);
                double angle = 2.0 * Math.PI * frac;
                double w = meanBinMag[k];
                cosSum += w * Math.Cos(angle);
                sinSum += w * Math.Sin(angle);
            }
            double tuningOffsetSemitones = Math.Atan2(sinSum, cosSum) / (2.0 * Math.PI);

            // 3. Fold tuning-compensated CQT bins into 12 pitch classes (0=C .. 11=B)
            double[] chroma = new double[12];
            for (int k = 0; k < nBins; k++)
            {
                double correctedMidi = BinMidi[k] - tuningOffsetSemitones;
                int pc = ((int)Math.Round(correctedMidi) % 12 + 12) % 12;
                chroma[pc] += meanBinMag[k];
            }

            double chromaSum = 0.0;
            for (int i = 0; i < 12; i++) chromaSum += chroma[i];
            if (chromaSum <= 1e-12)
                return KeyAnalysisResult.Empty;

            // 4. Pearson correlation with major and minor key profiles across all 12 tonics
            double[] scores = new double[24];
            double maxScore = double.NegativeInfinity;
            for (int tonic = 0; tonic < 12; tonic++)
            {
                double majCorr = PearsonCircular(chroma, MajorProfile, tonic);
                double minCorr = PearsonCircular(chroma, MinorProfile, tonic);

                int majClass = MajorPitchToClass[tonic];
                int minClass = MinorPitchToClass[tonic];
                scores[majClass] = majCorr;
                scores[minClass] = minCorr;
                if (majCorr > maxScore) maxScore = majCorr;
                if (minCorr > maxScore) maxScore = minCorr;
            }

            // Convert correlation scores [-1, 1] to calibrated softmax probabilities (temperature ~ 1/8)
            const double scale = 8.0;
            float[] probs = new float[24];
            double sumExp = 0.0;
            for (int i = 0; i < 24; i++)
            {
                double e = Math.Exp((scores[i] - maxScore) * scale);
                probs[i] = (float)e;
                sumExp += e;
            }
            if (sumExp > 0.0)
            {
                float inv = (float)(1.0 / sumExp);
                for (int i = 0; i < 24; i++) probs[i] *= inv;
            }

            return MusicalKeyCnnAnalyzer.BuildResultFromProbabilities(probs);
        }

        private static double PearsonCircular(double[] chroma, double[] profile, int tonic)
        {
            double meanX = 0.0, meanY = 0.0;
            for (int i = 0; i < 12; i++)
            {
                meanX += chroma[(tonic + i) % 12];
                meanY += profile[i];
            }
            meanX /= 12.0;
            meanY /= 12.0;

            double num = 0.0, denX = 0.0, denY = 0.0;
            for (int i = 0; i < 12; i++)
            {
                double dx = chroma[(tonic + i) % 12] - meanX;
                double dy = profile[i] - meanY;
                num += dx * dy;
                denX += dx * dx;
                denY += dy * dy;
            }

            double den = Math.Sqrt(denX * denY);
            return den > 1e-12 ? num / den : 0.0;
        }

        private static double[] BuildBinMidiTable()
        {
            double[] midi = new double[ConstantQTransform.NBins];
            for (int k = 0; k < ConstantQTransform.NBins; k++)
            {
                double freq = ConstantQTransform.FMin * Math.Pow(2.0, (double)k / ConstantQTransform.BinsPerOctave);
                midi[k] = 69.0 + 12.0 * Math.Log2(freq / 440.0);
            }
            return midi;
        }

        public void Dispose()
        {
        }
    }
}
