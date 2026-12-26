// BpmGenie.Core - BPM detection of bpmGenie
// Copyright (c) 2026 William Harvey
//
// Licensed under the MIT License. See LICENSE for the full text.

using System;

namespace bpmGenie
{
    /// <summary>
    /// Band-limited Kaiser-windowed sinc resampler for mono float PCM audio.
    /// Used when audio is passed to an <see cref="IBpmAnalyzer"/> at a sample rate
    /// different from its preferred <see cref="IBpmAnalyzer.SampleRate"/>.
    /// </summary>
    internal static class AudioResampler
    {
        private const int HalfWidth = 16;
        private const double KaiserBeta = 7.0;
        private static readonly double InvI0Beta = 1.0 / BesselI0(KaiserBeta);

        public static float[] Resample(ReadOnlySpan<float> input, int inputRate, int outputRate)
        {
            if (inputRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputRate));
            if (outputRate <= 0) throw new ArgumentOutOfRangeException(nameof(outputRate));

            if (input.Length == 0) return Array.Empty<float>();
            if (inputRate == outputRate) return input.ToArray();

            double ratio = (double)outputRate / inputRate;
            int outLen = Math.Max(1, (int)Math.Round(input.Length * ratio));
            float[] output = new float[outLen];

            // Low-pass cutoff prevents aliasing when downsampling
            double cutoff = Math.Min(1.0, ratio);
            double filterHalfWidth = HalfWidth / cutoff;
            int maxK = (int)Math.Ceiling(filterHalfWidth);

            for (int n = 0; n < outLen; n++)
            {
                double srcPos = n / ratio;
                int center = (int)Math.Floor(srcPos);
                int start = Math.Max(0, center - maxK);
                int end = Math.Min(input.Length - 1, center + maxK);

                double sum = 0.0;
                double weightSum = 0.0;

                for (int k = start; k <= end; k++)
                {
                    double dx = srcPos - k;
                    double x = dx / filterHalfWidth;
                    if (Math.Abs(x) >= 1.0) continue;

                    double sincArg = dx * cutoff;
                    double sinc = Math.Abs(sincArg) < 1e-12
                        ? 1.0
                        : Math.Sin(Math.PI * sincArg) / (Math.PI * sincArg);
                    double window = BesselI0(KaiserBeta * Math.Sqrt(1.0 - x * x)) * InvI0Beta;
                    double w = sinc * window * cutoff;

                    sum += input[k] * w;
                    weightSum += w;
                }

                output[n] = weightSum > 1e-12 ? (float)(sum / weightSum) : 0f;
            }

            return output;
        }

        private static double BesselI0(double x)
        {
            double sum = 1.0;
            double term = 1.0;
            double halfX = 0.5 * x;
            for (int k = 1; k <= 25; k++)
            {
                term *= (halfX / k);
                double sq = term * term;
                sum += sq;
                if (sq < 1e-16 * sum) break;
            }
            return sum;
        }
    }
}
