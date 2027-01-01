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
using System.Text.RegularExpressions;
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Fonts;

/// <summary>A Type 1 font. Its PostScript is searched for the parts that are needed rather than run.</summary>
internal sealed partial class Type1Font : FontProgram
{
    private const int MaxSubroutineDepth = 10;

    private readonly List<(string Name, byte[] Code)> glyphs = [];
    private readonly Dictionary<string, int> glyphsByName = new();
    private readonly Dictionary<int, byte[]> subrs = new();
    private readonly Dictionary<int, double> widths = new();

    [GeneratedRegex(@"/FontMatrix\s*\[([^\]]*)\]")]
    private static partial Regex FontMatrixPattern();

    [GeneratedRegex(@"dup\s+([0-9]+)\s*/([^\s/\[\]{}()<>%]+)\s+put")]
    private static partial Regex EncodingEntry();

    public Type1Font(byte[] source)
    {
        var data = RemoveSegmentHeaders(source);
        int marker = data.AsSpan().IndexOf("eexec"u8);
        string header = Encoding.Latin1.GetString(data, 0, marker < 0 ? data.Length : marker);
        ReadHeader(header);
        ReadPrivate(marker < 0 ? data : Decrypt(data, marker + 5));
        if (glyphs.Count == 0) throw new PdfFormatException("Type 1 font has no glyphs");
        for (int i = 0; i < glyphs.Count; i++) glyphsByName.TryAdd(glyphs[i].Name, i);
    }

    /// <summary>The glyph name for each character code, where the font has its own encoding.</summary>
    public Dictionary<int, string> Encoding256 { get; } = new();

    public override int GlyphCount => glyphs.Count;
    public string GetGlyphName(int glyph) => glyph >= 0 && glyph < glyphs.Count ? glyphs[glyph].Name : "";
    public override int FindGlyph(string name) => glyphsByName.GetValueOrDefault(name, -1);

    public override double? GetWidth(int glyph)
    {
        GetOutline(glyph);
        return widths.TryGetValue(glyph, out double width) ? width * Matrix[0] * 1000 : null;
    }

    private static byte[] RemoveSegmentHeaders(byte[] data)
    {
        if (data[0] != 0x80) return data;
        var result = new MemoryStream();
        for (int i = 0; i + 6 <= data.Length && data[i] == 0x80 && data[i + 1] is 1 or 2;)
        {
            long length = BitConverter.ToUInt32(data, i + 2);
            i += 6;
            int available = (int)Math.Min(length, data.Length - i);
            result.Write(data, i, available);
            i += available;
        }

        return result.ToArray();
    }

    private void ReadHeader(string text)
    {
        if (FontMatrixPattern().Match(text) is { Success: true } match)
        {
            var values = match.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0).ToArray();
            if (values.Length == 6 && values[0] * values[3] - values[1] * values[2] != 0) Matrix = values;
        }

        int start = text.IndexOf("/Encoding", StringComparison.Ordinal);
        if (start < 0) return;
        if (text.AsSpan(start + 9).TrimStart().StartsWith("StandardEncoding"))
        {
            var standard = FontData.StandardEncoding;
            for (int i = 0; i < standard.Length; i++)
                if (standard[i].Length > 0) Encoding256[i] = standard[i];
            return;
        }

        foreach (Match entry in EncodingEntry().Matches(text, start))
            if (int.TryParse(entry.Groups[1].Value, out int code) && code < 256) Encoding256[code] = entry.Groups[2].Value;
    }

    private static byte[] Decrypt(ReadOnlySpan<byte> data, ushort key, int discard)
    {
        var result = new byte[data.Length];
        for (int i = 0; i < data.Length; i++)
        {
            result[i] = (byte)(data[i] ^ (key >> 8));
            key = (ushort)((data[i] + key) * 52845 + 22719);
        }

        return discard < result.Length ? result[discard..] : [];
    }

    private static byte[] Decrypt(byte[] data, int start)
    {
        while (start < data.Length && Lexer.IsWhiteSpace(data[start])) start++;
        var encrypted = data.AsSpan(start);
        // It is hexadecimal when the first bytes all are.
        bool hex = encrypted.Length >= 8;
        for (int i = 0; i < 8 && hex; i++) hex = Lexer.ToHexDigit(encrypted[i]) >= 0 || Lexer.IsWhiteSpace(encrypted[i]);
        if (!hex) return Decrypt(encrypted, 55665, 4);

        var bytes = new List<byte>(encrypted.Length / 2);
        int first = -1;
        foreach (byte b in encrypted)
        {
            int digit = Lexer.ToHexDigit(b);
            if (digit < 0) continue;
            if (first < 0)
            {
                first = digit;
                continue;
            }

            bytes.Add((byte)((first << 4) | digit));
            first = -1;
        }

        return Decrypt(bytes.ToArray(), 55665, 4);
    }

    private ref struct Scanner(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> data = data;
        public int Position;

        private static bool IsDelimiter(int c) => c is '/' or '[' or ']' or '{' or '}' or '(' or ')';

        public string? Next()
        {
            while (Position < data.Length)
            {
                int c = data[Position];
                if (c == '%')
                {
                    while (Position < data.Length && data[Position] is not (0x0a or 0x0d)) Position++;
                }
                else if (c is 0 or 0x0c || Lexer.IsWhiteSpace(c))
                {
                    Position++;
                }
                else
                {
                    break;
                }
            }

            if (Position >= data.Length) return null;
            int start = Position++;
            if (IsDelimiter(data[start])) return ((char)data[start]).ToString();
            while (Position < data.Length && !IsDelimiter(data[Position]) && data[Position] != 0 && !Lexer.IsWhiteSpace(data[Position]))
                Position++;
            return Encoding.Latin1.GetString(data[start..Position]);
        }

        public int NextInt() => int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;

        // One space separates the operator from the binary data.
        public ReadOnlySpan<byte> Binary(int length)
        {
            Position++;
            length = Math.Clamp(length, 0, Math.Max(0, data.Length - Position));
            var bytes = length == 0 ? default : data.Slice(Position, length);
            Position += length;
            return bytes;
        }
    }

    private void ReadPrivate(byte[] data)
    {
        int discard = 4;
        byte[] Decode(ReadOnlySpan<byte> code) => discard < 0 ? code.ToArray() : Decrypt(code, 4330, discard);

        var scanner = new Scanner(data);
        while (scanner.Next() is { } token)
        {
            if (token != "/") continue;
            switch (scanner.Next())
            {
                case "lenIV":
                    discard = scanner.NextInt();
                    break;
                // Some fonts have a second set for high resolutions, which is ignored.
                case "Subrs" when subrs.Count == 0:
                    scanner.NextInt();
                    scanner.Next(); // array
                    while (true)
                    {
                        int before = scanner.Position;
                        if (scanner.Next() != "dup")
                        {
                            scanner.Position = before;
                            break;
                        }

                        int index = scanner.NextInt(), length = scanner.NextInt();
                        scanner.Next(); // RD
                        subrs[index] = Decode(scanner.Binary(length));
                        if (scanner.Next() == "noaccess") scanner.Next();
                    }

                    break;
                case "CharStrings" when glyphs.Count == 0:
                    while (scanner.Next() is { } item && item != "end")
                    {
                        if (item != "/") continue;
                        string name = scanner.Next() ?? "";
                        int length = scanner.NextInt();
                        scanner.Next(); // RD
                        glyphs.Add((name, Decode(scanner.Binary(length))));
                    }

                    break;
            }
        }
    }

    protected override GlyphPath ReadOutline(int glyph)
    {
        var interpreter = new Interpreter(this);
        interpreter.Run(glyphs[glyph].Code, 0);
        interpreter.Path.Close();
        widths[glyph] = interpreter.Width;
        return interpreter.Path;
    }

    private sealed class Interpreter(Type1Font font)
    {
        private readonly List<double> stack = [];
        private readonly Stack<double> postScript = new();
        private readonly List<(double X, double Y)> flex = [];
        private double x, y, sideBearing;
        private bool flexing, ended;

        public GlyphPath Path { get; } = new();
        public double Width { get; private set; }

        private double Pop()
        {
            if (stack.Count == 0) throw new PdfFormatException("Charstring stack underflow");
            double value = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return value;
        }

        private void Move(double dx, double dy)
        {
            x += dx;
            y += dy;
            if (flexing)
            {
                flex.Add((x, y));
            }
            else
            {
                Path.Close();
                Path.MoveTo(x, y);
            }
        }

        private void Curve(double dx1, double dy1, double dx2, double dy2, double dx3, double dy3)
        {
            double x1 = x + dx1, y1 = y + dy1, x2 = x1 + dx2, y2 = y1 + dy2;
            Path.CubicTo(x1, y1, x2, y2, x = x2 + dx3, y = y2 + dy3);
        }

        public void Run(byte[] code, int depth)
        {
            if (depth > MaxSubroutineDepth) throw new PdfFormatException("Charstring subroutines are nested too deeply");
            var s = stack;
            for (int i = 0; i < code.Length && !ended;)
            {
                int op = code[i++];
                bool clear = true;
                switch (op)
                {
                    case >= 32 and <= 246:
                        s.Add(op - 139);
                        continue;
                    case >= 247 and <= 250:
                        s.Add((op - 247) * 256 + code[i++] + 108);
                        continue;
                    case >= 251 and <= 254:
                        s.Add(-(op - 251) * 256 - code[i++] - 108);
                        continue;
                    case 255:
                        s.Add((code[i] << 24) | (code[i + 1] << 16) | (code[i + 2] << 8) | code[i + 3]);
                        i += 4;
                        continue;
                    case 4: Move(0, s[^1]); break;
                    case 5: Path.LineTo(x += s[^2], y += s[^1]); break;
                    case 6: Path.LineTo(x += s[^1], y); break;
                    case 7: Path.LineTo(x, y += s[^1]); break;
                    case 8: Curve(s[^6], s[^5], s[^4], s[^3], s[^2], s[^1]); break;
                    case 9: Path.Close(); break;
                    case 10:
                        clear = false;
                        if (!font.subrs.TryGetValue((int)Pop(), out var subr)) throw new PdfFormatException("Missing subroutine");
                        Run(subr, depth + 1);
                        break;
                    case 11: return;
                    case 13:
                        Width = s[^1];
                        x = sideBearing = s[^2];
                        break;
                    case 14: ended = true; break;
                    case 21: Move(s[^2], s[^1]); break;
                    case 22: Move(s[^1], 0); break;
                    case 30: Curve(0, s[^4], s[^3], s[^2], s[^1], 0); break;
                    case 31: Curve(s[^4], 0, s[^3], s[^2], 0, s[^1]); break;
                    case 12: clear = Escaped(code[i++], depth); break;
                }

                if (clear) s.Clear();
            }
        }

        private bool Escaped(int op, int depth)
        {
            var s = stack;
            switch (op)
            {
                case 6: // seac: an accent over a base character
                    double accentX = sideBearing + s[^4] - s[^5], accentY = s[^3];
                    Compose(s[^2], 0, 0, depth);
                    Compose(s[^1], accentX, accentY, depth);
                    ended = true;
                    return true;
                case 7: // sbw
                    Width = s[^2];
                    x = sideBearing = s[^4];
                    y = s[^3];
                    return true;
                case 12:
                    double divisor = Pop(), dividend = Pop();
                    s.Add(divisor == 0 ? 0 : dividend / divisor);
                    return false;
                case 16:
                    int number = (int)Pop(), count = (int)Pop();
                    postScript.Clear();
                    for (int i = 0; i < count; i++) postScript.Push(Pop());
                    if (number == 1)
                    {
                        flexing = true;
                        flex.Clear();
                    }
                    else if (number == 0 && flexing)
                    {
                        flexing = false;
                        // The first point is only a reference for the others.
                        if (flex.Count >= 7)
                        {
                            Path.CubicTo(flex[1].X, flex[1].Y, flex[2].X, flex[2].Y, flex[3].X, flex[3].Y);
                            Path.CubicTo(flex[4].X, flex[4].Y, flex[5].X, flex[5].Y, flex[6].X, flex[6].Y);
                        }
                    }

                    return false;
                case 17:
                    s.Add(postScript.TryPop(out double value) ? value : 0);
                    return false;
                default: // Hints, and setcurrentpoint, which only follows a flex.
                    return true;
            }
        }

        private void Compose(double code, double dx, double dy, int depth)
        {
            int glyph = font.FindGlyph(FontData.StandardEncoding[(int)code & 0xff]);
            if (glyph < 0) return;
            var part = new Interpreter(font);
            part.Run(font.glyphs[glyph].Code, depth + MaxSubroutineDepth / 2);
            part.Path.Close();
            Path.Append(part.Path, 1, 0, 0, 1, dx, dy);
        }
    }
}
