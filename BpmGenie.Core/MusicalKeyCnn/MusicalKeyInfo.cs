// BpmGenie.Core - Musical key detection ported from a1ex90/MusicalKeyCNN (MIT License)
// Copyright (c) 2025 Alexander Sommer (original MusicalKeyCNN)
// Copyright (c) 2026 William Harvey (BpmGenie C# port)

using System;
using System.Collections.Generic;

namespace bpmGenie
{
    /// <summary>
    /// Metadata for the 24 musical key classes used by <c>a1ex90/MusicalKeyCNN</c>
    /// (Camelot Wheel order: 0..11 = 1A..12A minor, 12..23 = 1B..12B major), plus
    /// parsing/comparison helpers for ID3v2 <c>TKEY</c> tags.
    /// </summary>
    public readonly record struct MusicalKeyClass(
        int ClassIndex,
        string StandardKey,
        string DisplayName,
        string Camelot,
        string OpenKey);

    /// <summary>
    /// Lookup table and helpers for MusicalKeyCNN's 24 key classes.
    /// </summary>
    public static class MusicalKeyInfo
    {
        /// <summary>All 24 key classes indexed by <see cref="MusicalKeyClass.ClassIndex"/> (0..23).</summary>
        public static readonly MusicalKeyClass[] Classes =
        [
            // Minor keys: 1A..12A (indices 0..11)
            new(0,  "G#m", "G# minor", "1A",  "6m"),
            new(1,  "Ebm", "Eb minor", "2A",  "7m"),
            new(2,  "Bbm", "Bb minor", "3A",  "8m"),
            new(3,  "Fm",  "F minor",  "4A",  "9m"),
            new(4,  "Cm",  "C minor",  "5A",  "10m"),
            new(5,  "Gm",  "G minor",  "6A",  "11m"),
            new(6,  "Dm",  "D minor",  "7A",  "12m"),
            new(7,  "Am",  "A minor",  "8A",  "1m"),
            new(8,  "Em",  "E minor",  "9A",  "2m"),
            new(9,  "Bm",  "B minor",  "10A", "3m"),
            new(10, "F#m", "F# minor", "11A", "4m"),
            new(11, "C#m", "C# minor", "12A", "5m"),

            // Major keys: 1B..12B (indices 12..23)
            new(12, "B",   "B major",  "1B",  "6d"),
            new(13, "F#",  "F# major", "2B",  "7d"),
            new(14, "Db",  "Db major", "3B",  "8d"),
            new(15, "Ab",  "Ab major", "4B",  "9d"),
            new(16, "Eb",  "Eb major", "5B",  "10d"),
            new(17, "Bb",  "Bb major", "6B",  "11d"),
            new(18, "F",   "F major",  "7B",  "12d"),
            new(19, "C",   "C major",  "8B",  "1d"),
            new(20, "G",   "G major",  "9B",  "2d"),
            new(21, "D",   "D major",  "10B", "3d"),
            new(22, "A",   "A major",  "11B", "4d"),
            new(23, "E",   "E major",  "12B", "5d"),
        ];

        private static readonly Dictionary<string, int> NameToIndex = BuildNameLookup();

        /// <summary>
        /// Parses a key string in Standard (<c>Am</c>, <c>F#m</c>, <c>C</c>, <c>Eb</c>),
        /// full name (<c>A minor</c>, <c>G# minor</c>, <c>Db major</c>), Camelot (<c>8A</c>, <c>8B</c>),
        /// or Open Key (<c>1m</c>, <c>1d</c>) notation into a class index (0..23).
        /// </summary>
        public static bool TryParseClassIndex(string? keyText, out int classIndex)
        {
            if (string.IsNullOrWhiteSpace(keyText))
            {
                classIndex = -1;
                return false;
            }

            string normalized = keyText.Trim().Replace("♯", "#").Replace("♭", "b");
            return NameToIndex.TryGetValue(normalized, out classIndex);
        }

        /// <summary>
        /// Rotates a Camelot class index (0..23) by <paramref name="semitones"/> semitones while
        /// preserving major/minor mode (e.g. A minor [7] + 1 semitone = Bb minor [2]).
        /// </summary>
        public static int ShiftCamelotIndex(int classIndex, int semitones)
        {
            if (classIndex < 0 || classIndex >= 24)
                return classIndex;

            int mod = ((semitones % 12) + 12) % 12;
            int camelotSteps = (mod & 1) == 0 ? mod : (mod + 6) % 12;
            int modeOffset = classIndex < 12 ? 0 : 12;
            return modeOffset + ((classIndex - modeOffset + camelotSteps) % 12);
        }

        /// <summary>
        /// MIREX audio key detection evaluation category between predicted and reference class indices (0..23).
        /// Returns <c>correct</c>, <c>fifth</c>, <c>relative</c>, <c>parallel</c>, or <c>other</c>.
        /// </summary>
        public static string ClassifyMirex(int predIdx, int refIdx)
        {
            if (predIdx < 0 || predIdx >= 24 || refIdx < 0 || refIdx >= 24)
                return "none";
            if (predIdx == refIdx)
                return "correct";

            bool predMinor = predIdx < 12;
            bool refMinor = refIdx < 12;
            int p = predIdx % 12;
            int r = refIdx % 12;

            if (predMinor == refMinor)
            {
                int circleDist = Math.Abs(p - r);
                if (circleDist == 1 || circleDist == 11)
                    return "fifth";
            }
            else
            {
                // Relative major/minor share the same Camelot wheel number (p == r)
                if (p == r)
                    return "relative";

                // Parallel major/minor are separated by 3 steps on the circle of fifths
                // Minor index p corresponds to major index (p + 3) % 12 (e.g. Am=7 -> A major=22 => p=7, r=10)
                int minorPos = predMinor ? p : r;
                int majorPos = predMinor ? r : p;
                if ((minorPos + 3) % 12 == majorPos)
                    return "parallel";
            }

            return "other";
        }

        private static Dictionary<string, int> BuildNameLookup()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            void Add(int idx, params string[] names)
            {
                foreach (string n in names)
                    map[n] = idx;
            }

            // Minor keys (0..11)
            Add(0,  "1A", "01A", "6m", "06m", "G#m", "Abm", "G#min", "Abmin", "G# minor", "Ab minor");
            Add(1,  "2A", "02A", "7m", "07m", "Ebm", "D#m", "Ebmin", "D#min", "Eb minor", "D# minor");
            Add(2,  "3A", "03A", "8m", "08m", "Bbm", "A#m", "Bbmin", "A#min", "Bb minor", "A# minor");
            Add(3,  "4A", "04A", "9m", "09m", "Fm", "Fmin", "F minor");
            Add(4,  "5A", "05A", "10m", "Cm", "Cmin", "C minor");
            Add(5,  "6A", "06A", "11m", "Gm", "Gmin", "G minor");
            Add(6,  "7A", "07A", "12m", "Dm", "Dmin", "D minor");
            Add(7,  "8A", "08A", "1m", "01m", "Am", "Amin", "A minor");
            Add(8,  "9A", "09A", "2m", "02m", "Em", "Emin", "E minor");
            Add(9,  "10A", "3m", "03m", "Bm", "Bmin", "B minor");
            Add(10, "11A", "4m", "04m", "F#m", "Gbm", "F#min", "Gbmin", "F# minor", "Gb minor");
            Add(11, "12A", "5m", "05m", "C#m", "Dbm", "C#min", "Dbmin", "C# minor", "Db minor");

            // Major keys (12..23)
            Add(12, "1B", "01B", "6d", "06d", "B", "Bmaj", "B major", "Cb", "Cb major");
            Add(13, "2B", "02B", "7d", "07d", "F#", "Gb", "F#maj", "Gbmaj", "F# major", "Gb major");
            Add(14, "3B", "03B", "8d", "08d", "Db", "C#", "Dbmaj", "C#maj", "Db major", "C# major");
            Add(15, "4B", "04B", "9d", "09d", "Ab", "G#", "Abmaj", "G#maj", "Ab major", "G# major");
            Add(16, "5B", "05B", "10d", "Eb", "D#", "Ebmaj", "D#maj", "Eb major", "D# major");
            Add(17, "6B", "06B", "11d", "Bb", "A#", "Bbmaj", "A#maj", "Bb major", "A# major");
            Add(18, "7B", "07B", "12d", "F", "Fmaj", "F major");
            Add(19, "8B", "08B", "1d", "01d", "C", "Cmaj", "C major");
            Add(20, "9B", "09B", "2d", "02d", "G", "Gmaj", "G major");
            Add(21, "10B", "3d", "03d", "D", "Dmaj", "D major");
            Add(22, "11B", "4d", "04d", "A", "Amaj", "A major");
            Add(23, "12B", "5d", "05d", "E", "Emaj", "E major");

            return map;
        }
    }
}
