/* Copyright 2012, 2024 Mozilla Foundation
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
using System.Runtime.CompilerServices;
using System.Text;
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Graphics;

/// <summary>Converts colors to 8-bit sRGB.</summary>
internal abstract class ColorSpace(int components)
{
    private const int MaxDepth = 8;

    public static readonly ColorSpace Gray = new DeviceGray();
    public static readonly ColorSpace Rgb = new DeviceRgb();
    public static readonly ColorSpace Cmyk = new DeviceCmyk();

    // Reading a profile is slow, and content often sets the same color space over and over.
    private static readonly ConditionalWeakTable<IObjectSource, ConcurrentDictionary<string, ColorSpace?>> Profiles = new();

    public int Components => components;

    /// <summary>Converts one color, given in the color space's own range, to three bytes.</summary>
    public abstract void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb);

    /// <summary>The range that image samples are spread over when there is no Decode array.</summary>
    public virtual double[] DefaultDecode(int bitsPerComponent) =>
        Enumerable.Range(0, Components * 2).Select(i => (double)(i & 1)).ToArray();

    public virtual double[] InitialColor => new double[Components];

    protected static byte ToByte(double value) => value >= 255 ? (byte)255 : value > 0 ? (byte)(value + 0.5) : (byte)0;

    public static ColorSpace Parse(IObjectSource xref, object? value, Dict? resources, int depth = 0)
    {
        if (depth > MaxDepth) throw new PdfFormatException("Color spaces are nested too deeply");
        value = xref.FetchIfRef(value);
        ColorSpace Sub(object? item) => Parse(xref, item, resources, depth + 1);

        if (value is Name name)
        {
            switch (name.Value)
            {
                case "G" or "DeviceGray" or "CalGray": return Gray;
                case "RGB" or "DeviceRGB" or "CalRGB": return Rgb;
                case "CMYK" or "DeviceCMYK": return Cmyk;
                case "Pattern": return new PatternSpace(null);
            }

            var named = resources?.GetDict("ColorSpace")?.Get(name.Value);
            return named is null ? Gray : Sub(named);
        }

        if (value is not List<object?> { Count: > 0 } list || xref.FetchIfRef(list[0]) is not Name mode) return Gray;
        object? Item(int index) => index < list.Count ? xref.FetchIfRef(list[index]) : null;

        switch (mode.Value)
        {
            case "CalGray" when Item(1) is Dict dict: return new CalGray(dict);
            case "CalRGB" when Item(1) is Dict dict: return new CalRgb(dict);
            case "Lab" when Item(1) is Dict dict: return new Lab(dict);
            case "ICCBased" when Item(1) is BaseStream { Dict: { } dict }:
                int count = dict.GetInt("N");
                if (GetProfile(xref, (BaseStream)Item(1)!, count) is { } profiled) return profiled;
                if (dict.Has("Alternate") && Sub(dict.Get("Alternate")) is var alternate && alternate.Components == count &&
                    alternate is not PatternSpace)
                {
                    return alternate;
                }

                return count switch { 3 => Rgb, 4 => Cmyk, _ => Gray };
            case "Pattern":
                return new PatternSpace(list.Count > 1 ? Sub(list[1]) : null);
            case "I" or "Indexed":
                return new Indexed(Sub(Item(1)), (int)Math.Clamp(Primitives.ToNumber(Item(2)), 0, 255), Item(3));
            case "Separation" or "DeviceN":
                return new Tinted(Item(1) is List<object?> names ? names.Count : 1, Sub(Item(2)), PdfFunction.Parse(xref, Item(3)));
            default:
                return list.Count == 1 ? Sub(mode) : mode.Value is "DeviceRGB" or "RGB" or "DeviceCMYK" or "CMYK" ? Sub(mode) : Gray;
        }
    }

    private static ColorSpace? GetProfile(IObjectSource xref, BaseStream stream, int components)
    {
        ColorSpace? Load()
        {
            stream.Reset();
            var profile = IccProfile.TryLoad(stream.GetBytes().ToArray());
            return profile is null || profile.Components != components ? null : profile.IsSrgb ? Rgb : new IccBased(profile);
        }

        return stream.Dict!.ObjId is { } id ? Profiles.GetOrCreateValue(xref).GetOrAdd(id, _ => Load()) : Load();
    }

    private sealed class IccBased(IccProfile profile) : ColorSpace(profile.Components)
    {
        public override double[] InitialColor => Components == 4 ? [0, 0, 0, 1] : new double[Components];
        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb) => profile.ToRgb(color, rgb);
    }

    private sealed class DeviceGray() : ColorSpace(1)
    {
        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb) => rgb[0] = rgb[1] = rgb[2] = ToByte(color[0] * 255);
    }

    private sealed class DeviceRgb() : ColorSpace(3)
    {
        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb)
        {
            rgb[0] = ToByte(color[0] * 255);
            rgb[1] = ToByte(color[1] * 255);
            rgb[2] = ToByte(color[2] * 255);
        }
    }

    private sealed class DeviceCmyk() : ColorSpace(4)
    {
        public override double[] InitialColor => [0, 0, 0, 1];

        private static readonly Lazy<IccProfile?> Profile = new(() =>
        {
            using var file = typeof(ColorSpace).Assembly.GetManifestResourceStream("Majorsilence.PdfJs.Data.cmyk.icc");
            if (file is null) return null;
            using var copy = new MemoryStream();
            file.CopyTo(copy);
            return IccProfile.TryLoad(copy.ToArray());
        });

        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb)
        {
            if (Profile.Value is { } profile)
            {
                profile.ToRgb(color, rgb);
                return;
            }

            // A polynomial that pdf.js fitted to samples of the US Web Coated (SWOP) color space.
            double c = Math.Clamp(color[0], 0, 1), m = Math.Clamp(color[1], 0, 1);
            double y = Math.Clamp(color[2], 0, 1), k = Math.Clamp(color[3], 0, 1);
            rgb[0] = ToByte(255 +
                c * (-4.387332384609988 * c + 54.48615194189176 * m + 18.82290502165302 * y + 212.25662451639585 * k - 285.2331026137004) +
                m * (1.7149763477362134 * m - 5.6096736904047315 * y - 17.873870861415444 * k - 5.497006427196366) +
                y * (-2.5217340131683033 * y - 21.248923337353073 * k + 17.5119270841813) +
                k * (-21.86122147463605 * k - 189.48180835922747));
            rgb[1] = ToByte(255 +
                c * (8.841041422036149 * c + 60.118027045597366 * m + 6.871425592049007 * y + 31.159100130055922 * k - 79.2970844816548) +
                m * (-15.310361306967817 * m + 17.575251261109482 * y + 131.35250912493976 * k - 190.9453302588951) +
                y * (4.444339102852739 * y + 9.8632861493405 * k - 24.86741582555878) +
                k * (-20.737325471181034 * k - 187.80453709719578));
            rgb[2] = ToByte(255 +
                c * (0.8842522430003296 * c + 8.078677503112928 * m + 30.89978309703729 * y - 0.23883238689178934 * k - 14.183576799673286) +
                m * (10.49593273432072 * m + 63.02378494754052 * y + 50.606957656360734 * k - 112.23884253719248) +
                y * (0.03296041114873217 * y + 115.60384449646641 * k - 193.58209356861505) +
                k * (-22.33816807309886 * k - 180.12613974708367));
        }
    }

    private static double[] WhitePoint(Dict dict) =>
        dict.TryGetNumbers("WhitePoint", 3, out var white) && white[0] > 0 && white[1] == 1 && white[2] > 0
            ? white
            : throw new PdfFormatException("Color space has no valid WhitePoint");

    private sealed class CalGray : ColorSpace
    {
        private readonly double gamma;

        public CalGray(Dict dict) : base(1)
        {
            WhitePoint(dict);
            gamma = Math.Max(1, dict.GetNumber("Gamma", 1));
        }

        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb)
        {
            double light = Math.Pow(Math.Clamp(color[0], 0, 1), gamma);
            rgb[0] = rgb[1] = rgb[2] = ToByte(295.8 * Math.Cbrt(light) - 40.8);
        }
    }

    private sealed class CalRgb : ColorSpace
    {
        private static readonly double[] Bradford = [0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296];
        private static readonly double[] BradfordInverse =
            [0.9869929, -0.1470543, 0.1599627, 0.4323053, 0.5183603, 0.0492912, -0.0085287, 0.0400428, 0.9684867];
        private static readonly double[] XyzToSrgb =
            [3.2404542, -1.5371385, -0.4985314, -0.9692660, 1.8760108, 0.0415560, 0.0556434, -0.2040259, 1.0572252];

        private readonly double[] white, gamma, matrix;

        public CalRgb(Dict dict) : base(3)
        {
            white = WhitePoint(dict);
            gamma = dict.TryGetNumbers("Gamma", 3, out var g) && g.All(v => v >= 0) ? g : [1, 1, 1];
            matrix = dict.TryGetNumbers("Matrix", 9, out var m) ? m : [1, 0, 0, 0, 1, 0, 0, 0, 1];
        }

        private static void Multiply(double[] m, Span<double> v)
        {
            double a = v[0], b = v[1], c = v[2];
            v[0] = m[0] * a + m[1] * b + m[2] * c;
            v[1] = m[3] * a + m[4] * b + m[5] * c;
            v[2] = m[6] * a + m[7] * b + m[8] * c;
        }

        private static double Transfer(double value) =>
            Math.Clamp(value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055, 0, 1);

        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb)
        {
            double a = Math.Pow(Math.Clamp(color[0], 0, 1), gamma[0]);
            double b = Math.Pow(Math.Clamp(color[1], 0, 1), gamma[1]);
            double c = Math.Pow(Math.Clamp(color[2], 0, 1), gamma[2]);
            Span<double> v = stackalloc double[3];
            for (int i = 0; i < 3; i++) v[i] = matrix[i] * a + matrix[3 + i] * b + matrix[6 + i] * c;

            // Adapt from the document's white point to D65.
            Multiply(Bradford, v);
            v[0] *= 0.95047 / white[0];
            v[2] *= 1.08883 / white[2];
            Multiply(BradfordInverse, v);
            Multiply(XyzToSrgb, v);
            for (int i = 0; i < 3; i++) rgb[i] = ToByte(Transfer(v[i]) * 255);
        }
    }

    private sealed class Lab : ColorSpace
    {
        private readonly double[] white, range;

        public Lab(Dict dict) : base(3)
        {
            white = WhitePoint(dict);
            range = dict.TryGetNumbers("Range", 4, out var r) && r[0] <= r[1] && r[2] <= r[3] ? r : [-100, 100, -100, 100];
        }

        public override double[] DefaultDecode(int bitsPerComponent) => [0, 100, .. range];

        private static double G(double x) => x >= 6.0 / 29 ? x * x * x : 108.0 / 841 * (x - 4.0 / 29);

        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb)
        {
            double m = (color[0] + 16) / 116;
            double l = m + Math.Clamp(color[1], range[0], range[1]) / 500;
            double n = m - Math.Clamp(color[2], range[2], range[3]) / 200;
            double x = white[0] * G(l), y = white[1] * G(m), z = white[2] * G(n);
            double r, g, b;
            if (white[2] < 1) // D50, otherwise D65.
            {
                r = x * 3.1339 + y * -1.617 + z * -0.4906;
                g = x * -0.9785 + y * 1.916 + z * 0.0333;
                b = x * 0.072 + y * -0.229 + z * 1.4057;
            }
            else
            {
                r = x * 3.2406 + y * -1.5372 + z * -0.4986;
                g = x * -0.9689 + y * 1.8758 + z * 0.0415;
                b = x * 0.0557 + y * -0.204 + z * 1.057;
            }

            rgb[0] = ToByte(Math.Sqrt(Math.Max(0, r)) * 255);
            rgb[1] = ToByte(Math.Sqrt(Math.Max(0, g)) * 255);
            rgb[2] = ToByte(Math.Sqrt(Math.Max(0, b)) * 255);
        }
    }

    internal sealed class Indexed : ColorSpace
    {
        private readonly byte[] palette;
        private readonly int highest;

        public Indexed(ColorSpace space, int highest, object? lookup) : base(1)
        {
            if (space is PatternSpace) throw new PdfFormatException("Invalid base for an Indexed color space");
            var data = lookup switch
            {
                BaseStream stream => stream.GetBytes().ToArray(),
                string text => Encoding.Latin1.GetBytes(text),
                _ => throw new PdfFormatException("Invalid lookup table")
            };
            this.highest = highest;
            palette = new byte[(highest + 1) * 3];
            var decode = space.DefaultDecode(8);
            var color = new double[space.Components];
            for (int i = 0; i <= highest; i++)
            {
                for (int c = 0; c < color.Length; c++)
                {
                    int offset = i * color.Length + c;
                    double sample = offset < data.Length ? data[offset] / 255.0 : 0;
                    color[c] = decode[2 * c] + sample * (decode[2 * c + 1] - decode[2 * c]);
                }

                space.ToRgb(color, palette.AsSpan(i * 3, 3));
            }
        }

        public override double[] DefaultDecode(int bitsPerComponent) => [0, (1 << bitsPerComponent) - 1];

        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb) =>
            palette.AsSpan((int)Math.Clamp(Math.Round(color[0]), 0, highest) * 3, 3).CopyTo(rgb);
    }

    private sealed class Tinted : ColorSpace
    {
        private readonly ColorSpace space;
        private readonly PdfFunction tint;

        public Tinted(int components, ColorSpace space, PdfFunction tint) : base(components)
        {
            if (space is PatternSpace || tint.Outputs < space.Components || tint.Inputs > components)
                throw new PdfFormatException("Invalid tint transform");
            this.space = space;
            this.tint = tint;
        }

        public override double[] InitialColor => Enumerable.Repeat(1.0, Components).ToArray();

        public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb)
        {
            Span<double> output = tint.Outputs <= 32 ? stackalloc double[tint.Outputs] : new double[tint.Outputs];
            tint.Evaluate(color, output);
            space.ToRgb(output, rgb);
        }
    }
}

/// <summary>Paints with a pattern. The underlying space colors patterns that have no color of their own.</summary>
internal sealed class PatternSpace(ColorSpace? underlying) : ColorSpace(underlying?.Components ?? 0)
{
    public ColorSpace? Underlying => underlying;
    public override void ToRgb(ReadOnlySpan<double> color, Span<byte> rgb) => rgb[..3].Clear();
}
