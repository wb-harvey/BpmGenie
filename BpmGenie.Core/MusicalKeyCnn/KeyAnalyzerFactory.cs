// BpmGenie.Core - Musical key analyzer factory
// Copyright (c) 2026 William Harvey
//
// Licensed under the MIT License. See LICENSE for the full text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace bpmGenie
{
    /// <summary>
    /// Built-in musical key detection algorithms available in BpmGenie.Core.
    /// Each algorithm can be used standalone or combined with others for probability
    /// ensembling or quorum voting.
    /// </summary>
    public enum KeyAnalyzerKind
    {
        /// <summary>a1ex90/MusicalKeyCNN (<c>keynet.onnx</c>, Nf=20, 1.85 MB, MIT) single pass.</summary>
        KeyNet,

        /// <summary>a1ex90/MusicalKeyCNN (<c>keynet.onnx</c>) with semitone-shift TTA (-2..+2 semitones).</summary>
        KeyNetTta,

        /// <summary>rekordcloud/openkeyscan-analyzer (<c>openkeyscan3.onnx</c>, Nf=64, 18.8 MB, MIT) single pass.</summary>
        OpenKeyScan3,

        /// <summary>rekordcloud/openkeyscan-analyzer (<c>openkeyscan3.onnx</c>) with semitone-shift TTA (-2..+2 semitones).</summary>
        OpenKeyScan3Tta,

        /// <summary>Clean-room DSP 12-pitch-class chromagram + Shaath key-profile correlation (zero ML, ~15 ms).</summary>
        ChromaDsp
    }

    /// <summary>
    /// Factory for creating individual or combined (ensemble / quorum) <see cref="IKeyAnalyzer"/> instances.
    /// </summary>
    public static class KeyAnalyzerFactory
    {
        /// <summary>Human-readable label for UI display.</summary>
        public static string GetDisplayName(KeyAnalyzerKind kind) => kind switch
        {
            KeyAnalyzerKind.KeyNet => "KeyNet (1.8 MB CNN, fast)",
            KeyAnalyzerKind.KeyNetTta => "KeyNet + Semitone TTA",
            KeyAnalyzerKind.OpenKeyScan3 => "OpenKeyScan3 (18.8 MB CNN)",
            KeyAnalyzerKind.OpenKeyScan3Tta => "OpenKeyScan3 + Semitone TTA",
            KeyAnalyzerKind.ChromaDsp => "Chroma Profile (DSP, no ML)",
            _ => kind.ToString()
        };

        /// <summary>Returns whether the required model file (if any) for <paramref name="kind"/> is present on disk.</summary>
        public static bool IsAvailable(KeyAnalyzerKind kind) => kind switch
        {
            KeyAnalyzerKind.KeyNet or KeyAnalyzerKind.KeyNetTta =>
                File.Exists(MusicalKeyCnnAnalyzer.FindDefaultModelPath("keynet.onnx")),
            KeyAnalyzerKind.OpenKeyScan3 or KeyAnalyzerKind.OpenKeyScan3Tta =>
                File.Exists(MusicalKeyCnnAnalyzer.FindDefaultModelPath("openkeyscan3.onnx")),
            KeyAnalyzerKind.ChromaDsp => true,
            _ => false
        };

        /// <summary>Recommended weight for each algorithm when used in a weighted probability ensemble.</summary>
        public static double GetDefaultWeight(KeyAnalyzerKind kind) => kind switch
        {
            KeyAnalyzerKind.KeyNet => 0.35,
            KeyAnalyzerKind.KeyNetTta => 0.35,
            KeyAnalyzerKind.OpenKeyScan3 => 0.65,
            KeyAnalyzerKind.OpenKeyScan3Tta => 0.65,
            KeyAnalyzerKind.ChromaDsp => 0.15,
            _ => 1.0
        };

        /// <summary>Parses a CLI algorithm name (e.g. <c>keynet</c>, <c>keynet-tta</c>, <c>oks3</c>, <c>oks3-tta</c>, <c>chroma</c>).</summary>
        public static KeyAnalyzerKind ParseKind(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Key analyzer name cannot be empty.", nameof(name));

            return name.Trim().ToLowerInvariant() switch
            {
                "keynet" or "musicalkeycnn" => KeyAnalyzerKind.KeyNet,
                "keynet-tta" or "keynet+tta" or "keynet_tta" => KeyAnalyzerKind.KeyNetTta,
                "openkeyscan3" or "oks3" => KeyAnalyzerKind.OpenKeyScan3,
                "openkeyscan3-tta" or "openkeyscan3+tta" or "oks3-tta" or "oks3+tta" or "oks3_tta" => KeyAnalyzerKind.OpenKeyScan3Tta,
                "chroma" or "chroma-dsp" or "dsp" => KeyAnalyzerKind.ChromaDsp,
                _ => throw new ArgumentException(
                    $"Unknown key analyzer '{name}'. Expected one of: keynet, keynet-tta, oks3, oks3-tta, chroma.",
                    nameof(name))
            };
        }

        /// <summary>Creates a single <see cref="IKeyAnalyzer"/> for <paramref name="kind"/>.</summary>
        public static IKeyAnalyzer Create(
            KeyAnalyzerKind kind,
            bool useGpu = true,
            int gpuDeviceId = 0,
            int intraOpNumThreads = 0)
        {
            return kind switch
            {
                KeyAnalyzerKind.KeyNet => new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                {
                    ModelPath = MusicalKeyCnnAnalyzer.FindDefaultModelPath("keynet.onnx"),
                    UseGpu = useGpu,
                    GpuDeviceId = gpuDeviceId,
                    IntraOpNumThreads = intraOpNumThreads,
                    UseSemitoneTta = false
                }),
                KeyAnalyzerKind.KeyNetTta => new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                {
                    ModelPath = MusicalKeyCnnAnalyzer.FindDefaultModelPath("keynet.onnx"),
                    UseGpu = useGpu,
                    GpuDeviceId = gpuDeviceId,
                    IntraOpNumThreads = intraOpNumThreads,
                    UseSemitoneTta = true
                }),
                KeyAnalyzerKind.OpenKeyScan3 => new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                {
                    ModelPath = MusicalKeyCnnAnalyzer.FindDefaultModelPath("openkeyscan3.onnx"),
                    UseGpu = useGpu,
                    GpuDeviceId = gpuDeviceId,
                    IntraOpNumThreads = intraOpNumThreads,
                    UseSemitoneTta = false
                }),
                KeyAnalyzerKind.OpenKeyScan3Tta => new MusicalKeyCnnAnalyzer(new MusicalKeyCnnOptions
                {
                    ModelPath = MusicalKeyCnnAnalyzer.FindDefaultModelPath("openkeyscan3.onnx"),
                    UseGpu = useGpu,
                    GpuDeviceId = gpuDeviceId,
                    IntraOpNumThreads = intraOpNumThreads,
                    UseSemitoneTta = true
                }),
                KeyAnalyzerKind.ChromaDsp => new ChromaKeyAnalyzer(),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown key analyzer kind.")
            };
        }

        /// <summary>
        /// Creates a single <see cref="IKeyAnalyzer"/> (when 1 kind is selected) or an
        /// <see cref="EnsembleKeyAnalyzer"/> combining all selected algorithms under
        /// <paramref name="mode"/> and <paramref name="minQuorum"/>.
        /// Shares ONNX sessions when both non-TTA and TTA variants of the same model are selected.
        /// </summary>
        public static IKeyAnalyzer CreateCombined(
            IReadOnlyList<KeyAnalyzerKind> kinds,
            KeyCombinationMode mode = KeyCombinationMode.WeightedProbability,
            int minQuorum = 0,
            bool useGpu = true,
            int gpuDeviceId = 0,
            int intraOpNumThreads = 0)
        {
            if (kinds == null || kinds.Count == 0)
                throw new ArgumentException("Select at least one key analyzer.", nameof(kinds));

            var unique = kinds.Distinct().ToList();
            if (unique.Count == 1)
                return Create(unique[0], useGpu, gpuDeviceId, intraOpNumThreads);

            var members = new List<IKeyAnalyzer>(unique.Count);
            var weights = new List<double>(unique.Count);
            var ownedSessions = new Dictionary<string, MusicalKeyCnnAnalyzer>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (KeyAnalyzerKind kind in unique)
                {
                    if (kind == KeyAnalyzerKind.ChromaDsp)
                    {
                        members.Add(new ChromaKeyAnalyzer());
                        weights.Add(GetDefaultWeight(kind));
                        continue;
                    }

                    bool isOks3 = kind is KeyAnalyzerKind.OpenKeyScan3 or KeyAnalyzerKind.OpenKeyScan3Tta;
                    bool useTta = kind is KeyAnalyzerKind.KeyNetTta or KeyAnalyzerKind.OpenKeyScan3Tta;
                    string modelFile = isOks3 ? "openkeyscan3.onnx" : "keynet.onnx";

                    if (ownedSessions.TryGetValue(modelFile, out MusicalKeyCnnAnalyzer? existing))
                    {
                        members.Add(existing.CreateCompanion(useSemitoneTta: useTta));
                    }
                    else
                    {
                        var created = (MusicalKeyCnnAnalyzer)Create(kind, useGpu, gpuDeviceId, intraOpNumThreads);
                        ownedSessions[modelFile] = created;
                        members.Add(created);
                    }
                    weights.Add(GetDefaultWeight(kind));
                }

                return new EnsembleKeyAnalyzer(members, weights, ownsMembers: true, mode: mode, minQuorum: minQuorum);
            }
            catch
            {
                for (int i = members.Count - 1; i >= 0; i--)
                    members[i].Dispose();
                throw;
            }
        }
    }
}
