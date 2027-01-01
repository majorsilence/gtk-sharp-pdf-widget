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
internal readonly record struct TextCharacter(string Text, SKPoint Start, SKPoint End, SKRect Bounds, float Size);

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

    // Codes that are UTF-16 themselves can hold half a character each, so only the whole text tells whether one is missing.
    private static string ReplaceUnpairedSurrogates(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\ud800', '\udfff')) return text;
        var valid = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) valid.Append(rune.ToString());
        return valid.ToString();
    }
}
