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
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Images;

/// <summary>Decodes JBIG2 images, as they are embedded in PDF files.</summary>
internal sealed class Jbig2Decoder
{
    private const long MaxPixels = 1L << 28;

    /// <summary>A bitmap with one byte for each pixel.</summary>
    private sealed class Bitmap
    {
        public readonly int Width, Height;
        public readonly byte[] Pixels;

        public Bitmap(int width, int height, int value = 0)
        {
            if (width < 0 || height < 0 || (long)width * height > MaxPixels) throw new PdfFormatException("Invalid JBIG2 bitmap size");
            (Width, Height) = (width, height);
            Pixels = new byte[width * height];
            if (value != 0) Pixels.AsSpan().Fill(1);
        }

        public Span<byte> Row(int y) => Pixels.AsSpan(y * Width, Width);
        public int Get(int x, int y) => x >= 0 && x < Width && y >= 0 && y < Height ? Pixels[y * Width + x] : 0;

        public Bitmap Slice(int x, int width)
        {
            var result = new Bitmap(width, Height);
            for (int y = 0; y < Height; y++) Row(y).Slice(x, width).CopyTo(result.Row(y));
            return result;
        }

        /// <summary>Combines another bitmap into this one. The operators are or, and, xor, xnor and replace.</summary>
        public void Draw(Bitmap source, long left, long top, int combination)
        {
            long firstX = Math.Max(0, -left), lastX = Math.Min(source.Width, Width - left);
            for (long y = Math.Max(0, -top); y < Math.Min(source.Height, Height - top) && firstX < lastX; y++)
            {
                var from = source.Row((int)y)[(int)firstX..(int)lastX];
                var to = Row((int)(y + top)).Slice((int)(left + firstX), from.Length);
                switch (combination)
                {
                    case 0: for (int i = 0; i < to.Length; i++) to[i] |= from[i]; break;
                    case 1: for (int i = 0; i < to.Length; i++) to[i] &= from[i]; break;
                    case 2: for (int i = 0; i < to.Length; i++) to[i] ^= from[i]; break;
                    case 3: for (int i = 0; i < to.Length; i++) to[i] = (byte)(1 ^ to[i] ^ from[i]); break;
                    default: from.CopyTo(to); break;
                }
            }
        }
    }

    /// <summary>The arithmetic decoder for a segment, and what it has learned.</summary>
    private sealed class DecodingContext(byte[] data, int start, int end)
    {
        private readonly Dictionary<string, byte[]> contexts = new();
        private ArithmeticDecoder? decoder;

        public byte[] Data => data;
        public int Start => start;
        public int End => end;
        public ArithmeticDecoder Decoder => decoder ??= new ArithmeticDecoder(data, start, end);

        public byte[] GetContexts(string name, int size = 1 << 16)
        {
            if (!contexts.TryGetValue(name, out var found)) contexts[name] = found = new byte[size];
            return found;
        }

        /// <summary>Starts decoding somewhere else, and keeps what was learned about refinement.</summary>
        public DecodingContext Restart(int position)
        {
            var result = new DecodingContext(data, position, end);
            result.contexts["GR"] = GetContexts("GR");
            return result;
        }

        /// <summary>Annex A.2. Null is the out-of-band value.</summary>
        public int? ReadInteger(string procedure)
        {
            var states = GetContexts(procedure, 512);
            int previous = 1;
            long ReadBits(int length)
            {
                long v = 0;
                for (int i = 0; i < length; i++)
                {
                    int bit = Decoder.ReadBit(states, previous);
                    previous = previous < 256 ? (previous << 1) | bit : (((previous << 1) | bit) & 511) | 256;
                    v = (v << 1) | (uint)bit;
                }

                return v;
            }

            bool negative = ReadBits(1) != 0;
            long value = ReadBits(1) == 0 ? ReadBits(2)
                : ReadBits(1) == 0 ? ReadBits(4) + 4
                : ReadBits(1) == 0 ? ReadBits(6) + 20
                : ReadBits(1) == 0 ? ReadBits(8) + 84
                : ReadBits(1) == 0 ? ReadBits(12) + 340 : ReadBits(32) + 4436;
            if (negative && value == 0) return null;
            return value <= int.MaxValue ? (int)(negative ? -value : value) : null;
        }

        /// <summary>Annex A.3.</summary>
        public int ReadSymbolId(int length)
        {
            if (length > 24) throw new PdfFormatException("Too many JBIG2 symbols");
            var states = GetContexts("IAID", 1 << (length + 1));
            int previous = 1;
            for (int i = 0; i < length; i++) previous = (previous << 1) | Decoder.ReadBit(states, previous);
            return previous - (1 << length);
        }
    }

    private readonly record struct Offset(int X, int Y);

    private static readonly Offset[][] CodingTemplates =
    [
        [new(-1, -2), new(0, -2), new(1, -2), new(-2, -1), new(-1, -1), new(0, -1), new(1, -1), new(2, -1), new(-4, 0), new(-3, 0), new(-2, 0), new(-1, 0)],
        [new(-1, -2), new(0, -2), new(1, -2), new(2, -2), new(-2, -1), new(-1, -1), new(0, -1), new(1, -1), new(2, -1), new(-3, 0), new(-2, 0), new(-1, 0)],
        [new(-1, -2), new(0, -2), new(1, -2), new(-2, -1), new(-1, -1), new(0, -1), new(1, -1), new(-2, 0), new(-1, 0)],
        [new(-3, -1), new(-2, -1), new(-1, -1), new(0, -1), new(1, -1), new(-4, 0), new(-3, 0), new(-2, 0), new(-1, 0)]
    ];

    private static readonly (Offset[] Coding, Offset[] Reference)[] RefinementTemplates =
    [
        ([new(0, -1), new(1, -1), new(-1, 0)],
            [new(0, -1), new(1, -1), new(-1, 0), new(0, 0), new(1, 0), new(-1, 1), new(0, 1), new(1, 1)]),
        ([new(-1, -1), new(0, -1), new(1, -1), new(-1, 0)],
            [new(0, -1), new(-1, 0), new(0, 0), new(1, 0), new(0, 1), new(1, 1)])
    ];

    private static readonly int[] PredictionContexts = [0x9b25, 0x0795, 0x00e5, 0x0195];
    private static readonly int[] RefinementPredictionContexts = [0x0020, 0x0008];
    private static readonly Offset[] DefaultAt = [new(3, -1), new(-3, -1), new(2, -2), new(-2, -2)];

    private readonly Dictionary<uint, List<Bitmap>> symbols = new();
    private readonly Dictionary<uint, List<Bitmap>> patterns = new();
    private readonly Dictionary<uint, Jbig2Huffman> tables = new();
    private readonly Dictionary<uint, Bitmap> regions = new();
    private Bitmap? page;
    private int pageOperator;
    private bool canOverrideOperator;

    /// <summary>Decodes an image into rows of 1-bit pixels, in which zero is black.</summary>
    public static RawImage Decode(byte[] data, byte[]? globals)
    {
        var decoder = new Jbig2Decoder();
        if (globals is not null) decoder.ReadSegments(globals);
        decoder.ReadSegments(data);
        var page = decoder.page ?? throw new PdfFormatException("JBIG2 image has no page");
        int stride = (page.Width + 7) / 8;
        var packed = new byte[stride * page.Height];
        for (int y = 0; y < page.Height; y++)
        {
            var row = page.Row(y);
            for (int x = 0; x < row.Length; x++)
                if (row[x] == 0) packed[y * stride + (x >> 3)] |= (byte)(0x80 >> (x & 7));
        }

        return new RawImage(page.Width, page.Height, 1, 1, packed);
    }

    private static uint U32(byte[] data, int position) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
    private static int U16(byte[] data, int position) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position));
    private static int Size(uint value) => value <= 1 << 20 ? (int)value : throw new PdfFormatException("Invalid JBIG2 size");
    private static int Log2(int value)
    {
        int result = 0;
        while (1L << result < value) result++;
        return result;
    }

    private void ReadSegments(byte[] data)
    {
        int position = 0;
        while (position + 11 <= data.Length)
        {
            uint number = U32(data, position);
            int flags = data[position + 4], type = flags & 0x3f, referredFlags = data[position + 5], count = referredFlags >> 5;
            position += 6;
            if (count == 7)
            {
                count = (int)(U32(data, position - 1) & 0x1fffffff);
                position += 3 + (count + 8) / 8;
            }

            int size = number <= 256 ? 1 : number <= 65536 ? 2 : 4;
            if ((long)count * size > data.Length - position) throw new PdfFormatException("Invalid JBIG2 segment");
            var referred = new uint[count];
            for (int i = 0; i < count; i++, position += size)
                referred[i] = size == 1 ? data[position] : size == 2 ? (uint)U16(data, position) : U32(data, position);
            position += (flags & 0x40) != 0 ? 4 : 1;
            uint length = U32(data, position);
            position += 4;
            int end;
            if (length == uint.MaxValue)
            {
                end = type is 36 or 38 or 39 ? FindEnd(data, position) : throw new PdfFormatException("Unknown JBIG2 segment length");
            }
            else
            {
                end = (int)Math.Min(data.Length, position + (long)length);
            }

            ReadSegment(type, number, referred, data, position, end);
            position = end;
            if (type == 51) break;
        }
    }

    private static int FindEnd(byte[] data, int position)
    {
        // The data ends with a marker and the number of rows.
        bool mmr = (data[position + 17] & 1) != 0;
        byte[] pattern = [mmr ? (byte)0 : (byte)0xff, mmr ? (byte)0 : (byte)0xac, .. data.AsSpan(position + 4, 4)];
        int found = data.AsSpan(position).IndexOf(pattern);
        return found >= 0 ? position + found + pattern.Length : throw new PdfFormatException("End of JBIG2 segment was not found");
    }

    private readonly record struct Region(int Width, int Height, uint X, uint Y, int Operator);

    private static Region ReadRegion(byte[] data, ref int position)
    {
        var region = new Region(Size(U32(data, position)), Size(U32(data, position + 4)), U32(data, position + 8), U32(data, position + 12),
            data[position + 16] & 7);
        position += 17;
        return region;
    }

    private static Offset[] ReadOffsets(byte[] data, ref int position, int count)
    {
        var result = new Offset[count];
        for (int i = 0; i < count; i++, position += 2) result[i] = new Offset((sbyte)data[position], (sbyte)data[position + 1]);
        return result;
    }

    private void FinishRegion(int type, uint number, Region region, Bitmap bitmap)
    {
        // Intermediate regions are only used by others.
        if (type is 4 or 20 or 36 or 40)
        {
            regions[number] = bitmap;
            return;
        }

        if (page is null) throw new PdfFormatException("JBIG2 region comes before its page");
        page.Draw(bitmap, region.X, region.Y, canOverrideOperator ? region.Operator : pageOperator);
    }

    private void ReadSegment(int type, uint number, uint[] referred, byte[] data, int position, int end)
    {
        switch (type)
        {
            case 0:
                symbols[number] = ReadSymbolDictionary(referred, data, position, end);
                break;
            case 4 or 6 or 7:
                ReadTextRegion(type, number, referred, data, position, end);
                break;
            case 16:
            {
                int flags = data[position], width = data[position + 1], height = data[position + 2];
                int last = Size(U32(data, position + 3)), template = (flags >> 1) & 3;
                var at = new[] { new Offset(-width, 0) }.Concat(template == 0 ? DefaultAt[1..] : []).ToArray();
                var all = DecodeBitmap((flags & 1) != 0, checked((last + 1) * width), height, template, false, null, at,
                    new DecodingContext(data, position + 7, end));
                patterns[number] = Enumerable.Range(0, last + 1).Select(i => all.Slice(i * width, width)).ToList();
                break;
            }
            case 20 or 22 or 23:
                ReadHalftoneRegion(type, number, referred, data, position, end);
                break;
            case 36 or 38 or 39:
            {
                var region = ReadRegion(data, ref position);
                int flags = data[position++], template = (flags >> 1) & 3;
                bool mmr = (flags & 1) != 0;
                var at = mmr ? [] : ReadOffsets(data, ref position, template == 0 ? 4 : 1);
                FinishRegion(type, number, region, DecodeBitmap(mmr, region.Width, region.Height, template, (flags & 8) != 0, null, at,
                    new DecodingContext(data, position, end)));
                break;
            }
            case 40 or 42 or 43:
            {
                var region = ReadRegion(data, ref position);
                int flags = data[position++], template = flags & 1;
                var at = template == 0 ? ReadOffsets(data, ref position, 2) : [];
                // Without another region, it is the page itself that is refined.
                var other = referred.Where(regions.ContainsKey).Select(n => regions[n]).FirstOrDefault();
                if (other is null && page is null) throw new PdfFormatException("JBIG2 region has nothing to refine");
                FinishRegion(type, number, region, DecodeRefinement(region.Width, region.Height, template, other ?? page!,
                    other is null ? -(int)region.X : 0, other is null ? -(int)region.Y : 0,
                    (flags & 2) != 0, at, new DecodingContext(data, position, end)));
                break;
            }
            case 48:
            {
                uint height = U32(data, position + 4);
                int flags = data[position + 16];
                // The height may only be known at the end, so make room for the largest region that follows.
                int rows = height == uint.MaxValue ? FindHeight(data, end) : Size(height);
                page = new Bitmap(Size(U32(data, position)), rows, (flags >> 2) & 1);
                pageOperator = (flags >> 3) & 3;
                canOverrideOperator = (flags & 64) != 0;
                break;
            }
            case 53:
                tables[number] = Jbig2Huffman.Read(data, position, end);
                break;
            case 49 or 50 or 51 or 52 or 62:
                break;
            default:
                throw new NotSupportedException($"JBIG2 segment type {type} is not supported");
        }
    }

    // End of stripe segments hold the number of the last row so far.
    private static int FindHeight(byte[] data, int position)
    {
        int height = 0;
        for (int i = position; i + 15 <= data.Length; i++)
            if ((data[i + 4] & 0x3f) == 50 && data[i + 5] == 0 && U32(data, i + 7) == 4) height = (int)Math.Max(height, Math.Min(1 << 20, U32(data, i + 11) + 1L));
        return height > 0 ? height : throw new PdfFormatException("JBIG2 page height is unknown");
    }

    private static Bitmap DecodeBitmap(bool mmr, int width, int height, int templateIndex, bool prediction, Bitmap? skip, Offset[] at,
        DecodingContext context)
    {
        if (mmr) return DecodeMmr(new Jbig2Reader(context.Data, context.Start, context.End), context.End, width, height, false);

        var decoder = context.Decoder;
        var states = context.GetContexts("GB");
        var bitmap = new Bitmap(width, height);
        if (width == 0) return bitmap;
        bool simple = templateIndex == 0 && skip is null && at.AsSpan().SequenceEqual(DefaultAt);
        // The pixels in reading order make up the context, with the nearest one in the lowest bit.
        var template = CodingTemplates[templateIndex].Concat(at).OrderBy(o => o.Y).ThenBy(o => o.X).ToArray();
        // Pixels whose right neighbour is also used can be shifted along instead of being read again.
        int reuse = 0;
        var changing = new List<(Offset Offset, int Bit)>();
        for (int k = 0; k < template.Length; k++)
        {
            int bit = 1 << (template.Length - 1 - k);
            if (k < template.Length - 1 && template[k].Y == template[k + 1].Y && template[k].X == template[k + 1].X - 1) reuse |= bit;
            else changing.Add((template[k], bit));
        }

        var changes = changing.ToArray();
        int left = -Math.Min(0, template.Min(o => o.X)), right = width - Math.Max(0, template.Max(o => o.X)), top = -template.Min(o => o.Y);
        int typical = 0;
        var pixels = bitmap.Pixels;
        for (int y = 0, start = 0; y < height; y++, start += width)
        {
            if (prediction)
            {
                typical ^= decoder.ReadBit(states, PredictionContexts[templateIndex]);
                if (typical != 0)
                {
                    if (y > 0) bitmap.Row(y - 1).CopyTo(bitmap.Row(y));
                    continue;
                }
            }

            int label = 0;
            if (simple)
            {
                int above1 = start - width, above2 = above1 - width;
                int One(int x) => y >= 1 && x < width ? pixels[above1 + x] : 0;
                int Two(int x) => y >= 2 && x < width ? pixels[above2 + x] : 0;
                label = (Two(0) << 13) | (Two(1) << 12) | (Two(2) << 11) | (One(0) << 7) | (One(1) << 6) | (One(2) << 5) | (One(3) << 4);
                for (int x = 0; x < width; x++)
                {
                    int pixel = pixels[start + x] = (byte)decoder.ReadBit(states, label);
                    label = ((label & 0x7bf7) << 1) | (Two(x + 3) << 11) | (One(x + 4) << 4) | pixel;
                }

                continue;
            }

            for (int x = 0; x < width; x++)
            {
                if (skip is not null && skip.Get(x, y) != 0) continue;
                if (x > left && x < right && y >= top && skip is null)
                {
                    label = (label << 1) & reuse;
                    foreach (var (offset, bit) in changes)
                        if (pixels[start + offset.Y * width + x + offset.X] != 0) label |= bit;
                }
                else
                {
                    label = 0;
                    foreach (var offset in template) label = (label << 1) | bitmap.Get(x + offset.X, y + offset.Y);
                }

                pixels[start + x] = (byte)decoder.ReadBit(states, label);
            }
        }

        return bitmap;
    }

    private static Bitmap DecodeMmr(Jbig2Reader reader, int end, int width, int height, bool endOfBlock)
    {
        var bitmap = new Bitmap(width, height);
        if (width == 0) return bitmap;
        var decoder = new CcittDecoder(reader.Data, reader.Position, end,
            new CcittOptions { K = -1, Columns = width, Rows = height, BlackIs1 = true, EndOfBlock = endOfBlock });
        bool finished = false;
        for (int y = 0; y < height; y++)
        {
            var row = bitmap.Row(y);
            int current = 0;
            for (int x = 0; x < width; x++)
            {
                if ((x & 7) == 0 && (current = decoder.ReadByte()) < 0)
                {
                    current = 0;
                    finished = true;
                }

                row[x] = (byte)((current >> (7 - (x & 7))) & 1);
            }
        }

        for (int i = 0; i < 5 && endOfBlock && !finished; i++)
            if (decoder.ReadByte() < 0) break;
        reader.Position = decoder.Position;
        reader.Align();
        return bitmap;
    }

    private static Bitmap DecodeRefinement(int width, int height, int templateIndex, Bitmap reference, int offsetX, int offsetY,
        bool prediction, Offset[] at, DecodingContext context)
    {
        var (coding, from) = RefinementTemplates[templateIndex];
        if (templateIndex == 0)
        {
            coding = [.. coding, at[0]];
            from = [.. from, at[1]];
        }

        var bitmap = new Bitmap(width, height);
        var decoder = context.Decoder;
        var states = context.GetContexts("GR");
        int typical = 0;
        for (int y = 0; y < height; y++)
        {
            if (prediction) typical ^= decoder.ReadBit(states, RefinementPredictionContexts[templateIndex]);
            var row = bitmap.Row(y);
            for (int x = 0; x < width; x++)
            {
                int rx = x - offsetX, ry = y - offsetY;
                if (typical != 0)
                {
                    // Where the reference is all one color, so is this.
                    int sum = 0;
                    for (int j = -1; j <= 1; j++)
                        for (int i = -1; i <= 1; i++) sum += reference.Get(rx + i, ry + j);
                    if (sum is 0 or 9)
                    {
                        row[x] = (byte)(sum / 9);
                        continue;
                    }
                }

                int label = 0;
                foreach (var offset in coding) label = (label << 1) | bitmap.Get(x + offset.X, y + offset.Y);
                foreach (var offset in from) label = (label << 1) | reference.Get(rx + offset.X, ry + offset.Y);
                row[x] = (byte)decoder.ReadBit(states, label);
            }
        }

        return bitmap;
    }

    private List<Bitmap> GetSymbols(uint[] referred) =>
        referred.Where(symbols.ContainsKey).SelectMany(n => symbols[n]).ToList();

    private Func<Jbig2Huffman> CustomTables(uint[] referred)
    {
        var found = new Queue<Jbig2Huffman>(referred.Where(tables.ContainsKey).Select(n => tables[n]));
        return () => found.TryDequeue(out var table) ? table : throw new PdfFormatException("Missing JBIG2 Huffman table");
    }

    private List<Bitmap> ReadSymbolDictionary(uint[] referred, byte[] data, int position, int end)
    {
        int flags = U16(data, position);
        position += 2;
        bool huffman = (flags & 1) != 0, refinement = (flags & 2) != 0;
        int template = (flags >> 10) & 3, refinementTemplate = (flags >> 12) & 1;
        var at = huffman ? [] : ReadOffsets(data, ref position, template == 0 ? 4 : 1);
        var refinementAt = refinement && refinementTemplate == 0 ? ReadOffsets(data, ref position, 2) : [];
        int newCount = Size(U32(data, position + 4));
        position += 8;

        var all = GetSymbols(referred);
        int inputCount = all.Count, total = inputCount + newCount, codeLength = Log2(total);
        var context = new DecodingContext(data, position, end);
        var reader = new Jbig2Reader(data, position, end);
        Jbig2Huffman? heights = null, widths = null, sizes = null, instanceCounts = null;
        if (huffman)
        {
            var custom = CustomTables(referred);
            heights = ((flags >> 2) & 3) is < 2 and var h ? Jbig2Huffman.GetStandard(h + 4) : custom();
            widths = ((flags >> 4) & 3) is < 2 and var w ? Jbig2Huffman.GetStandard(w + 2) : custom();
            sizes = (flags & 64) == 0 ? Jbig2Huffman.GetStandard(1) : custom();
            instanceCounts = (flags & 128) == 0 ? Jbig2Huffman.GetStandard(1) : custom();
        }

        int height = 0;
        while (all.Count < total)
        {
            height += (huffman ? heights!.Decode(reader) : context.ReadInteger("IADH")) ?? throw new PdfFormatException("Invalid JBIG2 symbol height");
            int width = 0, totalWidth = 0;
            var classWidths = new List<int>();
            while ((huffman ? widths!.Decode(reader) : context.ReadInteger("IADW")) is { } delta)
            {
                if (all.Count + classWidths.Count >= total) throw new PdfFormatException("Too many JBIG2 symbols");
                width += delta;
                totalWidth += width;
                if (huffman && !refinement)
                {
                    classWidths.Add(width);
                }
                else if (!refinement)
                {
                    all.Add(DecodeBitmap(false, width, height, template, false, null, at, context));
                }
                else
                {
                    int instances = (huffman ? instanceCounts!.Decode(reader) : context.ReadInteger("IAAI")) ?? 0;
                    if (instances > 1)
                    {
                        var region = new TextRegion { Refinement = true, RefinementTemplate = refinementTemplate, RefinementAt = refinementAt,
                            Instances = instances, CodeLength = codeLength, Corner = 1 };
                        if (huffman)
                        {
                            // Symbol numbers have codes of one length here, and the tables are fixed.
                            region.Huffman = true;
                            region.SymbolIds = Jbig2Huffman.FromLengths(Enumerable.Repeat(Math.Max(1, codeLength), total));
                            (region.FirstS, region.DeltaS, region.DeltaT) = (Jbig2Huffman.GetStandard(6), Jbig2Huffman.GetStandard(8), Jbig2Huffman.GetStandard(11));
                            region.RefinedWidth = region.RefinedHeight = region.RefinedX = region.RefinedY = Jbig2Huffman.GetStandard(15);
                            region.RefinedSize = Jbig2Huffman.GetStandard(1);
                        }

                        all.Add(DecodeTextRegion(region, width, height, all, context, huffman ? reader : null));
                    }
                    else
                    {
                        var offsets = Jbig2Huffman.GetStandard(15);
                        int id = huffman ? reader.ReadBits(Math.Max(1, codeLength)) : context.ReadSymbolId(codeLength);
                        int dx = (huffman ? offsets.Decode(reader) : context.ReadInteger("IARDX")) ?? 0;
                        int dy = (huffman ? offsets.Decode(reader) : context.ReadInteger("IARDY")) ?? 0;
                        int next = 0;
                        var source = context;
                        if (huffman)
                        {
                            next = Jbig2Huffman.GetStandard(1).Decode(reader) ?? 0;
                            reader.Align();
                            next += reader.Position;
                            source = context.Restart(reader.Position);
                        }

                        if (id >= all.Count) throw new PdfFormatException("Unknown JBIG2 symbol");
                        all.Add(DecodeRefinement(width, height, refinementTemplate, all[id], dx, dy, false, refinementAt, source));
                        if (huffman)
                        {
                            reader.Position = next;
                            reader.Align();
                        }
                    }
                }
            }

            if (!huffman || refinement) continue;
            // All symbols of this height are in one bitmap, side by side.
            int size = sizes!.Decode(reader) ?? 0;
            reader.Align();
            Bitmap together;
            if (size == 0)
            {
                together = new Bitmap(totalWidth, height);
                for (int y = 0; y < height; y++)
                {
                    var row = together.Row(y);
                    for (int x = 0; x < row.Length; x++) row[x] = (byte)reader.ReadBit();
                    reader.Align();
                }
            }
            else
            {
                int next = reader.Position + size;
                together = DecodeMmr(reader, Math.Min(next, end), totalWidth, height, false);
                reader.Position = next;
                reader.Align();
            }

            int left = 0;
            foreach (int w in classWidths)
            {
                all.Add(together.Slice(left, w));
                left += w;
            }
        }

        var exported = new List<Bitmap>();
        bool export = false;
        for (int i = 0, idle = 0; i < total; export = !export)
        {
            int run = (huffman ? Jbig2Huffman.GetStandard(1).Decode(reader) : context.ReadInteger("IAEX")) ?? 0;
            idle = run == 0 ? idle + 1 : 0;
            if (run < 0 || run > total - i || idle > 4) throw new PdfFormatException("Invalid JBIG2 export flags");
            if (export) exported.AddRange(all.GetRange(i, run));
            i += run;
        }

        return exported;
    }

    private sealed class TextRegion
    {
        public bool Huffman, Refinement, Transposed;
        public int LogStrips, Corner, Operator, DefaultPixel, SOffset, RefinementTemplate, Instances, CodeLength;
        public Offset[] RefinementAt = [];
        public Jbig2Huffman? FirstS, DeltaS, DeltaT, SymbolIds, RefinedWidth, RefinedHeight, RefinedX, RefinedY, RefinedSize;
    }

    private void ReadTextRegion(int type, uint number, uint[] referred, byte[] data, int position, int end)
    {
        var info = ReadRegion(data, ref position);
        int flags = U16(data, position);
        position += 2;
        var region = new TextRegion
        {
            Huffman = (flags & 1) != 0, Refinement = (flags & 2) != 0, LogStrips = (flags >> 2) & 3, Corner = (flags >> 4) & 3,
            Transposed = (flags & 64) != 0, Operator = (flags >> 7) & 3, DefaultPixel = (flags >> 9) & 1, SOffset = (flags << 17) >> 27,
            RefinementTemplate = (flags >> 15) & 1
        };
        int huffmanFlags = 0;
        if (region.Huffman)
        {
            huffmanFlags = U16(data, position);
            position += 2;
        }

        if (region.Refinement && region.RefinementTemplate == 0) region.RefinementAt = ReadOffsets(data, ref position, 2);
        region.Instances = Size(U32(data, position));
        position += 4;

        var input = GetSymbols(referred);
        region.CodeLength = Log2(input.Count);
        Jbig2Reader? reader = null;
        if (region.Huffman)
        {
            reader = new Jbig2Reader(data, position, end);
            region.SymbolIds = ReadSymbolIdTable(reader, input.Count);
            var custom = CustomTables(referred);
            region.FirstS = (huffmanFlags & 3) is < 2 and var s ? Jbig2Huffman.GetStandard(s + 6) : custom();
            region.DeltaS = ((huffmanFlags >> 2) & 3) is < 3 and var ds ? Jbig2Huffman.GetStandard(ds + 8) : custom();
            region.DeltaT = ((huffmanFlags >> 4) & 3) is < 3 and var dt ? Jbig2Huffman.GetStandard(dt + 11) : custom();
            Jbig2Huffman Refined(int shift) => ((huffmanFlags >> shift) & 3) is < 2 and var r ? Jbig2Huffman.GetStandard(r + 14) : custom();
            region.RefinedWidth = Refined(6);
            region.RefinedHeight = Refined(8);
            region.RefinedX = Refined(10);
            region.RefinedY = Refined(12);
            region.RefinedSize = (huffmanFlags & 0x4000) == 0 ? Jbig2Huffman.GetStandard(1) : custom();
        }

        FinishRegion(type, number, info, DecodeTextRegion(region, info.Width, info.Height, input, new DecodingContext(data, position, end), reader));
    }

    private static Jbig2Huffman ReadSymbolIdTable(Jbig2Reader reader, int count)
    {
        var runs = Jbig2Huffman.FromLengths(Enumerable.Range(0, 35).Select(_ => reader.ReadBits(4)).ToArray());
        var lengths = new List<int>();
        while (lengths.Count < count)
        {
            int code = runs.Decode(reader) ?? 0;
            if (code < 32)
            {
                lengths.Add(code);
                continue;
            }

            if (code == 32 && lengths.Count == 0) throw new PdfFormatException("Invalid JBIG2 symbol codes");
            int value = code == 32 ? lengths[^1] : 0;
            int repeat = code switch { 32 => reader.ReadBits(2) + 3, 33 => reader.ReadBits(3) + 3, _ => reader.ReadBits(7) + 11 };
            lengths.AddRange(Enumerable.Repeat(value, repeat));
        }

        reader.Align();
        return Jbig2Huffman.FromLengths(lengths);
    }

    private static Bitmap DecodeTextRegion(TextRegion region, int width, int height, List<Bitmap> input, DecodingContext context, Jbig2Reader? reader)
    {
        var bitmap = new Bitmap(width, height, region.DefaultPixel);
        int? Read(Jbig2Huffman? table, string procedure) => reader is not null ? table!.Decode(reader) : context.ReadInteger(procedure);
        int Need(int? value) => value ?? throw new PdfFormatException("Invalid JBIG2 text region");

        int strips = 1 << region.LogStrips;
        int stripT = -Need(Read(region.DeltaT, "IADT")), firstS = 0;
        for (int i = 0; i < region.Instances;)
        {
            stripT += Need(Read(region.DeltaT, "IADT"));
            firstS += Need(Read(region.FirstS, "IAFS"));
            int s = firstS;
            while (true)
            {
                int t = strips * stripT;
                if (strips > 1) t += reader is not null ? reader.ReadBits(region.LogStrips) : Need(context.ReadInteger("IAIT"));
                int id = reader is not null ? Need(region.SymbolIds!.Decode(reader)) : context.ReadSymbolId(region.CodeLength);
                if (id >= input.Count) throw new PdfFormatException("Unknown JBIG2 symbol");
                var symbol = input[id];
                if (region.Refinement && (reader?.ReadBit() ?? Need(context.ReadInteger("IARI"))) != 0)
                {
                    int dw = Need(Read(region.RefinedWidth, "IARDW")), dh = Need(Read(region.RefinedHeight, "IARDH"));
                    int dx = Need(Read(region.RefinedX, "IARDX")), dy = Need(Read(region.RefinedY, "IARDY"));
                    int next = 0;
                    var source = context;
                    if (reader is not null)
                    {
                        next = Need(region.RefinedSize!.Decode(reader));
                        reader.Align();
                        next += reader.Position;
                        source = context.Restart(reader.Position);
                    }

                    symbol = DecodeRefinement(symbol.Width + dw, symbol.Height + dh, region.RefinementTemplate, symbol,
                        (dw >> 1) + dx, (dh >> 1) + dy, false, region.RefinementAt, source);
                    if (reader is not null)
                    {
                        reader.Position = next;
                        reader.Align();
                    }
                }

                // The corners are bottom left, top left, bottom right and top right.
                bool isTop = (region.Corner & 1) != 0, isRight = (region.Corner & 2) != 0;
                if (region.Transposed)
                {
                    bitmap.Draw(symbol, isRight ? t - symbol.Width + 1 : t, s, region.Operator);
                    s += symbol.Height - 1;
                }
                else
                {
                    bitmap.Draw(symbol, s, isTop ? t : t - symbol.Height + 1, region.Operator);
                    s += symbol.Width - 1;
                }

                i++;
                if (Read(region.DeltaS, "IADS") is not { } delta) break;
                if (i >= region.Instances) break;
                s += delta + region.SOffset;
            }
        }

        return bitmap;
    }

    private void ReadHalftoneRegion(int type, uint number, uint[] referred, byte[] data, int position, int end)
    {
        var info = ReadRegion(data, ref position);
        int flags = data[position], template = (flags >> 1) & 3;
        bool mmr = (flags & 1) != 0;
        int gridWidth = Size(U32(data, position + 1)), gridHeight = Size(U32(data, position + 5));
        int gridX = (int)U32(data, position + 9), gridY = (int)U32(data, position + 13);
        int vectorX = U16(data, position + 17), vectorY = U16(data, position + 19);
        position += 21;
        if (referred.Length == 0 || !patterns.TryGetValue(referred[0], out var cells)) throw new PdfFormatException("Missing JBIG2 patterns");

        (int X, int Y) Place(int m, int n) =>
            ((int)((gridX + (long)m * vectorY + (long)n * vectorX) >> 8), (int)((gridY + (long)m * vectorX - (long)n * vectorY) >> 8));

        Bitmap? skip = null;
        if ((flags & 8) != 0)
        {
            // Cells that are outside of the region are not in the data.
            skip = new Bitmap(gridWidth, gridHeight);
            for (int m = 0; m < gridHeight; m++)
            {
                for (int n = 0; n < gridWidth; n++)
                {
                    var (x, y) = Place(m, n);
                    if (x + cells[0].Width <= 0 || x >= info.Width || y + cells[0].Height <= 0 || y >= info.Height) skip.Row(m)[n] = 1;
                }
            }
        }

        // The cell numbers are in bit planes with Gray coding.
        var at = new[] { new Offset(template <= 1 ? 3 : 2, -1) }.Concat(template == 0 ? DefaultAt[1..] : []).ToArray();
        var context = new DecodingContext(data, position, end);
        var reader = new Jbig2Reader(data, position, end);
        var numbers = new int[gridWidth * gridHeight];
        Bitmap? previous = null;
        for (int bits = Log2(cells.Count); bits > 0; bits--)
        {
            var plane = mmr ? DecodeMmr(reader, end, gridWidth, gridHeight, true)
                : DecodeBitmap(false, gridWidth, gridHeight, template, false, skip, at, context);
            for (int i = 0; i < numbers.Length; i++)
            {
                if (previous is not null) plane.Pixels[i] ^= previous.Pixels[i];
                numbers[i] = (numbers[i] << 1) | plane.Pixels[i];
            }

            previous = plane;
        }

        var bitmap = new Bitmap(info.Width, info.Height, flags >> 7);
        for (int m = 0, i = 0; m < gridHeight; m++)
        {
            for (int n = 0; n < gridWidth; n++, i++)
            {
                var (x, y) = Place(m, n);
                bitmap.Draw(cells[Math.Min(numbers[i], cells.Count - 1)], x, y, (flags >> 4) & 7);
            }
        }

        FinishRegion(type, number, info, bitmap);
    }
}
