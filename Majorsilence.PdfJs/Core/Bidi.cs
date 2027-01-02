/* Copyright 2012 Mozilla Foundation
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 *
 * Ported from JavaScript to C# and modified; see NOTICE.md.
 */
using System.Globalization;
using Majorsilence.PdfJs.Fonts;

namespace Majorsilence.PdfJs.Core;

/// <summary>
/// Puts text that was written in the order it is seen into the order it is read, for lines with Hebrew, Arabic and the like.
/// This is the part of the Unicode Bidirectional Algorithm that works without embedding characters.
/// </summary>
internal static class Bidi
{
    private enum Class : byte { L, R, AL, AN, EN, ES, ET, CS, NSM, WS, ON }

    private static readonly Lazy<(Class[] Basic, List<(int Start, int End, Class Class)> Others, Dictionary<string, string> Mirrored)> Tables = new(() =>
    {
        var basic = new Class[0x10000];
        var others = new List<(int, int, Class)>();
        var mirrored = new Dictionary<string, string>();
        foreach (string line in FontData.ReadLines("bidi.txt"))
        {
            var parts = line.Split(' ');
            var numbers = parts.Skip(1).Select(n => int.Parse(n, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
            for (int i = 0; i + 1 < numbers.Length; i += 2)
            {
                var (start, end) = (numbers[i], numbers[i + 1]);
                if (parts[0] == "mirror")
                {
                    mirrored[char.ConvertFromUtf32(start)] = char.ConvertFromUtf32(end);
                    mirrored[char.ConvertFromUtf32(end)] = char.ConvertFromUtf32(start);
                    continue;
                }

                // Nothing here tells apart the classes that are not letters, numbers or what goes with them.
                var type = Enum.TryParse<Class>(parts[0], out var known) ? known : Class.ON;
                if (start < 0x10000) basic.AsSpan(start, Math.Min(end, 0xffff) - start + 1).Fill(type);
                if (end >= 0x10000) others.Add((Math.Max(start, 0x10000), end, type));
            }
        }

        return (basic, others, mirrored);
    });

    private static Class GetClass(int character)
    {
        var (basic, others, _) = Tables.Value;
        return character < 0x10000 ? basic[character] : others.Find(r => character >= r.Start && character <= r.End).Class;
    }

    private static Class GetClass(string text) =>
        text.Length == 0 ? Class.ON : GetClass(char.IsSurrogatePair(text, 0) ? char.ConvertToUtf32(text, 0) : text[0]);

    /// <summary>Whether a text starts with a letter that is written from right to left.</summary>
    public static bool IsRightToLeft(string text) => text.Length > 0 && text[0] >= '\u0590' && GetClass(text) is Class.R or Class.AL;

    /// <summary>Finds the reading order of a line, or the other way around, how to write a line.</summary>
    /// <param name="line">The characters as they are seen from left to right, or as they are read.</param>
    /// <param name="isVisual">Whether the characters are as they are seen.</param>
    /// <returns>For each character in reading order, its place in the line, its text, with brackets turned around where needed, and whether it is read from right to left.</returns>
    public static List<(int Index, string Text, bool IsTurned)> Reorder(IReadOnlyList<string> line, bool isVisual = true)
    {
        var types = line.Select(GetClass).ToArray();
        int count = types.Length;
        // The letters at both ends tell which direction the line as a whole has.
        var strong = types.Where(t => t is Class.L or Class.R or Class.AL).ToList();
        int level = strong.Count > 0 && strong[0] != Class.L && (!isVisual || strong[^1] != Class.L) ? 1 : 0;
        var levels = Resolve(types, level);

        var order = Enumerable.Range(0, count).ToArray();
        int highest = levels.DefaultIfEmpty(0).Max();
        for (int current = highest; current >= 1; current--)
        {
            for (int i = 0; i < count; i++)
            {
                if (levels[i] < current) continue;
                int end = i;
                while (end < count && levels[end] >= current) end++;
                Array.Reverse(order, i, end - i);
                i = end;
            }
        }

        var mirrored = Tables.Value.Mirrored;
        return order.Select(i => (i, levels[i] % 2 == 1 ? mirrored.GetValueOrDefault(line[i], line[i]) : line[i], levels[i] % 2 == 1)).ToList();
    }

    // The names of the steps are those of the algorithm.
    private static int[] Resolve(Class[] types, int level)
    {
        int count = types.Length;
        var outer = level == 1 ? Class.R : Class.L;

        // W1
        var last = outer;
        for (int i = 0; i < count; i++)
        {
            if (types[i] == Class.NSM) types[i] = last;
            else last = types[i];
        }

        // W3. W2 is left out, as numbers in visual order say nothing about the letters before them.
        for (int i = 0; i < count; i++)
            if (types[i] == Class.AL) types[i] = Class.R;

        // W4
        for (int i = 1; i < count - 1; i++)
        {
            if (types[i] == Class.ES && types[i - 1] == Class.EN && types[i + 1] == Class.EN) types[i] = Class.EN;
            if (types[i] == Class.CS && types[i - 1] is Class.EN or Class.AN && types[i + 1] == types[i - 1]) types[i] = types[i - 1];
        }

        // W5
        for (int i = 0; i < count; i++)
        {
            if (types[i] != Class.EN) continue;
            for (int j = i - 1; j >= 0 && types[j] == Class.ET; j--) types[j] = Class.EN;
            for (int j = i + 1; j < count && types[j] == Class.ET; j++) types[j] = Class.EN;
        }

        // W6
        for (int i = 0; i < count; i++)
            if (types[i] is Class.WS or Class.ES or Class.ET or Class.CS) types[i] = Class.ON;

        // W7
        last = outer;
        for (int i = 0; i < count; i++)
        {
            if (types[i] == Class.EN && last == Class.L) types[i] = Class.L;
            else if (types[i] is Class.L or Class.R) last = types[i];
        }

        // N1 and N2
        static Class Side(Class type) => type == Class.L ? Class.L : Class.R;
        for (int i = 0; i < count; i++)
        {
            if (types[i] != Class.ON) continue;
            int end = i;
            while (end < count && types[end] == Class.ON) end++;
            var before = i > 0 ? Side(types[i - 1]) : outer;
            var after = end < count ? Side(types[end]) : outer;
            types.AsSpan(i, end - i).Fill(before == after ? before : outer);
            i = end - 1;
        }

        // I1 and I2
        return Array.ConvertAll(types, type => level == 0
            ? type switch { Class.R => 1, Class.AN or Class.EN => 2, _ => 0 }
            : type is Class.R ? 1 : 2);
    }
}
