/* Copyright 2010-2023 Tara McGrew
 * 
 * This file is part of ZILF.
 * 
 * ZILF is free software: you can redistribute it and/or modify it
 * under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 * 
 * ZILF is distributed in the hope that it will be useful, but
 * WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
 * General Public License for more details.
 * 
 * You should have received a copy of the GNU General Public License
 * along with ZILF.  If not, see <http://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.Linq;

namespace Zilf.Common.StringEncoding
{
    public enum StringEncoderMode
    {
        Normal = 0,
        NoAbbreviations = 1,
    }

    public class StringEncoder
    {
        readonly struct AbbrevEntry
        {
            public readonly string Text;
            public readonly byte Number;

            public AbbrevEntry(string text, byte number)
            {
                ArgumentException.ThrowIfNullOrEmpty(text);
                Text = text;
                Number = number;
            }
        }

        class AbbrevComparer : IComparer<AbbrevEntry>
        {
            public int Compare(AbbrevEntry x, AbbrevEntry y)
            {
                int d = y.Text.Length - x.Text.Length;
                return d != 0 ? d : string.Compare(x.Text, y.Text, StringComparison.Ordinal);
            }
        }

        static readonly string[] DefaultCharset = {
            "abcdefghijklmnopqrstuvwxyz",
            "ABCDEFGHIJKLMNOPQRSTUVWXYZ",
            "0123456789.,!?_#'\"/\\-:()"   // 2 chars omitted at the beginning
        };
        readonly byte[][] charset;

        readonly Dictionary<char, byte> unicodeMap;
        bool usingCustomUnicodeTable;

        readonly List<AbbrevEntry> abbrevs = new();
        static readonly AbbrevComparer abbrevLengthComparer = new();

        public StringEncoder()
        {
            // convert characters in DefaultCharset through unicode mapping and into bytes
            charset = DefaultCharset.Select(s => s.Select(UnicodeTranslation.ToZscii).ToArray()).ToArray();

            unicodeMap = new Dictionary<char, byte>(UnicodeTranslation.Table);
            usingCustomUnicodeTable = false;
        }

        public int AbbreviationCount => abbrevs.Count;

        public bool Frozen { get; private set; }

        /// <exception cref="InvalidOperationException">Too late to add abbreviations, or too many abbreviations.</exception>
        public void AddAbbreviation(string str)
        {
            if (Frozen)
                throw new InvalidOperationException("Too late to add abbreviations");
            if (abbrevs.Count >= 96)
                throw new InvalidOperationException("Too many abbreviations");

            var entry = new AbbrevEntry(str, (byte)abbrevs.Count);
            var idx = abbrevs.BinarySearch(entry, abbrevLengthComparer);
            abbrevs.Insert(idx < 0 ? ~idx : idx, entry);
        }

        public byte[] Encode(string str) =>
            Encode(str, null, StringEncoderMode.Normal);

        public byte[] Encode(string str, StringEncoderMode mode) =>
            Encode(str, null, mode);

        public byte[] Encode(string str, int? size, StringEncoderMode mode) =>
            Encode(str, size, mode, out _);

        /// <summary>
        /// Chooses the least costly parse using Wagner's algorithm. Each entry is the
        /// selected abbreviation index or -1 for a literal.
        /// </summary>
        /// <remarks>
        /// This was originally based on Matthew Russotto's implementation of
        /// Robert A. Wagner's optimal parse algorithm.
        /// </remarks>
        private int[] ChooseAbbreviations(string text)
        {
            var abbrLocs = new List<int>?[text.Length];
            for (int i = 0; i < abbrevs.Count; i++)
            {
                var idx = text.IndexOf(abbrevs[i].Text, StringComparison.Ordinal);
                while (idx >= 0)
                {
                    (abbrLocs[idx] ??= new()).Add(i);
                    idx = text.IndexOf(abbrevs[i].Text, idx + 1, StringComparison.Ordinal);
                }
            }
            var minRemainingCost = new int[text.Length + 1]; // Wagner's 'f' or 'F'
            var chosenAbbr = new int[text.Length]; // -1 for "no abbreviation"
            minRemainingCost[text.Length] = 0;
            const int abbrRefCost = 2; // An abbreviation reference is 2 characters, always.
            for (int idx = text.Length - 1; idx >= 0; idx--)
            {
                int charCost = GetCharCostInZchars(text[idx]);
                minRemainingCost[idx] = minRemainingCost[idx + 1] + charCost;
                chosenAbbr[idx] = -1;
                var locs = abbrLocs[idx];
                if (locs != null)
                {
                    foreach (int abbrNo in locs)
                    {
                        int abbrLen = abbrevs[abbrNo].Text.Length;
                        int costWithPattern = abbrRefCost + minRemainingCost[idx + abbrLen];
                        if (costWithPattern < minRemainingCost[idx])
                        {
                            chosenAbbr[idx] = abbrNo;
                            minRemainingCost[idx] = costWithPattern;
                        }
                    }
                }
            }
            return chosenAbbr;
        }

        private int GetCharCostInZchars(char c)
        {
            if (c == ' ')
                return 1;

            if (c == '\n')
                return 2;

            if (!TryGetZscii(c, out var b))
                throw new InvalidOperationException($"No Unicode mapping exists for '{c}'");

            if (Array.IndexOf(charset[0], b) >= 0)
                return 1;

            if (Array.IndexOf(charset[1], b) >= 0 || Array.IndexOf(charset[2], b) >= 0)
                return 2;

            return 4;
        }

        public byte[] Encode(string str, int? size, StringEncoderMode mode, out int zchars)
        {
            var noAbbrevs = mode == StringEncoderMode.NoAbbreviations;

            if (!noAbbrevs)
                Frozen = true;

            var temp = new List<byte>();
            var choices = noAbbrevs || abbrevs.Count == 0 ? null : ChooseAbbreviations(str);

            for (int i = 0; i < str.Length;)
            {
                if (choices != null && choices[i] >= 0)
                {
                    var entry = abbrevs[choices[i]];
                    temp.Add((byte)(1 + entry.Number / 32));
                    temp.Add((byte)(entry.Number % 32));
                    i += entry.Text.Length;
                    continue;
                }

                char c = str[i++];
                if (c == ' ')
                {
                    temp.Add(0);
                }
                else if (c == '\n')
                {
                    temp.Add(5);
                    temp.Add(7);
                }
                else
                {
                    if (!TryGetZscii(c, out var b))
                        throw new InvalidOperationException($"No Unicode mapping exists for '{c}'");

                    int idx;
                    if ((idx = Array.IndexOf(charset[0], b)) >= 0)
                    {
                        temp.Add((byte)(idx + 6));
                    }
                    else if ((idx = Array.IndexOf(charset[1], b)) >= 0)
                    {
                        temp.Add(4);
                        temp.Add((byte)(idx + 6));
                    }
                    else if ((idx = Array.IndexOf(charset[2], b)) >= 0)
                    {
                        temp.Add(5);
                        temp.Add((byte)(idx + 8));
                    }
                    else
                    {
                        temp.Add(5);
                        temp.Add(6);
                        temp.Add((byte)((b >> 5) & 31));
                        temp.Add((byte)(b & 31));
                    }
                }
            }

            zchars = temp.Count;

            int resultSize;
            if (size == null)
            {
                if (temp.Count == 0)
                    temp.Add(5);

                while (temp.Count % 3 != 0)
                    temp.Add(5);

                resultSize = temp.Count * 2 / 3;
            }
            else
            {
                while (temp.Count < size)
                    temp.Add(5);

                resultSize = size.Value * 2 / 3;
            }

            var result = new byte[Math.Min(resultSize, temp.Count * 2 / 3)];

            for (int i = 0, t = 0; i < result.Length; )
            {
                // _aaaaabb bbbccccc
                byte a = temp[t++], b = temp[t++], c = temp[t++];
                result[i++] = (byte)(a << 2 | b >> 3);
                result[i++] = (byte)(b << 5 | c);
            }

            if (result.Length >= 2)
                result[^2] |= 0x80;
            return result;
        }

        /// <exception cref="InvalidOperationException">Too late to change charset.</exception>
        public void SetCharset(int charsetNum, IEnumerable<byte> characters)
        {
            if (Frozen)
                throw new InvalidOperationException("Too late to change charset");

            var cs = new List<byte>(26);

            foreach (var b in characters)
                cs.Add(b);

            while (cs.Count < 26)
                cs.Insert(0, (byte)' ');

            if (charsetNum == 2)
                cs.RemoveRange(0, 2);

            charset[charsetNum] = cs.ToArray();
        }

        public IReadOnlyDictionary<char, int> GetCharsetMap()
        {
            var result = new Dictionary<char, int>(charset[0].Length + charset[1].Length + charset[2].Length);

            for (int i = 2; i >= 0; i--)
                foreach (var c in charset[i])
                    result[(char)c] = i;

            return result;
        }

        public static bool IsPrintable(byte zscii, int zversion)
        {
            return zscii switch
            {
                // only printable in V6
                9 or 11 => zversion == 6,
                // technically unprintable, but in encoded strings we translate it to a printable newline
                10 => true,
                // printable in all versions
                0 or 13 or >= 32 and <= 126 or >= 155 and <= 251 => true,
                // unprintable
                _ => false,
            };
        }

        public void ResetUnicodeTable()
        {
            unicodeMap.Clear();
            foreach (var kvp in UnicodeTranslation.Table)
                unicodeMap[kvp.Key] = kvp.Value;

            usingCustomUnicodeTable = false;
        }

        public void StartCustomUnicodeTable()
        {
            unicodeMap.Clear();
            usingCustomUnicodeTable = true;
        }

        public void AddUnicodeMapping(char c, int index)
        {
            if (!usingCustomUnicodeTable)
                StartCustomUnicodeTable();

            unicodeMap[c] = (byte)(155 + index);
        }

        bool TryGetZscii(char c, out byte zscii)
        {
            if (unicodeMap.TryGetValue(c, out zscii))
                return true;

            if (usingCustomUnicodeTable && c > 0x7f)
            {
                zscii = 0;
                return false;
            }

            zscii = (byte)c;
            return true;
        }
    }
}
