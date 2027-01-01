/* Copyright 2012, 2026 Mozilla Foundation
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

internal sealed class FlateStream : DecodeStream
{
    private static readonly int[] CodeLengthOrder = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
    private static readonly int[] LengthBase =
        [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    private static readonly int[] LengthExtra =
        [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
    private static readonly int[] DistanceBase =
        [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073,
            4097, 6145, 8193, 12289, 16385, 24577];
    private static readonly int[] DistanceExtra =
        [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];

    private static readonly HuffmanTable FixedLiterals = CreateFixedLiterals();
    private static readonly HuffmanTable FixedDistances = new(Enumerable.Repeat((byte)5, 30).ToArray());

    private readonly BaseStream source;
    private int codeSize;
    private int codeBuffer;

    public FlateStream(BaseStream source, int lengthHint) : base(lengthHint)
    {
        this.source = source;
        int cmf = source.GetByte(), flg = source.GetByte();
        if (cmf == -1 || flg == -1 || (cmf & 0x0f) != 8 || ((cmf << 8) + flg) % 31 != 0 || (flg & 0x20) != 0)
            throw new PdfFormatException($"Invalid header in flate stream: {cmf}, {flg}");
    }

    private sealed class HuffmanTable
    {
        public readonly int[] Codes;
        public readonly int MaxLength;

        public HuffmanTable(ReadOnlySpan<byte> lengths)
        {
            foreach (byte length in lengths) MaxLength = Math.Max(MaxLength, length);
            int size = 1 << MaxLength;
            Codes = new int[size];
            for (int length = 1, code = 0, skip = 2; length <= MaxLength; length++, code <<= 1, skip <<= 1)
            {
                for (int value = 0; value < lengths.Length; value++)
                {
                    if (lengths[value] != length) continue;
                    int reversed = 0;
                    for (int i = 0, t = code; i < length; i++, t >>= 1) reversed = (reversed << 1) | (t & 1);
                    for (int i = reversed; i < size; i += skip) Codes[i] = (length << 16) | value;
                    code++;
                }
            }
        }
    }

    private static HuffmanTable CreateFixedLiterals()
    {
        var lengths = new byte[288];
        for (int i = 0; i < 288; i++) lengths[i] = (byte)(i < 144 ? 8 : i < 256 ? 9 : i < 280 ? 7 : 8);
        return new HuffmanTable(lengths);
    }

    private int GetBits(int count)
    {
        while (codeSize < count)
        {
            int b = source.GetByte();
            if (b == -1) throw new PdfFormatException("Bad encoding in flate stream");
            codeBuffer |= b << codeSize;
            codeSize += 8;
        }

        int value = codeBuffer & ((1 << count) - 1);
        codeBuffer >>>= count;
        codeSize -= count;
        return value;
    }

    private int GetCode(HuffmanTable table)
    {
        while (codeSize < table.MaxLength)
        {
            int b = source.GetByte();
            if (b == -1) break; // What is left may still be a whole code.
            codeBuffer |= b << codeSize;
            codeSize += 8;
        }

        int code = table.Codes[codeBuffer & (table.Codes.Length - 1)];
        int length = code >> 16;
        if (length < 1 || codeSize < length) throw new PdfFormatException("Bad encoding in flate stream");
        codeBuffer >>>= length;
        codeSize -= length;
        return code & 0xffff;
    }

    protected override void ReadBlock()
    {
        try
        {
            ReadBlockCore();
        }
        catch (PdfFormatException)
        {
            AtEnd = true; // Keep what was decoded before the damage.
        }
    }

    private void ReadBlockCore()
    {
        int header = GetBits(3);
        if ((header & 1) != 0) AtEnd = true;

        HuffmanTable literals, distances;
        switch (header >> 1)
        {
            case 0:
                ReadStored();
                return;
            case 1:
                literals = FixedLiterals;
                distances = FixedDistances;
                break;
            case 2:
                ReadTables(out literals, out distances);
                break;
            default:
                throw new PdfFormatException("Unknown block type in flate stream");
        }

        while (true)
        {
            int code = GetCode(literals);
            if (code < 256)
            {
                EnsureBuffer(BufferLength + 1)[BufferLength++] = (byte)code;
                continue;
            }

            if (code == 256) return;
            code -= 257;
            if (code >= LengthBase.Length) throw new PdfFormatException("Bad length in flate stream");
            int length = LengthBase[code] + GetBits(LengthExtra[code]);
            code = GetCode(distances);
            if (code >= DistanceBase.Length) throw new PdfFormatException("Bad distance in flate stream");
            int distance = DistanceBase[code] + GetBits(DistanceExtra[code]);
            if (distance > BufferLength) throw new PdfFormatException("Bad distance in flate stream");

            var buffer = EnsureBuffer(BufferLength + length);
            if (length <= distance)
            {
                buffer.AsSpan(BufferLength - distance, length).CopyTo(buffer.AsSpan(BufferLength));
                BufferLength += length;
            }
            else
            {
                for (int i = 0; i < length; i++, BufferLength++) buffer[BufferLength] = buffer[BufferLength - distance];
            }
        }
    }

    private void ReadStored()
    {
        var header = source.GetBytes(4);
        if (header.Length < 4) throw new PdfFormatException("Bad block header in flate stream");
        int length = header[0] | (header[1] << 8);
        int check = header[2] | (header[3] << 8);
        if (check != (~length & 0xffff) && (length != 0 || check != 0))
            throw new PdfFormatException("Bad uncompressed block length in flate stream");

        codeBuffer = 0;
        codeSize = 0;
        if (length == 0)
        {
            if (source.PeekByte() == -1) AtEnd = true;
            return;
        }

        var block = source.GetBytes(length);
        block.CopyTo(EnsureBuffer(BufferLength + block.Length).AsSpan(BufferLength));
        BufferLength += block.Length;
        if (block.Length < length) AtEnd = true;
    }

    private void ReadTables(out HuffmanTable literals, out HuffmanTable distances)
    {
        int literalCount = GetBits(5) + 257, distanceCount = GetBits(5) + 1, codeLengthCount = GetBits(4) + 4;
        var codeLengthLengths = new byte[CodeLengthOrder.Length];
        for (int n = 0; n < codeLengthCount; n++) codeLengthLengths[CodeLengthOrder[n]] = (byte)GetBits(3);
        var codeLengthTable = new HuffmanTable(codeLengthLengths);

        var lengths = new byte[literalCount + distanceCount];
        byte last = 0;
        for (int i = 0; i < lengths.Length;)
        {
            int code = GetCode(codeLengthTable);
            if (code < 16)
            {
                lengths[i++] = last = (byte)code;
                continue;
            }

            int repeat;
            if (code == 16)
            {
                repeat = GetBits(2) + 3;
            }
            else
            {
                last = 0;
                repeat = code == 17 ? GetBits(3) + 3 : GetBits(7) + 11;
            }

            repeat = Math.Min(repeat, lengths.Length - i);
            lengths.AsSpan(i, repeat).Fill(last);
            i += repeat;
        }

        literals = new HuffmanTable(lengths.AsSpan(0, literalCount));
        distances = new HuffmanTable(lengths.AsSpan(literalCount));
    }
}

internal sealed class LzwStream : DecodeStream
{
    private const int MaxCodes = 4096;

    private readonly BaseStream source;
    private readonly int earlyChange;
    private readonly byte[] values = new byte[MaxCodes];
    private readonly ushort[] lengths = new ushort[MaxCodes];
    private readonly ushort[] previousCodes = new ushort[MaxCodes];
    private readonly byte[] sequence = new byte[MaxCodes + 1];
    private int sequenceLength, previousCode, codeLength = 9, nextCode = 258;
    private uint cached;
    private int cachedBits;

    public LzwStream(BaseStream source, int lengthHint, int earlyChange) : base(lengthHint)
    {
        this.source = source;
        this.earlyChange = earlyChange;
        for (int i = 0; i < 256; i++)
        {
            values[i] = (byte)i;
            lengths[i] = 1;
        }
    }

    protected override void ReadBlock()
    {
        for (int n = 0; n < 512; n++)
        {
            while (cachedBits < codeLength)
            {
                int b = source.GetByte();
                if (b == -1)
                {
                    AtEnd = true;
                    return;
                }

                cached = (cached << 8) | (uint)b;
                cachedBits += 8;
            }

            cachedBits -= codeLength;
            int code = (int)(cached >> cachedBits) & ((1 << codeLength) - 1);
            bool hasPrevious = sequenceLength > 0;

            if (code < 256)
            {
                sequence[0] = (byte)code;
                sequenceLength = 1;
            }
            else if (code == 256)
            {
                codeLength = 9;
                nextCode = 258;
                sequenceLength = 0;
                continue;
            }
            else if (code == 257)
            {
                AtEnd = true;
                return;
            }
            else if (code < nextCode)
            {
                sequenceLength = lengths[code];
                for (int j = sequenceLength - 1, q = code; j >= 0; j--, q = previousCodes[q]) sequence[j] = values[q];
            }
            else if (sequenceLength < sequence.Length)
            {
                sequence[sequenceLength++] = sequence[0];
            }

            if (hasPrevious && nextCode < MaxCodes)
            {
                previousCodes[nextCode] = (ushort)previousCode;
                lengths[nextCode] = (ushort)(lengths[previousCode] + 1);
                values[nextCode] = sequence[0];
                nextCode++;
                int next = nextCode + earlyChange;
                if ((next & (next - 1)) == 0) codeLength = Math.Min(System.Numerics.BitOperations.Log2((uint)next) + 1, 12);
            }

            previousCode = code;
            sequence.AsSpan(0, sequenceLength).CopyTo(EnsureBuffer(BufferLength + sequenceLength).AsSpan(BufferLength));
            BufferLength += sequenceLength;
        }
    }
}

internal sealed class PredictorStream : DecodeStream
{
    private readonly BaseStream source;
    private readonly bool tiff;
    private readonly int colors, bits, columns, pixelBytes, rowBytes;

    private PredictorStream(BaseStream source, int lengthHint, int predictor, Dict parameters) : base(lengthHint)
    {
        this.source = source;
        tiff = predictor == 2;
        colors = NonZero(parameters.Get("Colors"), 1);
        bits = NonZero(parameters.Get("BPC", "BitsPerComponent"), 8);
        columns = NonZero(parameters.Get("Columns"), 1);
        long row = ((long)columns * colors * bits + 7) >> 3;
        if (colors < 1 || bits is < 1 or > 16 || row is < 1 or > int.MaxValue / 2)
            throw new PdfFormatException("Invalid predictor parameters");
        pixelBytes = (colors * bits + 7) >> 3;
        rowBytes = (int)row;
    }

    private static int NonZero(object? value, int fallback) => value is int i && i != 0 ? i : fallback;

    /// <summary>Wraps a stream, unless the parameters ask for no prediction.</summary>
    public static BaseStream Create(BaseStream source, int lengthHint, Dict? parameters)
    {
        int predictor = parameters is null ? 1 : NonZero(parameters.Get("Predictor"), 1);
        if (predictor <= 1) return source;
        if (predictor != 2 && predictor is < 10 or > 15) throw new PdfFormatException($"Unsupported predictor: {predictor}");
        return new PredictorStream(source, lengthHint, predictor, parameters!);
    }

    protected override void ReadBlock()
    {
        int filter = tiff ? 0 : source.GetByte();
        var raw = source.GetBytes(rowBytes);
        if (raw.Length == 0)
        {
            AtEnd = true;
            return;
        }

        var buffer = EnsureBuffer(BufferLength + rowBytes);
        var row = buffer.AsSpan(BufferLength, rowBytes);
        // A short last row is padded with zeros.
        row.Clear();
        raw.CopyTo(row);

        if (tiff)
        {
            DecodeTiff(row);
        }
        else
        {
            var previous = BufferLength >= rowBytes ? buffer.AsSpan(BufferLength - rowBytes, rowBytes) : new byte[rowBytes];
            DecodePng(filter, row, previous);
        }

        BufferLength += rowBytes;
    }

    private void DecodePng(int filter, Span<byte> row, ReadOnlySpan<byte> previous)
    {
        switch (filter)
        {
            case 0:
                break;
            case 1:
                for (int i = pixelBytes; i < row.Length; i++) row[i] += row[i - pixelBytes];
                break;
            case 2:
                for (int i = 0; i < row.Length; i++) row[i] += previous[i];
                break;
            case 3:
                for (int i = 0; i < row.Length; i++)
                    row[i] += (byte)((previous[i] + (i < pixelBytes ? 0 : row[i - pixelBytes])) >> 1);
                break;
            case 4:
                for (int i = 0; i < row.Length; i++)
                {
                    int left = i < pixelBytes ? 0 : row[i - pixelBytes], up = previous[i];
                    int upLeft = i < pixelBytes ? 0 : previous[i - pixelBytes];
                    int p = left + up - upLeft;
                    int pa = Math.Abs(p - left), pb = Math.Abs(p - up), pc = Math.Abs(p - upLeft);
                    row[i] += (byte)(pa <= pb && pa <= pc ? left : pb <= pc ? up : upLeft);
                }

                break;
            default:
                throw new PdfFormatException($"Unsupported predictor: {filter}");
        }
    }

    private void DecodeTiff(Span<byte> row)
    {
        if (bits == 8)
        {
            for (int i = colors; i < row.Length; i++) row[i] += row[i - colors];
        }
        else if (bits == 16)
        {
            int pixel = colors * 2;
            for (int i = pixel; i + 1 < row.Length; i += 2)
            {
                int sum = (row[i] << 8) + row[i + 1] + (row[i - pixel] << 8) + row[i - pixel + 1];
                row[i] = (byte)(sum >> 8);
                row[i + 1] = (byte)sum;
            }
        }
        else
        {
            var components = new int[colors];
            int mask = (1 << bits) - 1, inBuffer = 0, inBits = 0, outBuffer = 0, outBits = 0, read = 0, write = 0;
            for (int i = 0; i < columns; i++)
            {
                for (int c = 0; c < colors; c++)
                {
                    while (inBits < bits)
                    {
                        inBuffer = (inBuffer << 8) | row[read++];
                        inBits += 8;
                    }

                    components[c] = (components[c] + (inBuffer >> (inBits - bits))) & mask;
                    inBits -= bits;
                    outBuffer = (outBuffer << bits) | components[c];
                    outBits += bits;
                    while (outBits >= 8)
                    {
                        row[write++] = (byte)(outBuffer >> (outBits - 8));
                        outBits -= 8;
                    }
                }
            }

            if (outBits > 0) row[write] = (byte)(outBuffer << (8 - outBits));
        }
    }
}

internal sealed class Ascii85Stream(BaseStream source, int lengthHint) : DecodeStream(lengthHint / 5 * 4)
{
    private int NextByte()
    {
        int c;
        do c = source.GetByte(); while (Lexer.IsWhiteSpace(c));
        return c;
    }

    protected override void ReadBlock()
    {
        int c = NextByte();
        if (c is -1 or '~')
        {
            AtEnd = true;
            return;
        }

        var buffer = EnsureBuffer(BufferLength + 4);
        if (c == 'z')
        {
            buffer.AsSpan(BufferLength, 4).Clear();
            BufferLength += 4;
            return;
        }

        uint value = (uint)(c - 0x21);
        int count = 1;
        for (; count < 5; count++)
        {
            c = NextByte();
            if (c is -1 or '~') break;
            value = value * 85 + (uint)(c - 0x21);
        }

        if (count < 5)
        {
            AtEnd = true;
            for (int i = count; i < 5; i++) value = value * 85 + 84;
        }

        for (int i = 0; i < count - 1; i++) buffer[BufferLength++] = (byte)(value >> (24 - 8 * i));
    }
}

internal sealed class AsciiHexStream(BaseStream source, int lengthHint) : DecodeStream(lengthHint / 2)
{
    protected override void ReadBlock()
    {
        int first = -1;
        while (true)
        {
            int ch = source.GetByte();
            if (ch is -1 or '>')
            {
                AtEnd = true;
                if (first >= 0) EnsureBuffer(BufferLength + 1)[BufferLength++] = (byte)(first << 4);
                return;
            }

            int digit = Lexer.ToHexDigit(ch);
            if (digit < 0) continue;
            if (first < 0)
            {
                first = digit;
                continue;
            }

            EnsureBuffer(BufferLength + 1)[BufferLength++] = (byte)((first << 4) | digit);
            return;
        }
    }
}

internal sealed class RunLengthStream(BaseStream source, int lengthHint) : DecodeStream(lengthHint)
{
    protected override void ReadBlock()
    {
        int n = source.GetByte(), value = source.GetByte();
        if (n is -1 or 128 || value == -1)
        {
            AtEnd = true;
            return;
        }

        if (n < 128)
        {
            EnsureBuffer(BufferLength + n + 1)[BufferLength++] = (byte)value;
            var copy = source.GetBytes(n);
            copy.CopyTo(Buffer.AsSpan(BufferLength));
            BufferLength += copy.Length;
        }
        else
        {
            n = 257 - n;
            EnsureBuffer(BufferLength + n).AsSpan(BufferLength, n).Fill((byte)value);
            BufferLength += n;
        }
    }
}

/// <summary>A whole stream decoded in one go, the first time it is read.</summary>
internal sealed class DeferredStream(Func<byte[]> decode, int lengthHint) : DecodeStream(lengthHint)
{
    protected override void ReadBlock()
    {
        Buffer = decode();
        BufferLength = Buffer.Length;
        AtEnd = true;
    }
}

internal enum ImageCodec { Jpeg, Jpeg2000, CcittFax, Jbig2 }

/// <summary>Image data that is still compressed. Reading it gives the compressed bytes.</summary>
internal sealed class EncodedImageStream(BaseStream source, ImageCodec codec, Dict? parameters, int lengthHint)
    : DecodeStream(lengthHint)
{
    public ImageCodec Codec => codec;
    public Dict? Parameters => parameters;
    public override bool IsImageStream => true;

    protected override void ReadBlock()
    {
        Buffer = source.GetBytes().ToArray();
        BufferLength = Buffer.Length;
        AtEnd = true;
    }
}
