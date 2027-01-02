/* This file is part of Majorsilence.PdfJs, which is licensed under the Apache License, Version 2.0. */
using System.Globalization;
using System.Text;

namespace Majorsilence.PdfJs.Core;

/// <summary>Chooses the shape of each Arabic letter by the letters next to it.</summary>
internal static class ArabicForms
{
    // Isolated, final, initial and medial. Letters that do not join to the next one only have the first two.
    private static readonly Lazy<Dictionary<string, char[]>> Forms = new(() =>
    {
        // Unicode has the shapes of each letter next to each other and in this order.
        var forms = new Dictionary<string, List<char>>();
        // Letters with a hamza or the like are one character in text.
        var composed = Enumerable.Range(0x0622, 0x06d3 - 0x0622 + 1).Select(c => (char)c).Where(c => Decomposition.Get(c) is { Length: 2 } parts && char.GetUnicodeCategory(parts[1]) == UnicodeCategory.NonSpacingMark)
            .ToDictionary(c => Decomposition.Get(c)!, c => c.ToString());
        foreach (var (start, end) in new[] { ('\ufe80', '\ufefc'), ('\ufb50', '\ufbb1'), ('\ufbd3', '\ufbe9'), ('\ufbfc', '\ufbff') })
        {
            for (char c = start; c <= end; c++)
            {
                if (Decomposition.Get(c) is not { } letter) continue;
                foreach (var (letters, whole) in composed) letter = letter.Replace(letters, whole);
                if (!forms.TryGetValue(letter, out var known)) forms[letter] = known = [];
                known.Add(c);
            }
        }

        // The forms of this one are in two places, with only the ones that Uighur needs in the second.
        forms["\u0649"] = ['\ufeef', '\ufef0', '\ufbe8', '\ufbe9'];
        return forms.Where(f => f.Value.Count is 1 or 2 or 4).ToDictionary(f => f.Key, f => f.Value.ToArray());
    });

    private static bool IsMark(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark;

    /// <summary>Replaces letters, in the order they are read, by their shapes.</summary>
    public static string Shape(string text)
    {
        if (!text.Any(c => c is >= '\u0621' and <= '\u06d3')) return text;
        var forms = Forms.Value;
        // Some pairs of letters are always written as one.
        foreach (var (pair, shapes) in forms.Where(f => f.Key is ['\u0644', _])) text = text.Replace(pair, shapes[0].ToString());
        var letters = forms.Values.Where(f => f.Length == 2).ToDictionary(f => f[0]);

        char[]? Get(int i) => forms.GetValueOrDefault(text[i].ToString()) ?? letters.GetValueOrDefault(text[i]);
        int Find(int i, int step)
        {
            do i += step;
            while (i >= 0 && i < text.Length && IsMark(text[i]));
            return i >= 0 && i < text.Length ? i : -1;
        }

        const char Lengthener = '\u0640';
        bool JoinsNext(int i) => i >= 0 && (text[i] == Lengthener || Get(i) is { Length: 4 });
        bool JoinsLast(int i) => i >= 0 && (text[i] == Lengthener || Get(i) is { Length: >= 2 });

        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (Get(i) is not { } shapes)
            {
                result.Append(text[i]);
                continue;
            }

            bool last = shapes.Length >= 2 && JoinsNext(Find(i, -1)), next = shapes.Length == 4 && JoinsLast(Find(i, 1));
            result.Append(shapes[(last ? 1 : 0) + (next ? 2 : 0)]);
        }

        return result.ToString();
    }
}
