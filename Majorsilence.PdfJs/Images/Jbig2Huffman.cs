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

/// <summary>Reads bits, starting with the highest of each byte.</summary>
internal sealed class Jbig2Reader(byte[] data, int start, int end)
{
    private int shift = -1, current;

    public byte[] Data => data;
    public int Position { get; set; } = start;
    public int End => end;

    public int ReadBit()
    {
        if (shift < 0)
        {
            if (Position >= end) throw new PdfFormatException("JBIG2 data ends early");
            current = data[Position++];
            shift = 7;
        }

        return (current >> shift--) & 1;
    }

    public int ReadBits(int count)
    {
        int value = 0;
        while (count-- > 0) value = (value << 1) | ReadBit();
        return value;
    }

    public void Align() => shift = -1;
}

/// <summary>A table of prefix codes for numbers.</summary>
internal sealed class Jbig2Huffman
{
    private enum Kind { Range, Lower, OutOfBand }

    private record struct Line(int Low, int PrefixLength, int RangeLength, int Code, Kind Kind = Kind.Range);

    private sealed class Node
    {
        public Node? Zero, One;
        public Line? Line;
    }

    private static readonly Lazy<Jbig2Huffman>[] Standard = CreateStandard();

    private readonly Node root = new();

    private Jbig2Huffman(List<Line> lines, bool hasCodes)
    {
        if (!hasCodes)
        {
            // Codes of the same length follow each other.
            int code = 0, previous = 0;
            for (int length = 1; length <= lines.Max(l => l.PrefixLength); length++)
            {
                code = (code + previous) << 1;
                previous = 0;
                for (int i = 0; i < lines.Count; i++)
                    if (lines[i].PrefixLength == length) lines[i] = lines[i] with { Code = code + previous++ };
            }
        }

        foreach (var line in lines)
        {
            if (line.PrefixLength <= 0) continue;
            var node = root;
            for (int shift = line.PrefixLength - 1; shift >= 0; shift--)
                node = ((line.Code >> shift) & 1) == 0 ? node.Zero ??= new Node() : node.One ??= new Node();
            node.Line = line;
        }
    }

    public static Jbig2Huffman GetStandard(int number) => Standard[number - 1].Value;

    /// <summary>Creates a table for values that only have a code length each.</summary>
    public static Jbig2Huffman FromLengths(IEnumerable<int> lengths) =>
        new(lengths.Select((length, i) => new Line(i, length, 0, 0)).ToList(), false);

    /// <summary>Reads a table that comes with the image.</summary>
    public static Jbig2Huffman Read(byte[] data, int start, int end)
    {
        if (end - start < 9) throw new PdfFormatException("Invalid JBIG2 table");
        int flags = data[start];
        int lowest = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(start + 1)), highest = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(start + 5));
        var reader = new Jbig2Reader(data, start + 9, end);
        int prefixBits = ((flags >> 1) & 7) + 1, rangeBits = ((flags >> 4) & 7) + 1;
        var lines = new List<Line>();
        long low = lowest;
        do
        {
            int prefix = reader.ReadBits(prefixBits), range = reader.ReadBits(rangeBits);
            lines.Add(new Line((int)low, prefix, range, 0));
            low += 1L << range;
        } while (low < highest);

        lines.Add(new Line(lowest - 1, reader.ReadBits(prefixBits), 32, 0, Kind.Lower));
        lines.Add(new Line(highest, reader.ReadBits(prefixBits), 32, 0));
        if ((flags & 1) != 0) lines.Add(new Line(0, reader.ReadBits(prefixBits), 0, 0, Kind.OutOfBand));
        return new Jbig2Huffman(lines, false);
    }

    /// <summary>Reads a number, or null for the out-of-band value.</summary>
    public int? Decode(Jbig2Reader reader)
    {
        var node = root;
        while (node.Line is null) node = (reader.ReadBit() == 0 ? node.Zero : node.One) ?? throw new PdfFormatException("Invalid JBIG2 code");
        var line = node.Line.Value;
        if (line.Kind == Kind.OutOfBand) return null;
        int offset = reader.ReadBits(line.RangeLength);
        return line.Low + (line.Kind == Kind.Lower ? -offset : offset);
    }

    private static Lazy<Jbig2Huffman>[] CreateStandard()
    {
        static Lazy<Jbig2Huffman> Table(params Line[] lines) => new(() => new Jbig2Huffman([.. lines], true));
        return
        [
            Table( // B.1
                new(0, 1, 4, 0x0), new(16, 2, 8, 0x2), new(272, 3, 16, 0x6), new(65808, 3, 32, 0x7)),
            Table( // B.2
                new(0, 1, 0, 0x0), new(1, 2, 0, 0x2), new(2, 3, 0, 0x6), new(3, 4, 3, 0xe),
                new(11, 5, 6, 0x1e), new(75, 6, 32, 0x3e), new(0, 6, 0, 0x3f, Kind.OutOfBand)),
            Table( // B.3
                new(-256, 8, 8, 0xfe), new(0, 1, 0, 0x0), new(1, 2, 0, 0x2), new(2, 3, 0, 0x6),
                new(3, 4, 3, 0xe), new(11, 5, 6, 0x1e), new(-257, 8, 32, 0xff, Kind.Lower), new(75, 7, 32, 0x7e),
                new(0, 6, 0, 0x3e, Kind.OutOfBand)),
            Table( // B.4
                new(1, 1, 0, 0x0), new(2, 2, 0, 0x2), new(3, 3, 0, 0x6), new(4, 4, 3, 0xe),
                new(12, 5, 6, 0x1e), new(76, 5, 32, 0x1f)),
            Table( // B.5
                new(-255, 7, 8, 0x7e), new(1, 1, 0, 0x0), new(2, 2, 0, 0x2), new(3, 3, 0, 0x6),
                new(4, 4, 3, 0xe), new(12, 5, 6, 0x1e), new(-256, 7, 32, 0x7f, Kind.Lower), new(76, 6, 32, 0x3e)),
            Table( // B.6
                new(-2048, 5, 10, 0x1c), new(-1024, 4, 9, 0x8), new(-512, 4, 8, 0x9), new(-256, 4, 7, 0xa),
                new(-128, 5, 6, 0x1d), new(-64, 5, 5, 0x1e), new(-32, 4, 5, 0xb), new(0, 2, 7, 0x0),
                new(128, 3, 7, 0x2), new(256, 3, 8, 0x3), new(512, 4, 9, 0xc), new(1024, 4, 10, 0xd),
                new(-2049, 6, 32, 0x3e, Kind.Lower), new(2048, 6, 32, 0x3f)),
            Table( // B.7
                new(-1024, 4, 9, 0x8), new(-512, 3, 8, 0x0), new(-256, 4, 7, 0x9), new(-128, 5, 6, 0x1a),
                new(-64, 5, 5, 0x1b), new(-32, 4, 5, 0xa), new(0, 4, 5, 0xb), new(32, 5, 5, 0x1c),
                new(64, 5, 6, 0x1d), new(128, 4, 7, 0xc), new(256, 3, 8, 0x1), new(512, 3, 9, 0x2),
                new(1024, 3, 10, 0x3), new(-1025, 5, 32, 0x1e, Kind.Lower), new(2048, 5, 32, 0x1f)),
            Table( // B.8
                new(-15, 8, 3, 0xfc), new(-7, 9, 1, 0x1fc), new(-5, 8, 1, 0xfd), new(-3, 9, 0, 0x1fd),
                new(-2, 7, 0, 0x7c), new(-1, 4, 0, 0xa), new(0, 2, 1, 0x0), new(2, 5, 0, 0x1a),
                new(3, 6, 0, 0x3a), new(4, 3, 4, 0x4), new(20, 6, 1, 0x3b), new(22, 4, 4, 0xb),
                new(38, 4, 5, 0xc), new(70, 5, 6, 0x1b), new(134, 5, 7, 0x1c), new(262, 6, 7, 0x3c),
                new(390, 7, 8, 0x7d), new(646, 6, 10, 0x3d), new(-16, 9, 32, 0x1fe, Kind.Lower), new(1670, 9, 32, 0x1ff),
                new(0, 2, 0, 0x1, Kind.OutOfBand)),
            Table( // B.9
                new(-31, 8, 4, 0xfc), new(-15, 9, 2, 0x1fc), new(-11, 8, 2, 0xfd), new(-7, 9, 1, 0x1fd),
                new(-5, 7, 1, 0x7c), new(-3, 4, 1, 0xa), new(-1, 3, 1, 0x2), new(1, 3, 1, 0x3),
                new(3, 5, 1, 0x1a), new(5, 6, 1, 0x3a), new(7, 3, 5, 0x4), new(39, 6, 2, 0x3b),
                new(43, 4, 5, 0xb), new(75, 4, 6, 0xc), new(139, 5, 7, 0x1b), new(267, 5, 8, 0x1c),
                new(523, 6, 8, 0x3c), new(779, 7, 9, 0x7d), new(1291, 6, 11, 0x3d), new(-32, 9, 32, 0x1fe, Kind.Lower),
                new(3339, 9, 32, 0x1ff), new(0, 2, 0, 0x0, Kind.OutOfBand)),
            Table( // B.10
                new(-21, 7, 4, 0x7a), new(-5, 8, 0, 0xfc), new(-4, 7, 0, 0x7b), new(-3, 5, 0, 0x18),
                new(-2, 2, 2, 0x0), new(2, 5, 0, 0x19), new(3, 6, 0, 0x36), new(4, 7, 0, 0x7c),
                new(5, 8, 0, 0xfd), new(6, 2, 6, 0x1), new(70, 5, 5, 0x1a), new(102, 6, 5, 0x37),
                new(134, 6, 6, 0x38), new(198, 6, 7, 0x39), new(326, 6, 8, 0x3a), new(582, 6, 9, 0x3b),
                new(1094, 6, 10, 0x3c), new(2118, 7, 11, 0x7d), new(-22, 8, 32, 0xfe, Kind.Lower), new(4166, 8, 32, 0xff),
                new(0, 2, 0, 0x2, Kind.OutOfBand)),
            Table( // B.11
                new(1, 1, 0, 0x0), new(2, 2, 1, 0x2), new(4, 4, 0, 0xc), new(5, 4, 1, 0xd),
                new(7, 5, 1, 0x1c), new(9, 5, 2, 0x1d), new(13, 6, 2, 0x3c), new(17, 7, 2, 0x7a),
                new(21, 7, 3, 0x7b), new(29, 7, 4, 0x7c), new(45, 7, 5, 0x7d), new(77, 7, 6, 0x7e),
                new(141, 7, 32, 0x7f)),
            Table( // B.12
                new(1, 1, 0, 0x0), new(2, 2, 0, 0x2), new(3, 3, 1, 0x6), new(5, 5, 0, 0x1c),
                new(6, 5, 1, 0x1d), new(8, 6, 1, 0x3c), new(10, 7, 0, 0x7a), new(11, 7, 1, 0x7b),
                new(13, 7, 2, 0x7c), new(17, 7, 3, 0x7d), new(25, 7, 4, 0x7e), new(41, 8, 5, 0xfe),
                new(73, 8, 32, 0xff)),
            Table( // B.13
                new(1, 1, 0, 0x0), new(2, 3, 0, 0x4), new(3, 4, 0, 0xc), new(4, 5, 0, 0x1c),
                new(5, 4, 1, 0xd), new(7, 3, 3, 0x5), new(15, 6, 1, 0x3a), new(17, 6, 2, 0x3b),
                new(21, 6, 3, 0x3c), new(29, 6, 4, 0x3d), new(45, 6, 5, 0x3e), new(77, 7, 6, 0x7e),
                new(141, 7, 32, 0x7f)),
            Table( // B.14
                new(-2, 3, 0, 0x4), new(-1, 3, 0, 0x5), new(0, 1, 0, 0x0), new(1, 3, 0, 0x6),
                new(2, 3, 0, 0x7)),
            Table( // B.15
                new(-24, 7, 4, 0x7c), new(-8, 6, 2, 0x3c), new(-4, 5, 1, 0x1c), new(-2, 4, 0, 0xc),
                new(-1, 3, 0, 0x4), new(0, 1, 0, 0x0), new(1, 3, 0, 0x5), new(2, 4, 0, 0xd),
                new(3, 5, 1, 0x1d), new(5, 6, 2, 0x3d), new(9, 7, 4, 0x7d), new(-25, 7, 32, 0x7e, Kind.Lower),
                new(25, 7, 32, 0x7f)),
        ];
    }
}
