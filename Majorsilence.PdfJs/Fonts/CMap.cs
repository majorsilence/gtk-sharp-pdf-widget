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

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Fonts;

/// <summary>Splits strings into character codes, and maps the codes to CIDs or to text.</summary>
internal sealed class CMap
{
    private const int MaxEntries = 1 << 21;
    private const int MaxNesting = 8;

    private static readonly ConcurrentDictionary<string, CMap?> Predefined = new();

    private readonly List<(uint Low, uint High)>[] codeSpaces = [[], [], [], []];
    private readonly Dictionary<uint, int> cids = new();
    private readonly Dictionary<uint, string> texts = new(); // One char per byte.
    private bool identity;
    private int budget = MaxEntries;

    public bool Vertical { get; private set; }
    public bool HasText => texts.Count > 0 || identity;

    /// <summary>Gets one of the CMaps that PDF viewers are expected to have, or null.</summary>
    public static CMap? GetPredefined(string name) => Predefined.GetOrAdd(name, static n => LoadPredefined(n, 0));

    private static CMap? LoadPredefined(string name, int depth)
    {
        if (name is "Identity-H" or "Identity-V")
        {
            var map = new CMap { identity = true, Vertical = name[^1] == 'V' };
            map.codeSpaces[1].Add((0, 0xffff));
            return map;
        }

        if (depth > MaxNesting) return null;
        using var resource = FontData.OpenCMap(name);
        if (resource is null) return null;
        using var brotli = new BrotliStream(resource, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        brotli.CopyTo(buffer);
        var result = new CMap();
        result.ReadBinary(new Core.Stream(buffer.ToArray()), depth);
        return result;
    }

    /// <summary>Reads the value of a font's Encoding or ToUnicode entry.</summary>
    public static CMap? Parse(object? value)
    {
        if (value is Name name) return GetPredefined(name.Value);
        if (value is not BaseStream stream) return null;
        var map = new CMap();
        object? baseMap = stream.Dict?.Get("UseCMap");
        map.ReadText(new Lexer(new Core.Stream(stream.GetBytes().ToArray())), baseMap);
        return map;
    }

    /// <summary>Reads the character code at a position in a string.</summary>
    public int ReadCode(string text, int position, out int length)
    {
        uint code = 0;
        for (int n = 0; n < 4 && position + n < text.Length; n++)
        {
            code = (code << 8) | text[position + n];
            foreach (var (low, high) in codeSpaces[n])
            {
                if (code < low || code > high) continue;
                length = n + 1;
                return (int)code;
            }
        }

        // Broken files have single bytes that are mapped but are in no range.
        length = 1;
        return cids.ContainsKey(text[position]) ? text[position] : 0;
    }

    public int ToCid(int code) => identity ? code : cids.GetValueOrDefault((uint)code);

    /// <summary>Gets the text for a code, or null if it is not mapped.</summary>
    public string? ToText(int code)
    {
        if (identity) return ((char)code).ToString();
        if (!texts.TryGetValue((uint)code, out string? bytes))
            return cids.TryGetValue((uint)code, out int cid) && cid is > 0 and < 0xd800 ? ((char)cid).ToString() : null;
        return bytes.Length == 1 ? bytes : Encoding.BigEndianUnicode.GetString(Encoding.Latin1.GetBytes(bytes));
    }

    private void Extend(CMap? other)
    {
        if (other is null) return;
        if (other.identity && cids.Count == 0) identity = true;
        if (Array.TrueForAll(codeSpaces, c => c.Count == 0))
            for (int i = 0; i < 4; i++) codeSpaces[i].AddRange(other.codeSpaces[i]);
        foreach (var (key, value) in other.cids) cids.TryAdd(key, value);
        foreach (var (key, value) in other.texts) texts.TryAdd(key, value);
    }

    private void AddCids(uint low, uint high, int cid)
    {
        for (long code = low; code <= high && budget-- > 0; code++) cids[(uint)code] = cid++;
    }

    private void AddTexts(uint low, uint high, string text)
    {
        if (text.Length == 0) return;
        var chars = text.ToCharArray();
        for (long code = low; code <= high && budget-- > 0; code++)
        {
            texts[(uint)code] = new string(chars);
            // Only the last byte should need to change, but allow it to carry.
            if (++chars[^1] <= 0xff) continue;
            chars[^1] = '\0';
            if (chars.Length > 1) chars[^2] = (char)((chars[^2] + 1) & 0xff);
        }
    }

    private static uint ToInt(string text)
    {
        uint value = 0;
        foreach (char c in text) value = (value << 8) | c;
        return value;
    }

    private void ReadText(Lexer lexer, object? baseMap)
    {
        object? previous = null;
        while (true)
        {
            object? obj;
            try
            {
                obj = lexer.GetObj();
            }
            catch (PdfFormatException)
            {
                continue;
            }

            if (ReferenceEquals(obj, Primitives.Eof)) break;
            if (obj is Name { Value: "WMode" })
            {
                if (lexer.GetObj() is int mode) Vertical = mode != 0;
            }
            else if (obj is Cmd cmd)
            {
                if (cmd.Value == "endcmap") break;
                if (cmd.Value == "usecmap") baseMap ??= previous;
                else if (cmd.Value is "begincodespacerange" or "beginbfchar" or "begincidchar" or "beginbfrange" or "begincidrange")
                    ReadSection(lexer, cmd.Value[5..]);
            }

            previous = obj;
        }

        Extend(baseMap is BaseStream or Name ? Parse(baseMap) : null);
    }

    private void ReadSection(Lexer lexer, string kind)
    {
        try
        {
            while (lexer.GetObj() is string first)
            {
                uint low = ToInt(first), high = low;
                if (!kind.EndsWith("char", StringComparison.Ordinal))
                {
                    if (lexer.GetObj() is not string last) return;
                    high = ToInt(last);
                    if (kind == "codespacerange")
                    {
                        if (last.Length is >= 1 and <= 4) codeSpaces[last.Length - 1].Add((low, high));
                        continue;
                    }
                }

                var target = lexer.GetObj();
                if (kind.StartsWith("cid", StringComparison.Ordinal))
                {
                    if (target is not int cid) return;
                    AddCids(low, high, cid);
                }
                else if (target is string text)
                {
                    AddTexts(low, high, text);
                }
                else if (target is int code)
                {
                    AddTexts(low, high, new string([(char)((code >> 8) & 0xff), (char)(code & 0xff)]));
                }
                else if (Primitives.IsCmd(target, "["))
                {
                    for (uint c = low; lexer.GetObj() is string item; c++)
                        if (c <= high) AddTexts(c, c, item);
                }
                else
                {
                    return;
                }
            }
        }
        catch (PdfFormatException)
        {
            // Keep what has been read.
        }
    }

    // The compact format that pdf.js stores the predefined CMaps in.
    private void ReadBinary(Core.Stream stream, int depth)
    {
        uint ReadNumber()
        {
            uint n = 0;
            while (true)
            {
                int b = stream.GetByte();
                if (b < 0) throw new PdfFormatException("Unexpected end of CMap");
                n = (n << 7) | (uint)(b & 0x7f);
                if ((b & 0x80) == 0) return n;
            }
        }

        int ReadSigned()
        {
            uint n = ReadNumber();
            return (n & 1) != 0 ? ~(int)(n >> 1) : (int)(n >> 1);
        }

        uint ReadHex(int size)
        {
            uint n = 0;
            for (int i = 0; i < size; i++) n = (n << 8) | (uint)Math.Max(0, stream.GetByte());
            return n;
        }

        BigInteger ReadLongHex(int size)
        {
            BigInteger n = 0;
            for (int i = 0; i < size; i++) n = (n << 8) | Math.Max(0, stream.GetByte());
            return n;
        }

        BigInteger ReadLongSigned()
        {
            BigInteger n = 0;
            int b;
            do
            {
                b = stream.GetByte();
                if (b < 0) throw new PdfFormatException("Unexpected end of CMap");
                n = (n << 7) | (b & 0x7f);
            } while ((b & 0x80) != 0);

            return n.IsEven ? n >> 1 : -(n >> 1) - 1;
        }

        static string ToBytes(BigInteger value, int size)
        {
            var chars = new char[size];
            for (int i = size - 1; i >= 0; i--, value >>= 8) chars[i] = (char)(int)(value & 0xff);
            return new string(chars);
        }

        Vertical = (stream.GetByte() & 1) != 0;
        string? baseName = null;
        int header;
        while ((header = stream.GetByte()) >= 0)
        {
            int type = header >> 5;
            if (type == 7)
            {
                var text = new StringBuilder();
                for (uint n = ReadNumber(); n > 0; n--) text.Append((char)ReadNumber());
                if ((header & 0x1f) == 1) baseName = text.ToString();
                continue;
            }

            bool sequence = (header & 0x10) != 0;
            int size = (header & 15) + 1;
            if (size > 4 && type is not (4 or 5)) throw new PdfFormatException("Unsupported CMap data size");
            uint mask = size >= 4 ? uint.MaxValue : (1u << (size * 8)) - 1;
            uint items = ReadNumber(), start = 0, end = 0;
            int code = 0;
            BigInteger textCode = 0;
            var textMask = (BigInteger.One << (size * 8)) - 1;
            for (uint i = 0; i < items; i++)
            {
                switch (type)
                {
                    case 0 or 1 or 3:
                        start = i == 0 ? ReadHex(size) : type == 3 && sequence ? end + 1 : end + 1 + ReadNumber();
                        start &= mask;
                        end = (start + ReadNumber()) & mask;
                        if (type == 0) codeSpaces[size - 1].Add((start, end));
                        else if (type == 1) ReadNumber();
                        else AddCids(start, end, (int)ReadNumber());
                        break;
                    case 2:
                        start = i == 0 ? ReadHex(size) : (start + 1 + (sequence ? 0 : ReadNumber())) & mask;
                        code = i == 0 ? (int)ReadNumber() : ReadSigned() + code + 1;
                        cids[start] = code;
                        break;
                    case 4:
                        start = i == 0 ? ReadHex(2) : (start + 1 + (sequence ? 0 : ReadNumber())) & 0xffff;
                        textCode = (i == 0 ? ReadLongHex(size) : textCode + 1 + ReadLongSigned()) & textMask;
                        texts[start] = ToBytes(textCode, size);
                        break;
                    case 5:
                        start = (i == 0 ? ReadHex(2) : sequence ? end + 1 : end + 1 + ReadNumber()) & 0xffff;
                        end = (start + ReadNumber()) & 0xffff;
                        AddTexts(start, end, ToBytes(ReadLongHex(size), size));
                        break;
                    default:
                        throw new PdfFormatException("Unknown CMap record type");
                }
            }
        }

        if (baseName is not null) Extend(LoadPredefined(baseName, depth + 1));
    }
}
