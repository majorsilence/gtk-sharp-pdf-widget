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

using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Fonts;

internal enum PathVerb : byte { Move, Line, Quad, Cubic, Close }

/// <summary>An outline made of lines and curves.</summary>
internal sealed class GlyphPath
{
    public List<PathVerb> Verbs { get; } = [];
    public List<float> Points { get; } = [];
    public bool IsEmpty => Verbs.Count == 0;

    private void Add(PathVerb verb, params ReadOnlySpan<double> values)
    {
        Verbs.Add(verb);
        foreach (double value in values) Points.Add((float)value);
    }

    public void MoveTo(double x, double y) => Add(PathVerb.Move, x, y);
    public void LineTo(double x, double y) => Add(PathVerb.Line, x, y);
    public void QuadTo(double x1, double y1, double x, double y) => Add(PathVerb.Quad, x1, y1, x, y);
    public void CubicTo(double x1, double y1, double x2, double y2, double x, double y) =>
        Add(PathVerb.Cubic, x1, y1, x2, y2, x, y);

    public void Close()
    {
        if (Verbs.Count > 0 && Verbs[^1] != PathVerb.Close) Verbs.Add(PathVerb.Close);
    }

    public void Append(GlyphPath other, double a, double b, double c, double d, double e, double f)
    {
        Verbs.AddRange(other.Verbs);
        for (int i = 0; i + 1 < other.Points.Count; i += 2)
        {
            double x = other.Points[i], y = other.Points[i + 1];
            Points.Add((float)(a * x + c * y + e));
            Points.Add((float)(b * x + d * y + f));
        }
    }
}

/// <summary>A font file that glyph outlines can be read from.</summary>
internal abstract class FontProgram
{
    protected static readonly double[] DefaultMatrix = [0.001, 0, 0, 0.001, 0, 0];

    private readonly Dictionary<int, GlyphPath> outlines = new();

    public abstract int GlyphCount { get; }

    /// <summary>Converts from the font's units to text space.</summary>
    public virtual double[] Matrix { get; protected set; } = DefaultMatrix;

    protected abstract GlyphPath ReadOutline(int glyph);

    /// <summary>Gets an outline. Damaged glyphs are empty.</summary>
    public GlyphPath GetOutline(int glyph)
    {
        if (outlines.TryGetValue(glyph, out var path)) return path;
        path = new GlyphPath();
        if (glyph >= 0 && glyph < GlyphCount)
        {
            try
            {
                path = ReadOutline(glyph);
            }
            catch (Exception ex) when (ex is PdfFormatException or IndexOutOfRangeException or ArgumentOutOfRangeException
                                           or InvalidOperationException)
            {
                // Leave it empty.
            }
        }

        return outlines[glyph] = path;
    }

    /// <summary>Finds a glyph by its PostScript name, or -1.</summary>
    public abstract int FindGlyph(string name);

    /// <summary>The glyph's width in thousandths of text space, when the font file has one.</summary>
    public virtual double? GetWidth(int glyph) => null;

    /// <summary>Reads whichever kind of font file this is, or returns null if it cannot be read.</summary>
    public static FontProgram? Load(byte[] data)
    {
        try
        {
            if (data.Length < 4) return null;
            var start = data.AsSpan();
            if (start.StartsWith("OTTO"u8) || start.StartsWith("true"u8) || start.StartsWith("ttcf"u8) ||
                start.StartsWith(new byte[] { 0, 1, 0, 0 }))
            {
                return new TrueTypeFont(data);
            }

            if (start.StartsWith("%!"u8) || (data[0] == 0x80 && data[1] == 1)) return new Type1Font(data);
            if (data[0] == 1 && data[3] is >= 1 and <= 4) return new CffFont(data);
            return data.AsSpan().IndexOf("eexec"u8) >= 0 ? new Type1Font(data) : null;
        }
        catch (Exception ex) when (ex is PdfFormatException or IndexOutOfRangeException or ArgumentException
                                       or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }
}
