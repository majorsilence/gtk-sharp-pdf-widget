/* Copyright 2012, 2014 Mozilla Foundation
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

using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Graphics;
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>A smooth change of colors over an area.</summary>
internal static class Shading
{
    private const int Stops = 512;
    private const int GridSize = 256;
    private const int MaxVertices = 2_000_000;

    /// <summary>Creates a shader in the shading's own coordinates, or null if nothing would be painted.</summary>
    public static SKShader? Create(IObjectSource xref, object? value, Dict? resources, SKMatrix matrix, bool useBackground)
    {
        var stream = value as BaseStream;
        var dict = value as Dict ?? stream?.Dict ?? throw new PdfFormatException("Invalid shading");
        var space = ColorSpace.Parse(xref, dict.GetRaw("ColorSpace") ?? dict.GetRaw("CS"), resources);
        var function = dict.Has("Function") ? PdfFunction.Parse(xref, dict.Get("Function")) : null;
        SKColor? background = useBackground && dict.TryGetNumbers("Background", space.Components, out var back) ? Color(space, back) : null;

        int type = dict.GetInt("ShadingType");
        var shader = type switch
        {
            1 => FromFunction(dict, space, function, matrix),
            2 or 3 => Gradient(dict, space, function, matrix, type == 3),
            >= 4 and <= 7 when stream is not null => Mesh(new MeshReader(stream, dict, space, function), type, dict, matrix),
            _ => throw new PdfFormatException($"Unknown shading type {type}")
        };

        if (shader is not null && dict.TryGetNumbers("BBox", 4, out var box))
        {
            var bounds = new SKRect((float)box[0], (float)box[1], (float)box[2], (float)box[3]).Standardized;
            using var unclipped = shader;
            // The inner shader is already in the outer space, so undo that while recording.
            if (!matrix.TryInvert(out var inverse)) return null;
            using var local = unclipped.WithLocalMatrix(inverse);
            shader = Record(bounds, matrix, canvas =>
            {
                using var paint = new SKPaint { Shader = local };
                canvas.DrawRect(bounds, paint);
            });
        }

        if (background is not { } color) return shader;
        var solid = SKShader.CreateColor(color);
        if (shader is null) return solid;
        using (solid)
        using (shader) return SKShader.CreateCompose(solid, shader);
    }

    private static SKColor Color(ColorSpace space, ReadOnlySpan<double> values)
    {
        Span<byte> rgb = stackalloc byte[3];
        space.ToRgb(values, rgb);
        return new SKColor(rgb[0], rgb[1], rgb[2]);
    }

    private static SKShader Record(SKRect bounds, SKMatrix matrix, Action<SKCanvas> draw)
    {
        using var recorder = new SKPictureRecorder();
        // The shader puts the corner of its area at zero, so that is where the picture has to be.
        var area = SKRect.Create(bounds.Width, bounds.Height);
        var canvas = recorder.BeginRecording(area);
        canvas.Translate(-bounds.Left, -bounds.Top);
        draw(canvas);
        using var picture = recorder.EndRecording();
        return picture.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, SKFilterMode.Linear,
            SKMatrix.Concat(matrix, SKMatrix.CreateTranslation(bounds.Left, bounds.Top)), area);
    }

    private static SKShader? FromFunction(Dict dict, ColorSpace space, PdfFunction? function, SKMatrix matrix)
    {
        if (function is null) throw new PdfFormatException("Shading has no function");
        if (!dict.TryGetNumbers("Domain", 4, out var domain)) domain = [0, 1, 0, 1];
        if (dict.TryGetNumbers("Matrix", 6, out var own)) matrix = SKMatrix.Concat(matrix, Renderer.ToMatrix(own));

        var pixels = new byte[GridSize * GridSize * 4];
        Span<double> input = stackalloc double[2];
        var output = new double[Math.Max(function.Outputs, space.Components)];
        double width = domain[1] - domain[0], height = domain[3] - domain[2];
        for (int y = 0, p = 0; y < GridSize; y++)
        {
            for (int x = 0; x < GridSize; x++, p += 4)
            {
                input[0] = domain[0] + width * (x + 0.5) / GridSize;
                input[1] = domain[2] + height * (y + 0.5) / GridSize;
                function.Evaluate(input, output);
                space.ToRgb(output, pixels.AsSpan(p, 3));
                pixels[p + 3] = 255;
            }
        }

        using var image = SKImage.FromPixelCopy(new SKImageInfo(GridSize, GridSize, SKColorType.Rgba8888, SKAlphaType.Opaque), pixels);
        var place = new SKMatrix((float)(width / GridSize), 0, (float)domain[0], 0, (float)(height / GridSize), (float)domain[2], 0, 0, 1);
        return image.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, new SKSamplingOptions(SKFilterMode.Linear),
            SKMatrix.Concat(matrix, place));
    }

    private static SKShader? Gradient(Dict dict, ColorSpace space, PdfFunction? function, SKMatrix matrix, bool radial)
    {
        if (function is null) throw new PdfFormatException("Shading has no function");
        if (!dict.TryGetNumbers("Coords", radial ? 6 : 4, out var c)) throw new PdfFormatException("Invalid shading Coords");
        if (!dict.TryGetNumbers("Domain", 2, out var domain)) domain = [0, 1];
        var extend = dict.GetArray("Extend");
        bool before = extend is { Count: > 0 } && extend[0] is true, after = extend is { Count: > 1 } && extend[1] is true;

        var colors = new List<SKColor>();
        var positions = new List<float>();
        void Add(double position, SKColor color)
        {
            // A run of one color only needs its ends.
            if (colors.Count >= 2 && colors[^1] == color && colors[^2] == color) positions[^1] = (float)position;
            else
            {
                colors.Add(color);
                positions.Add((float)position);
            }
        }

        if (!before) Add(0, SKColors.Transparent);
        var output = new double[Math.Max(function.Outputs, space.Components)];
        for (int i = 0; i <= Stops; i++)
        {
            double t = (double)i / Stops;
            function.Evaluate([domain[0] + (domain[1] - domain[0]) * t], output);
            Add(t, Color(space, output));
        }

        if (!after) Add(1, SKColors.Transparent);

        if (!radial)
        {
            if (c[0] == c[2] && c[1] == c[3]) return null;
            return SKShader.CreateLinearGradient(new SKPoint((float)c[0], (float)c[1]), new SKPoint((float)c[2], (float)c[3]),
                colors.ToArray(), positions.ToArray(), SKShaderTileMode.Clamp, matrix);
        }

        if (c[0] == c[3] && c[1] == c[4] && c[2] == c[5]) return null;
        return SKShader.CreateTwoPointConicalGradient(new SKPoint((float)c[0], (float)c[1]), (float)Math.Abs(c[2]),
            new SKPoint((float)c[3], (float)c[4]), (float)Math.Abs(c[5]), colors.ToArray(), positions.ToArray(),
            SKShaderTileMode.Clamp, matrix);
    }

    private sealed class MeshReader(BaseStream stream, Dict dict, ColorSpace space, PdfFunction? function)
    {
        private readonly byte[] data = stream.GetBytes().ToArray();
        private readonly int coordinateBits = dict.GetInt("BitsPerCoordinate"), componentBits = dict.GetInt("BitsPerComponent");
        private readonly double[] decode = dict.TryGetNumbers("Decode", 4 + 2 * (function is null ? space.Components : 1), out var d)
            ? d : throw new PdfFormatException("Invalid mesh Decode");
        private readonly double[] values = new double[Math.Max(space.Components, function?.Outputs ?? 0)];
        private long position;

        public bool HasData => position + 2L * coordinateBits <= data.Length * 8L && coordinateBits is > 0 and <= 32 && componentBits is > 0 and <= 16;

        private uint ReadBits(int count)
        {
            ulong value = 0;
            for (int i = 0; i < count;)
            {
                int index = (int)(position >> 3), offset = (int)(position & 7), take = Math.Min(8 - offset, count - i);
                int b = index < data.Length ? data[index] : 0;
                value = (value << take) | (uint)((b >> (8 - offset - take)) & ((1 << take) - 1));
                position += take;
                i += take;
            }

            return (uint)value;
        }

        public int ReadFlag() => (int)ReadBits(dict.GetInt("BitsPerFlag")) & 3;
        public void Align() => position = (position + 7) & ~7L;

        public SKPoint ReadPoint()
        {
            double max = Math.Pow(2, coordinateBits) - 1;
            double x = ReadBits(coordinateBits) / max, y = ReadBits(coordinateBits) / max;
            return new SKPoint((float)(decode[0] + x * (decode[1] - decode[0])), (float)(decode[2] + y * (decode[3] - decode[2])));
        }

        public SKColor ReadColor()
        {
            double max = Math.Pow(2, componentBits) - 1;
            Span<double> read = stackalloc double[(decode.Length - 4) / 2];
            for (int i = 0; i < read.Length; i++)
                read[i] = decode[4 + 2 * i] + ReadBits(componentBits) / max * (decode[5 + 2 * i] - decode[4 + 2 * i]);
            if (function is null) return Color(space, read);
            function.Evaluate(read, values);
            return Color(space, values);
        }
    }

    private static SKShader? Mesh(MeshReader reader, int type, Dict dict, SKMatrix matrix)
    {
        var points = new List<SKPoint>();
        var colors = new List<SKColor>();
        void Vertex(SKPoint p, SKColor c)
        {
            points.Add(p);
            colors.Add(c);
        }

        void Lattice(SKPoint[] p, SKColor[] c, int perRow)
        {
            for (int i = 0; i + perRow < p.Length; i++)
            {
                if (i % perRow == perRow - 1) continue;
                foreach (int n in (ReadOnlySpan<int>)[i, i + 1, i + perRow, i + 1, i + perRow, i + perRow + 1])
                    if (n < p.Length) Vertex(p[n], c[n]);
            }
        }

        switch (type)
        {
            case 4:
                while (reader.HasData && points.Count < MaxVertices)
                {
                    int flag = reader.ReadFlag();
                    var (p, c) = (reader.ReadPoint(), reader.ReadColor());
                    reader.Align();
                    int count = points.Count;
                    if (flag == 0 || count < 3)
                    {
                        Vertex(p, c);
                        for (int i = 0; i < 2; i++)
                        {
                            reader.ReadFlag();
                            Vertex(reader.ReadPoint(), reader.ReadColor());
                            reader.Align();
                        }
                    }
                    else
                    {
                        int first = flag == 1 ? count - 2 : count - 3;
                        Vertex(points[first], colors[first]);
                        Vertex(points[count - 1], colors[count - 1]);
                        Vertex(p, c);
                    }
                }

                break;
            case 5:
                int perRow = dict.GetInt("VerticesPerRow");
                if (perRow < 2) throw new PdfFormatException("Invalid VerticesPerRow");
                var (rowPoints, rowColors) = (new List<SKPoint>(), new List<SKColor>());
                while (reader.HasData && rowPoints.Count < MaxVertices)
                {
                    rowPoints.Add(reader.ReadPoint());
                    rowColors.Add(reader.ReadColor());
                }

                Lattice(rowPoints.ToArray(), rowColors.ToArray(), perRow);
                break;
            default:
                ReadPatches(reader, type == 7, (p, c) =>
                {
                    if (points.Count < MaxVertices) Lattice(Split(p, c, out var split), split, PatchSteps + 1);
                });
                break;
        }

        // An incomplete triangle at the end is dropped.
        int usable = points.Count / 3 * 3;
        if (usable == 0) return null;
        var vertices = points.GetRange(0, usable).ToArray();
        var bounds = new SKRect(vertices.Min(p => p.X), vertices.Min(p => p.Y), vertices.Max(p => p.X), vertices.Max(p => p.Y));
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        return Record(bounds, matrix, canvas =>
        {
            using var paint = new SKPaint { Color = SKColors.White };
            canvas.DrawVertices(SKVertexMode.Triangles, vertices, null, colors.GetRange(0, usable).ToArray(), SKBlendMode.Dst, null, paint);
        });
    }

    private const int PatchSteps = 12;

    // The control points are in rows: p[row * 4 + column]. The colors are for the corners 0, 3, 12 and 15.
    private static void ReadPatches(MeshReader reader, bool tensor, Action<SKPoint[], SKColor[]> add)
    {
        var p = new SKPoint[16];
        var c = new SKColor[4];
        bool first = true;
        while (reader.HasData)
        {
            int flag = reader.ReadFlag();
            if (first) flag = 0;
            first = false;
            var old = (SKPoint[])p.Clone();
            var oldColors = (SKColor[])c.Clone();
            int[] shared = flag switch { 1 => [12, 13, 14, 15], 2 => [15, 11, 7, 3], 3 => [3, 2, 1, 0], _ => [] };
            int[] sharedColors = flag switch { 1 => [2, 3], 2 => [3, 1], 3 => [1, 0], _ => [] };

            int[] edge = [0, 4, 8, 12, 13, 14, 15, 11, 7, 3, 2, 1];
            for (int i = 0; i < 12; i++) p[edge[i]] = i < shared.Length ? old[shared[i]] : reader.ReadPoint();
            if (tensor)
            {
                foreach (int i in (ReadOnlySpan<int>)[5, 9, 10, 6]) p[i] = reader.ReadPoint();
            }
            else
            {
                SKPoint Inner(int a, int far, int b1, int b2, int c1, int c2, int d1, int d2) => new(
                    (-4 * p[a].X - p[far].X + 6 * (p[b1].X + p[b2].X) - 2 * (p[c1].X + p[c2].X) + 3 * (p[d1].X + p[d2].X)) / 9,
                    (-4 * p[a].Y - p[far].Y + 6 * (p[b1].Y + p[b2].Y) - 2 * (p[c1].Y + p[c2].Y) + 3 * (p[d1].Y + p[d2].Y)) / 9);
                p[5] = Inner(0, 15, 4, 1, 12, 3, 13, 7);
                p[6] = Inner(3, 12, 2, 7, 0, 15, 4, 14);
                p[9] = Inner(12, 3, 8, 13, 0, 15, 11, 1);
                p[10] = Inner(15, 0, 11, 14, 12, 3, 2, 8);
            }

            int[] corners = [0, 2, 3, 1];
            for (int i = 0; i < 4; i++) c[corners[i]] = i < sharedColors.Length ? oldColors[sharedColors[i]] : reader.ReadColor();
            reader.Align();
            add(p, c);
        }
    }

    private static readonly double[][] Bernstein = Enumerable.Range(0, PatchSteps + 1).Select(i =>
    {
        double t = (double)i / PatchSteps, u = 1 - t;
        return new[] { u * u * u, 3 * t * u * u, 3 * t * t * u, t * t * t };
    }).ToArray();

    private static SKPoint[] Split(SKPoint[] p, SKColor[] c, out SKColor[] colors)
    {
        const int size = PatchSteps + 1;
        var points = new SKPoint[size * size];
        colors = new SKColor[size * size];
        for (int row = 0, k = 0; row < size; row++)
        {
            for (int column = 0; column < size; column++, k++)
            {
                double x = 0, y = 0;
                for (int i = 0; i < 16; i++)
                {
                    double m = Bernstein[row][i >> 2] * Bernstein[column][i & 3];
                    x += p[i].X * m;
                    y += p[i].Y * m;
                }

                points[k] = new SKPoint((float)x, (float)y);
                double v = (double)row / PatchSteps, u = (double)column / PatchSteps;
                byte Mix(byte a, byte b, byte d, byte e) => (byte)((a * (1 - u) + b * u) * (1 - v) + (d * (1 - u) + e * u) * v);
                colors[k] = new SKColor(Mix(c[0].Red, c[1].Red, c[2].Red, c[3].Red), Mix(c[0].Green, c[1].Green, c[2].Green, c[3].Green),
                    Mix(c[0].Blue, c[1].Blue, c[2].Blue, c[3].Blue));
            }
        }

        return points;
    }
}
