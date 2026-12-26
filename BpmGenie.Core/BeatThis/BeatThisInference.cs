// BpmGenie.Core - BPM detection of bpmGenie
// Ported from mosynthkey/beat_this_cpp InferenceProcessor.h/.cpp (MIT License)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace bpmGenie
{
    /// <summary>
    /// Runs chunked Beat This! ONNX inference over a flat Mel spectrogram and aggregates
    /// overlapping chunk predictions using <c>keep_first</c> overlap resolution.
    /// </summary>
    internal static class BeatThisInference
    {
        public const int ChunkSize = 1500;
        public const int BorderSize = 6;
        private const int NMels = BeatThisMelSpectrogram.NMels;
        private static readonly string[] OutputNames = ["beat", "downbeat"];

        public static (float[] BeatLogits, float[] DownbeatLogits) ProcessSpectrogram(
            InferenceSession session,
            float[] spectrogram,
            int frameCount,
            CancellationToken ct,
            object? inferenceLock = null)
        {
            if (frameCount <= 0)
                return (Array.Empty<float>(), Array.Empty<float>());

            var starts = new List<int>();
            int step = ChunkSize - 2 * BorderSize;
            for (int start = -BorderSize; start < frameCount - BorderSize; start += step)
            {
                starts.Add(start);
            }

            if (frameCount > step && starts.Count > 0)
            {
                starts[^1] = frameCount - (ChunkSize - BorderSize);
            }

            var predChunks = new List<(float[] Beat, float[] Downbeat)>(starts.Count);

            foreach (int start in starts)
            {
                ct.ThrowIfCancellationRequested();

                int actualStart = Math.Max(0, start);
                int actualEnd = Math.Min(start + ChunkSize, frameCount);
                int copyFrames = Math.Max(0, actualEnd - actualStart);

                int leftPad = Math.Max(0, -start);
                int rightPad = Math.Max(0, Math.Min(BorderSize, start + ChunkSize - frameCount));
                int chunkFrames = leftPad + copyFrames + rightPad;

                float[] inputBuffer = new float[chunkFrames * NMels];
                if (copyFrames > 0)
                {
                    Array.Copy(
                        spectrogram,
                        actualStart * NMels,
                        inputBuffer,
                        leftPad * NMels,
                        copyFrames * NMels);
                }

                predChunks.Add(RunOnnxChunk(session, inputBuffer, chunkFrames, inferenceLock));
            }

            return AggregatePredictions(predChunks, starts, frameCount);
        }

        private static (float[] Beat, float[] Downbeat) RunOnnxChunk(
            InferenceSession session,
            float[] inputBuffer,
            int chunkFrames,
            object? inferenceLock)
        {
            var tensor = new DenseTensor<float>(inputBuffer, [1, chunkFrames, NMels]);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor("input_spectrogram", tensor)
            };

            if (inferenceLock != null)
            {
                lock (inferenceLock)
                {
                    using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results =
                        session.Run(inputs, OutputNames);
                    return (results[0].AsEnumerable<float>().ToArray(), results[1].AsEnumerable<float>().ToArray());
                }
            }
            else
            {
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results =
                    session.Run(inputs, OutputNames);
                return (results[0].AsEnumerable<float>().ToArray(), results[1].AsEnumerable<float>().ToArray());
            }
        }

        private static (float[] Beat, float[] Downbeat) AggregatePredictions(
            List<(float[] Beat, float[] Downbeat)> predChunks,
            List<int> starts,
            int fullSize)
        {
            float[] pieceBeat = new float[fullSize];
            float[] pieceDownbeat = new float[fullSize];
            Array.Fill(pieceBeat, -1000.0f);
            Array.Fill(pieceDownbeat, -1000.0f);

            // Reverse order implements Python's overlap_mode = "keep_first"
            for (int i = predChunks.Count - 1; i >= 0; i--)
            {
                float[] beatChunk = predChunks[i].Beat;
                float[] downbeatChunk = predChunks[i].Downbeat;
                int start = starts[i];

                if (beatChunk.Length < 2 * BorderSize)
                {
                    for (int j = 0; j < beatChunk.Length; j++)
                    {
                        int targetIdx = start + j;
                        if (targetIdx >= 0 && targetIdx < fullSize)
                        {
                            pieceBeat[targetIdx] = beatChunk[j];
                            pieceDownbeat[targetIdx] = downbeatChunk[j];
                        }
                    }
                }
                else
                {
                    for (int j = BorderSize; j < beatChunk.Length - BorderSize; j++)
                    {
                        int targetIdx = start + j;
                        if (targetIdx >= 0 && targetIdx < fullSize)
                        {
                            pieceBeat[targetIdx] = beatChunk[j];
                            pieceDownbeat[targetIdx] = downbeatChunk[j];
                        }
                    }
                }
            }

            return (pieceBeat, pieceDownbeat);
        }
    }
}
