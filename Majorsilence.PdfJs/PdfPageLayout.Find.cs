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
using System.Text;
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs;

/// <summary>How to look for text.</summary>
[Flags]
public enum PdfFindOptions
{
    /// <summary>Small and capital letters are the same, and so are letters with and without accents.</summary>
    None = 0,
    /// <summary>Tell small letters from capital ones.</summary>
    MatchCase = 1,
    /// <summary>Tell letters with accents from ones without.</summary>
    MatchDiacritics = 2,
    /// <summary>Leave out what is only part of a word.</summary>
    WholeWords = 4
}

public sealed partial class PdfPageLayout
{
    private readonly Dictionary<PdfFindOptions, (string Text, List<int> Places)> searchable = new();

    /// <summary>Finds text on the page. It may continue on the next line, and words that are divided there are found as well.</summary>
    /// <param name="text">What to look for.</param>
    /// <param name="options">How to look for it.</param>
    /// <returns>The positions of each place in the text, to use with <see cref="GetRectangles"/>.</returns>
    public IReadOnlyList<(int Start, int End)> Find(string text, PdfFindOptions options = PdfFindOptions.None)
    {
        ArgumentNullException.ThrowIfNull(text);
        var look = options & ~PdfFindOptions.WholeWords;
        string wanted = Normalize(text, look).Trim();
        var result = new List<(int, int)>();
        if (wanted.Length == 0) return result;

        string all;
        List<int> places;
        lock (searchable)
        {
            if (!searchable.TryGetValue(look, out var found)) searchable[look] = found = CreateSearchable(look);
            (all, places) = found;
        }

        for (int at = 0; (at = all.IndexOf(wanted, at, StringComparison.Ordinal)) >= 0;)
        {
            int end = at + wanted.Length;
            if ((options & PdfFindOptions.WholeWords) != 0 && ((at > 0 && IsWordPart(all[at - 1]) && IsWordPart(all[at])) || (end < all.Length && IsWordPart(all[end]) && IsWordPart(all[end - 1]))))
            {
                at++;
                continue;
            }

            // The letter goes on with an accent, which makes it another one.
            if (end < all.Length && char.GetUnicodeCategory(all[end]) == UnicodeCategory.NonSpacingMark)
            {
                at++;
                continue;
            }

            result.Add((places[at], places[end - 1] + 1));
            at = end;
        }

        return result;
    }

    private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    // Ideographs and the like, which have no spaces between words.
    private static bool IsUnspaced(char c) => c is >= '\u2e80' and <= '\ua4cf' or >= '\uf900' and <= '\ufaff' or >= '\uff00' and <= '\uffef';

    private static string Normalize(string text, PdfFindOptions options)
    {
        text = Decomposition.Apply(text);
        var result = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\u00ad' || ((options & PdfFindOptions.MatchDiacritics) == 0 && char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)) continue;
            char plain = c switch
            {
                '\u2018' or '\u2019' or '\u201a' or '\u201b' => '\'', '\u201c' or '\u201d' or '\u201e' or '\u201f' => '"',
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' => '-', _ => c
            };
            if (char.IsWhiteSpace(plain))
            {
                if (result.Length == 0 || result[^1] != ' ') result.Append(' ');
            }
            else
            {
                result.Append((options & PdfFindOptions.MatchCase) != 0 ? plain : char.ToLowerInvariant(plain));
            }
        }

        return result.ToString();
    }

    // The text to look in, and the character that each part of it comes from.
    private (string, List<int>) CreateSearchable(PdfFindOptions options)
    {
        var text = new StringBuilder();
        var places = new List<int>();
        void Add(string part, int place)
        {
            foreach (char c in part)
            {
                if (c == ' ' && (text.Length == 0 || text[^1] == ' ')) continue;
                text.Append(c);
                places.Add(place);
            }
        }

        for (int i = 0; i < characters.Count; i++)
        {
            string own = Normalize(characters[i].Text, options);
            if (separators[i] == '\n' && text.Length > 0)
            {
                // A word that was divided at the end of the line.
                if (text.Length > 1 && text[^1] == '-' && char.IsLetter(text[^2]) && characters[i].Text is [var next, ..] && char.IsLower(next))
                {
                    text.Length--;
                    places.RemoveAt(places.Count - 1);
                }
                else if (!(IsUnspaced(text[^1]) && own.Length > 0 && IsUnspaced(own[0])))
                {
                    Add(" ", i - 1);
                }
            }
            else if (separators[i] == ' ')
            {
                Add(" ", i - 1);
            }

            Add(own, i);
        }

        return (text.ToString(), places);
    }
}
