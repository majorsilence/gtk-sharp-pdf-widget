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

using System.Runtime.CompilerServices;
using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Fonts;
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>What the pages of a document share: fonts, images and layer visibility.</summary>
internal sealed class RenderContext(XRef xref) : IDisposable
{
    private const long MaxCachedImageBytes = 128L << 20;

    private readonly SubstituteFonts substitutes = new();
    private readonly Dictionary<Dict, PdfFont?> fonts = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(PdfFont, int), SKPath> glyphs = new();
    private readonly Dictionary<object, SKImage> images = new();
    private long imageBytes;

    public XRef XRef => xref;

    /// <summary>The keys of the streams that are being run, which must not run themselves again.</summary>
    public HashSet<object> Active { get; } = [];

    /// <summary>Identifies a stream, of which there is a new instance each time it is fetched.</summary>
    public static object GetKey(BaseStream stream) => stream.Dict?.ObjId is { } id ? id : stream;

    public OptionalContent Layers { get; } = new(xref);

    /// <summary>Told about content that could not be drawn.</summary>
    public Action<string>? Log { get; set; }

    public PdfFont? GetFont(Dict dict)
    {
        if (fonts.TryGetValue(dict, out var font)) return font;
        try
        {
            font = new PdfFont(xref, dict, substitutes.Get);
        }
        catch (Exception ex) when (Renderer.IsContentError(ex))
        {
            Log?.Invoke($"Font: {ex.Message}");
        }

        return fonts[dict] = font;
    }

    /// <summary>Gets a glyph's outline in the font's own units.</summary>
    public SKPath GetGlyph(PdfFont font, int glyph)
    {
        if (glyphs.TryGetValue((font, glyph), out var path)) return path;
        return glyphs[(font, glyph)] = Convert(font.Program!.GetOutline(glyph));
    }

    private static SKPath Convert(GlyphPath outline)
    {
        using var builder = new SKPathBuilder();
        var p = outline.Points;
        int i = 0;
        foreach (var verb in outline.Verbs)
        {
            switch (verb)
            {
                case PathVerb.Move:
                    builder.MoveTo(p[i], p[i + 1]);
                    i += 2;
                    break;
                case PathVerb.Line:
                    builder.LineTo(p[i], p[i + 1]);
                    i += 2;
                    break;
                case PathVerb.Quad:
                    builder.QuadTo(p[i], p[i + 1], p[i + 2], p[i + 3]);
                    i += 4;
                    break;
                case PathVerb.Cubic:
                    builder.CubicTo(p[i], p[i + 1], p[i + 2], p[i + 3], p[i + 4], p[i + 5]);
                    i += 6;
                    break;
                default:
                    builder.Close();
                    break;
            }
        }

        return builder.Detach();
    }

    public SKImage GetImage(BaseStream stream, Func<SKImage> decode)
    {
        var key = GetKey(stream);
        if (images.TryGetValue(key, out var image)) return image;
        image = decode();
        long bytes = (long)image.Width * image.Height * image.Info.BytesPerPixel;
        if (imageBytes + bytes > MaxCachedImageBytes) ClearImages();
        imageBytes += bytes;
        return images[key] = image;
    }

    private void ClearImages()
    {
        foreach (var image in images.Values) image.Dispose();
        images.Clear();
        imageBytes = 0;
    }

    public void Dispose()
    {
        ClearImages();
        foreach (var path in glyphs.Values) path.Dispose();
        glyphs.Clear();
        substitutes.Dispose();
    }
}
