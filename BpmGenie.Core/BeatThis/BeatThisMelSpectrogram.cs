// BpmGenie.Core - BPM detection of bpmGenie
// Ported from mosynthkey/beat_this_cpp MelSpectrogram.h/.cpp (MIT License)

using System;
using System.Threading;

namespace bpmGenie
{
    /// <summary>
    /// Computes 128-band Slaney-scale log-Mel spectrograms at 22050 Hz (50 fps) matching
    /// <c>torchaudio</c> / <c>beat_this_cpp</c>. Thread-safe after construction.
    /// </summary>
    internal sealed class BeatThisMelSpectrogram
    {
        public const int SampleRate = 22050;
        public const int NFft = 1024;
        public const int WinLength = 1024;
        public const int HopLength = 441; // 22050 / 441 = 50 fps
        public const int FMin = 30;
        public const int FMax = 11000;
        public const int NMels = 128;
        private const double LogMultiplier = 1000.0;
        private const double Amin = 1e-10;
        private const int NBins = NFft / 2 + 1; // 513
        private static readonly double InvSqrtWinLength = 1.0 / Math.Sqrt(WinLength);

        private readonly double[] _hannWindow;
        private readonly double[][] _melFilterWeights; // [m][bin - startBin]
        private readonly int[] _melStartBin;
        private readonly int[] _melEndBin;

        // Precomputed radix-2 FFT tables for N = 1024
        private static readonly int[] BitRev = BuildBitReversalTable(NFft);
        private static readonly double[][] StageCos;
        private static readonly double[][] StageSin;

        static BeatThisMelSpectrogram()
        {
            int stages = 10; // log2(1024)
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

        public BeatThisMelSpectrogram()
        {
            _hannWindow = CreatePeriodicHannWindow(WinLength);
            (_melFilterWeights, _melStartBin, _melEndBin) = CreateMelFilterbank();
        }

        /// <summary>
        /// Computes the log-Mel spectrogram as a flat row-major array of shape [frameCount, 128].
        /// </summary>
        public (float[] Data, int FrameCount) Compute(ReadOnlySpan<float> audio, CancellationToken ct)
        {
            if (audio.Length == 0)
                return (Array.Empty<float>(), 0);

            int padSize = NFft / 2;
            float[] padded = new float[audio.Length + 2 * padSize];

            // Pre-padding (reflect), matching torchaudio.stft(center=True, pad_mode="reflect")
            for (int i = 0; i < padSize; i++)
            {
                int srcIdx = ReflectIndex(padSize - i, audio.Length);
                padded[i] = audio[srcIdx];
            }

            audio.CopyTo(padded.AsSpan(padSize));

            // Post-padding (reflect)
            int postStart = padSize + audio.Length;
            for (int i = 0; i < padSize; i++)
            {
                int srcIdx = ReflectIndex(audio.Length - 2 - i, audio.Length);
                padded[postStart + i] = audio[srcIdx];
            }

            int numFrames = (padded.Length - NFft) / HopLength + 1;
            if (numFrames <= 0)
                return (Array.Empty<float>(), 0);

            float[] output = new float[numFrames * NMels];
            double[] real = new double[NFft];
            double[] imag = new double[NFft];
            double[] amplitude = new double[NBins];

            for (int frame = 0; frame < numFrames; frame++)
            {
                if ((frame & 63) == 0)
                    ct.ThrowIfCancellationRequested();

                int startIdx = frame * HopLength;
                for (int j = 0; j < NFft; j++)
                {
                    int rev = BitRev[j];
                    real[rev] = padded[startIdx + j] * _hannWindow[j];
                    imag[rev] = 0.0;
                }

                FftInPlaceBitReversed(real, imag);

                for (int k = 0; k < NBins; k++)
                {
                    double re = real[k];
                    double im = imag[k];
                    amplitude[k] = Math.Sqrt(re * re + im * im) * InvSqrtWinLength;
                }

                int rowOffset = frame * NMels;
                for (int m = 0; m < NMels; m++)
                {
                    int bStart = _melStartBin[m];
                    int bEnd = _melEndBin[m];
                    double[] weights = _melFilterWeights[m];
                    double melEnergy = 0.0;
                    for (int k = bStart; k <= bEnd; k++)
                    {
                        melEnergy += amplitude[k] * weights[k - bStart];
                    }

                    double clamped = melEnergy > Amin ? melEnergy : Amin;
                    output[rowOffset + m] = (float)Math.Log(1.0 + LogMultiplier * clamped);
                }
            }

            return (output, numFrames);
        }

        private static int ReflectIndex(int idx, int length)
        {
            if (length <= 1) return 0;
            while (idx < 0 || idx >= length)
            {
                if (idx < 0) idx = -idx;
                if (idx >= length) idx = 2 * length - 2 - idx;
            }
            return idx;
        }

        private static double HzToMel(double hz)
        {
            const double fMin = 0.0;
            const double fSp = 200.0 / 3.0;
            const double minLogHz = 1000.0;
            const double minLogMel = (minLogHz - fMin) / fSp;
            double logstep = Math.Log(6.4) / 27.0;

            if (hz >= minLogHz)
                return minLogMel + Math.Log(hz / minLogHz) / logstep;
            return (hz - fMin) / fSp;
        }

        private static double MelToHz(double mel)
        {
            const double fMin = 0.0;
            const double fSp = 200.0 / 3.0;
            const double minLogHz = 1000.0;
            const double minLogMel = (minLogHz - fMin) / fSp;
            double logstep = Math.Log(6.4) / 27.0;

            if (mel >= minLogMel)
                return minLogHz * Math.Exp(logstep * (mel - minLogMel));
            return fMin + fSp * mel;
        }

        private static double[] CreatePeriodicHannWindow(int size)
        {
            double[] window = new double[size];
            double factor = 2.0 * Math.PI / size;
            for (int i = 0; i < size; i++)
            {
                window[i] = 0.5 * (1.0 - Math.Cos(factor * i));
            }
            return window;
        }

        private static (double[][] Weights, int[] StartBin, int[] EndBin) CreateMelFilterbank()
        {
            double melMin = HzToMel(FMin);
            double melMax = HzToMel(FMax);

            double[] hzPoints = new double[NMels + 2];
            for (int i = 0; i < NMels + 2; i++)
            {
                double mel = melMin + (melMax - melMin) * i / (NMels + 1);
                hzPoints[i] = MelToHz(mel);
            }

            double[] freqs = new double[NBins];
            for (int k = 0; k < NBins; k++)
            {
                freqs[k] = (double)k * SampleRate / NFft;
            }

            double[][] weights = new double[NMels][];
            int[] startBins = new int[NMels];
            int[] endBins = new int[NMels];

            for (int m = 0; m < NMels; m++)
            {
                double hzLeft = hzPoints[m];
                double hzCenter = hzPoints[m + 1];
                double hzRight = hzPoints[m + 2];

                int first = NBins;
                int last = -1;
                double[] full = new double[NBins];

                for (int k = 0; k < NBins; k++)
                {
                    double hz = freqs[k];
                    double leftSlope = hzCenter != hzLeft ? (hz - hzLeft) / (hzCenter - hzLeft) : 0.0;
                    double rightSlope = hzRight != hzCenter ? (hzRight - hz) / (hzRight - hzCenter) : 0.0;
                    double w = Math.Max(0.0, Math.Min(leftSlope, rightSlope));
                    full[k] = w;
                    if (w > 0.0)
                    {
                        if (k < first) first = k;
                        if (k > last) last = k;
                    }
                }

                if (last < first)
                {
                    startBins[m] = 0;
                    endBins[m] = -1;
                    weights[m] = Array.Empty<double>();
                }
                else
                {
                    startBins[m] = first;
                    endBins[m] = last;
                    int count = last - first + 1;
                    weights[m] = new double[count];
                    Array.Copy(full, first, weights[m], 0, count);
                }
            }

            return (weights, startBins, endBins);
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
