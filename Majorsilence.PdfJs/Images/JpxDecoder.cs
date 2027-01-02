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
using Majorsilence.PdfJs.Graphics;

namespace Majorsilence.PdfJs.Images;

/// <summary>Decodes JPEG 2000 images.</summary>
internal sealed class JpxDecoder
{
    private const long MaxSamples = 1L << 28;

    private sealed class CodingStyle
    {
        public bool UsesSop, UsesEph, ComponentTransform, ResetContexts, SegmentationSymbols, Reversible, Bypass, TerminatesEach, StripeCausal;
        public int Progression, Layers, Levels, BlockWidthLog2, BlockHeightLog2;
        public (int X, int Y)[]? Precincts;

        public CodingStyle Clone() => (CodingStyle)MemberwiseClone();
    }

    private sealed class Quantization
    {
        public bool Derived;
        public int GuardBits;
        public List<(int Exponent, int Mantissa)> Steps = [];
    }

    private sealed class Component
    {
        public int Precision, StepX, StepY, Left, Top, Width, Height;
        public float[] Samples = [];
    }

    private sealed class Segment
    {
        public int Passes, MaxPasses;
        public List<(int Start, int Length)> Data = [];
    }

    /// <summary>Packets whose order differs from the usual one.</summary>
    private sealed record OrderChange(int FirstResolution, int FirstComponent, int EndLayer, int EndResolution, int EndComponent, int Progression);

    private sealed class CodeBlock
    {
        public int X0, Y0, X1, Y1, Column, Row, LengthBits = 3, ZeroPlanes, Passes;
        public bool Included;
        public List<Segment> Segments = [];

        /// <summary>Gets the run of passes that the next one belongs to. Each run is coded by itself.</summary>
        public Segment GetSegment(CodingStyle style)
        {
            if (Segments.Count > 0 && Segments[^1].Passes < Segments[^1].MaxPasses) return Segments[^1];
            int max = style.TerminatesEach ? 1
                : !style.Bypass ? int.MaxValue
                : Segments.Count == 0 ? 10
                : Segments[^1].MaxPasses == 2 ? 1 : 2;
            Segments.Add(new Segment { MaxPasses = max });
            return Segments[^1];
        }
    }

    /// <summary>The blocks of one sub-band that belong to one precinct.</summary>
    private sealed class PrecinctBand
    {
        public List<CodeBlock> Blocks = [];
        public TagTree? Inclusion, ZeroPlanes;
    }

    private sealed class SubBand
    {
        public int X0, Y0, X1, Y1;
        public bool HighX, HighY;
        public PrecinctBand[] Precincts = [];
    }

    private sealed class Resolution
    {
        public int X0, Y0, X1, Y1, PrecinctsWide, PrecinctsHigh, PrecinctWidthLog2, PrecinctHeightLog2;
        public List<SubBand> Bands = [];
        public CodingStyle Style = null!;
    }

    private sealed class TileComponent
    {
        public int X0, Y0, X1, Y1;
        public CodingStyle Style = null!;
        public Quantization Quantization = null!;
        public Resolution[] Resolutions = [];
    }

    private sealed class Tile
    {
        public int X0, Y0, X1, Y1;
        public CodingStyle? Style;
        public Quantization? Quantization;
        public readonly Dictionary<int, CodingStyle> ComponentStyles = new();
        public readonly List<OrderChange> OrderChanges = [];
        public readonly Dictionary<int, Quantization> ComponentQuantizations = new();
        public TileComponent[]? Components;
        public IEnumerator<(Resolution Resolution, int Precinct, int Layer)>? Packets;
    }

    private readonly byte[] data;
    private readonly List<Component> components = [];
    private readonly Tile defaults = new();
    private Tile[] tiles = [];
    private int x0, y0, x1, y1;

    // From the container, if there is one.
    private int? enumeratedSpace;
    private byte[][]? palette;
    private List<(int Component, bool UsesPalette, int Column)>? mapping;
    private int alphaChannel = -1;

    private JpxDecoder(byte[] data) => this.data = data;

    private int U16(int position) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position));
    private uint U32(int position) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
    private int Coordinate(int position) => U32(position) is <= int.MaxValue / 2 and var value ? (int)value : throw new PdfFormatException("JPEG 2000 image is too large");

    private static int CeilDiv(int value, int divisor) => (int)(((long)value + divisor - 1) / divisor);
    private static int CeilShift(int value, int shift) => (int)((value + (1L << shift) - 1) >> shift);

    public static RawImage Decode(byte[] data, bool indexed)
    {
        var decoder = new JpxDecoder(data);
        if (data.Length < 12) throw new PdfFormatException("JPEG 2000 file is too short");
        if (decoder.U16(0) == 0xff4f) decoder.ReadCodestream(0, data.Length);
        else decoder.ReadBoxes(0, data.Length);
        if (decoder.components.Count == 0) throw new PdfFormatException("JPEG 2000 file has no image");
        return decoder.CreateImage(indexed);
    }

    private void ReadBoxes(int position, int end)
    {
        while (position + 8 <= end)
        {
            long length = U32(position);
            uint type = U32(position + 4);
            int start = position + 8;
            if (length == 1 && position + 16 <= end)
            {
                length = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(start));
                start += 8;
            }

            if (length == 0) length = end - position;
            if (length < start - position) throw new PdfFormatException("Invalid JPEG 2000 box");
            int next = (int)Math.Min(end, position + length);
            switch (type)
            {
                case 0x6a703268: // jp2h
                    ReadBoxes(start, next);
                    break;
                case 0x636f6c72 when next - start >= 7 && data[start] == 1: // colr
                    enumeratedSpace ??= (int)U32(start + 3);
                    break;
                case 0x70636c72: // pclr
                    int entries = U16(start), columns = data[start + 2], p = start + 3 + columns;
                    palette = Enumerable.Range(0, columns).Select(_ => new byte[entries]).ToArray();
                    for (int i = 0; i < entries; i++)
                    {
                        for (int c = 0; c < columns; c++)
                        {
                            int bits = (data[start + 3 + c] & 0x7f) + 1;
                            int value = bits > 8 ? U16(p) : data[p];
                            p += bits > 8 ? 2 : 1;
                            palette[c][i] = Scale(value, bits);
                        }
                    }

                    break;
                case 0x636d6170: // cmap
                    mapping = [];
                    for (int i = start; i + 4 <= next; i += 4) mapping.Add((U16(i), data[i + 2] == 1, data[i + 3]));
                    break;
                case 0x63646566: // cdef
                    for (int i = 0, q = start + 2; i < U16(start) && q + 6 <= next; i++, q += 6)
                        if (U16(q + 2) is 1 or 2) alphaChannel = U16(q);
                    break;
                case 0x6a703263: // jp2c
                    if (components.Count == 0) ReadCodestream(start, next);
                    break;
            }

            position = next;
        }
    }

    private static byte Scale(double value, int bits) => (byte)Math.Clamp(value * 255 / ((1L << bits) - 1) + 0.5, 0, 255);

    private void ReadCodestream(int position, int end)
    {
        Tile? current = null;
        int tileEnd = 0;
        try
        {
            while (position + 1 < end)
            {
                int marker = U16(position);
                position += 2;
                if (marker == 0xff4f) continue;
                if (marker == 0xffd9) break;
                if (marker == 0xff93)
                {
                    if (current is null) throw new PdfFormatException("JPEG 2000 data comes before its tile");
                    if (current.Components is null) PrepareTile(current);
                    ReadPackets(current, position, Math.Min(tileEnd, end));
                    position = tileEnd;
                    continue;
                }

                int length = U16(position), stop = Math.Min(end, position + length), j = position + 2;
                var target = current ?? defaults;
                switch (marker)
                {
                    case 0xff51:
                        ReadSize(position);
                        break;
                    case 0xff52: // COD
                    {
                        int flags = data[j];
                        var style = new CodingStyle
                        {
                            UsesSop = (flags & 2) != 0, UsesEph = (flags & 4) != 0, Progression = data[j + 1], Layers = U16(j + 2),
                            ComponentTransform = data[j + 4] != 0
                        };
                        ReadBlockStyle(style, j + 5, stop, (flags & 1) != 0);
                        target.Style = style;
                        if (current is not null) current.ComponentStyles.Clear();
                        break;
                    }
                    case 0xff53: // COC
                    {
                        int component = components.Count < 257 ? data[j++] : U16((j += 2) - 2);
                        int flags = data[j++];
                        var style = (target.Style ?? throw new PdfFormatException("JPEG 2000 file has no coding style")).Clone();
                        ReadBlockStyle(style, j, stop, (flags & 1) != 0);
                        target.ComponentStyles[component] = style;
                        break;
                    }
                    case 0xff5c: // QCD
                        target.Quantization = ReadQuantization(j, stop);
                        if (current is not null) current.ComponentQuantizations.Clear();
                        break;
                    case 0xff5d: // QCC
                    {
                        int component = components.Count < 257 ? data[j++] : U16((j += 2) - 2);
                        target.ComponentQuantizations[component] = ReadQuantization(j, stop);
                        break;
                    }
                    case 0xff90: // SOT
                        int index = U16(j);
                        uint tileLength = U32(j + 2);
                        if (index >= tiles.Length) throw new PdfFormatException("Invalid JPEG 2000 tile");
                        tileEnd = tileLength == 0 ? end : (int)Math.Min(end, position - 2 + (long)tileLength);
                        current = tiles[index];
                        if (current.Style is null)
                        {
                            current.Style = defaults.Style;
                            current.Quantization = defaults.Quantization;
                            foreach (var (key, value) in defaults.ComponentStyles) current.ComponentStyles[key] = value;
                            foreach (var (key, value) in defaults.ComponentQuantizations) current.ComponentQuantizations[key] = value;
                        }

                        break;
                    case 0xff5f: // POC
                        int wide = components.Count < 257 ? 1 : 2;
                        int Number(int at) => wide == 1 ? data[at] : U16(at);
                        for (; j + 5 + 2 * wide <= stop; j += 5 + 2 * wide)
                        {
                            int endComponent = Number(j + 4 + wide);
                            target.OrderChanges.Add(new OrderChange(data[j], Number(j + 1), U16(j + 1 + wide), data[j + 3 + wide],
                                endComponent == 0 ? int.MaxValue : endComponent, data[j + 4 + 2 * wide]));
                        }

                        break;
                }

                position += length;
            }
        }
        catch (Exception ex) when (ex is PdfFormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // What was read before the damage can still be shown.
            if (!Array.Exists(tiles, t => t.Components is not null)) throw;
        }

        foreach (var tile in tiles)
            if (tile.Components is not null) TransformTile(tile);
    }

    private void ReadSize(int position)
    {
        (x1, y1, x0, y0) = (Coordinate(position + 4), Coordinate(position + 8), Coordinate(position + 12), Coordinate(position + 16));
        int tileWidth = (int)Math.Min(int.MaxValue / 2, U32(position + 20)), tileHeight = (int)Math.Min(int.MaxValue / 2, U32(position + 24));
        int tileX = Coordinate(position + 28), tileY = Coordinate(position + 32), count = U16(position + 36);
        if (x1 <= x0 || y1 <= y0 || tileWidth == 0 || tileHeight == 0 || count == 0 || (long)(x1 - x0) * (y1 - y0) * count > MaxSamples)
            throw new PdfFormatException("Invalid JPEG 2000 size");
        components.Clear();
        for (int i = 0; i < count; i++)
        {
            int p = position + 38 + i * 3;
            var component = new Component { Precision = (data[p] & 0x7f) + 1, StepX = data[p + 1], StepY = data[p + 2] };
            if (component.StepX == 0 || component.StepY == 0 || component.Precision > 24) throw new PdfFormatException("Invalid JPEG 2000 component");
            (component.Left, component.Top) = (CeilDiv(x0, component.StepX), CeilDiv(y0, component.StepY));
            component.Width = CeilDiv(x1, component.StepX) - component.Left;
            component.Height = CeilDiv(y1, component.StepY) - component.Top;
            component.Samples = new float[component.Width * component.Height];
            components.Add(component);
        }

        int across = CeilDiv(x1 - tileX, tileWidth), down = CeilDiv(y1 - tileY, tileHeight);
        if (across < 1 || down < 1 || (long)across * down > 65535) throw new PdfFormatException("Invalid JPEG 2000 tiles");
        tiles = new Tile[across * down];
        for (int i = 0; i < tiles.Length; i++)
        {
            int left = tileX + i % across * tileWidth, top = tileY + i / across * tileHeight;
            tiles[i] = new Tile
            {
                X0 = Math.Max(left, x0), Y0 = Math.Max(top, y0),
                X1 = (int)Math.Min((long)left + tileWidth, x1), Y1 = (int)Math.Min((long)top + tileHeight, y1)
            };
        }
    }

    private void ReadBlockStyle(CodingStyle style, int j, int end, bool customPrecincts)
    {
        style.Levels = data[j];
        style.BlockWidthLog2 = (data[j + 1] & 15) + 2;
        style.BlockHeightLog2 = (data[j + 2] & 15) + 2;
        int flags = data[j + 3];
        style.Bypass = (flags & 1) != 0;
        style.TerminatesEach = (flags & 4) != 0;
        style.StripeCausal = (flags & 8) != 0;
        style.ResetContexts = (flags & 2) != 0;
        style.SegmentationSymbols = (flags & 32) != 0;
        style.Reversible = data[j + 4] != 0;
        if (style.Levels > 32) throw new PdfFormatException("Invalid JPEG 2000 levels");
        style.Precincts = null;
        if (!customPrecincts) return;
        if (end - j - 5 <= style.Levels) throw new PdfFormatException("Invalid JPEG 2000 precincts");
        style.Precincts = new (int, int)[style.Levels + 1];
        for (int i = 0; i <= style.Levels; i++) style.Precincts[i] = (data[j + 5 + i] & 15, data[j + 5 + i] >> 4);
    }

    private Quantization ReadQuantization(int j, int end)
    {
        int flags = data[j++], kind = flags & 31;
        if (kind > 2) throw new PdfFormatException("Invalid JPEG 2000 quantization");
        var result = new Quantization { Derived = kind == 1, GuardBits = flags >> 5 };
        while (j < end)
        {
            if (kind == 0)
            {
                result.Steps.Add((data[j++] >> 3, 0));
            }
            else
            {
                int value = U16(j);
                j += 2;
                result.Steps.Add((value >> 11, value & 0x7ff));
            }
        }

        return result;
    }

    private void PrepareTile(Tile tile)
    {
        var style = tile.Style ?? throw new PdfFormatException("JPEG 2000 file has no coding style");
        var quantization = tile.Quantization ?? throw new PdfFormatException("JPEG 2000 file has no quantization");
        var prepared = new TileComponent[components.Count];
        for (int i = 0; i < prepared.Length; i++)
        {
            var c = components[i];
            var t = prepared[i] = new TileComponent
            {
                X0 = CeilDiv(tile.X0, c.StepX), Y0 = CeilDiv(tile.Y0, c.StepY), X1 = CeilDiv(tile.X1, c.StepX), Y1 = CeilDiv(tile.Y1, c.StepY),
                Style = tile.ComponentStyles.GetValueOrDefault(i, style),
                Quantization = tile.ComponentQuantizations.GetValueOrDefault(i, quantization)
            };
            t.Resolutions = Enumerable.Range(0, t.Style.Levels + 1).Select(r => CreateResolution(t, r)).ToArray();
        }

        tile.Components = prepared;
        tile.Packets = GetPackets(tile, prepared, style).GetEnumerator();
    }

    private static Resolution CreateResolution(TileComponent t, int level)
    {
        int shift = t.Style.Levels - level;
        var (precinctX, precinctY) = t.Style.Precincts?[level] ?? (15, 15);
        var r = new Resolution
        {
            X0 = CeilShift(t.X0, shift), Y0 = CeilShift(t.Y0, shift), X1 = CeilShift(t.X1, shift), Y1 = CeilShift(t.Y1, shift),
            PrecinctWidthLog2 = precinctX, PrecinctHeightLog2 = precinctY, Style = t.Style
        };
        r.PrecinctsWide = r.X1 > r.X0 ? CeilShift(r.X1, precinctX) - (r.X0 >> precinctX) : 0;
        r.PrecinctsHigh = r.Y1 > r.Y0 ? CeilShift(r.Y1, precinctY) - (r.Y0 >> precinctY) : 0;
        if ((long)r.PrecinctsWide * r.PrecinctsHigh > 1 << 20) throw new PdfFormatException("Too many JPEG 2000 precincts");

        foreach (var (highX, highY) in level == 0 ? [(false, false)] : new[] { (true, false), (false, true), (true, true) })
        {
            int bandShift = level == 0 ? shift : shift + 1;
            int Edge(int value, bool high) => (int)((value - (high ? 1L << (bandShift - 1) : 0) + (1L << bandShift) - 1) >> bandShift);
            var band = new SubBand
            {
                HighX = highX, HighY = highY, X0 = Edge(t.X0, highX), Y0 = Edge(t.Y0, highY), X1 = Edge(t.X1, highX), Y1 = Edge(t.Y1, highY),
                Precincts = new PrecinctBand[r.PrecinctsWide * r.PrecinctsHigh]
            };
            for (int i = 0; i < band.Precincts.Length; i++) band.Precincts[i] = new PrecinctBand();
            r.Bands.Add(band);
            if (band.X1 <= band.X0 || band.Y1 <= band.Y0) continue;

            // Precincts are half the size in the sub-bands of the higher levels.
            int px = precinctX - (level == 0 ? 0 : 1), py = precinctY - (level == 0 ? 0 : 1);
            if (px < 0 || py < 0) throw new PdfFormatException("Invalid JPEG 2000 precinct size");
            int width = Math.Min(t.Style.BlockWidthLog2, px), height = Math.Min(t.Style.BlockHeightLog2, py);
            int firstX = r.X0 >> precinctX, firstY = r.Y0 >> precinctY;
            for (int row = band.Y0 >> height; row < CeilShift(band.Y1, height); row++)
            {
                for (int column = band.X0 >> width; column < CeilShift(band.X1, width); column++)
                {
                    int precinct = ((column << width) >> px) - firstX + (((row << height) >> py) - firstY) * r.PrecinctsWide;
                    band.Precincts[precinct].Blocks.Add(new CodeBlock
                    {
                        Column = column, Row = row, X0 = Math.Max(band.X0, column << width), Y0 = Math.Max(band.Y0, row << height),
                        X1 = Math.Min(band.X1, (column + 1) << width), Y1 = Math.Min(band.Y1, (row + 1) << height)
                    });
                }
            }

            foreach (var precinct in band.Precincts)
            {
                if (precinct.Blocks.Count == 0) continue;
                int left = precinct.Blocks[0].Column, top = precinct.Blocks[0].Row;
                foreach (var block in precinct.Blocks)
                {
                    block.Column -= left;
                    block.Row -= top;
                }

                precinct.Inclusion = new TagTree(precinct.Blocks[^1].Column + 1, precinct.Blocks[^1].Row + 1);
                precinct.ZeroPlanes = new TagTree(precinct.Blocks[^1].Column + 1, precinct.Blocks[^1].Row + 1);
            }
        }

        return r;
    }

    private IEnumerable<(Resolution, int, int)> GetPackets(Tile tile, TileComponent[] prepared, CodingStyle style)
    {
        var changes = tile.OrderChanges.Count > 0 ? tile.OrderChanges : defaults.OrderChanges;
        if (changes.Count == 0)
        {
            foreach (var packet in GetPackets(tile, prepared, style.Progression, style.Layers, _ => true)) yield return packet;
            yield break;
        }

        // Later parts of the tile can add to these, and no packet comes twice.
        var seen = new HashSet<(Resolution, int, int)>();
        for (int i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            foreach (var packet in GetPackets(tile, prepared, change.Progression, Math.Min(style.Layers, change.EndLayer), p =>
                         p.R >= change.FirstResolution && p.R < change.EndResolution && p.C >= change.FirstComponent && p.C < change.EndComponent))
            {
                if (seen.Add(packet)) yield return packet;
            }
        }
    }

    private IEnumerable<(Resolution, int, int)> GetPackets(Tile tile, TileComponent[] prepared, int progression, int layers,
        Func<(int C, int R), bool> includes)
    {
        // Each precinct, with its place in the image.
        var all = new List<(int C, int R, int K, long X, long Y, Resolution Resolution)>();
        for (int c = 0; c < prepared.Length; c++)
        {
            for (int r = 0; r < prepared[c].Resolutions.Length; r++)
            {
                if (!includes((c, r))) continue;
                var resolution = prepared[c].Resolutions[r];
                int shift = prepared[c].Style.Levels - r;
                for (int k = 0; k < resolution.PrecinctsWide * resolution.PrecinctsHigh; k++)
                {
                    long px = (long)((resolution.X0 >> resolution.PrecinctWidthLog2) + k % resolution.PrecinctsWide) << (resolution.PrecinctWidthLog2 + shift);
                    long py = (long)((resolution.Y0 >> resolution.PrecinctHeightLog2) + k / resolution.PrecinctsWide) << (resolution.PrecinctHeightLog2 + shift);
                    all.Add((c, r, k, Math.Max(tile.X0, px * components[c].StepX), Math.Max(tile.Y0, py * components[c].StepY), resolution));
                }
            }
        }

        switch (progression)
        {
            case 0:
                var byResolution = all.OrderBy(p => p.R).ThenBy(p => p.C).ThenBy(p => p.K).ToList();
                return Enumerable.Range(0, layers).SelectMany(l => byResolution.Select(p => (p.Resolution, p.K, l)));
            case 1:
                return all.GroupBy(p => p.R).OrderBy(g => g.Key).SelectMany(g =>
                    Enumerable.Range(0, layers).SelectMany(l => g.OrderBy(p => p.C).ThenBy(p => p.K).Select(p => (p.Resolution, p.K, l))));
        }

        var ordered = progression switch
        {
            2 => all.OrderBy(p => p.R).ThenBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.C).ThenBy(p => p.K),
            3 => all.OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.C).ThenBy(p => p.R).ThenBy(p => p.K),
            4 => all.OrderBy(p => p.C).ThenBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.R).ThenBy(p => p.K),
            _ => throw new PdfFormatException("Unknown JPEG 2000 progression order")
        };
        return ordered.SelectMany(p => Enumerable.Range(0, layers).Select(l => (p.Resolution, p.K, l)));
    }

    private sealed class BitReader(byte[] data, int position, int end)
    {
        private int buffer, count;
        private bool stuffed;

        public int Position { get; set; } = position;

        /// <summary>Whether ones follow the end, rather than that being an error.</summary>
        public bool PadsWithOnes { get; init; }

        public int ReadBit()
        {
            if (count == 0)
            {
                if (Position >= end && PadsWithOnes) return 1;
                if (Position >= end) throw new PdfFormatException("JPEG 2000 packet ends early");
                buffer = data[Position++];
                // A bit of zero is added after a byte of ones.
                count = stuffed ? 7 : 8;
                stuffed = buffer == 0xff;
            }

            return (buffer >> --count) & 1;
        }

        public int ReadBits(int length)
        {
            int value = 0;
            while (length-- > 0) value = (value << 1) | ReadBit();
            return value;
        }

        public void Align()
        {
            count = 0;
            if (stuffed) Position++;
            stuffed = false;
        }

        public void SkipMarker(int marker, int length)
        {
            if (Position + 1 < end && data[Position] == 0xff && data[Position + 1] == marker) Position += length;
        }
    }

    /// <summary>A tree that codes the smallest values of areas before the values themselves.</summary>
    private sealed class TagTree
    {
        private readonly List<(int Width, int Offset)> levels = [];
        private readonly int[] values, low;

        public TagTree(int width, int height)
        {
            int total = 0;
            while (true)
            {
                levels.Add((width, total));
                total += width * height;
                if (width * height <= 1) break;
                (width, height) = ((width + 1) / 2, (height + 1) / 2);
            }

            values = new int[total];
            values.AsSpan().Fill(int.MaxValue);
            low = new int[total];
        }

        /// <summary>Reads as much as is needed to tell whether the value is below the threshold.</summary>
        public bool IsBelow(int column, int row, int threshold, BitReader reader)
        {
            int bound = 0, node = 0;
            for (int level = levels.Count - 1; level >= 0; level--)
            {
                node = levels[level].Offset + (row >> level) * levels[level].Width + (column >> level);
                bound = low[node] = Math.Max(low[node], bound);
                while (bound < threshold && bound < values[node])
                {
                    if (reader.ReadBit() != 0) values[node] = bound;
                    else bound++;
                }

                low[node] = bound;
            }

            return values[node] < threshold;
        }
    }

    private void ReadPackets(Tile tile, int position, int end)
    {
        var reader = new BitReader(data, position, end);
        var style = tile.Style!;
        var queue = new List<(Segment Segment, int Length)>();
        while (reader.Position < end && tile.Packets!.MoveNext())
        {
            var (resolution, precinct, layer) = tile.Packets.Current;
            if (style.UsesSop) reader.SkipMarker(0x91, 6);
            queue.Clear();
            if (reader.ReadBit() != 0)
            {
                foreach (var band in resolution.Bands)
                {
                    var part = band.Precincts[precinct];
                    foreach (var block in part.Blocks)
                    {
                        if (block.Included)
                        {
                            if (reader.ReadBit() == 0) continue;
                        }
                        else
                        {
                            if (!part.Inclusion!.IsBelow(block.Column, block.Row, layer + 1, reader)) continue;
                            block.Included = true;
                            while (!part.ZeroPlanes!.IsBelow(block.Column, block.Row, block.ZeroPlanes + 1, reader)) block.ZeroPlanes++;
                        }

                        int passes = ReadPassCount(reader);
                        while (reader.ReadBit() != 0) block.LengthBits++;
                        block.Passes += passes;
                        while (passes > 0)
                        {
                            var segment = block.GetSegment(resolution.Style);
                            int count = Math.Min(passes, segment.MaxPasses - segment.Passes), bits = block.LengthBits + int.Log2(count);
                            if (bits > 31) throw new PdfFormatException("Invalid JPEG 2000 packet");
                            segment.Passes += count;
                            passes -= count;
                            queue.Add((segment, reader.ReadBits(bits)));
                        }
                    }
                }
            }

            reader.Align();
            if (style.UsesEph) reader.SkipMarker(0x92, 2);
            foreach (var (segment, length) in queue)
            {
                int available = Math.Clamp(end - reader.Position, 0, length);
                segment.Data.Add((reader.Position, available));
                reader.Position += length;
            }
        }
    }

    private static int ReadPassCount(BitReader reader)
    {
        if (reader.ReadBit() == 0) return 1;
        if (reader.ReadBit() == 0) return 2;
        int value = reader.ReadBits(2);
        if (value < 3) return value + 3;
        value = reader.ReadBits(5);
        return value < 31 ? value + 6 : reader.ReadBits(7) + 37;
    }

    private void TransformTile(Tile tile)
    {
        var results = new float[components.Count][];
        for (int c = 0; c < components.Count; c++) results[c] = TransformComponent(tile.Components![c], components[c].Precision);

        if (tile.Style!.ComponentTransform && results.Length >= 3 && results[0].Length == results[1].Length && results[0].Length == results[2].Length)
        {
            var (a, b, c) = (results[0], results[1], results[2]);
            bool reversible = tile.Components![0].Style.Reversible;
            for (int i = 0; i < a.Length; i++)
            {
                float y = a[i], cb = b[i], cr = c[i];
                if (reversible)
                {
                    float g = y - MathF.Floor((cb + cr) / 4);
                    (a[i], b[i], c[i]) = (cr + g, g, cb + g);
                }
                else
                {
                    (a[i], b[i], c[i]) = (y + 1.402f * cr, y - 0.34413f * cb - 0.71414f * cr, y + 1.772f * cb);
                }
            }
        }

        for (int c = 0; c < results.Length; c++)
        {
            var t = tile.Components![c];
            int width = t.X1 - t.X0;
            for (int y = t.Y0; y < t.Y1; y++)
                results[c].AsSpan((y - t.Y0) * width, width).CopyTo(components[c].Samples.AsSpan((y - components[c].Top) * components[c].Width + t.X0 - components[c].Left));
        }
    }

    private float[] TransformComponent(TileComponent t, int precision)
    {
        float[] result = [];
        int step = 0;
        for (int level = 0; level < t.Resolutions.Length; level++)
        {
            var r = t.Resolutions[level];
            int width = r.X1 - r.X0, height = r.Y1 - r.Y0;
            var items = new float[width * height];
            if (level > 0)
            {
                // The lower resolution goes where the low frequencies are.
                var lower = t.Resolutions[level - 1];
                int lowerWidth = lower.X1 - lower.X0;
                for (int y = lower.Y0; y < lower.Y1; y++)
                    for (int x = lower.X0; x < lower.X1; x++)
                        items[(2 * y - r.Y0) * width + 2 * x - r.X0] = result[(y - lower.Y0) * lowerWidth + x - lower.X0];
            }

            foreach (var band in r.Bands)
            {
                int exponent, mantissa;
                if (t.Quantization.Derived)
                {
                    (exponent, mantissa) = t.Quantization.Steps[0];
                    if (level > 0) exponent += 1 - level;
                }
                else
                {
                    (exponent, mantissa) = t.Quantization.Steps[step++];
                }

                int gain = (band.HighX ? 1 : 0) + (band.HighY ? 1 : 0);
                float delta = t.Style.Reversible ? 1 : (float)(Math.Pow(2, precision + gain - exponent) * (1 + mantissa / 2048.0));
                int planes = t.Quantization.GuardBits + exponent - 1;
                foreach (var precinct in band.Precincts)
                    foreach (var block in precinct.Blocks)
                        if (block.Passes > 0) DecodeBlock(block, band, level > 0, r, items, width, delta, planes, t.Style);
            }

            if (level > 0) Wavelet.Inverse(items, width, height, r.X0 & 1, r.Y0 & 1, t.Style.Reversible);
            result = items;
        }

        return result;
    }

    private void DecodeBlock(CodeBlock block, SubBand band, bool interleave, Resolution r, float[] items, int stride, float delta, int planes, CodingStyle style)
    {
        int width = block.X1 - block.X0, height = block.Y1 - block.Y0;
        var model = new BitModel(width, height, band.HighX, band.HighY, block.ZeroPlanes, style.StripeCausal);
        int pass = 0, type = 2;
        foreach (var segment in block.Segments)
        {
            var encoded = new byte[segment.Data.Sum(d => d.Length)];
            int position = 0;
            foreach (var (start, length) in segment.Data)
            {
                data.AsSpan(start, length).CopyTo(encoded.AsSpan(position));
                position += length;
            }

            model.Start(encoded, style.Bypass && pass >= 10 && type != 2);
            for (int i = 0; i < segment.Passes; i++, pass++, type = (type + 1) % 3)
            {
                if (type == 0) model.RunSignificancePass();
                else if (type == 1) model.RunRefinementPass();
                else
                {
                    model.RunCleanupPass();
                    if (style.SegmentationSymbols) model.CheckSegmentationSymbol();
                }

                if (style.ResetContexts) model.Reset();
            }
        }

        for (int y = 0, i = 0; y < height; y++)
        {
            int row = interleave ? 2 * (block.Y0 + y) + (band.HighY ? 1 : 0) - r.Y0 : block.Y0 + y - r.Y0;
            for (int x = 0; x < width; x++, i++)
            {
                int magnitude = model.Magnitudes[i];
                if (magnitude == 0) continue;
                int missing = planes - model.BitsDecoded[i];
                // A value that was cut short is most likely in the middle of its range.
                float value = style.Reversible && missing <= 0 ? magnitude : (magnitude + 0.5f) * MathF.Pow(2, missing);
                int column = interleave ? 2 * (block.X0 + x) + (band.HighX ? 1 : 0) - r.X0 : block.X0 + x - r.X0;
                items[row * stride + column] = (model.Signs[i] != 0 ? -value : value) * delta;
            }
        }
    }

    /// <summary>Decodes the bit planes of a code block.</summary>
    private sealed class BitModel
    {
        private const int UniformContext = 17, RunLengthContext = 18;
        private const byte Processed = 1, FirstRefinement = 2;

        private static readonly byte[] LowContexts =
        [
            0, 5, 8, 0, 3, 7, 8, 0, 4, 7, 8, 0, 0, 0, 0, 0, 1, 6, 8, 0, 3, 7, 8, 0, 4, 7, 8, 0, 0, 0, 0, 0, 2, 6, 8, 0, 3, 7, 8, 0, 4, 7, 8, 0,
            0, 0, 0, 0, 2, 6, 8, 0, 3, 7, 8, 0, 4, 7, 8, 0, 0, 0, 0, 0, 2, 6, 8, 0, 3, 7, 8, 0, 4, 7, 8
        ];

        private static readonly byte[] HighXContexts =
        [
            0, 3, 4, 0, 5, 7, 7, 0, 8, 8, 8, 0, 0, 0, 0, 0, 1, 3, 4, 0, 6, 7, 7, 0, 8, 8, 8, 0, 0, 0, 0, 0, 2, 3, 4, 0, 6, 7, 7, 0, 8, 8, 8, 0,
            0, 0, 0, 0, 2, 3, 4, 0, 6, 7, 7, 0, 8, 8, 8, 0, 0, 0, 0, 0, 2, 3, 4, 0, 6, 7, 7, 0, 8, 8, 8
        ];

        private static readonly byte[] HighBothContexts =
        [
            0, 1, 2, 0, 1, 2, 2, 0, 2, 2, 2, 0, 0, 0, 0, 0, 3, 4, 5, 0, 4, 5, 5, 0, 5, 5, 5, 0, 0, 0, 0, 0, 6, 7, 7, 0, 7, 7, 7, 0, 7, 7, 7, 0,
            0, 0, 0, 0, 8, 8, 8, 0, 8, 8, 8, 0, 8, 8, 8, 0, 0, 0, 0, 0, 8, 8, 8, 0, 8, 8, 8, 0, 8, 8, 8
        ];

        private readonly int width, height;
        private readonly byte[] labels, neighbours, flags, contexts = new byte[19];
        private readonly bool causal;
        private ArithmeticDecoder decoder = null!;
        private BitReader? raw;

        public BitModel(int width, int height, bool highX, bool highY, int zeroPlanes, bool causal)
        {
            (this.width, this.height, this.causal) = (width, height, causal);
            labels = highX ? highY ? HighBothContexts : HighXContexts : LowContexts;
            int count = width * height;
            neighbours = new byte[count];
            flags = new byte[count];
            Signs = new byte[count];
            Magnitudes = new int[count];
            BitsDecoded = new byte[count];
            BitsDecoded.AsSpan().Fill((byte)zeroPlanes);
            Reset();
        }

        /// <summary>Goes on with other data.</summary>
        /// <param name="encoded">The data.</param>
        /// <param name="isRaw">Whether the bits were stored as they are.</param>
        public void Start(byte[] encoded, bool isRaw)
        {
            raw = isRaw ? new BitReader(encoded, 0, encoded.Length) { PadsWithOnes = true } : null;
            if (!isRaw) decoder = new ArithmeticDecoder(encoded, 0, encoded.Length);
        }

        private int ReadBit(int context) => raw is not null ? raw.ReadBit() : decoder.ReadBit(contexts, context);

        public byte[] Signs { get; }
        public int[] Magnitudes { get; }
        public byte[] BitsDecoded { get; }

        public void Reset()
        {
            contexts.AsSpan().Clear();
            contexts[0] = 4 << 1;
            contexts[UniformContext] = 46 << 1;
            contexts[RunLengthContext] = 3 << 1;
        }

        // Counts neighbours: sideways in bits 0-1, up and down in bits 2-3 and diagonally in bits 4-6.
        private void SetSignificant(int row, int column, int index)
        {
            Signs[index] = (byte)ReadSign(row, column, index);
            Magnitudes[index] = 1;
            flags[index] |= FirstRefinement;
            bool left = column > 0, right = column + 1 < width;
            foreach (int i in (ReadOnlySpan<int>)[row > 0 && !(causal && row % 4 == 0) ? index - width : -1, row + 1 < height ? index + width : -1])
            {
                if (i < 0) continue;
                if (left) neighbours[i - 1] += 0x10;
                if (right) neighbours[i + 1] += 0x10;
                neighbours[i] += 4;
            }

            if (left) neighbours[index - 1]++;
            if (right) neighbours[index + 1]++;
        }

        private int ReadSign(int row, int column, int index)
        {
            if (raw is not null) return raw.ReadBit();
            int Sign(bool exists, int i) => exists && Magnitudes[i] != 0 ? 1 - 2 * Signs[i] : 0;
            int horizontal = Math.Clamp(Sign(column > 0, index - 1) + Sign(column + 1 < width, index + 1), -1, 1);
            int vertical = Math.Clamp(Sign(row > 0, index - width) + Sign(row + 1 < height && !(causal && row % 4 == 3), index + width), -1, 1);
            int contribution = 3 * horizontal + vertical;
            return contribution >= 0 ? decoder.ReadBit(contexts, 9 + contribution) : decoder.ReadBit(contexts, 9 - contribution) ^ 1;
        }

        public void RunSignificancePass()
        {
            for (int top = 0; top < height; top += 4)
            {
                int bottom = Math.Min(top + 4, height);
                for (int column = 0; column < width; column++)
                {
                    for (int row = top, index = top * width + column; row < bottom; row++, index += width)
                    {
                        flags[index] &= unchecked((byte)~Processed);
                        if (Magnitudes[index] != 0 || neighbours[index] == 0) continue;
                        if (ReadBit(labels[neighbours[index]]) != 0) SetSignificant(row, column, index);
                        BitsDecoded[index]++;
                        flags[index] |= Processed;
                    }
                }
            }
        }

        public void RunRefinementPass()
        {
            for (int top = 0; top < height; top += 4)
            {
                int bottom = Math.Min(top + 4, height);
                for (int column = 0; column < width; column++)
                {
                    for (int row = top, index = top * width + column; row < bottom; row++, index += width)
                    {
                        if (Magnitudes[index] == 0 || (flags[index] & Processed) != 0) continue;
                        int context = 16;
                        if ((flags[index] & FirstRefinement) != 0)
                        {
                            flags[index] ^= FirstRefinement;
                            context = neighbours[index] == 0 ? 14 : 15;
                        }

                        Magnitudes[index] = (Magnitudes[index] << 1) | ReadBit(context);
                        BitsDecoded[index]++;
                        flags[index] |= Processed;
                    }
                }
            }
        }

        public void RunCleanupPass()
        {
            for (int top = 0; top < height; top += 4)
            {
                int bottom = Math.Min(top + 4, height);
                for (int column = 0; column < width; column++)
                {
                    int first = top * width + column, row = top;
                    bool empty = bottom - top == 4;
                    for (int i = 0; i < 4 && empty; i++) empty = flags[first + i * width] == 0 && neighbours[first + i * width] == 0;
                    if (empty)
                    {
                        // Four at once.
                        int skipped = 4;
                        if (decoder.ReadBit(contexts, RunLengthContext) != 0)
                        {
                            skipped = (decoder.ReadBit(contexts, UniformContext) << 1) | decoder.ReadBit(contexts, UniformContext);
                            SetSignificant(top + skipped, column, first + skipped * width);
                            skipped++;
                        }

                        for (int i = 0; i < skipped; i++) BitsDecoded[first + i * width]++;
                        row += skipped;
                    }

                    for (int index = row * width + column; row < bottom; row++, index += width)
                    {
                        if (Magnitudes[index] != 0 || (flags[index] & Processed) != 0) continue;
                        if (ReadBit(labels[neighbours[index]]) != 0) SetSignificant(row, column, index);
                        BitsDecoded[index]++;
                    }
                }
            }
        }

        public void CheckSegmentationSymbol()
        {
            int symbol = 0;
            for (int i = 0; i < 4; i++) symbol = (symbol << 1) | decoder.ReadBit(contexts, UniformContext);
            if (symbol != 0xa) throw new PdfFormatException("Invalid JPEG 2000 segmentation symbol");
        }
    }

    /// <summary>Puts frequencies back together.</summary>
    private static class Wavelet
    {
        private const int Padding = 5;
        private const int Lanes = 16;

        public static void Inverse(float[] items, int width, int height, int oddX, int oddY, bool reversible)
        {
            var row = new float[width + 2 * Padding + 1];
            for (int y = 0; y < height; y++)
            {
                var line = items.AsSpan(y * width, width);
                line.CopyTo(row.AsSpan(Padding + oddX));
                Filter(row, Padding + oddX, width, oddX, reversible);
                row.AsSpan(Padding + oddX, width).CopyTo(line);
            }

            // Several columns at a time are kinder to the cache.
            var columns = Enumerable.Range(0, Lanes).Select(_ => new float[height + 2 * Padding + 1]).ToArray();
            for (int x = 0; x < width; x += Lanes)
            {
                int count = Math.Min(Lanes, width - x);
                for (int y = 0, i = x; y < height; y++, i += width)
                    for (int c = 0; c < count; c++) columns[c][Padding + oddY + y] = items[i + c];
                for (int c = 0; c < count; c++) Filter(columns[c], Padding + oddY, height, oddY, reversible);
                for (int y = 0, i = x; y < height; y++, i += width)
                    for (int c = 0; c < count; c++) items[i + c] = columns[c][Padding + oddY + y];
            }
        }

        // The samples are at the offset, and the low frequencies are where the distance from the padding is even.
        private static void Filter(float[] x, int offset, int length, int odd, bool reversible)
        {
            if (length == 0) return;
            if (length == 1)
            {
                if (odd != 0) x[offset] *= 0.5f;
                return;
            }

            // Mirror the samples at both ends.
            int period = 2 * (length - 1);
            for (int i = 1; i <= Padding - 1 && offset - i >= 0; i++) x[offset - i] = x[offset + Mirror(i, period, length)];
            for (int i = 0; i < Padding && offset + length + i < x.Length; i++) x[offset + length + i] = x[offset + Mirror(length + i, period, length)];

            int start = Padding, end = offset + length;
            if (reversible)
            {
                for (int n = start; n < end + 1; n += 2) x[n] -= MathF.Floor((x[n - 1] + x[n + 1] + 2) / 4);
                for (int n = start - 1 + 2 * (1 - odd); n < end; n += 2) x[n] += MathF.Floor((x[n - 1] + x[n + 1]) / 2);
                return;
            }

            const float alpha = -1.586134342059924f, beta = -0.052980118572961f, gamma = 0.882911075530934f, delta = 0.443506852043971f,
                k = 1.230174104914001f;
            for (int n = start - 4; n < end + 4 && n < x.Length; n++) x[n] *= ((n - start) & 1) == 0 ? k : 1 / k;
            for (int n = start - 2; n < end + 3 && n + 1 < x.Length; n += 2) x[n] -= delta * (x[n - 1] + x[n + 1]);
            for (int n = start - 1; n < end + 2 && n + 1 < x.Length; n += 2) x[n] -= gamma * (x[n - 1] + x[n + 1]);
            for (int n = start; n < end + 1 && n + 1 < x.Length; n += 2) x[n] -= beta * (x[n - 1] + x[n + 1]);
            for (int n = start + 1; n < end && n + 1 < x.Length; n += 2) x[n] -= alpha * (x[n - 1] + x[n + 1]);
        }

        private static int Mirror(int i, int period, int length)
        {
            i %= period;
            return i < length ? i : period - i;
        }
    }

    private RawImage CreateImage(bool indexed)
    {
        int width = x1 - x0, height = y1 - y0;
        // The PDF has its own palette then.
        if (indexed) (palette, mapping) = (null, null);
        var channels = new List<byte[]>();
        foreach (var (index, usesPalette, column) in mapping ?? Enumerable.Range(0, palette is null ? components.Count : palette.Length)
                     .Select(i => palette is null ? (i, false, 0) : (0, true, i)).ToList())
        {
            if (index >= components.Count) throw new PdfFormatException("Invalid JPEG 2000 channel");
            var c = components[index];
            var entries = usesPalette && palette is not null && column < palette.Length ? palette[column] : null;
            var channel = new byte[width * height];
            double half = 1L << (c.Precision - 1);
            for (int y = 0, p = 0; y < height; y++)
            {
                int row = Math.Clamp((y + y0) / c.StepY - c.Top, 0, c.Height - 1) * c.Width;
                for (int x = 0; x < width; x++, p++)
                {
                    double value = Math.Round(c.Samples[row + Math.Clamp((x + x0) / c.StepX - c.Left, 0, c.Width - 1)] + half);
                    channel[p] = entries is not null ? entries[(int)Math.Clamp(value, 0, entries.Length - 1)] : indexed ? (byte)Math.Clamp(value, 0, 255) : Scale(value, c.Precision);
                }
            }

            channels.Add(channel);
        }

        // Without a definition, a channel that the color space has no use for is opacity.
        byte[]? alpha = null;
        int expected = enumeratedSpace switch { 16 or 18 => 3, 17 => 1, _ => channels.Count is 2 ? 1 : channels.Count };
        if (alphaChannel < 0 && channels.Count == expected + 1) alphaChannel = expected;
        if (alphaChannel >= 0 && alphaChannel < channels.Count && channels.Count > 1)
        {
            alpha = channels[alphaChannel];
            channels.RemoveAt(alphaChannel);
        }

        int count = channels.Count;
        var result = new byte[checked(width * height * count)];
        for (int c = 0; c < count; c++)
            for (int i = 0, p = c; i < channels[c].Length; i++, p += count) result[p] = channels[c][i];
        if (enumeratedSpace == 18 && count == 3)
        {
            for (int p = 0; p < result.Length; p += 3)
            {
                double y = result[p], cb = result[p + 1] - 128.0, cr = result[p + 2] - 128.0;
                result[p] = (byte)Math.Clamp(y + 1.402 * cr + 0.5, 0, 255);
                result[p + 1] = (byte)Math.Clamp(y - 0.34413 * cb - 0.71414 * cr + 0.5, 0, 255);
                result[p + 2] = (byte)Math.Clamp(y + 1.772 * cb + 0.5, 0, 255);
            }
        }

        return new RawImage(width, height, count, 8, result)
        {
            Alpha = alpha, Space = count switch { 1 => ColorSpace.Gray, 3 => ColorSpace.Rgb, 4 => ColorSpace.Cmyk, _ => null }
        };
    }
}
