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
using Majorsilence.PdfJs.Forms;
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

    private readonly Dictionary<string, Dict> standardFonts = new();

    /// <summary>Gets a font dictionary for one of the 14 standard fonts.</summary>
    public Dict GetStandardFont(string name)
    {
        if (standardFonts.TryGetValue(name, out var dict)) return dict;
        dict = new Dict(xref);
        dict.Set("Type", new Name("Font"));
        dict.Set("Subtype", new Name("Type1"));
        dict.Set("BaseFont", new Name(name));
        if (name is not ("Symbol" or "ZapfDingbats")) dict.Set("Encoding", new Name("WinAnsiEncoding"));
        return standardFonts[name] = dict;
    }

    /// <summary>Creates a font dictionary that has all of some characters, for drawing only. Its codes are UTF-16.</summary>
    public Dict CreateTextFont(string characters)
    {
        var substitute = substitutes.Get(new FontRequest("Helvetica", null, false, false, false, false, null));
        var widths = new List<object?>();
        foreach (char c in characters.Where(c => !char.IsSurrogate(c)).Distinct())
        {
            widths.Add((int)c);
            widths.Add(new List<object?> { substitute.GetWidth(substitute.LookupUnicode(c)) ?? 500 });
        }

        var descendant = new Dict(xref);
        descendant.Set("Type", new Name("Font"));
        descendant.Set("Subtype", new Name("CIDFontType2"));
        descendant.Set("BaseFont", new Name("Helvetica"));
        descendant.Set("W", widths);
        var dict = new Dict(xref);
        dict.Set("Type", new Name("Font"));
        dict.Set("Subtype", new Name("Type0"));
        dict.Set("BaseFont", new Name("Helvetica"));
        dict.Set("Encoding", new Name("Identity-H"));
        dict.Set("DescendantFonts", new List<object?> { descendant });
        return dict;
    }

    private readonly Dictionary<Dict, BaseStream?> fieldAppearances = new(ReferenceEqualityComparer.Instance);

    private Dict? AcroForm => xref.Root.GetDict("AcroForm");

    /// <summary>Gets what draws a form field that has no appearance of its own, or whose own is out of date.</summary>
    public BaseStream? GetFieldAppearance(Dict widget)
    {
        if (fieldAppearances.TryGetValue(widget, out var form)) return form;
        var field = new FormField(xref, widget, AcroForm);
        try
        {
            form = FieldAppearance.Create(this, field, field.IsOn, out _);
        }
        catch (Exception ex) when (Renderer.IsContentError(ex))
        {
            Log?.Invoke($"Form field: {ex.Message}");
        }

        return fieldAppearances[widget] = form;
    }

    /// <summary>Creates what draws the text of a FreeText annotation.</summary>
    public BaseStream? CreateTextAppearance(Dict annotation, out bool isPortable)
    {
        // It is shown in the same way as a text field with several lines.
        var widget = new Dict(xref);
        foreach (string key in new[] { "Rect", "Q", "DR" })
            if (annotation.Has(key)) widget.Set(key, annotation.GetRaw(key));
        widget.Set("DA", annotation.Get("DA") is string look ? look : "/Helv 10 Tf 0 g");
        widget.Set("FT", new Name("Tx"));
        widget.Set("Ff", (int)FormField.Flags.Multiline);
        widget.Set("V", annotation.Get("Contents"));
        var style = new Dict(xref);
        style.Set("R", annotation.GetInt("Rotate"));
        if (annotation.GetArray("C") is { Count: > 0 } color) style.Set("BG", color);
        widget.Set("MK", style);
        return FieldAppearance.Create(this, new FormField(xref, widget, null), false, out isPortable);
    }

    /// <summary>Gets what draws an annotation whose text has no appearance of its own.</summary>
    public BaseStream? GetTextAppearance(Dict annotation)
    {
        if (!fieldAppearances.TryGetValue(annotation, out var form)) fieldAppearances[annotation] = form = CreateTextAppearance(annotation, out _);
        return form;
    }

    /// <summary>Whether a field's appearance follows from its value, so that it can be made again.</summary>
    public bool CanRedraw(Dict widget) => new FormField(xref, widget, AcroForm).Kind is FieldKind.Text or FieldKind.ComboBox or FieldKind.ListBox
        or FieldKind.CheckBox or FieldKind.RadioButton;

    /// <summary>Forgets the appearances, after a field was changed.</summary>
    public void ClearFieldAppearances() => fieldAppearances.Clear();

    /// <summary>Whether the document leaves it to the viewer to draw its fields.</summary>
    public bool NeedsAppearances => AcroForm?.Get("NeedAppearances") is true;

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
