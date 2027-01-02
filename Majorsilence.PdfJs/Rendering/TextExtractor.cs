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

using System.Text;
using Majorsilence.PdfJs.Core;
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>A character where it was shown, in points from the top left of the page.</summary>
internal readonly record struct TextCharacter(string Text, SKPoint Start, SKPoint End, SKRect Bounds, float Size)
{
    /// <summary>What goes before it, if that does not follow from the places.</summary>
    public char? Separator { get; init; }

    /// <summary>The form that it is in, and the number that the structure tree knows it by.</summary>
    public (string? Stream, int Id)? Content { get; init; }

    /// <summary>For letters that are read from right to left.</summary>
    public TextCharacter Turn() => this with { Start = End, End = Start };
}

/// <summary>An image where it was shown. The matrix takes a unit square to the page, and the bounds are what is left after clipping.</summary>
internal sealed record PlacedImage(BaseStream Stream, Dict Resources, SKMatrix Matrix, SKRect Bounds, bool IsStencil, SKColor Color);

/// <summary>Puts characters together into lines of text.</summary>
internal static class TextExtractor
{
    private const float SpaceWidth = 0.17f;
    private const float LineTolerance = 0.5f;

    public static string Join(IEnumerable<TextCharacter> characters)
    {
        var text = new StringBuilder();
        TextCharacter? previous = null;
        foreach (var c in characters)
        {
            if (c.Text.Length == 0) continue;
            if (previous is { } last && GetSeparator(last, c) is not '\0' and var separator) text.Append(separator);
            text.Append(c.Text);
            previous = c;
        }

        return ReplaceUnpairedSurrogates(text.ToString());
    }

    /// <summary>Finds what belongs between two characters: a line break, a space, or nothing, which is zero.</summary>
    public static char GetSeparator(TextCharacter last, TextCharacter next)
    {
        if (next.Separator is { } known) return known;
        // Measure along and across the direction that the last character was written in.
        var direction = last.End - last.Start;
        float length = direction.Length;
        var gap = next.Start - last.End;
        float along = gap.X, across = gap.Y;
        if (length > 0)
        {
            direction = new SKPoint(direction.X / length, direction.Y / length);
            along = gap.X * direction.X + gap.Y * direction.Y;
            across = gap.Y * direction.X - gap.X * direction.Y;
        }

        float size = Math.Max(last.Size, next.Size);
        if (Math.Abs(across) > size * LineTolerance || along < -size * 2) return '\n';
        return along > size * SpaceWidth && !char.IsWhiteSpace(last.Text[^1]) && !string.IsNullOrWhiteSpace(next.Text) ? ' ' : '\0';
    }

    /// <summary>Removes characters that were drawn again in almost the same place, which is how some programs make text bold.</summary>
    public static void RemoveRepeats(List<TextCharacter> characters)
    {
        const float Shift = 0.12f;
        var seen = new Dictionary<(string, int, int), SKPoint>();
        characters.RemoveAll(c =>
        {
            float limit = Math.Min(c.Size * Shift, c.Bounds.Width / 2);
            if (string.IsNullOrWhiteSpace(c.Text) || !(limit > 0)) return false;
            // Whatever is near enough is in this cell or one beside it.
            int x = (int)Math.Floor(c.Start.X / limit), y = (int)Math.Floor(c.Start.Y / limit);
            for (int i = -1; i <= 1; i++)
                for (int j = -1; j <= 1; j++)
                    if (seen.TryGetValue((c.Text, x + i, y + j), out var other) && SKPoint.Distance(other, c.Start) <= limit) return true;
            seen[(c.Text, x, y)] = c.Start;
            return false;
        });
    }

    /// <summary>Puts lines with letters that go from right to left into the order they are read in, if they were drawn from left to right.</summary>
    public static void PutInReadingOrder(List<TextCharacter> characters)
    {
        if (!characters.Exists(c => Bidi.IsRightToLeft(c.Text))) return;
        for (int start = 0; start < characters.Count;)
        {
            int end = start + 1;
            while (end < characters.Count && (characters[end].Text.Length == 0 || characters[end - 1].Text.Length == 0 ||
                       GetSeparator(characters[end - 1], characters[end]) != '\n')) end++;
            ReorderLine(characters, start, end);
            start = end;
        }
    }

    private static void ReorderLine(List<TextCharacter> characters, int start, int end)
    {
        // Count which way each letter is from the one before it.
        int balance = 0;
        TextCharacter? previous = null;
        for (int i = start; i < end; i++)
        {
            var next = characters[i];
            if (next.Text.Length == 0) continue;
            if (!Bidi.IsRightToLeft(next.Text))
            {
                // Accents, spaces and punctuation in between do not matter.
                if (char.IsLetterOrDigit(next.Text, 0)) previous = null;
                continue;
            }

            if (previous is { } last)
            {
                var direction = last.End - last.Start;
                var step = next.Start - last.Start;
                balance += Math.Sign(step.X * direction.X + step.Y * direction.Y);
            }

            previous = next;
        }

        if (balance <= 0)
        {
            for (int i = start; i < end; i++)
                if (Bidi.IsRightToLeft(characters[i].Text)) characters[i] = characters[i].Turn();
            return;
        }

        var line = characters.GetRange(start, end - start);
        // The space between words is not always a character.
        var texts = new List<string>();
        var places = new List<int>();
        for (int i = 0; i < line.Count; i++)
        {
            if (i > 0 && line[i - 1].Text.Length > 0 && line[i].Text.Length > 0 && GetSeparator(line[i - 1], line[i]) == ' ')
            {
                texts.Add(" ");
                places.Add(-1);
            }

            texts.Add(line[i].Text);
            places.Add(i);
        }

        int at = start;
        bool isSpaced = false;
        foreach (var (index, text, isTurned) in Bidi.Reorder(texts))
        {
            if (places[index] < 0)
            {
                isSpaced = true;
                continue;
            }

            var character = isTurned ? line[places[index]].Turn() : line[places[index]];
            characters[at] = character with { Text = text, Separator = at == start ? null : isSpaced ? ' ' : '\0' };
            at++;
            isSpaced = false;
        }
    }

    // Codes that are UTF-16 themselves can hold half a character each, so only the whole text tells whether one is missing.
    private static string ReplaceUnpairedSurrogates(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\ud800', '\udfff')) return text;
        var valid = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) valid.Append(rune.ToString());
        return valid.ToString();
    }
}
