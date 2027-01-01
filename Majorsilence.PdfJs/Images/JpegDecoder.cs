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

/// <summary>Decodes baseline and progressive JPEG images. pdf.js's decoder was forked from https://github.com/notmasteryet/jpgjs.</summary>
internal sealed class JpegDecoder
{
    private sealed class WrongHeightException(int height) : PdfFormatException("JPEG has a different number of lines")
    {
        public int Height => height;
    }

    private sealed class EndOfImageException() : PdfFormatException("JPEG ends early");

    private sealed class Component
    {
        public int Id, H, V, QuantizationId, Prediction, BlocksPerLine, BlocksPerColumn;
        public short[] Blocks = [];
        public int[]? DcTable, AcTable;

        public int GetOffset(int row, int column) => 64 * ((BlocksPerLine + 1) * row + column);
    }

    private static ReadOnlySpan<byte> ZigZag =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];

    private readonly byte[] data;
    private readonly List<Component> components = [];
    private readonly int[]?[] quantization = new int[16][], dcTables = new int[16][], acTables = new int[16][];
    private int offset, width, height, maxH, maxV, mcusPerLine, mcusPerColumn, precision, resetInterval;
    private bool progressive, hasFrame;
    private int? adobeTransform;

    // The scan being read.
    private int bits, bitCount, eobRun, successive, spectralStart, spectralEnd, blockRow;
    private int acState, acNext;
    private bool checkHeight;

    private JpegDecoder(byte[] data) => this.data = data;

    /// <param name="data">The file.</param>
    /// <param name="colorTransform">The ColorTransform entry of the PDF filter, or -1.</param>
    public static RawImage Decode(byte[] data, int colorTransform)
    {
        var decoder = new JpegDecoder(data);
        try
        {
            decoder.Parse(null);
        }
        catch (WrongHeightException ex)
        {
            decoder = new JpegDecoder(data);
            decoder.Parse(ex.Height);
        }

        return decoder.CreateImage(colorTransform);
    }

    private int At(int index) => index < data.Length ? data[index] : 0;
    private int U16(int index) => index + 1 < data.Length ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index)) : 0;

    private int Read16()
    {
        int value = U16(offset);
        offset += 2;
        return value;
    }

    private void Parse(int? knownHeight)
    {
        // Some files have other bytes in front.
        int start = data.AsSpan().IndexOf(new byte[] { 0xff, 0xd8 });
        if (start < 0) throw new PdfFormatException("JPEG has no start marker");
        offset = start + 2;
        int scans = 0;
        int marker = Read16();
        while (marker != 0xffd9)
        {
            switch (marker)
            {
                case >= 0xffe0 and <= 0xffef or 0xfffe:
                {
                    int length = U16(offset), next = offset + Math.Max(2, length);
                    if (next > data.Length) next = FindMarker(offset, offset)?.Offset ?? data.Length;
                    if (marker == 0xffee && data.AsSpan(offset + 2).StartsWith("Adobe"u8)) adobeTransform = At(offset + 13);
                    offset = next;
                    break;
                }
                case 0xffdb:
                {
                    int end = offset + U16(offset);
                    offset += 2;
                    while (offset < end)
                    {
                        int spec = At(offset++);
                        if (spec >> 4 > 1) throw new PdfFormatException("Invalid JPEG quantization table");
                        var table = new int[64];
                        for (int i = 0; i < 64; i++) table[ZigZag[i]] = spec >> 4 == 0 ? At(offset++) : Read16();
                        quantization[spec & 15] = table;
                    }

                    break;
                }
                case 0xffc0 or 0xffc1 or 0xffc2:
                    ReadFrame(marker == 0xffc2, knownHeight);
                    break;
                case 0xffc4:
                {
                    int end = offset + U16(offset);
                    offset += 2;
                    while (offset < end)
                    {
                        int spec = At(offset++);
                        if (offset + 16 > data.Length) throw new PdfFormatException("Invalid JPEG Huffman table");
                        var lengths = data.AsSpan(offset, 16);
                        offset += 16;
                        int count = 0;
                        foreach (byte n in lengths) count += n;
                        if (offset + count > data.Length) throw new PdfFormatException("Invalid JPEG Huffman table");
                        (spec >> 4 == 0 ? dcTables : acTables)[spec & 15] = BuildTree(lengths, data.AsSpan(offset, count));
                        offset += count;
                    }

                    break;
                }
                case 0xffdd:
                    offset += 2;
                    resetInterval = Read16();
                    break;
                case 0xffda:
                    try
                    {
                        ReadScan(++scans == 1 && knownHeight is null);
                    }
                    catch (EndOfImageException)
                    {
                        return;
                    }

                    break;
                case 0xffdc:
                    offset += 4;
                    break;
                case 0xffff:
                    if (At(offset) != 0xff) offset--; // A fill byte.
                    break;
                default:
                    // The end of the last block may have been taken for the start of a marker.
                    if (FindMarker(offset - 2, offset - 3) is not { } found || offset >= data.Length - 1)
                    {
                        if (!hasFrame) throw new PdfFormatException("JPEG has no frame");
                        return;
                    }

                    if (!found.Skipped) throw new PdfFormatException($"Unknown JPEG marker {marker:x}");
                    offset = found.Offset;
                    break;
            }

            if (offset >= data.Length - 1) break;
            marker = Read16();
        }

        if (!hasFrame) throw new PdfFormatException("JPEG has no frame");
    }

    /// <summary>Looks for the next marker, and says whether anything was skipped to reach it.</summary>
    private (int Offset, int Marker, bool Skipped)? FindMarker(int current, int start)
    {
        int position = Math.Max(0, Math.Min(current, start));
        if (current >= data.Length - 1) return null;
        int marker = U16(current);
        if (marker is >= 0xffc0 and <= 0xfffe) return (current, marker, false);
        for (; position < data.Length - 1; position++)
            if (U16(position) is >= 0xffc0 and <= 0xfffe and var next) return (position, next, true);
        return null;
    }

    // Two entries for each node: the next node, or the complement of a value. Zero is an invalid code.
    private static int[] BuildTree(ReadOnlySpan<byte> lengths, ReadOnlySpan<byte> values)
    {
        var tree = new List<int> { 0, 0 };
        int code = 0, k = 0;
        for (int length = 1; length <= 16; length++, code <<= 1)
        {
            for (int i = 0; i < lengths[length - 1]; i++, code++)
            {
                int node = 0;
                for (int bit = length - 1; bit >= 0; bit--)
                {
                    int slot = node * 2 + ((code >> bit) & 1);
                    if (bit == 0)
                    {
                        tree[slot] = ~values[k++];
                    }
                    else if (tree[slot] <= 0)
                    {
                        node = tree.Count / 2;
                        tree[slot] = node;
                        tree.Add(0);
                        tree.Add(0);
                    }
                    else
                    {
                        node = tree[slot];
                    }
                }
            }
        }

        return tree.ToArray();
    }

    private void ReadFrame(bool isProgressive, int? knownHeight)
    {
        if (hasFrame) throw new PdfFormatException("JPEG has more than one frame");
        hasFrame = true;
        progressive = isProgressive;
        offset += 2;
        precision = At(offset++);
        height = Read16();
        height = knownHeight ?? height;
        width = Read16();
        int count = At(offset++);
        for (int i = 0; i < count; i++, offset += 3)
        {
            var component = new Component { Id = At(offset), H = At(offset + 1) >> 4, V = At(offset + 1) & 15, QuantizationId = At(offset + 2) & 15 };
            if (component.H is < 1 or > 4 || component.V is < 1 or > 4) throw new PdfFormatException("Invalid JPEG sampling");
            maxH = Math.Max(maxH, component.H);
            maxV = Math.Max(maxV, component.V);
            components.Add(component);
        }

        if (count is < 1 or > 4 || width == 0 || height == 0) throw new PdfFormatException("Invalid JPEG frame");
        mcusPerLine = (width + 8 * maxH - 1) / (8 * maxH);
        mcusPerColumn = (height + 8 * maxV - 1) / (8 * maxV);
        foreach (var c in components)
        {
            c.BlocksPerLine = ((width + 7) / 8 * c.H + maxH - 1) / maxH;
            c.BlocksPerColumn = ((height + 7) / 8 * c.V + maxV - 1) / maxV;
            c.Blocks = new short[checked(64 * mcusPerColumn * c.V * (mcusPerLine * c.H + 1))];
        }
    }

    private int ReadBit()
    {
        if (bitCount > 0)
        {
            bitCount--;
            return (bits >> bitCount) & 1;
        }

        bits = At(offset++);
        if (bits == 0xff)
        {
            int next = At(offset++);
            if (next != 0)
            {
                if (next == 0xdc && checkHeight)
                {
                    offset += 2;
                    int lines = Read16();
                    if (lines > 0 && lines != height) throw new WrongHeightException(lines);
                }
                else if (next == 0xd9)
                {
                    // The height can be far too large when it was not known in advance.
                    int lines = blockRow * (precision == 8 ? 8 : 0);
                    if (checkHeight && lines > 0 && Math.Round((double)height / lines) >= 5) throw new WrongHeightException(lines);
                    throw new EndOfImageException();
                }

                throw new PdfFormatException("Unexpected marker in JPEG data");
            }
        }

        bitCount = 7;
        return bits >> 7;
    }

    private int ReadHuffman(int[]? tree)
    {
        if (tree is null) throw new PdfFormatException("Missing JPEG Huffman table");
        int node = 0;
        while (true)
        {
            int next = tree[node * 2 + ReadBit()];
            if (next < 0) return ~next;
            if (next == 0) throw new PdfFormatException("Invalid JPEG Huffman code");
            node = next;
        }
    }

    private int Receive(int length)
    {
        int n = 0;
        while (length-- > 0) n = (n << 1) | ReadBit();
        return n;
    }

    private int ReceiveAndExtend(int length)
    {
        int n = Receive(length);
        return length == 0 || n >= 1 << (length - 1) ? n : n + (-1 << length) + 1;
    }

    private void DecodeBaseline(Component component, Span<short> block)
    {
        block[0] = (short)(component.Prediction += ReceiveAndExtend(ReadHuffman(component.DcTable)));
        for (int k = 1; k < 64; k++)
        {
            int rs = ReadHuffman(component.AcTable), s = rs & 15, r = rs >> 4;
            if (s == 0)
            {
                if (r < 15) break;
                k += 15;
                continue;
            }

            k += r;
            int value = ReceiveAndExtend(s);
            if (k < 64) block[ZigZag[k]] = (short)value;
        }
    }

    private void DecodeAcFirst(Component component, Span<short> block)
    {
        if (eobRun > 0)
        {
            eobRun--;
            return;
        }

        for (int k = spectralStart; k <= spectralEnd; k++)
        {
            int rs = ReadHuffman(component.AcTable), s = rs & 15, r = rs >> 4;
            if (s == 0)
            {
                if (r < 15)
                {
                    eobRun = Receive(r) + (1 << r) - 1;
                    break;
                }

                k += 15;
                continue;
            }

            k += r;
            int value = ReceiveAndExtend(s) * (1 << successive);
            if (k < 64) block[ZigZag[k]] = (short)value;
        }
    }

    private void DecodeAcRefine(Component component, Span<short> block)
    {
        int k = spectralStart, r = 0;
        while (k <= spectralEnd)
        {
            ref short value = ref block[ZigZag[k]];
            int sign = value < 0 ? -1 : 1;
            switch (acState)
            {
                case 0:
                    int rs = ReadHuffman(component.AcTable), s = rs & 15;
                    r = rs >> 4;
                    if (s == 0)
                    {
                        if (r < 15)
                        {
                            eobRun = Receive(r) + (1 << r);
                            acState = 4;
                        }
                        else
                        {
                            r = 16;
                            acState = 1;
                        }
                    }
                    else
                    {
                        if (s != 1) throw new PdfFormatException("Invalid JPEG refinement");
                        acNext = ReceiveAndExtend(s);
                        acState = r != 0 ? 2 : 3;
                    }

                    continue;
                case 1 or 2: // Skip zeros.
                    if (value != 0) value += (short)(sign * (ReadBit() << successive));
                    else if (--r == 0) acState = acState == 2 ? 3 : 0;
                    break;
                case 3:
                    if (value != 0)
                    {
                        value += (short)(sign * (ReadBit() << successive));
                    }
                    else
                    {
                        value = (short)(acNext << successive);
                        acState = 0;
                    }

                    break;
                case 4: // In a run of finished blocks.
                    if (value != 0) value += (short)(sign * (ReadBit() << successive));
                    break;
            }

            k++;
        }

        if (acState == 4 && --eobRun == 0) acState = 0;
    }

    private void ReadScan(bool mayFixHeight)
    {
        if (!hasFrame) throw new PdfFormatException("JPEG scan comes before its frame");
        checkHeight = mayFixHeight;
        offset += 2;
        int count = At(offset++);
        var selected = new List<Component>();
        for (int i = 0; i < count; i++)
        {
            int id = At(offset++), tables = At(offset++);
            var component = components.Find(c => c.Id == id) ?? throw new PdfFormatException("Unknown JPEG component");
            component.DcTable = dcTables[tables >> 4];
            component.AcTable = acTables[tables & 15];
            selected.Add(component);
        }

        if (count == 0) throw new PdfFormatException("Empty JPEG scan");
        spectralStart = At(offset++);
        spectralEnd = Math.Min(63, At(offset++));
        int approximation = At(offset++), previous = approximation >> 4;
        successive = approximation & 15;
        bitCount = acState = blockRow = 0;

        void Decode(Component component, int row, int column)
        {
            blockRow = row;
            int start = component.GetOffset(row, column);
            if (start + 64 > component.Blocks.Length) throw new PdfFormatException("Too much JPEG data");
            var block = component.Blocks.AsSpan(start, 64);
            if (!progressive) DecodeBaseline(component, block);
            else if (spectralStart == 0)
            {
                if (previous == 0)
                    block[0] = (short)(component.Prediction += ReceiveAndExtend(ReadHuffman(component.DcTable)) << successive);
                else block[0] = (short)((ushort)block[0] | (ReadBit() << successive));
            }
            else if (previous == 0) DecodeAcFirst(component, block);
            else DecodeAcRefine(component, block);
        }

        int mcu = 0, expected = count == 1 ? selected[0].BlocksPerLine * selected[0].BlocksPerColumn : mcusPerLine * mcusPerColumn;
        while (mcu <= expected)
        {
            int toRead = resetInterval > 0 ? Math.Min(expected - mcu, resetInterval) : expected;
            if (toRead > 0)
            {
                foreach (var component in selected) component.Prediction = 0;
                eobRun = 0;
                for (int n = 0; n < toRead && mcu < expected; n++, mcu++)
                {
                    if (count == 1)
                    {
                        Decode(selected[0], mcu / selected[0].BlocksPerLine, mcu % selected[0].BlocksPerLine);
                        continue;
                    }

                    foreach (var component in selected)
                    {
                        for (int j = 0; j < component.V; j++)
                            for (int k = 0; k < component.H; k++)
                                Decode(component, mcu / mcusPerLine * component.V + j, mcu % mcusPerLine * component.H + k);
                    }
                }
            }

            bitCount = 0;
            if (FindMarker(offset, offset) is not { } next) break;
            offset = next.Offset;
            if (next.Marker is not (>= 0xffd0 and <= 0xffd7)) break;
            offset += 2;
        }
    }

    // From 'Practical Fast 1-D DCT Algorithms with 11 Multiplications' by Loeffler, Ligtenberg and Moschytz.
    private static void Transform(Span<short> block, int[] table, Span<int> p)
    {
        const int cos1 = 4017, sin1 = 799, cos3 = 3406, sin3 = 2276, cos6 = 1567, sin6 = 3784, sqrt2 = 5793, sqrt1d2 = 2896;
        int v0, v1, v2, v3, v4, v5, v6, v7, t;
        for (int row = 0; row < 64; row += 8)
        {
            int p0 = block[row] * table[row];
            if (block.Slice(row + 1, 7).IndexOfAnyExcept((short)0) < 0)
            {
                p.Slice(row, 8).Fill((sqrt2 * p0 + 512) >> 10);
                continue;
            }

            int p1 = block[row + 1] * table[row + 1], p2 = block[row + 2] * table[row + 2], p3 = block[row + 3] * table[row + 3],
                p4 = block[row + 4] * table[row + 4], p5 = block[row + 5] * table[row + 5], p6 = block[row + 6] * table[row + 6],
                p7 = block[row + 7] * table[row + 7];
            v0 = (sqrt2 * p0 + 128) >> 8;
            v1 = (sqrt2 * p4 + 128) >> 8;
            v2 = p2;
            v3 = p6;
            v4 = (sqrt1d2 * (p1 - p7) + 128) >> 8;
            v7 = (sqrt1d2 * (p1 + p7) + 128) >> 8;
            v5 = p3 << 4;
            v6 = p5 << 4;

            v0 = (v0 + v1 + 1) >> 1;
            v1 = v0 - v1;
            t = (v2 * sin6 + v3 * cos6 + 128) >> 8;
            v2 = (v2 * cos6 - v3 * sin6 + 128) >> 8;
            v3 = t;
            v4 = (v4 + v6 + 1) >> 1;
            v6 = v4 - v6;
            v7 = (v7 + v5 + 1) >> 1;
            v5 = v7 - v5;
            Finish(p, row, 1);
        }

        for (int column = 0; column < 8; column++)
        {
            int p0 = p[column], p1 = p[column + 8], p2 = p[column + 16], p3 = p[column + 24], p4 = p[column + 32], p5 = p[column + 40],
                p6 = p[column + 48], p7 = p[column + 56];
            v0 = (sqrt2 * p0 + 2048) >> 12;
            v1 = (sqrt2 * p4 + 2048) >> 12;
            v2 = p2;
            v3 = p6;
            v4 = (sqrt1d2 * (p1 - p7) + 2048) >> 12;
            v7 = (sqrt1d2 * (p1 + p7) + 2048) >> 12;
            v5 = p3;
            v6 = p5;

            // The 128.5 that is added here makes the results unsigned.
            v0 = ((v0 + v1 + 1) >> 1) + 4112;
            v1 = v0 - v1;
            t = (v2 * sin6 + v3 * cos6 + 2048) >> 12;
            v2 = (v2 * cos6 - v3 * sin6 + 2048) >> 12;
            v3 = t;
            v4 = (v4 + v6 + 1) >> 1;
            v6 = v4 - v6;
            v7 = (v7 + v5 + 1) >> 1;
            v5 = v7 - v5;
            Finish(p, column, 8);
            for (int i = column; i < 64; i += 8) block[i] = (short)Math.Clamp(p[i] >> 4, 0, 255);
        }

        void Finish(Span<int> output, int start, int step)
        {
            v0 = (v0 + v3 + 1) >> 1;
            v3 = v0 - v3;
            v1 = (v1 + v2 + 1) >> 1;
            v2 = v1 - v2;
            t = (v4 * sin3 + v7 * cos3 + 2048) >> 12;
            v4 = (v4 * cos3 - v7 * sin3 + 2048) >> 12;
            v7 = t;
            t = (v5 * sin1 + v6 * cos1 + 2048) >> 12;
            v5 = (v5 * cos1 - v6 * sin1 + 2048) >> 12;
            v6 = t;
            output[start] = v0 + v7;
            output[start + 7 * step] = v0 - v7;
            output[start + step] = v1 + v6;
            output[start + 6 * step] = v1 - v6;
            output[start + 2 * step] = v2 + v5;
            output[start + 5 * step] = v2 - v5;
            output[start + 3 * step] = v3 + v4;
            output[start + 4 * step] = v3 - v4;
        }
    }

    private bool NeedsColorTransform(int colorTransform)
    {
        if (adobeTransform is { } transform) return transform != 0;
        if (components.Count != 3) return colorTransform == 1;
        // Components can also be named for the colors they hold.
        return colorTransform != 0 && !(components[0].Id == 'R' && components[1].Id == 'G' && components[2].Id == 'B');
    }

    private RawImage CreateImage(int colorTransform)
    {
        int count = components.Count;
        var result = new byte[checked(width * height * count)];
        Span<int> buffer = stackalloc int[64];
        var columns = new int[width];
        for (int n = 0; n < count; n++)
        {
            var c = components[n];
            var table = quantization[c.QuantizationId] ?? throw new PdfFormatException("Missing JPEG quantization table");
            for (int row = 0; row < c.BlocksPerColumn; row++)
                for (int column = 0; column < c.BlocksPerLine; column++)
                    Transform(c.Blocks.AsSpan(c.GetOffset(row, column), 64), table, buffer);

            for (int x = 0; x < width; x++)
            {
                int sx = x * c.H / maxH;
                columns[x] = ((sx & ~7) << 3) | (sx & 7);
            }

            for (int y = 0; y < height; y++)
            {
                int sy = y * c.V / maxV, line = c.GetOffset(sy >> 3, 0) + ((sy & 7) << 3);
                for (int x = 0, p = y * width * count + n; x < width; x++, p += count) result[p] = (byte)c.Blocks[line + columns[x]];
            }
        }

        static byte Limit(double value) => (byte)Math.Clamp(value + 0.5, 0, 255);
        if (count >= 3 && NeedsColorTransform(colorTransform))
        {
            for (int i = 0; i < result.Length; i += count)
            {
                double y = result[i], cb = result[i + 1], cr = result[i + 2];
                double r = y - 179.456 + 1.402 * cr, g = y + 135.459 - 0.344 * cb - 0.714 * cr, b = y - 226.816 + 1.772 * cb;
                // With four components these are the complements, and black stays as it is.
                result[i] = Limit(count == 4 ? 255 - r : r);
                result[i + 1] = Limit(count == 4 ? 255 - g : g);
                result[i + 2] = Limit(count == 4 ? 255 - b : b);
            }
        }

        return new RawImage(width, height, count, 8, result);
    }
}
