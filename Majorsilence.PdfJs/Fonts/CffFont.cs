/* Copyright 2012, 2016 Mozilla Foundation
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

namespace Majorsilence.PdfJs.Fonts;

/// <summary>A Compact Font Format font, as used by Type 1C, CIDFontType0C and OpenType.</summary>
internal sealed class CffFont : FontProgram
{
    private const int MaxSubroutineDepth = 10;

    private sealed class FontDict
    {
        public ReadOnlyMemory<byte>[] Subrs = [];
        public double DefaultWidth, NominalWidth;
        public double[]? Matrix;
    }

    private readonly byte[] data;
    private readonly ReadOnlyMemory<byte>[] charStrings, globalSubrs, strings;
    private readonly FontDict[] fontDicts;
    private readonly byte[]? fdSelect;
    private readonly string[] glyphNames = [];
    private readonly Dictionary<string, int> glyphsByName = new();
    private readonly Dictionary<int, int> glyphsByCid = new();
    private readonly Dictionary<int, double> widths = new();

    public CffFont(byte[] source)
    {
        data = source;
        int position = data[2];
        ReadIndex(ref position); // Names
        var topDicts = ReadIndex(ref position);
        strings = ReadIndex(ref position);
        globalSubrs = ReadIndex(ref position);
        if (topDicts.Length == 0) throw new PdfFormatException("CFF font has no top dictionary");

        var top = ReadDict(topDicts[0].Span);
        int offset = Offset(top, 17);
        if (offset <= 0) throw new PdfFormatException("CFF font has no CharStrings");
        charStrings = ReadIndex(ref offset);
        IsCid = top.ContainsKey(Escape(30));
        var matrix = top.TryGetValue(Escape(7), out var m) && IsUsable(m) ? m : null;

        if (IsCid)
        {
            offset = Offset(top, Escape(36));
            fontDicts = offset > 0 ? Array.ConvertAll(ReadIndex(ref offset), d => ReadFontDict(ReadDict(d.Span))) : [];
            if (fontDicts.Length == 0) fontDicts = [new FontDict()];
            offset = Offset(top, Escape(37));
            fdSelect = offset > 0 ? ReadFdSelect(offset) : null;
            foreach (var fd in fontDicts)
            {
                // Both may have a matrix, in which case they are combined.
                if (matrix is not null && fd.Matrix is not null) fd.Matrix = Multiply(fd.Matrix, matrix);
                else fd.Matrix ??= matrix ?? DefaultMatrix;
            }

            Matrix = fontDicts[0].Matrix!;
        }
        else
        {
            fontDicts = [ReadFontDict(top)];
            Matrix = matrix ?? DefaultMatrix;
        }

        int charset = Offset(top, 15);
        var ids = charset > 2 ? ReadCharset(charset) : null;
        if (IsCid)
        {
            for (int glyph = charStrings.Length - 1; glyph >= 0; glyph--)
                glyphsByCid[ids is null ? glyph : ids[glyph]] = glyph;
            Encoding = [];
            return;
        }

        var predefined = ids is null ? FontData.GetCffCharset(charset) : [];
        glyphNames = new string[charStrings.Length];
        for (int glyph = charStrings.Length - 1; glyph >= 0; glyph--)
        {
            glyphNames[glyph] = ids is not null ? GetString(ids[glyph]) : glyph < predefined.Length ? predefined[glyph] : "";
            glyphsByName[glyphNames[glyph]] = glyph;
        }

        Encoding = ReadEncoding(Offset(top, 16));
    }

    public bool IsCid { get; }

    /// <summary>The glyph for each character code. Empty for CID fonts.</summary>
    public Dictionary<int, int> Encoding { get; }

    public override int GlyphCount => charStrings.Length;

    public override int FindGlyph(string name) => glyphsByName.GetValueOrDefault(name, -1);
    public int FindCid(int cid) => IsCid ? glyphsByCid.GetValueOrDefault(cid, -1) : cid < GlyphCount ? cid : -1;
    public string GetGlyphName(int glyph) => glyph >= 0 && glyph < glyphNames.Length ? glyphNames[glyph] : "";

    public override double? GetWidth(int glyph)
    {
        GetOutline(glyph);
        return widths.TryGetValue(glyph, out double width) ? width * Matrix[0] * 1000 : null;
    }

    private static int Escape(int op) => (12 << 8) | op;
    private static bool IsUsable(double[] m) => m.Length == 6 && m[0] * m[3] - m[1] * m[2] != 0;
    private static int Offset(Dictionary<int, double[]> dict, int key) =>
        dict.TryGetValue(key, out var value) && value.Length > 0 ? (int)value[0] : 0;

    private static double[] Multiply(double[] a, double[] b) =>
    [
        a[0] * b[0] + a[1] * b[2], a[0] * b[1] + a[1] * b[3], a[2] * b[0] + a[3] * b[2], a[2] * b[1] + a[3] * b[3],
        a[4] * b[0] + a[5] * b[2] + b[4], a[4] * b[1] + a[5] * b[3] + b[5]
    ];

    private int U16(int position) => (data[position] << 8) | data[position + 1];

    private ReadOnlyMemory<byte>[] ReadIndex(ref int position)
    {
        int count = U16(position);
        position += 2;
        if (count == 0) return [];
        int size = data[position++];
        if (size is < 1 or > 4) throw new PdfFormatException("Invalid CFF index");

        // Offsets count from the byte before the data. They are limited so that entries cannot overlap.
        int start = position + (count + 1) * size - 1, previous = start;
        var items = new ReadOnlyMemory<byte>[count];
        for (int i = 0; i <= count; i++)
        {
            long value = 0;
            for (int j = 0; j < size; j++) value = (value << 8) | data[position++];
            int offset = (int)Math.Clamp(start + value, Math.Min(previous, data.Length), data.Length);
            if (i > 0) items[i - 1] = data.AsMemory(previous, offset - previous);
            previous = offset;
        }

        position = previous;
        return items;
    }

    private static Dictionary<int, double[]> ReadDict(ReadOnlySpan<byte> bytes)
    {
        var dict = new Dictionary<int, double[]>();
        var operands = new List<double>();
        for (int i = 0; i < bytes.Length;)
        {
            int b = bytes[i++];
            switch (b)
            {
                case <= 21:
                    if (b == 12 && i < bytes.Length) b = Escape(bytes[i++]);
                    dict[b] = operands.ToArray();
                    operands.Clear();
                    break;
                case 28 when i + 1 < bytes.Length:
                    operands.Add((short)((bytes[i] << 8) | bytes[i + 1]));
                    i += 2;
                    break;
                case 29 when i + 3 < bytes.Length:
                    operands.Add((bytes[i] << 24) | (bytes[i + 1] << 16) | (bytes[i + 2] << 8) | bytes[i + 3]);
                    i += 4;
                    break;
                case 30:
                    var text = new StringBuilder();
                    for (bool done = false; !done && i < bytes.Length; i++)
                    {
                        foreach (int nibble in (ReadOnlySpan<int>)[bytes[i] >> 4, bytes[i] & 15])
                        {
                            if (nibble == 15)
                            {
                                done = true;
                                break;
                            }

                            text.Append(nibble switch { < 10 => (char)('0' + nibble), 10 => '.', 11 => 'E', 12 => "E-", 14 => '-', _ => "" });
                        }
                    }

                    operands.Add(double.TryParse(text.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double real) ? real : 0);
                    break;
                case >= 32 and <= 246:
                    operands.Add(b - 139);
                    break;
                case >= 247 and <= 250 when i < bytes.Length:
                    operands.Add((b - 247) * 256 + bytes[i++] + 108);
                    break;
                case >= 251 and <= 254 when i < bytes.Length:
                    operands.Add(-(b - 251) * 256 - bytes[i++] - 108);
                    break;
            }
        }

        return dict;
    }

    private FontDict ReadFontDict(Dictionary<int, double[]> dict)
    {
        var result = new FontDict();
        if (dict.TryGetValue(Escape(7), out var matrix) && IsUsable(matrix)) result.Matrix = matrix;
        if (!dict.TryGetValue(18, out var location) || location.Length < 2) return result;

        int size = (int)location[0], offset = (int)location[1];
        if (size <= 0 || offset <= 0 || offset >= data.Length) return result;
        var priv = ReadDict(data.AsSpan(offset, Math.Min(size, data.Length - offset)));
        result.DefaultWidth = priv.TryGetValue(20, out var w) && w.Length > 0 ? w[0] : 0;
        result.NominalWidth = priv.TryGetValue(21, out w) && w.Length > 0 ? w[0] : 0;
        int subrs = Offset(priv, 19);
        if (subrs > 0 && offset + subrs < data.Length - 2)
        {
            subrs += offset;
            result.Subrs = ReadIndex(ref subrs);
        }

        return result;
    }

    private string GetString(int id)
    {
        var standard = FontData.CffStrings;
        if (id < standard.Length) return standard[id];
        id -= standard.Length;
        return id < strings.Length ? System.Text.Encoding.Latin1.GetString(strings[id].Span) : "";
    }

    private int[] ReadCharset(int position)
    {
        var ids = new int[charStrings.Length];
        int format = data[position++];
        for (int glyph = 1; glyph < ids.Length && position + 1 < data.Length;)
        {
            int id = U16(position);
            position += 2;
            int extra = 0;
            if (format == 1)
            {
                extra = data[position++];
            }
            else if (format == 2)
            {
                extra = U16(position);
                position += 2;
            }

            for (int i = 0; i <= extra && glyph < ids.Length; i++) ids[glyph++] = id++;
        }

        return ids;
    }

    private Dictionary<int, int> ReadEncoding(int position)
    {
        var encoding = new Dictionary<int, int>();
        if (position is 0 or 1)
        {
            var names = position == 0 ? FontData.StandardEncoding : FontData.ExpertEncoding;
            for (int code = 0; code < names.Length; code++)
                if (names[code].Length > 0 && FindGlyph(names[code]) is > 0 and var glyph) encoding[code] = glyph;
            return encoding;
        }

        int format = data[position++], count = data[position++];
        int next = 1;
        for (int i = 0; i < count; i++)
        {
            int first = data[position++];
            int left = (format & 0x7f) == 1 ? data[position++] : 0;
            for (int code = first; code <= first + left; code++) encoding[code] = next++;
        }

        if ((format & 0x80) != 0)
        {
            count = data[position++];
            for (int i = 0; i < count; i++, position += 3)
                if (FindGlyph(GetString(U16(position + 1))) is >= 0 and var glyph) encoding[data[position]] = glyph;
        }

        return encoding;
    }

    private byte[] ReadFdSelect(int position)
    {
        var select = new byte[charStrings.Length];
        int format = data[position++];
        if (format == 0)
        {
            data.AsSpan(position, select.Length).CopyTo(select);
        }
        else if (format == 3)
        {
            int ranges = U16(position);
            position += 2;
            for (int i = 0; i < ranges; i++, position += 3)
            {
                int first = i == 0 ? 0 : U16(position), next = Math.Min(U16(position + 3), select.Length);
                if (next > first) select.AsSpan(first, next - first).Fill(data[position + 2]);
            }
        }
        else
        {
            throw new PdfFormatException("Unknown FDSelect format");
        }

        return select;
    }

    protected override GlyphPath ReadOutline(int glyph)
    {
        int index = fdSelect?[glyph] ?? 0;
        var dict = fontDicts[index < fontDicts.Length ? index : 0];
        var interpreter = new Type2Interpreter(this, dict);
        interpreter.Run(charStrings[glyph].Span, 0);
        interpreter.Path.Close();
        widths[glyph] = interpreter.Width ?? dict.DefaultWidth;

        // Fonts with several dictionaries can scale each differently.
        if (dict.Matrix is null || dict.Matrix.AsSpan().SequenceEqual(Matrix)) return interpreter.Path;
        double scale = dict.Matrix[0] / Matrix[0];
        var scaled = new GlyphPath();
        scaled.Append(interpreter.Path, scale, 0, 0, dict.Matrix[3] / Matrix[3], 0, 0);
        widths[glyph] *= scale;
        return scaled;
    }

    private sealed class Type2Interpreter(CffFont font, FontDict dict)
    {
        private const int MaxStack = 513;

        private readonly List<double> stack = [];
        private readonly double[] transient = new double[32];
        private double x, y;
        private int stems;
        private bool widthRead, ended;

        public GlyphPath Path { get; } = new();
        public double? Width { get; private set; }

        private static int Bias(int count) => count < 1240 ? 107 : count < 33900 ? 1131 : 32768;

        // The first operator that clears the stack may have the width in front of its own operands.
        private void TakeWidth(bool present)
        {
            if (!widthRead && present)
            {
                Width = dict.NominalWidth + stack[0];
                stack.RemoveAt(0);
            }

            widthRead = true;
        }

        private void Stems()
        {
            TakeWidth(stack.Count % 2 != 0);
            stems += stack.Count / 2;
            stack.Clear();
        }

        private void Move(double dx, double dy)
        {
            Path.Close();
            Path.MoveTo(x += dx, y += dy);
            stack.Clear();
        }

        private void Line(double dx, double dy) => Path.LineTo(x += dx, y += dy);

        private void Curve(double dx1, double dy1, double dx2, double dy2, double dx3, double dy3)
        {
            double x1 = x + dx1, y1 = y + dy1, x2 = x1 + dx2, y2 = y1 + dy2;
            Path.CubicTo(x1, y1, x2, y2, x = x2 + dx3, y = y2 + dy3);
        }

        private double Pop()
        {
            if (stack.Count == 0) throw new PdfFormatException("Charstring stack underflow");
            double value = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return value;
        }

        public void Run(ReadOnlySpan<byte> code, int depth)
        {
            if (depth > MaxSubroutineDepth) throw new PdfFormatException("Charstring subroutines are nested too deeply");
            var s = stack;
            for (int i = 0; i < code.Length && !ended;)
            {
                int op = code[i++];
                if (s.Count > MaxStack) throw new PdfFormatException("Charstring stack overflow");
                switch (op)
                {
                    case 1 or 3 or 18 or 23:
                        Stems();
                        break;
                    case 19 or 20:
                        Stems();
                        i += (stems + 7) >> 3;
                        break;
                    case 21:
                        TakeWidth(s.Count > 2);
                        Move(s[0], s[1]);
                        break;
                    case 22:
                        TakeWidth(s.Count > 1);
                        Move(s[0], 0);
                        break;
                    case 4:
                        TakeWidth(s.Count > 1);
                        Move(0, s[0]);
                        break;
                    case 5:
                        for (int n = 0; n + 1 < s.Count; n += 2) Line(s[n], s[n + 1]);
                        s.Clear();
                        break;
                    case 6 or 7:
                        for (int n = 0; n < s.Count; n++)
                        {
                            if ((n % 2 == 0) == (op == 6)) Line(s[n], 0);
                            else Line(0, s[n]);
                        }

                        s.Clear();
                        break;
                    case 8:
                        for (int n = 0; n + 5 < s.Count; n += 6) Curve(s[n], s[n + 1], s[n + 2], s[n + 3], s[n + 4], s[n + 5]);
                        s.Clear();
                        break;
                    case 24:
                    {
                        int n = 0;
                        for (; n + 7 < s.Count; n += 6) Curve(s[n], s[n + 1], s[n + 2], s[n + 3], s[n + 4], s[n + 5]);
                        Line(s[n], s[n + 1]);
                        s.Clear();
                        break;
                    }
                    case 25:
                    {
                        int n = 0;
                        for (; n + 7 < s.Count; n += 2) Line(s[n], s[n + 1]);
                        Curve(s[n], s[n + 1], s[n + 2], s[n + 3], s[n + 4], s[n + 5]);
                        s.Clear();
                        break;
                    }
                    case 26:
                    {
                        int n = s.Count % 4 != 0 ? 1 : 0;
                        double dx = n == 1 ? s[0] : 0;
                        for (; n + 3 < s.Count; n += 4, dx = 0) Curve(dx, s[n], s[n + 1], s[n + 2], 0, s[n + 3]);
                        s.Clear();
                        break;
                    }
                    case 27:
                    {
                        int n = s.Count % 4 != 0 ? 1 : 0;
                        double dy = n == 1 ? s[0] : 0;
                        for (; n + 3 < s.Count; n += 4, dy = 0) Curve(s[n], dy, s[n + 1], s[n + 2], s[n + 3], 0);
                        s.Clear();
                        break;
                    }
                    case 30 or 31:
                    {
                        bool horizontal = op == 31;
                        for (int n = 0; n + 3 < s.Count; n += 4, horizontal = !horizontal)
                        {
                            double last = s.Count - n == 5 ? s[n + 4] : 0;
                            if (horizontal) Curve(s[n], 0, s[n + 1], s[n + 2], last, s[n + 3]);
                            else Curve(0, s[n], s[n + 1], s[n + 2], s[n + 3], last);
                        }

                        s.Clear();
                        break;
                    }
                    case 10 or 29:
                        var subrs = op == 10 ? dict.Subrs : font.globalSubrs;
                        int index = (int)Pop() + Bias(subrs.Length);
                        if (index >= 0 && index < subrs.Length) Run(subrs[index].Span, depth + 1);
                        break;
                    case 11:
                        return;
                    case 14:
                        TakeWidth(s.Count is 1 or 5);
                        if (s.Count >= 4)
                        {
                            // An accented character built from two others.
                            Compose(s[^2], 0, 0);
                            Compose(s[^1], s[^4], s[^3]);
                        }

                        ended = true;
                        return;
                    case 28:
                        s.Add((short)((code[i] << 8) | code[i + 1]));
                        i += 2;
                        break;
                    case 12:
                        Escaped(code[i++]);
                        break;
                    case >= 32 and <= 246:
                        s.Add(op - 139);
                        break;
                    case >= 247 and <= 250:
                        s.Add((op - 247) * 256 + code[i++] + 108);
                        break;
                    case >= 251 and <= 254:
                        s.Add(-(op - 251) * 256 - code[i++] - 108);
                        break;
                    case 255:
                        s.Add(((code[i] << 24) | (code[i + 1] << 16) | (code[i + 2] << 8) | code[i + 3]) / 65536.0);
                        i += 4;
                        break;
                    default:
                        s.Clear();
                        break;
                }
            }
        }

        private void Compose(double code, double dx, double dy)
        {
            int glyph = font.FindGlyph(FontData.StandardEncoding[(int)code & 0xff]);
            if (glyph < 0) return;
            var part = new Type2Interpreter(font, dict) { ended = false };
            part.stack.Clear();
            part.Run(font.charStrings[glyph].Span, MaxSubroutineDepth / 2);
            part.Path.Close();
            Path.Append(part.Path, 1, 0, 0, 1, dx, dy);
        }

        private void Escaped(int op)
        {
            var s = stack;
            double a, b;
            switch (op)
            {
                case 34: // hflex
                    Curve(s[0], 0, s[1], s[2], s[3], 0);
                    Curve(s[4], 0, s[5], -s[2], s[6], 0);
                    s.Clear();
                    break;
                case 35: // flex
                    Curve(s[0], s[1], s[2], s[3], s[4], s[5]);
                    Curve(s[6], s[7], s[8], s[9], s[10], s[11]);
                    s.Clear();
                    break;
                case 36: // hflex1
                    Curve(s[0], s[1], s[2], s[3], s[4], 0);
                    Curve(s[5], 0, s[6], s[7], s[8], -(s[1] + s[3] + s[7]));
                    s.Clear();
                    break;
                case 37: // flex1
                    double dx = s[0] + s[2] + s[4] + s[6] + s[8], dy = s[1] + s[3] + s[5] + s[7] + s[9];
                    bool wide = Math.Abs(dx) > Math.Abs(dy);
                    Curve(s[0], s[1], s[2], s[3], s[4], s[5]);
                    Curve(s[6], s[7], s[8], s[9], wide ? s[10] : -dx, wide ? -dy : s[10]);
                    s.Clear();
                    break;
                case 3: b = Pop(); a = Pop(); s.Add(a != 0 && b != 0 ? 1 : 0); break;
                case 4: b = Pop(); a = Pop(); s.Add(a != 0 || b != 0 ? 1 : 0); break;
                case 5: s.Add(Pop() == 0 ? 1 : 0); break;
                case 9: s.Add(Math.Abs(Pop())); break;
                case 10: b = Pop(); s.Add(Pop() + b); break;
                case 11: b = Pop(); s.Add(Pop() - b); break;
                case 12: b = Pop(); a = Pop(); s.Add(b == 0 ? 0 : a / b); break;
                case 14: s.Add(-Pop()); break;
                case 15: b = Pop(); s.Add(Pop() == b ? 1 : 0); break;
                case 18: Pop(); break;
                case 20: b = Pop(); a = Pop(); transient[(int)b & 31] = a; break;
                case 21: s.Add(transient[(int)Pop() & 31]); break;
                case 22:
                    double v2 = Pop(), v1 = Pop(), s2 = Pop(), s1 = Pop();
                    s.Add(v1 <= v2 ? s1 : s2);
                    break;
                case 23: s.Add(0.5); break;
                case 24: b = Pop(); s.Add(Pop() * b); break;
                case 26: s.Add(Math.Sqrt(Math.Max(0, Pop()))); break;
                case 27: a = Pop(); s.Add(a); s.Add(a); break;
                case 28: b = Pop(); a = Pop(); s.Add(b); s.Add(a); break;
                case 29: int n = Math.Max(0, (int)Pop()); s.Add(s[^(n + 1)]); break;
                case 30:
                    int by = (int)Pop(), count = (int)Pop();
                    if (count <= 0) break;
                    var window = s.GetRange(s.Count - count, count);
                    for (int i = 0; i < count; i++) s[s.Count - count + (((i + by) % count + count) % count)] = window[i];
                    break;
                default: s.Clear(); break;
            }
        }
    }
}
