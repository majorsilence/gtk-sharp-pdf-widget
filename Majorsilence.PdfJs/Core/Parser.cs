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

namespace Majorsilence.PdfJs.Core;

/// <summary>Builds PDF objects from tokens.</summary>
internal sealed class Parser
{
    private readonly Lexer lexer;
    private readonly IObjectSource? xref;
    private readonly bool allowStreams;
    private readonly bool recoveryMode;
    private object? buf1;
    private object? buf2;

    public Parser(Lexer lexer, IObjectSource? xref = null, bool allowStreams = false, bool recoveryMode = false)
    {
        this.lexer = lexer;
        this.xref = xref;
        this.allowStreams = allowStreams;
        this.recoveryMode = recoveryMode;
        buf1 = lexer.GetObj();
        buf2 = lexer.GetObj();
    }

    public BaseStream Stream => lexer.Stream;

    private static bool IsEof(object? value) => ReferenceEquals(value, Primitives.Eof);

    private void Shift()
    {
        if (Primitives.IsCmd(buf2, "ID"))
        {
            buf1 = buf2;
            buf2 = null; // Image data follows, which is not made of tokens.
        }
        else
        {
            buf1 = buf2;
            buf2 = lexer.GetObj();
        }
    }

    private bool TryShift()
    {
        try
        {
            Shift();
            return true;
        }
        catch (PdfFormatException)
        {
            return false;
        }
    }

    public object? GetObj(CipherTransform? cipher = null)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        var first = buf1;
        Shift();

        switch (first)
        {
            case Cmd { Value: "BI" }:
                return MakeInlineImage(cipher);
            case Cmd { Value: "[" }:
                var array = new List<object?>();
                while (!Primitives.IsCmd(buf1, "]") && !IsEof(buf1)) array.Add(GetObj(cipher));
                if (IsEof(buf1))
                {
                    if (recoveryMode) return array;
                    throw new ParserEofException("End of file inside array.");
                }

                Shift();
                return array;
            case Cmd { Value: "<<" }:
                var dict = new Dict(xref);
                while (!Primitives.IsCmd(buf1, ">>") && !IsEof(buf1))
                {
                    if (buf1 is not Name key)
                    {
                        Shift(); // Not a key, so skip it.
                        continue;
                    }

                    Shift();
                    if (IsEof(buf1)) break;
                    dict.Set(key.Value, GetObj(cipher));
                }

                if (IsEof(buf1))
                {
                    if (recoveryMode) return dict;
                    throw new ParserEofException("End of file inside dictionary.");
                }

                // Content and object streams cannot contain streams.
                if (Primitives.IsCmd(buf2, "stream")) return allowStreams ? MakeStream(dict, cipher) : dict;
                Shift();
                return dict;
            case int num when buf1 is int gen && Primitives.IsCmd(buf2, "R"):
                Shift();
                Shift();
                return new Ref(num, gen);
            case string s:
                return cipher is null ? s : cipher.DecryptString(s);
            default:
                return first;
        }
    }

    /// <summary>Finds the end of inline image data by looking for a plausible EI operator.</summary>
    private static int FindDefaultInlineStreamEnd(BaseStream stream)
    {
        const int lookahead = 15;
        int start = stream.Pos, state = 0, candidate = -1, ch;
        while ((ch = stream.GetByte()) != -1)
        {
            if (state == 0)
            {
                state = ch == 'E' ? 1 : 0;
                continue;
            }

            if (state == 1)
            {
                state = ch == 'I' ? 2 : 0;
                continue;
            }

            if (!Lexer.IsWhiteSpace(ch) || ch == 0x09)
            {
                state = 0;
                continue;
            }

            candidate = stream.Pos;
            var following = stream.PeekBytes(lookahead);
            if (following.Length == 0) break;
            for (int i = 0; i < following.Length; i++)
            {
                int next = following[i];
                // A single NUL is tolerated, as some writers put one after the image.
                if (next == 0 && (i + 1 >= following.Length || following[i + 1] != 0)) continue;
                if (next is not (0x0a or 0x0d) and (< 0x20 or > 0x7f))
                {
                    state = 0;
                    break;
                }
            }

            if (state != 2) continue;

            // EI may still be part of the data, so check that a valid operator comes next.
            var probe = new Lexer(new Stream(stream.PeekBytes(5 * lookahead).ToArray()), Operators.KnownCommands);
            int arguments = 0;
            while (true)
            {
                object? next;
                try
                {
                    next = probe.GetObj();
                }
                catch (PdfFormatException)
                {
                    next = Primitives.Eof;
                }

                if (IsEof(next))
                {
                    state = 0;
                    break;
                }

                if (next is not Cmd cmd)
                {
                    arguments++;
                    continue;
                }

                if (!Operators.Map.TryGetValue(cmd.Value, out var known))
                {
                    state = 0;
                    break;
                }

                if (known.VariableArgs ? arguments <= known.NumArgs : arguments == known.NumArgs) break;
                arguments = 0;
            }

            if (state == 2) break;
        }

        if (ch == -1 && candidate != -1) stream.Pos = candidate;

        int endOffset = 4;
        int position = stream.Pos;
        stream.Pos = Math.Max(start, position - endOffset);
        ch = stream.PeekByte();
        stream.Pos = position;
        if (!Lexer.IsWhiteSpace(ch)) endOffset--; // EI directly after the data.
        return Math.Max(0, stream.Pos - endOffset - start);
    }

    private static int FindDctInlineStreamEnd(BaseStream stream)
    {
        int start = stream.Pos, b;
        while ((b = stream.GetByte()) != -1)
        {
            if (b != 0xff) continue;
            int marker = stream.GetByte();
            if (marker == 0xff)
            {
                stream.Skip(-1); // A fill byte.
            }
            else if (marker == 0xd9)
            {
                break;
            }
            else if (marker is >= 0xc0 and <= 0xcf and not 0xc8 or >= 0xda and <= 0xef or 0xfe)
            {
                int length = stream.GetUint16();
                stream.Skip(length > 2 ? length - 2 : -2);
            }
        }

        return SkipEi(stream, start, b);
    }

    private static int FindMarkerInlineStreamEnd(BaseStream stream, char marker)
    {
        int start = stream.Pos, ch;
        while ((ch = stream.GetByte()) != -1 && ch != marker)
        {
        }

        return SkipEi(stream, start, ch);
    }

    private static int SkipEi(BaseStream stream, int start, int ch)
    {
        if (ch == -1)
        {
            stream.Pos = start;
            return FindDefaultInlineStreamEnd(stream);
        }

        int length = stream.Pos - start, state = 0;
        while (state < 3 && (ch = stream.GetByte()) != -1)
        {
            state = state switch
            {
                0 => ch == 'E' ? 1 : 0,
                1 => ch == 'I' ? 2 : 0,
                _ => 3
            };
        }

        return length;
    }

    private BaseStream MakeInlineImage(CipherTransform? cipher)
    {
        var stream = lexer.Stream;
        var dict = new Dict(xref);
        while (!Primitives.IsCmd(buf1, "ID") && !IsEof(buf1))
        {
            if (buf1 is not Name key) throw new PdfFormatException("Dictionary key must be a name object");
            Shift();
            if (IsEof(buf1)) break;
            dict.Set(key.Value, GetObj(cipher));
        }

        var filter = dict.Get("F", "Filter");
        var first = filter is List<object?> { Count: > 0 } list ? xref.FetchIfRef(list[0]) : filter;
        int start = stream.Pos;
        int length = (first as Name)?.Value switch
        {
            "DCT" or "DCTDecode" => FindDctInlineStreamEnd(stream),
            "A85" or "ASCII85Decode" => FindMarkerInlineStreamEnd(stream, '~'),
            "AHx" or "ASCIIHexDecode" => FindMarkerInlineStreamEnd(stream, '>'),
            _ => FindDefaultInlineStreamEnd(stream)
        };

        BaseStream image = stream.MakeSubStream(start, length, dict);
        if (cipher is not null && !HasCryptFilter(filter)) image = cipher.CreateStream(image, length);
        image = Filter(image, dict, length, cipher);
        image.Dict = dict;

        buf2 = new Cmd("EI");
        Shift();
        return image;
    }

    private bool HasCryptFilter(object? filter) => filter is List<object?> list
        ? list.Exists(f => Primitives.IsName(xref.FetchIfRef(f), "Crypt"))
        : Primitives.IsName(filter, "Crypt");

    private int FindStreamLength(int start)
    {
        var stream = lexer.Stream;
        stream.Pos = start;
        var data = stream.GetBytes();
        for (int pos = 0; pos < data.Length;)
        {
            int found = data[pos..].IndexOf("end"u8);
            if (found < 0) break;
            pos += found;
            var rest = data[(pos + 3)..];
            // The last two are misspellings that occur in real files.
            if (rest.StartsWith("stream"u8) ||
                (rest.StartsWith("steam"u8) && rest.Length > 5 && Lexer.IsWhiteSpace(rest[5])) ||
                (rest.StartsWith("strea"u8) && rest.Length > 5 && Lexer.IsWhiteSpace(rest[5])))
            {
                stream.Pos = start + pos;
                return pos;
            }

            pos++;
        }

        return -1;
    }

    private BaseStream MakeStream(Dict dict, CipherTransform? cipher)
    {
        lexer.SkipToNextLine();
        int start = lexer.Stream.Pos - 1;
        int length = Math.Max(0, dict.GetInt("Length"));

        lexer.Stream.Pos = (int)Math.Min((long)start + length, int.MaxValue - 16);
        lexer.NextChar();
        if (TryShift() && Primitives.IsCmd(buf2, "endstream"))
        {
            Shift();
        }
        else
        {
            length = FindStreamLength(start);
            if (length < 0) throw new PdfFormatException("Missing endstream command.");
            lexer.NextChar();
            Shift();
            Shift();
        }

        Shift();

        BaseStream stream = lexer.Stream.MakeSubStream(start, length, dict);
        // Streams with a Crypt filter are decrypted as part of the filter chain instead.
        if (cipher is not null && !HasCryptFilter(dict.Get("F", "Filter"))) stream = cipher.CreateStream(stream, length);
        stream = Filter(stream, dict, length, cipher);
        stream.Dict = dict;
        return stream;
    }

    private BaseStream Filter(BaseStream stream, Dict dict, int length, CipherTransform? cipher)
    {
        var filter = dict.Get("F", "Filter");
        var parameters = dict.Get("DP", "DecodeParms");
        if (filter is Name name) return MakeFilter(stream, name.Value, length, parameters as Dict, cipher);
        if (filter is not List<object?> filters) return stream;

        var list = parameters as List<object?>;
        int? known = length;
        for (int i = 0; i < filters.Count; i++)
        {
            if (xref.FetchIfRef(filters[i]) is not Name item) throw new PdfFormatException("Bad filter name");
            var itemParameters = list is not null && i < list.Count ? xref.FetchIfRef(list[i]) as Dict : null;
            stream = MakeFilter(stream, item.Value, known, itemParameters, cipher);
            known = null; // Only the first filter's input has a known length.
        }

        return stream;
    }

    private static BaseStream MakeFilter(BaseStream stream, string name, int? length, Dict? parameters, CipherTransform? cipher)
    {
        if (length == 0) return new Stream([]);
        int hint = length ?? 0;
        try
        {
            switch (name)
            {
                case "Fl" or "FlateDecode":
                    return PredictorStream.Create(new FlateStream(stream, hint), hint, parameters);
                case "LZW" or "LZWDecode":
                    return PredictorStream.Create(
                        new LzwStream(stream, hint, parameters?.GetInt("EarlyChange", 1) ?? 1), hint, parameters);
                case "A85" or "ASCII85Decode":
                    return new Ascii85Stream(stream, hint);
                case "AHx" or "ASCIIHexDecode":
                    return new AsciiHexStream(stream, hint);
                case "RL" or "RunLengthDecode":
                    return new RunLengthStream(stream, hint);
                case "BrotliDecode":
                    return PredictorStream.Create(new DeferredStream(() => Unbrotli(stream), hint), hint, parameters);
                case "DCT" or "DCTDecode":
                    return new EncodedImageStream(stream, ImageCodec.Jpeg, parameters, hint);
                case "JPX" or "JPXDecode":
                    return new EncodedImageStream(stream, ImageCodec.Jpeg2000, parameters, hint);
                case "CCF" or "CCITTFaxDecode":
                    return new EncodedImageStream(stream, ImageCodec.CcittFax, parameters, hint);
                case "JBIG2Decode":
                    return new EncodedImageStream(stream, ImageCodec.Jbig2, parameters, hint);
                case "Crypt" when cipher is not null:
                    return cipher.CreateStream(stream, hint, parameters?.GetName("Name") ?? "Identity");
                default:
                    return stream;
            }
        }
        catch (PdfFormatException)
        {
            return new Stream([]);
        }
    }

    private static byte[] Unbrotli(BaseStream stream)
    {
        using var input = new MemoryStream(stream.GetBytes().ToArray());
        using var brotli = new System.IO.Compression.BrotliStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        try
        {
            brotli.CopyTo(output);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException)
        {
            // Keep what was decoded before the damage.
        }

        return output.ToArray();
    }
}
