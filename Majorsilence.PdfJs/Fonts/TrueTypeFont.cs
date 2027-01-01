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

using System.Buffers.Binary;
using System.Text;
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Fonts;

/// <summary>A TrueType or OpenType font.</summary>
internal sealed class TrueTypeFont : FontProgram
{
    private const int MaxCompositeDepth = 8;

    private readonly byte[] data;
    private readonly Dictionary<string, (int Offset, int Length)> tables = new();
    private readonly List<(int Platform, int Encoding, int Offset)> cmaps = [];
    private readonly Lazy<Dictionary<string, int>> names;
    private readonly Lazy<Dictionary<long, long>> glyphEnds;
    private readonly Lazy<Dictionary<int, int>> characters;
    private readonly bool longOffsets;
    private readonly int glyphCount, horizontalMetrics, unitsPerEm = 1000;

    public TrueTypeFont(byte[] source)
    {
        data = source;
        int start = data.AsSpan().StartsWith("ttcf"u8) ? (int)U32(12) : 0;
        int count = U16(start + 4);
        for (int i = 0; i < count; i++)
        {
            int record = start + 12 + i * 16;
            if (record + 16 > data.Length) break;
            long offset = U32(record + 8), length = U32(record + 12);
            if (offset >= data.Length) continue;
            tables[Encoding.Latin1.GetString(data, record, 4)] = ((int)offset, (int)Math.Min(length, data.Length - offset));
        }

        if (tables.TryGetValue("CFF ", out var cff)) Cff = new CffFont(data.AsSpan(cff.Offset, cff.Length).ToArray());
        if (tables.TryGetValue("head", out var head) && head.Length >= 54)
        {
            unitsPerEm = U16(head.Offset + 18) is > 0 and var units ? units : 1000;
            longOffsets = U16(head.Offset + 50) != 0;
        }

        if (Cff is null && !(tables.ContainsKey("glyf") && tables.ContainsKey("loca")))
            throw new PdfFormatException("TrueType font has no outlines");

        int fromLoca = tables.TryGetValue("loca", out var loca) ? loca.Length / (longOffsets ? 4 : 2) - 1 : 0;
        glyphCount = Cff?.GlyphCount ??
            (tables.TryGetValue("maxp", out var maxp) ? Math.Min(U16(maxp.Offset + 4), fromLoca) : fromLoca);
        if (tables.TryGetValue("hhea", out var hhea) && hhea.Length >= 36) horizontalMetrics = U16(hhea.Offset + 34);
        Matrix = Cff?.Matrix ?? [1.0 / unitsPerEm, 0, 0, 1.0 / unitsPerEm, 0, 0];
        glyphEnds = new Lazy<Dictionary<long, long>>(FindGlyphEnds);
        characters = new Lazy<Dictionary<int, int>>(ReadCharacters);
        names = new Lazy<Dictionary<string, int>>(ReadNames);

        if (tables.TryGetValue("cmap", out var cmap) && cmap.Length >= 4)
        {
            count = U16(cmap.Offset + 2);
            if (4 + count * 8 > cmap.Length) throw new PdfFormatException("TrueType font is damaged");
            for (int i = 0; i < count && cmap.Offset + 12 + i * 8 <= data.Length; i++)
            {
                int record = cmap.Offset + 4 + i * 8;
                long offset = cmap.Offset + U32(record + 4);
                if (offset + 6 < data.Length) cmaps.Add((U16(record), U16(record + 2), (int)offset));
            }
        }
    }

    /// <summary>The CFF outlines of an OpenType font, if it has them.</summary>
    public CffFont? Cff { get; }

    public override int GlyphCount => glyphCount;

    private int U16(int position) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position));
    private int S16(int position) => BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(position));
    private uint U32(int position) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));

    public override double? GetWidth(int glyph)
    {
        if (!tables.TryGetValue("hmtx", out var hmtx) || horizontalMetrics == 0 || glyph < 0) return null;
        int position = Math.Min(glyph, horizontalMetrics - 1) * 4;
        return position + 2 <= hmtx.Length ? U16(hmtx.Offset + position) * 1000.0 / unitsPerEm : null;
    }

    public override int FindGlyph(string name) =>
        names.Value.TryGetValue(name, out int glyph) ? glyph : Cff?.FindGlyph(name) ?? -1;

    private Dictionary<string, int> ReadNames()
    {
        var result = new Dictionary<string, int>();
        if (!tables.TryGetValue("post", out var post) || post.Length < 32) return result;
        var standard = FontData.MacGlyphOrder;
        uint version = U32(post.Offset);
        if (version == 0x00010000)
        {
            for (int i = 0; i < standard.Length; i++) result.TryAdd(standard[i], i);
        }
        else if (version == 0x00020000 && post.Length >= 34)
        {
            int end = post.Offset + post.Length, count = U16(post.Offset + 32), position = post.Offset + 34 + count * 2;
            var custom = new List<string>();
            while (position < end)
            {
                int length = data[position++];
                if (position + length > end) break;
                custom.Add(Encoding.Latin1.GetString(data, position, length));
                position += length;
            }

            for (int i = 0; i < count && post.Offset + 36 + i * 2 <= end; i++)
            {
                int index = U16(post.Offset + 34 + i * 2);
                if (index < standard.Length) result.TryAdd(standard[index], i);
                else if (index - standard.Length < custom.Count) result.TryAdd(custom[index - standard.Length], i);
            }
        }

        return result;
    }

    public bool HasCMap(int platform, int encoding) => cmaps.Exists(c => c.Platform == platform && c.Encoding == encoding);
    public bool HasAnyCMap => cmaps.Count > 0;

    /// <summary>Looks a code up in one of the font's character maps. Zero means it is missing.</summary>
    public int Lookup(int platform, int encoding, int code)
    {
        foreach (var map in cmaps)
            if (map.Platform == platform && map.Encoding == encoding) return Lookup(map.Offset, code);
        return 0;
    }

    public int LookupFirst(int code) => cmaps.Count > 0 ? Lookup(cmaps[0].Offset, code) : 0;

    /// <summary>Looks up a Unicode character.</summary>
    public int LookupUnicode(int code)
    {
        foreach (var map in cmaps)
        {
            if ((map.Platform == 3 && map.Encoding is 1 or 10) || map.Platform == 0)
                if (Lookup(map.Offset, code) is > 0 and var glyph) return glyph;
        }

        return 0;
    }

    /// <summary>Finds a character that a glyph is used for, or zero.</summary>
    public int FindCharacter(int glyph) => characters.Value.GetValueOrDefault(glyph);

    private Dictionary<int, int> ReadCharacters()
    {
        var result = new Dictionary<int, int>();
        for (int code = 0x20; code < 0x10000 && cmaps.Count > 0; code++)
            if (code is (< 0xd800 or >= 0xf900) && LookupUnicode(code) is > 0 and var glyph) result.TryAdd(glyph, code);
        return result;
    }

    private int Lookup(int offset, int code)
    {
        try
        {
            switch (U16(offset))
            {
                case 0:
                    return code is >= 0 and < 256 ? data[offset + 6 + code] : 0;
                case 4:
                    int segments = U16(offset + 6) / 2;
                    for (int i = 0; i < segments; i++)
                    {
                        int end = offset + 14 + i * 2;
                        if (code > U16(end)) continue;
                        int start = end + segments * 2 + 2, delta = start + segments * 2, range = delta + segments * 2;
                        if (code < U16(start)) return 0;
                        int rangeOffset = U16(range);
                        if (rangeOffset is 0 or 0xffff) return (code + U16(delta)) & 0xffff;
                        int glyph = U16(range + rangeOffset + (code - U16(start)) * 2);
                        return glyph == 0 ? 0 : (glyph + U16(delta)) & 0xffff;
                    }

                    return 0;
                case 6:
                    int index = code - U16(offset + 6);
                    return index >= 0 && index < U16(offset + 8) ? U16(offset + 10 + index * 2) : 0;
                case 12 or 13:
                    long groups = U32(offset + 12);
                    for (int i = 0, p = offset + 16; i < groups; i++, p += 12)
                    {
                        if (code > U32(p + 4)) continue;
                        if (code < U32(p)) return 0;
                        return (int)(U32(p + 8) + (U16(offset) == 12 ? code - U32(p) : 0));
                    }

                    return 0;
                default:
                    return 0;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            return 0;
        }
    }

    protected override GlyphPath ReadOutline(int glyph)
    {
        if (Cff is not null) return Cff.GetOutline(glyph);
        var path = new GlyphPath();
        ReadGlyph(path, glyph, 1, 0, 0, 1, 0, 0, 0);
        return path;
    }

    private long GetGlyphOffset(int glyph)
    {
        int loca = tables["loca"].Offset;
        return longOffsets ? U32(loca + glyph * 4) : U16(loca + glyph * 2) * 2L;
    }

    // In fonts where glyphs are out of order, one ends where the next one in the file starts.
    private Dictionary<long, long> FindGlyphEnds()
    {
        var starts = Enumerable.Range(0, glyphCount).Select(GetGlyphOffset).Append(tables["glyf"].Length).Distinct().Order().ToList();
        return starts.Zip(starts.Skip(1)).ToDictionary(p => p.First, p => p.Second);
    }

    private void ReadGlyph(GlyphPath path, int glyph, double a, double b, double c, double d, double e, double f, int depth)
    {
        if (glyph < 0 || glyph >= glyphCount || depth > MaxCompositeDepth) return;
        var glyf = tables["glyf"];
        long start = GetGlyphOffset(glyph), end = GetGlyphOffset(glyph + 1);
        if (end < start) end = glyphEnds.Value.GetValueOrDefault(start);
        if (end <= start || start + 10 > glyf.Length) return;

        int p = glyf.Offset + (int)start;
        int contours = S16(p);
        p += 10;
        if (contours < 0)
        {
            int flags;
            do
            {
                flags = U16(p);
                int part = U16(p + 2);
                p += 4;
                double dx = 0, dy = 0;
                if ((flags & 1) != 0)
                {
                    if ((flags & 2) != 0) (dx, dy) = (S16(p), S16(p + 2));
                    p += 4;
                }
                else
                {
                    if ((flags & 2) != 0) (dx, dy) = ((sbyte)data[p], (sbyte)data[p + 1]);
                    p += 2;
                }

                double xx = 1, xy = 0, yx = 0, yy = 1;
                if ((flags & 0x08) != 0)
                {
                    xx = yy = S16(p) / 16384.0;
                    p += 2;
                }
                else if ((flags & 0x40) != 0)
                {
                    (xx, yy) = (S16(p) / 16384.0, S16(p + 2) / 16384.0);
                    p += 4;
                }
                else if ((flags & 0x80) != 0)
                {
                    (xx, xy, yx, yy) = (S16(p) / 16384.0, S16(p + 2) / 16384.0, S16(p + 4) / 16384.0, S16(p + 6) / 16384.0);
                    p += 8;
                }

                ReadGlyph(path, part, a * xx + c * xy, b * xx + d * xy, a * yx + c * yy, b * yx + d * yy,
                    a * dx + c * dy + e, b * dx + d * dy + f, depth + 1);
            } while ((flags & 0x20) != 0);

            return;
        }

        if (contours == 0) return;
        var ends = new int[contours];
        for (int i = 0; i < contours; i++, p += 2) ends[i] = U16(p);
        p += 2 + U16(p); // Hinting instructions are not used.

        int count = ends[^1] + 1;
        var flagList = new byte[count];
        for (int i = 0; i < count;)
        {
            byte flag = data[p++];
            int repeat = (flag & 8) != 0 ? data[p++] + 1 : 1;
            while (repeat-- > 0 && i < count) flagList[i++] = flag;
        }

        var xs = ReadCoordinates(ref p, flagList, 0x02, 0x10);
        var ys = ReadCoordinates(ref p, flagList, 0x04, 0x20);
        var points = new (double X, double Y, bool On)[count];
        for (int i = 0; i < count; i++)
            points[i] = (a * xs[i] + c * ys[i] + e, b * xs[i] + d * ys[i] + f, (flagList[i] & 1) != 0);

        int first = 0;
        foreach (int last in ends)
        {
            if (last >= first) AddContour(path, points.AsSpan(first, last - first + 1));
            first = last + 1;
        }
    }

    private int[] ReadCoordinates(ref int p, byte[] flags, int isShort, int sameOrPositive)
    {
        var values = new int[flags.Length];
        int value = 0;
        for (int i = 0; i < flags.Length; i++)
        {
            bool same = (flags[i] & sameOrPositive) != 0;
            if ((flags[i] & isShort) != 0)
            {
                value += same ? data[p] : -data[p];
                p++;
            }
            else if (!same)
            {
                value += S16(p);
                p += 2;
            }

            values[i] = value;
        }

        return values;
    }

    private static void AddContour(GlyphPath path, ReadOnlySpan<(double X, double Y, bool On)> points)
    {
        static (double X, double Y, bool On) Middle((double X, double Y, bool On) p, (double X, double Y, bool On) q) =>
            ((p.X + q.X) / 2, (p.Y + q.Y) / 2, true);

        // Start on the curve. Between two points that are off it, there is an implied one in the middle.
        int count = points.Length, offset = 0;
        var start = points[0];
        if (start.On) offset = 1;
        else if (points[^1].On) (start, count) = (points[^1], count - 1);
        else start = Middle(points[0], points[^1]);

        path.MoveTo(start.X, start.Y);
        for (int i = offset; i < count; i++)
        {
            var point = points[i];
            if (point.On)
            {
                path.LineTo(point.X, point.Y);
                continue;
            }

            var next = i + 1 < count ? points[i + 1] : start;
            if (next.On) i++;
            else next = Middle(point, next);
            path.QuadTo(point.X, point.Y, next.X, next.Y);
        }

        path.Close();
    }
}
