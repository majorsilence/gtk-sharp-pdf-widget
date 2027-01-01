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
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>A character where it was shown, in the coordinates of the page.</summary>
internal readonly record struct TextCharacter(string Text, SKPoint Start, SKPoint End, SKRect Bounds, float Size);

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
            if (previous is { } last && text.Length > 0)
            {
                // Measure along and across the direction that the last character was written in.
                var direction = last.End - last.Start;
                float length = direction.Length;
                var gap = c.Start - last.End;
                float along = gap.X, across = gap.Y;
                if (length > 0)
                {
                    direction = new SKPoint(direction.X / length, direction.Y / length);
                    along = gap.X * direction.X + gap.Y * direction.Y;
                    across = gap.Y * direction.X - gap.X * direction.Y;
                }

                float size = Math.Max(last.Size, c.Size);
                if (Math.Abs(across) > size * LineTolerance || along < -size * 2) text.Append('\n');
                else if (along > size * SpaceWidth && !char.IsWhiteSpace(text[^1]) && !string.IsNullOrWhiteSpace(c.Text)) text.Append(' ');
            }

            text.Append(c.Text);
            previous = c;
        }

        return ReplaceUnpairedSurrogates(text.ToString());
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
