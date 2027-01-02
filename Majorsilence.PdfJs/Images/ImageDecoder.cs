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

using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Graphics;
using SkiaSharp;

namespace Majorsilence.PdfJs.Images;

/// <summary>Samples from a codec, in rows with no padding apart from the last byte of each.</summary>
internal sealed record RawImage(int Width, int Height, int Components, int Bits, byte[] Data)
{
    /// <summary>The codec's own color space, which applies when the PDF gives none.</summary>
    public ColorSpace? Space { get; init; }

    /// <summary>Whether there is one more component, which is the opacity.</summary>
    public byte[]? Alpha { get; init; }
}

/// <summary>Turns image dictionaries into pixels.</summary>
internal static class ImageDecoder
{
    private const long MaxPixels = 1L << 28, MaxMaskPixels = 1L << 24;

    /// <summary>Decodes a 1-bit mask into coverage, which takes on the current color when it is drawn.</summary>
    public static SKImage DecodeStencil(BaseStream stream)
    {
        var (width, height, alpha) = ReadStencil(stream);
        return SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul), alpha);
    }

    private static (int Width, int Height, byte[] Alpha) ReadStencil(BaseStream stream)
    {
        var dict = stream.Dict!;
        var raw = ReadRaw(stream, dict, 1, 1);
        // By default, zeros are painted.
        bool inverted = dict.GetArray("D", "Decode") is { Count: > 0 } decode && Primitives.ToNumber(decode[0]) == 1;
        var alpha = new byte[raw.Width * raw.Height];
        int stride = (raw.Width * raw.Bits * raw.Components + 7) / 8;
        for (int y = 0, p = 0; y < raw.Height; y++)
        {
            for (int x = 0; x < raw.Width; x++, p++)
            {
                int index = y * stride + (raw.Bits == 1 ? x >> 3 : x * raw.Components * raw.Bits / 8);
                // Data that is missing is not painted.
                if (index >= raw.Data.Length) continue;
                bool set = raw.Bits == 1 ? ((raw.Data[index] >> (7 - (x & 7))) & 1) != 0 : raw.Data[index] >= 128;
                if (set == inverted) alpha[p] = 255;
            }
        }

        return (raw.Width, raw.Height, alpha);
    }

    private static int GetSize(Dict dict, string key, string alternative)
    {
        double size = Primitives.ToNumber(dict.Get(key, alternative));
        return size is >= 1 and <= 1 << 20 ? (int)size : throw new PdfFormatException("Invalid image size");
    }

    private static RawImage ReadRaw(BaseStream stream, Dict dict, int components, int bits, bool indexed = false)
    {
        stream.Reset();
        if (stream is EncodedImageStream encoded) return ImageCodecs.Decode(encoded, dict, indexed);
        int width = GetSize(dict, "W", "Width"), height = GetSize(dict, "H", "Height");
        if ((long)width * height > MaxPixels) throw new PdfFormatException("Image is too large");
        return new RawImage(width, height, components, bits, stream.GetBytes(checked((int)Math.Min(int.MaxValue,
            ((long)width * components * bits + 7) / 8 * height))).ToArray());
    }

    /// <summary>Decodes an image with its masks.</summary>
    public static SKImage Decode(IObjectSource xref, BaseStream stream, Dict? resources)
    {
        var dict = stream.Dict!;
        int bits = dict.Get("BPC", "BitsPerComponent") is int b ? b : 8;
        object? spaceValue = dict.GetRaw("CS") ?? dict.GetRaw("ColorSpace");
        var space = spaceValue is null ? null : ColorSpace.Parse(xref, spaceValue, resources);
        var raw = ReadRaw(stream, dict, space?.Components ?? 1, bits, space is ColorSpace.Indexed);
        // JPEG 2000 files may have a palette or color space that differs from what the dictionary says.
        bool isJpx = stream is EncodedImageStream { Codec: ImageCodec.Jpeg2000 };
        if (space is null || (isJpx ? space.Components > raw.Components : space.Components != raw.Components))
        {
            space = raw.Components switch
            {
                _ when raw.Space is not null => raw.Space,
                1 or 2 => ColorSpace.Gray,
                4 => ColorSpace.Cmyk,
                _ => ColorSpace.Rgb
            };
        }

        int width = raw.Width, height = raw.Height;
        var pixels = new byte[checked(width * height * 4)];
        double[]? decode = dict.GetArray("D", "Decode")?.ConvertAll(v => Primitives.ToNumber(v)).ToArray();
        if (decode is not null && decode.Length < space.Components * 2) decode = null;
        ConvertColors(raw, space, decode, pixels);

        bool opaque = true;
        var softMask = dict.Get("SMask") as BaseStream ?? dict.Get("SM") as BaseStream;
        var mask = dict.Get("Mask", "IM");
        if (softMask?.Dict is not null)
        {
            opaque = false;
            ApplySoftMask(xref, softMask, space, ref pixels, ref width, ref height);
        }
        else if (dict.GetInt("SMaskInData") != 0 && raw.Alpha is not null)
        {
            opaque = false;
            bool premultiplied = dict.GetInt("SMaskInData") == 2;
            Span<byte> matte = stackalloc byte[3];
            matte.Clear();
            if (premultiplied && dict.TryGetNumbers("Matte", space.Components, out var backdrop)) space.ToRgb(backdrop, matte);
            for (int i = 0; i < raw.Alpha.Length; i++)
            {
                int alpha = pixels[i * 4 + 3] = raw.Alpha[i];
                if (!premultiplied || alpha is 0 or 255) continue;
                for (int c = 0; c < 3; c++) pixels[i * 4 + c] = (byte)Math.Clamp(matte[c] + Math.Round((pixels[i * 4 + c] - matte[c]) * 255.0 / alpha), 0, 255);
            }
        }
        else if (mask is BaseStream { Dict: not null } stencil && stencil.Dict.Get("IM", "ImageMask") is true)
        {
            opaque = false;
            // Ones are masked out here, so painted zeros are what stays.
            var (maskWidth, maskHeight, alpha) = ReadStencil(stencil);
            ApplyAlpha(alpha, maskWidth, maskHeight, ref pixels, ref width, ref height);
        }
        else if (mask is List<object?> keys)
        {
            opaque = false;
            ApplyColorKey(raw, keys.ConvertAll(k => Primitives.ToNumber(xref.FetchIfRef(k))), pixels);
        }

        return SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Rgba8888, opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul), pixels);
    }

    // Reads the samples of one row.
    private static void ReadRow(RawImage raw, int y, Span<int> samples)
    {
        int stride = (int)(((long)raw.Width * raw.Components * raw.Bits + 7) / 8);
        long start = (long)y * stride;
        if (start >= raw.Data.Length)
        {
            samples.Clear();
            return;
        }

        var row = raw.Data.AsSpan((int)start, (int)Math.Min(stride, raw.Data.Length - start));
        switch (raw.Bits)
        {
            case 8:
                for (int i = 0; i < samples.Length; i++) samples[i] = i < row.Length ? row[i] : 0;
                break;
            case 16:
                for (int i = 0; i < samples.Length; i++) samples[i] = 2 * i + 1 < row.Length ? (row[2 * i] << 8) | row[2 * i + 1] : 0;
                break;
            default:
                int buffer = 0, available = 0, position = 0, mask = (1 << raw.Bits) - 1;
                for (int i = 0; i < samples.Length; i++)
                {
                    while (available < raw.Bits)
                    {
                        buffer = ((buffer << 8) | (position < row.Length ? row[position] : 0)) & 0xffffff;
                        position++;
                        available += 8;
                    }

                    available -= raw.Bits;
                    samples[i] = (buffer >> available) & mask;
                }

                break;
        }
    }

    private static void ConvertColors(RawImage raw, ColorSpace space, double[]? decode, byte[] pixels)
    {
        int components = raw.Components, used = Math.Min(space.Components, components);
        if (raw.Bits is < 1 or > 16) throw new PdfFormatException("Invalid BitsPerComponent");
        decode ??= space.DefaultDecode(raw.Bits);
        bool isDefault = decode.AsSpan(0, space.Components * 2).SequenceEqual(space.DefaultDecode(raw.Bits));
        double max = (1 << raw.Bits) - 1;
        var samples = new int[raw.Width * components];

        // With few possible colors, convert each one only once.
        byte[]? table = null;
        if (components == 1 && used == 1)
        {
            int count = raw.Bits == 16 ? 65536 : 1 << raw.Bits;
            table = new byte[count * 3];
            var one = new double[Math.Max(1, space.Components)];
            for (int i = 0; i < count; i++)
            {
                one[0] = decode[0] + i * (decode[1] - decode[0]) / max;
                space.ToRgb(one, table.AsSpan(i * 3, 3));
            }
        }

        bool direct = ReferenceEquals(space, ColorSpace.Rgb) && raw.Bits == 8 && components == 3 && isDefault;
        var color = new double[space.Components];
        var last = new int[components];
        last[0] = -1;
        for (int y = 0, p = 0; y < raw.Height; y++)
        {
            ReadRow(raw, y, samples);
            for (int x = 0, s = 0; x < raw.Width; x++, s += components, p += 4)
            {
                pixels[p + 3] = 255;
                if (direct)
                {
                    pixels[p] = (byte)samples[s];
                    pixels[p + 1] = (byte)samples[s + 1];
                    pixels[p + 2] = (byte)samples[s + 2];
                }
                else if (table is not null)
                {
                    table.AsSpan(samples[s] * 3, 3).CopyTo(pixels.AsSpan(p));
                }
                else
                {
                    var sample = samples.AsSpan(s, components);
                    if (sample.SequenceEqual(last) && p > 0)
                    {
                        pixels.AsSpan(p - 4, 3).CopyTo(pixels.AsSpan(p));
                        continue;
                    }

                    sample.CopyTo(last);
                    for (int i = 0; i < used; i++) color[i] = decode[2 * i] + sample[i] * (decode[2 * i + 1] - decode[2 * i]) / max;
                    space.ToRgb(color, pixels.AsSpan(p, 3));
                }
            }
        }
    }

    private static void ApplyColorKey(RawImage raw, List<double> keys, byte[] pixels)
    {
        int components = raw.Components;
        if (keys.Count < components * 2) return;
        var samples = new int[raw.Width * components];
        for (int y = 0, p = 3; y < raw.Height; y++)
        {
            ReadRow(raw, y, samples);
            for (int x = 0; x < raw.Width; x++, p += 4)
            {
                bool masked = true;
                for (int i = 0; i < components && masked; i++)
                {
                    int sample = samples[x * components + i];
                    masked = sample >= keys[2 * i] && sample <= keys[2 * i + 1];
                }

                if (masked) pixels[p] = 0;
            }
        }
    }

    private static void ApplySoftMask(IObjectSource xref, BaseStream stream, ColorSpace space, ref byte[] pixels, ref int width, ref int height)
    {
        var dict = stream.Dict!;
        var raw = ReadRaw(stream, dict, 1, dict.GetInt("BitsPerComponent", 8));
        var decode = dict.TryGetNumbers("Decode", 2, out var d) ? d : [0, 1];
        var alpha = new byte[raw.Width * raw.Height];
        var samples = new int[raw.Width * raw.Components];
        double max = (1 << raw.Bits) - 1;
        for (int y = 0, p = 0; y < raw.Height; y++)
        {
            ReadRow(raw, y, samples);
            for (int x = 0; x < raw.Width; x++, p++)
                alpha[p] = (byte)Math.Clamp((decode[0] + samples[x * raw.Components] * (decode[1] - decode[0]) / max) * 255 + 0.5, 0, 255);
        }

        ApplyAlpha(alpha, raw.Width, raw.Height, ref pixels, ref width, ref height);

        // The colors may already be blended with a matte, which has to be undone.
        if (!dict.TryGetNumbers("Matte", space.Components, out var matte)) return;
        Span<byte> rgb = stackalloc byte[3];
        space.ToRgb(matte, rgb);
        for (int p = 0; p < pixels.Length; p += 4)
        {
            int a = pixels[p + 3];
            if (a is 0 or 255) continue;
            for (int i = 0; i < 3; i++) pixels[p + i] = (byte)Math.Clamp(rgb[i] + (pixels[p + i] - rgb[i]) * 255 / a, 0, 255);
        }
    }

    private static (byte[] Alpha, int Width, int Height) Halve(byte[] alpha, int width, int height)
    {
        int newWidth = (width + 1) / 2, newHeight = (height + 1) / 2;
        var result = new byte[newWidth * newHeight];
        for (int y = 0, p = 0; y < newHeight; y++)
        {
            int row = 2 * y * width, next = Math.Min(2 * y + 1, height - 1) * width;
            for (int x = 0; x < newWidth; x++, p++)
            {
                int left = 2 * x, right = Math.Min(left + 1, width - 1);
                result[p] = (byte)((alpha[row + left] + alpha[row + right] + alpha[next + left] + alpha[next + right] + 2) / 4);
            }
        }

        return (result, newWidth, newHeight);
    }

    private static void ApplyAlpha(byte[] alpha, int alphaWidth, int alphaHeight, ref byte[] pixels, ref int width, ref int height)
    {
        // The result is as large as the larger of the two, but a huge mask is made smaller first.
        while ((long)alphaWidth * alphaHeight > MaxMaskPixels && alphaWidth > width && alphaHeight > height)
            (alpha, alphaWidth, alphaHeight) = Halve(alpha, alphaWidth, alphaHeight);
        int newWidth = Math.Max(width, alphaWidth), newHeight = Math.Max(height, alphaHeight);
        if ((long)newWidth * newHeight > MaxPixels) (newWidth, newHeight) = (width, height);
        if (newWidth != width || newHeight != height)
        {
            var scaled = new byte[checked(newWidth * newHeight * 4)];
            for (int y = 0, p = 0; y < newHeight; y++)
            {
                int row = (int)((long)y * height / newHeight) * width;
                for (int x = 0; x < newWidth; x++, p += 4)
                    pixels.AsSpan((row + (int)((long)x * width / newWidth)) * 4, 4).CopyTo(scaled.AsSpan(p));
            }

            (pixels, width, height) = (scaled, newWidth, newHeight);
        }

        for (int y = 0, p = 3; y < height; y++)
        {
            int row = (int)((long)y * alphaHeight / height) * alphaWidth;
            for (int x = 0; x < width; x++, p += 4) pixels[p] = alpha[row + (int)((long)x * alphaWidth / width)];
        }
    }
}
