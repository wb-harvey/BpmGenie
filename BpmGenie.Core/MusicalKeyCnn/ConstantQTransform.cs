// BpmGenie.Core - Musical key detection ported from a1ex90/MusicalKeyCNN (MIT License)
// Computes log1p(|CQT|) matching librosa.cqt(sr=44100, hop_length=8820, n_bins=105,
// bins_per_octave=24, fmin=65) at 11025 Hz / hop=2205 using a single N=8192 FFT per frame.

using System;
using System.Collections.Generic;
using System.Threading;

namespace bpmGenie
{
    /// <summary>
    /// Computes the 105-bin log-magnitude Constant-Q Transform spectrogram expected by
    /// <c>MusicalKeyCNN</c> (<c>fmin = 65 Hz</c>, <c>bins_per_octave = 24</c>, <c>n_bins = 105</c>,
    /// <c>5 fps</c>). Operates natively at 11025 Hz (<c>hop_length = 2205</c>, <c>n_fft = 8192</c>)
    /// with amplitude scaled by <c>sqrt(44100 / 11025) = 2</c> to match 44100 Hz <c>librosa.cqt</c>.
    /// Immutable and thread-safe after construction.
    /// </summary>
    internal sealed class ConstantQTransform
    {
        public const int SampleRate = 11025;
        public const int HopLength = 2205;        // 11025 / 2205 = 5.0 fps (matches 44100 / 8820)
        public const int NFft = 8192;             // Covers lowest filter length (~5875 samples at 65 Hz)
        public const int NBins = 105;
        public const int BinsPerOctave = 24;
        public const double FMin = 65.0;

        // Scale factor matching librosa.cqt at sr=44100 (sqrt(44100 / 11025) = 2.0)
        private const double ReferenceRateScale = 2.0;
        private const double SparsityThreshold = 1e-4;
        private const int PositiveBins = NFft / 2 + 1;

        private readonly int[][] _sparseIdx;
        private readonly double[][] _sparseRe;
        private readonly double[][] _sparseIm;

        // Precomputed radix-2 FFT tables for N = 8192 (13 stages)
        private static readonly int[] BitRev = BuildBitReversalTable(NFft);
        private static readonly double[][] StageCos;
        private static readonly double[][] StageSin;

        static ConstantQTransform()
        {
            const int stages = 13; // log2(8192)
            StageCos = new double[stages][];
            StageSin = new double[stages][];
            for (int s = 0; s < stages; s++)
            {
                int halfLen = 1 << s;
                int len = halfLen << 1;
                StageCos[s] = new double[halfLen];
                StageSin[s] = new double[halfLen];
                double angleStep = -2.0 * Math.PI / len;
                for (int k = 0; k < halfLen; k++)
                {
                    double angle = angleStep * k;
                    StageCos[s][k] = Math.Cos(angle);
                    StageSin[s][k] = Math.Sin(angle);
                }
            }
        }

        public ConstantQTransform()
        {
            _sparseIdx = new int[NBins][];
            _sparseRe = new double[NBins][];
            _sparseIm = new double[NBins][];

            double r = Math.Pow(2.0, 1.0 / BinsPerOctave);
            double alpha = (r * r - 1.0) / (r * r + 1.0);
            double q = 1.0 / alpha;

            double[] bufRe = new double[NFft];
            double[] bufIm = new double[NFft];

            for (int k = 0; k < NBins; k++)
            {
                double freq = FMin * Math.Pow(2.0, (double)k / BinsPerOctave);
                double ilen = q * SampleRate / freq;

                int start = (int)Math.Floor(-ilen / 2.0);
                int end = (int)Math.Floor(ilen / 2.0);
                int len = end - start;

                double[] sigRe = new double[len];
                double[] sigIm = new double[len];
                double l1Norm = 0.0;
                double phaseFactor = 2.0 * Math.PI * freq / SampleRate;
                double winFactor = 2.0 * Math.PI / len;

                for (int i = 0; i < len; i++)
                {
                    double win = 0.5 * (1.0 - Math.Cos(winFactor * i));
                    double angle = phaseFactor * (start + i);
                    double re = Math.Cos(angle) * win;
                    double im = Math.Sin(angle) * win;
                    sigRe[i] = re;
                    sigIm[i] = im;
                    l1Norm += Math.Sqrt(re * re + im * im);
                }

                // Center inside n_fft buffer and apply L1 normalization
                Array.Clear(bufRe);
                Array.Clear(bufIm);
                int padLeft = (NFft - len) / 2;
                double invNorm = l1Norm > 0.0 ? 1.0 / l1Norm : 0.0;
                for (int i = 0; i < len; i++)
                {
                    int rev = BitRev[padLeft + i];
                    bufRe[rev] = sigRe[i] * invNorm;
                    bufIm[rev] = sigIm[i] * invNorm;
                }

                FftInPlaceBitReversed(bufRe, bufIm);

                // librosa scaling: (ilen / n_fft) / sqrt(ilen) * sqrt(44100 / 11025)
                double scale = ReferenceRateScale * Math.Sqrt(ilen) / NFft;
                double peakMag = 0.0;
                for (int b = 0; b < PositiveBins; b++)
                {
                    bufRe[b] *= scale;
                    bufIm[b] *= scale;
                    double mag = Math.Sqrt(bufRe[b] * bufRe[b] + bufIm[b] * bufIm[b]);
                    if (mag > peakMag) peakMag = mag;
                }

                double cutoff = peakMag * SparsityThreshold;
                var idxList = new List<int>(32);
                var reList = new List<double>(32);
                var imList = new List<double>(32);

                for (int b = 0; b < PositiveBins; b++)
                {
                    double re = bufRe[b];
                    double im = bufIm[b];
                    if (re * re + im * im >= cutoff * cutoff)
                    {
                        idxList.Add(b);
                        reList.Add(re);
                        imList.Add(im);
                    }
                }

                _sparseIdx[k] = idxList.ToArray();
                _sparseRe[k] = reList.ToArray();
                _sparseIm[k] = imList.ToArray();
            }
        }

        /// <summary>
        /// Computes log1p(|CQT|) sliced to match <c>MusicalKeyCNN</c> (<c>spec[:, :-2]</c>),
        /// returned in flat NCHW layout <c>[NBins, TimeFrames]</c> ready for <c>keynet.onnx</c>.
        /// </summary>
        public (float[] Data, int TimeFrames) Compute(ReadOnlySpan<float> audio11k, CancellationToken ct)
        {
            if (audio11k.Length == 0)
                return (Array.Empty<float>(), 0);

            int pad = NFft / 2;
            int rawFrames = audio11k.Length / HopLength + 1;
            // MusicalKeyCNN slices spec[:, 0:-2] (drops last 2 frames)
            int timeFrames = rawFrames > 2 ? rawFrames - 2 : rawFrames;
            if (timeFrames <= 0)
                return (Array.Empty<float>(), 0);

            float[] output = new float[NBins * timeFrames];
            double[] real = new double[NFft];
            double[] imag = new double[NFft];

            for (int t = 0; t < timeFrames; t++)
            {
                if ((t & 15) == 0)
                    ct.ThrowIfCancellationRequested();

                // Center-padded STFT frame with zero padding (pad_mode='constant') and rectangular window
                int centerSample = t * HopLength;
                int startSample = centerSample - pad;

                for (int j = 0; j < NFft; j++)
                {
                    int rev = BitRev[j];
                    int srcIdx = startSample + j;
                    real[rev] = (uint)srcIdx < (uint)audio11k.Length ? audio11k[srcIdx] : 0.0;
                    imag[rev] = 0.0;
                }

                FftInPlaceBitReversed(real, imag);

                for (int k = 0; k < NBins; k++)
                {
                    int[] indices = _sparseIdx[k];
                    double[] bRe = _sparseRe[k];
                    double[] bIm = _sparseIm[k];

                    double sumRe = 0.0;
                    double sumIm = 0.0;
                    for (int m = 0; m < indices.Length; m++)
                    {
                        int bin = indices[m];
                        double xr = real[bin];
                        double xi = imag[bin];
                        double br = bRe[m];
                        double bi = bIm[m];

                        sumRe += br * xr - bi * xi;
                        sumIm += br * xi + bi * xr;
                    }

                    double mag = Math.Sqrt(sumRe * sumRe + sumIm * sumIm);
                    output[k * timeFrames + t] = (float)Math.Log(1.0 + mag);
                }
            }

            return (output, timeFrames);
        }

        private static int[] BuildBitReversalTable(int n)
        {
            int bits = 0;
            for (int t = n; t > 1; t >>= 1) bits++;

            int[] table = new int[n];
            for (int i = 0; i < n; i++)
            {
                int x = i;
                int rev = 0;
                for (int b = 0; b < bits; b++)
                {
                    rev = (rev << 1) | (x & 1);
                    x >>= 1;
                }
                table[i] = rev;
            }
            return table;
        }

        private static void FftInPlaceBitReversed(double[] real, double[] imag)
        {
            int n = real.Length;
            for (int s = 0; s < StageCos.Length; s++)
            {
                int halfLen = 1 << s;
                int len = halfLen << 1;
                double[] cosTable = StageCos[s];
                double[] sinTable = StageSin[s];

                for (int i = 0; i < n; i += len)
                {
                    for (int k = 0; k < halfLen; k++)
                    {
                        int u = i + k;
                        int v = u + halfLen;
                        double wr = cosTable[k];
                        double wi = sinTable[k];

                        double tr = wr * real[v] - wi * imag[v];
                        double ti = wr * imag[v] + wi * real[v];

                        real[v] = real[u] - tr;
                        imag[v] = imag[u] - ti;
                        real[u] += tr;
                        imag[u] += ti;
                    }
                }
            }
        }
    }
}
