/* This file is part of Majorsilence.PdfJs, which is licensed under the Apache License, Version 2.0.
 * It does the work that pdf.js leaves to the qcms library, and is not derived from it; see NOTICE.md.
 */
using System.Buffers.Binary;
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Graphics;

/// <summary>Converts from the colors that an ICC profile describes to sRGB, with the perceptual intent.</summary>
internal sealed class IccProfile
{
    private const int MaxTableSize = 1 << 24;

    // From XYZ with a white of D50 to linear sRGB.
    private static readonly double[] ToSrgb =
        [3.1338561, -1.6168667, -0.4906146, -0.9787684, 1.9161415, 0.0334540, 0.0719453, -0.2289914, 1.4052427];

    private static readonly double[] D50 = [0.9642, 1, 0.8249];

    private readonly byte[] data;
    private readonly Dictionary<string, (int Start, int Length)> tags = new();
    private readonly bool isLab;
    private readonly Curve[]? curves;
    private readonly double[]? matrix;
    private readonly Pipeline? pipeline;

    // The results at regular intervals, which the others are found between.
    private readonly float[]? grid;
    private readonly int gridSize;

    private IccProfile(byte[] data)
    {
        this.data = data;
        if (data.Length < 132) throw new PdfFormatException("ICC profile is too short");
        Components = Signature(16) switch
        {
            "GRAY" => 1,
            "RGB " => 3,
            "CMYK" => 4,
            _ => throw new PdfFormatException("ICC profile has an unsupported color space")
        };
        isLab = Signature(20) switch
        {
            "Lab " => true,
            "XYZ " => false,
            _ => throw new PdfFormatException("ICC profile has an unsupported connection space")
        };
        uint count = U32(128);
        for (int i = 0; i < Math.Min(count, 200); i++)
        {
            int entry = 132 + i * 12;
            uint start = U32(entry + 4), length = U32(entry + 8);
            if ((long)start + length <= data.Length) tags.TryAdd(Signature(entry), ((int)start, (int)length));
        }

        if (Components == 1 && tags.TryGetValue("kTRC", out var gray))
        {
            curves = [Curve.Read(data, gray.Start, out _)];
            return;
        }

        if (tags.TryGetValue("A2B0", out var table) || tags.TryGetValue("A2B1", out table))
        {
            pipeline = ReadPipeline(table.Start);
            gridSize = Components switch { 1 => 256, 3 => 33, _ => 17 };
            grid = CreateGrid();
            return;
        }

        if (Components != 3 || isLab) throw new PdfFormatException("ICC profile has no usable tables");
        curves = new Curve[3];
        matrix = new double[9];
        string[] names = ["r", "g", "b"];
        for (int i = 0; i < 3; i++)
        {
            if (!tags.TryGetValue(names[i] + "TRC", out var curve) || !tags.TryGetValue(names[i] + "XYZ", out var column))
                throw new PdfFormatException("ICC profile lacks a color");
            curves[i] = Curve.Read(data, curve.Start, out _);
            for (int j = 0; j < 3; j++) matrix[j * 3 + i] = Fixed(column.Start + 8 + j * 4);
        }
    }

    public int Components { get; }

    /// <summary>Whether the profile is so close to sRGB that there is nothing to convert.</summary>
    public bool IsSrgb { get; private init; }

    /// <summary>Reads a profile, or returns null if it cannot be used.</summary>
    public static IccProfile? TryLoad(byte[] data)
    {
        try
        {
            var profile = new IccProfile(data);
            return profile.Components == 3 && profile.MatchesSrgb() ? new IccProfile(data) { IsSrgb = true } : profile;
        }
        catch (Exception ex) when (ex is PdfFormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private bool MatchesSrgb()
    {
        ReadOnlySpan<double> levels = [0, 0.1, 0.25, 0.5, 0.75, 1];
        Span<byte> rgb = stackalloc byte[3];
        Span<double> color = stackalloc double[3];
        foreach (double r in levels)
        foreach (double g in levels)
        foreach (double b in levels)
        {
            (color[0], color[1], color[2]) = (r, g, b);
            ToRgb(color, rgb);
            for (int i = 0; i < 3; i++)
                if (Math.Abs(rgb[i] - color[i] * 255) > 2) return false;
        }

        return true;
    }

    private uint U32(int position) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
    private int U16(int position) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position));
    private double Fixed(int position) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(position)) / 65536.0;
    private string Signature(int position) => System.Text.Encoding.Latin1.GetString(data, position, 4);

    private static double Encode(double linear) =>
        linear <= 0.0031308 ? 12.92 * Math.Max(0, linear) : 1.055 * Math.Pow(Math.Min(1, linear), 1 / 2.4) - 0.055;

    /// <summary>Converts one color. The components are from 0 to 1.</summary>
    public void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb)
    {
        if (grid is not null)
        {
            Interpolate(color, rgb);
            return;
        }

        if (matrix is null)
        {
            rgb[0] = rgb[1] = rgb[2] = ToByte(Encode(curves![0].Evaluate(color[0])));
            return;
        }

        double r = curves![0].Evaluate(color[0]), g = curves[1].Evaluate(color[1]), b = curves[2].Evaluate(color[2]);
        Span<double> xyz = stackalloc double[3];
        for (int i = 0; i < 3; i++) xyz[i] = matrix[i * 3] * r + matrix[i * 3 + 1] * g + matrix[i * 3 + 2] * b;
        for (int i = 0; i < 3; i++) rgb[i] = ToByte(Encode(ToSrgb[i * 3] * xyz[0] + ToSrgb[i * 3 + 1] * xyz[1] + ToSrgb[i * 3 + 2] * xyz[2]));
    }

    private static byte ToByte(double value) => (byte)(Math.Clamp(value, 0, 1) * 255 + 0.5);

    private float[] CreateGrid()
    {
        int points = 1;
        for (int i = 0; i < Components; i++) points *= gridSize;
        var result = new float[points * 3];
        Span<double> color = stackalloc double[Components];
        Span<double> pcs = stackalloc double[3];
        for (int p = 0; p < points; p++)
        {
            for (int i = Components - 1, rest = p; i >= 0; i--, rest /= gridSize) color[i] = (double)(rest % gridSize) / (gridSize - 1);
            pipeline!.Evaluate(color, pcs);
            ToXyz(pcs);
            for (int i = 0; i < 3; i++)
                result[p * 3 + i] = (float)(255 * Encode(ToSrgb[i * 3] * pcs[0] + ToSrgb[i * 3 + 1] * pcs[1] + ToSrgb[i * 3 + 2] * pcs[2]));
        }

        return result;
    }

    // Takes encoded values of the connection space to XYZ.
    private void ToXyz(Span<double> pcs)
    {
        if (!isLab)
        {
            for (int i = 0; i < 3; i++) pcs[i] *= 1 + 32767.0 / 32768;
            return;
        }

        // 16-bit tables have an encoding of their own.
        double scale = pipeline!.IsLegacyLab ? 65535.0 / 65280 : 1;
        double l = pcs[0] * scale * 100, a = pcs[1] * scale * 255 - 128, b = pcs[2] * scale * 255 - 128;
        double y = (l + 16) / 116;
        pcs[0] = D50[0] * Invert(y + a / 500);
        pcs[1] = D50[1] * Invert(y);
        pcs[2] = D50[2] * Invert(y - b / 200);
        static double Invert(double t) => t > 6.0 / 29 ? t * t * t : 108.0 / 841 * (t - 4.0 / 29);
    }

    private void Interpolate(ReadOnlySpan<double> color, Span<byte> rgb)
    {
        int n = Components;
        Span<float> part = stackalloc float[4];
        Span<int> step = stackalloc int[4];
        int origin = 0;
        for (int i = 0, stride = grid!.Length; i < n; i++)
        {
            stride /= gridSize;
            double position = (color[i] > 0 ? Math.Min(color[i], 1) : 0) * (gridSize - 1);
            int cell = Math.Min((int)position, gridSize - 2);
            part[i] = (float)(position - cell);
            step[i] = stride;
            origin += cell * stride;
        }

        float r = 0, g = 0, b = 0;
        for (int corner = 0; corner < 1 << n; corner++)
        {
            float weight = 1;
            int at = origin;
            for (int i = 0; i < n; i++)
            {
                if ((corner >> i & 1) != 0)
                {
                    weight *= part[i];
                    at += step[i];
                }
                else
                {
                    weight *= 1 - part[i];
                }
            }

            if (weight == 0) continue;
            r += weight * grid[at];
            g += weight * grid[at + 1];
            b += weight * grid[at + 2];
        }

        rgb[0] = (byte)(r + 0.5f);
        rgb[1] = (byte)(g + 0.5f);
        rgb[2] = (byte)(b + 0.5f);
    }

    private Pipeline ReadPipeline(int start)
    {
        string type = Signature(start);
        int inputs = data[start + 8], outputs = data[start + 9];
        if (inputs != Components || outputs != 3) throw new PdfFormatException("ICC table has an unexpected size");
        var result = new Pipeline();
        switch (type)
        {
            case "mft1" or "mft2":
                bool wide = type == "mft2";
                result.IsLegacyLab = wide;
                int grid = data[start + 10];
                int inputSize = wide ? U16(start + 48) : 256, outputSize = wide ? U16(start + 50) : 256;
                int bytes = wide ? 2 : 1, position = start + (wide ? 52 : 48);
                result.First = ReadTables(ref position, inputs, inputSize, bytes);
                result.Table = ReadLookup(ref position, Enumerable.Repeat(grid, inputs).ToArray(), bytes);
                result.Last = ReadTables(ref position, outputs, outputSize, bytes);
                break;
            case "mAB ":
                int Offset(int index) => checked((int)U32(start + 12 + index * 4));
                int b = Offset(0), m = Offset(1), mid = Offset(2), table = Offset(3), a = Offset(4);
                if (a != 0 && table != 0)
                {
                    result.First = ReadCurves(start + a, inputs);
                    int at = start + table + 20;
                    result.Table = ReadLookup(ref at, data.AsSpan(start + table, inputs).ToArray().Select(size => (int)size).ToArray(),
                        data[start + table + 16] == 2 ? 2 : 1);
                }
                else if (inputs != outputs)
                {
                    throw new PdfFormatException("ICC table has no lookup table");
                }

                if (mid != 0 && m != 0)
                {
                    result.Middle = ReadCurves(start + mid, outputs);
                    result.Matrix = Enumerable.Range(0, 12).Select(i => Fixed(start + m + i * 4)).ToArray();
                }

                if (b != 0) result.Last = ReadCurves(start + b, outputs);
                break;
            default:
                throw new PdfFormatException("ICC table has an unknown type");
        }

        return result;
    }

    private Curve[] ReadCurves(int position, int count)
    {
        var result = new Curve[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = Curve.Read(data, position, out int length);
            position += (length + 3) & ~3;
        }

        return result;
    }

    private Curve[] ReadTables(ref int position, int count, int size, int bytes)
    {
        if (size < 2) throw new PdfFormatException("ICC table has an unexpected size");
        var result = new Curve[count];
        for (int i = 0; i < count; i++) result[i] = new Curve(ReadSamples(ref position, size, bytes));
        return result;
    }

    private float[] ReadSamples(ref int position, int count, int bytes)
    {
        var samples = new float[count];
        for (int i = 0; i < count; i++, position += bytes) samples[i] = bytes == 2 ? U16(position) / 65535f : data[position] / 255f;
        return samples;
    }

    private (int[] Size, float[] Samples) ReadLookup(ref int position, int[] size, int bytes)
    {
        long count = 3;
        foreach (int length in size)
        {
            count *= length;
            if (length < 2 || count > MaxTableSize) throw new PdfFormatException("ICC table has an unexpected size");
        }

        return (size, ReadSamples(ref position, (int)count, bytes));
    }

    /// <summary>The steps of a table that takes device colors to the connection space.</summary>
    private sealed class Pipeline
    {
        public Curve[]? First, Middle, Last;
        public (int[] Size, float[] Samples)? Table;
        public double[]? Matrix;
        public bool IsLegacyLab;

        public void Evaluate(ReadOnlySpan<double> color, Span<double> result)
        {
            Span<double> input = stackalloc double[color.Length];
            for (int i = 0; i < color.Length; i++) input[i] = First is null ? color[i] : First[i].Evaluate(color[i]);
            if (Table is { } table) Lookup(table.Size, table.Samples, input, result);
            else input[..3].CopyTo(result);

            if (Middle is not null)
            {
                for (int i = 0; i < 3; i++) result[i] = Middle[i].Evaluate(result[i]);
                double x = result[0], y = result[1], z = result[2];
                for (int i = 0; i < 3; i++) result[i] = Matrix![i * 3] * x + Matrix[i * 3 + 1] * y + Matrix[i * 3 + 2] * z + Matrix[9 + i];
            }

            if (Last is null) return;
            for (int i = 0; i < 3; i++) result[i] = Last[i].Evaluate(result[i]);
        }

        private static void Lookup(int[] size, float[] samples, ReadOnlySpan<double> color, Span<double> result)
        {
            int n = size.Length, origin = 0, stride = 3;
            Span<double> part = stackalloc double[n];
            Span<int> step = stackalloc int[n];
            for (int i = n - 1; i >= 0; i--)
            {
                double position = Math.Clamp(color[i], 0, 1) * (size[i] - 1);
                int cell = Math.Min((int)position, size[i] - 2);
                part[i] = position - cell;
                step[i] = stride;
                origin += cell * stride;
                stride *= size[i];
            }

            result.Clear();
            for (int corner = 0; corner < 1 << n; corner++)
            {
                double weight = 1;
                int at = origin;
                for (int i = 0; i < n; i++)
                {
                    bool upper = (corner >> i & 1) != 0;
                    weight *= upper ? part[i] : 1 - part[i];
                    if (upper) at += step[i];
                }

                if (weight == 0) continue;
                for (int c = 0; c < 3; c++) result[c] += weight * samples[at + c];
            }
        }
    }

    /// <summary>A tone curve: a table, or a formula.</summary>
    private sealed class Curve
    {
        private readonly float[]? table;
        private readonly int type;
        private readonly double[] p = [];

        public Curve(float[] table) => this.table = table;

        private Curve(int type, double[] parameters) => (this.type, p) = (type, parameters);

        public static Curve Read(byte[] data, int start, out int length)
        {
            uint U32(int position) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            switch (U32(start))
            {
                case 0x63757276: // curv
                    uint count = U32(start + 8);
                    if (count > MaxTableSize) throw new PdfFormatException("ICC curve is too long");
                    length = 12 + (int)count * 2;
                    if (count == 0) return new Curve(0, [1]);
                    if (count == 1) return new Curve(0, [BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 12)) / 256.0]);
                    var table = new float[count];
                    for (int i = 0; i < table.Length; i++) table[i] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 12 + i * 2)) / 65535f;
                    return new Curve(table);
                case 0x70617261: // para
                    int type = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 8));
                    int size = type switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => throw new PdfFormatException("ICC curve has an unknown type") };
                    length = 12 + size * 4;
                    var values = new double[size];
                    for (int i = 0; i < size; i++) values[i] = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(start + 12 + i * 4)) / 65536.0;
                    return new Curve(type, values);
                default:
                    throw new PdfFormatException("ICC curve has an unknown type");
            }
        }

        public double Evaluate(double x)
        {
            x = x > 0 ? Math.Min(x, 1) : 0;
            if (table is not null)
            {
                double position = x * (table.Length - 1);
                int cell = Math.Min((int)position, table.Length - 2);
                return table[cell] + (position - cell) * (table[cell + 1] - table[cell]);
            }

            double Power(double value) => Math.Pow(Math.Max(0, value), p[0]);
            double y = type switch
            {
                0 => p[0] == 1 ? x : Power(x),
                1 => x >= -p[2] / p[1] ? Power(p[1] * x + p[2]) : 0,
                2 => x >= -p[2] / p[1] ? Power(p[1] * x + p[2]) + p[3] : p[3],
                3 => x >= p[4] ? Power(p[1] * x + p[2]) : p[3] * x,
                _ => x >= p[4] ? Power(p[1] * x + p[2]) + p[5] : p[3] * x + p[6]
            };
            return double.IsFinite(y) ? Math.Clamp(y, 0, 1) : 0;
        }
    }
}
