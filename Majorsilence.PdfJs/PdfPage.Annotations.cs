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
using System.Globalization;
using System.Text;
using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Forms;
using Majorsilence.PdfJs.Rendering;
using SkiaSharp;

namespace Majorsilence.PdfJs;

/// <summary>A color without transparency.</summary>
/// <param name="R">The amount of red.</param>
/// <param name="G">The amount of green.</param>
/// <param name="B">The amount of blue.</param>
public readonly record struct PdfColor(byte R, byte G, byte B)
{
    internal List<object?> ToList() => [Math.Round(R / 255.0, 4), Math.Round(G / 255.0, 4), Math.Round(B / 255.0, 4)];
    internal string ToOperator(bool fill) => string.Join(' ', ToList().Select(c => PdfText.Number((double)c!))) + (fill ? " rg" : " RG");
}

/// <summary>A note, drawing or the like on a page.</summary>
public sealed class PdfAnnotation
{
    private readonly PdfPage page;

    internal PdfAnnotation(PdfPage page, Dict dict, PdfRectangle bounds) => (this.page, Dict, Bounds) = (page, dict, bounds);

    internal Dict Dict { get; }

    /// <summary>What it is, such as Highlight, Text, FreeText, Ink or Stamp.</summary>
    public string Type => page.Document.Read(() => Dict.GetName("Subtype") ?? "");
    /// <summary>The area, in points from the top left of the page as it is displayed.</summary>
    public PdfRectangle Bounds { get; }
    /// <summary>Its text. Empty if it has none.</summary>
    public string Contents => page.Document.Read(() => Dict.Get("Contents") is string text ? PdfText.Decode(text) : "");
    /// <summary>Who made it. Empty if the document does not say.</summary>
    public string Author => page.Document.Read(() => Dict.Get("T") is string text ? PdfText.Decode(text) : "");
    /// <summary>When it was last changed, or made.</summary>
    public DateTimeOffset? Date => page.Document.Read(() => Catalog.ParseDate((Dict.Get("M") ?? Dict.Get("CreationDate")) as string));

    /// <summary>Takes it off the page.</summary>
    public void Remove() => page.Remove(this);
}

public sealed partial class PdfPage
{
    internal PdfDocument Document => document;

    /// <summary>Gets the notes, drawings and the like, from the bottom one to the top one. Links and form fields are not among them.</summary>
    public IReadOnlyList<PdfAnnotation> GetAnnotations() => document.Read(() =>
    {
        var result = new List<PdfAnnotation>();
        foreach (var annotation in ReadAnnotations())
        {
            try
            {
                if (annotation.GetName("Subtype") is null or "Link" or "Widget" or "Popup" || GetBounds(annotation) is not { } bounds) continue;
                result.Add(new PdfAnnotation(this, annotation, ToRectangle(bounds)));
            }
            catch (Exception ex) when (Renderer.IsContentError(ex))
            {
                // Leave it out.
            }
        }

        return result;
    });

    /// <summary>The number of the page, starting from zero.</summary>
    public int Index { get; }

    private SKPoint ToPagePoint(double x, double y)
    {
        GetMatrix(1, 1).TryInvert(out var inverse);
        return inverse.MapPoint((float)x, (float)y);
    }

    private SKRect ToPageRect(PdfRectangle area)
    {
        if (!(area.Width > 0) || !(area.Height > 0)) throw new ArgumentException("The area is empty.");
        GetMatrix(1, 1).TryInvert(out var inverse);
        return inverse.MapRect(new SKRect((float)area.X, (float)area.Y, (float)(area.X + area.Width), (float)(area.Y + area.Height)));
    }

    private static string N(double value) => PdfText.Number(Math.Round(value, 3));
    private static List<object?> ToList(SKRect r) => [Math.Round(r.Left, 3), Math.Round(r.Top, 3), Math.Round(r.Right, 3), Math.Round(r.Bottom, 3)];

    private XRef XRef => document.Context.XRef;

    private Dict CreateAnnotation(string type, SKRect rect, string? author)
    {
        var annotation = new Dict(XRef);
        annotation.Set("Type", new Name("Annot"));
        annotation.Set("Subtype", new Name(type));
        annotation.Set("Rect", ToList(rect));
        annotation.Set("F", 4); // To be printed.
        annotation.Set("Border", new List<object?> { 0, 0, 0 });
        annotation.Set("CreationDate", "D:" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "Z");
        if (!string.IsNullOrEmpty(author)) annotation.Set("T", PdfText.Encode(author));
        if (Ref.Parse(dict.ObjId) is { } own) annotation.Set("P", own);
        return annotation;
    }

    private Dict CreateForm(SKRect box, double opacity, bool multiplies)
    {
        var form = new Dict(XRef);
        form.Set("Type", new Name("XObject"));
        form.Set("Subtype", new Name("Form"));
        form.Set("BBox", ToList(box));
        var settings = new Dict(XRef);
        settings.Set("Type", new Name("ExtGState"));
        settings.Set("CA", opacity);
        settings.Set("ca", opacity);
        if (multiplies) settings.Set("BM", new Name("Multiply"));
        var states = new Dict(XRef);
        states.Set("R0", settings);
        var resources = new Dict(XRef);
        resources.Set("ExtGState", states);
        form.Set("Resources", resources);
        return form;
    }

    private PdfAnnotation Add(Dict annotation, BaseStream? appearance)
    {
        if (appearance is not null)
        {
            var states = new Dict(XRef);
            states.Set("N", XRef.AddObject(appearance));
            annotation.Set("AP", states);
        }

        var reference = XRef.AddObject(annotation);
        if (dict.Get("Annots") is List<object?> list)
        {
            list.Add(reference);
            if (dict.GetRaw("Annots") is Ref own) XRef.SetObject(own, list);
            else XRef.MarkChanged(dict);
        }
        else
        {
            SetAnnotations([reference]);
        }

        return new PdfAnnotation(this, annotation, ToRectangle(GetBounds(annotation)!.Value));
    }

    // What is here is a copy of the page, with more in it.
    private void SetAnnotations(List<object?> list)
    {
        dict.Set("Annots", list);
        if (Ref.Parse(dict.ObjId) is not { } own || XRef.Fetch(own) is not Dict original) throw new InvalidOperationException("The page cannot be changed.");
        original.Set("Annots", list);
        XRef.MarkChanged(original);
    }

    internal void Remove(PdfAnnotation annotation) => document.Change([Index], () =>
    {
        if (dict.Get("Annots") is not List<object?> list) return;
        // The window with its text goes with it.
        var popup = annotation.Dict.Get("Popup");
        if (list.RemoveAll(item => XRef.FetchIfRef(item) is { } value && (ReferenceEquals(value, annotation.Dict) || ReferenceEquals(value, popup))) == 0) return;
        if (dict.GetRaw("Annots") is Ref own) XRef.SetObject(own, list);
        else XRef.MarkChanged(dict);
    });

    private static void CheckOpacity(double opacity)
    {
        if (!(opacity is > 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(opacity));
    }

    /// <summary>Highlights areas, such as those of <see cref="PdfPageLayout.GetRectangles"/>.</summary>
    /// <param name="areas">The areas, in points from the top left of the page as it is displayed.</param>
    /// <param name="color">The color.</param>
    /// <param name="opacity">How strong it is, up to 1.</param>
    /// <param name="author">Who it is from.</param>
    /// <param name="contents">A comment.</param>
    public PdfAnnotation AddHighlight(IReadOnlyList<PdfRectangle> areas, PdfColor color, double opacity = 1, string? author = null, string? contents = null)
    {
        ArgumentNullException.ThrowIfNull(areas);
        if (areas.Count == 0) throw new ArgumentException("There are no areas.", nameof(areas));
        CheckOpacity(opacity);
        PdfAnnotation? result = null;
        document.Change([Index], () =>
        {
            var content = new StringBuilder($"/R0 gs {color.ToOperator(true)}\n");
            var corners = new List<object?>();
            SKRect? bounds = null;
            foreach (var area in areas)
            {
                var rect = ToPageRect(area);
                bounds = bounds is { } so_far ? SKRect.Union(so_far, rect) : rect;
                content.Append($"{N(rect.Left)} {N(rect.Top)} {N(rect.Width)} {N(rect.Height)} re\n");
                // The top left, top right, bottom left and bottom right as they are seen.
                foreach (var (x, y) in new[] { (area.X, area.Y), (area.X + area.Width, area.Y), (area.X, area.Y + area.Height), (area.X + area.Width, area.Y + area.Height) })
                {
                    var point = ToPagePoint(x, y);
                    corners.Add(Math.Round(point.X, 3));
                    corners.Add(Math.Round(point.Y, 3));
                }
            }

            content.Append('f');
            var annotation = CreateAnnotation("Highlight", bounds!.Value, author);
            annotation.Set("QuadPoints", corners);
            annotation.Set("C", color.ToList());
            annotation.Set("CA", opacity);
            if (!string.IsNullOrEmpty(contents)) annotation.Set("Contents", PdfText.Encode(contents));
            result = Add(annotation, new Core.Stream(Encoding.Latin1.GetBytes(content.ToString()), CreateForm(bounds.Value, opacity, true)));
        });
        return result!;
    }

    /// <summary>Draws lines, as with a pen.</summary>
    /// <param name="strokes">The points of each line, in points from the top left of the page as it is displayed.</param>
    /// <param name="color">The color.</param>
    /// <param name="thickness">How thick the lines are, in points.</param>
    /// <param name="opacity">How strong the color is, up to 1.</param>
    /// <param name="author">Who it is from.</param>
    public PdfAnnotation AddInk(IReadOnlyList<IReadOnlyList<(double X, double Y)>> strokes, PdfColor color, double thickness = 1, double opacity = 1, string? author = null)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        if (strokes.Count == 0 || strokes.Any(s => s is null || s.Count == 0)) throw new ArgumentException("There is a line without points.", nameof(strokes));
        if (!(thickness > 0)) throw new ArgumentOutOfRangeException(nameof(thickness));
        CheckOpacity(opacity);
        PdfAnnotation? result = null;
        document.Change([Index], () =>
        {
            var lines = strokes.Select(s => s.Select(p => ToPagePoint(p.X, p.Y)).ToList()).ToList();
            var content = new StringBuilder($"/R0 gs {N(thickness / unit)} w 1 J 1 j {color.ToOperator(false)}\n");
            foreach (var line in lines)
            {
                content.Append($"{N(line[0].X)} {N(line[0].Y)} m\n");
                // Curves through the middles of the lines between the points look smoother.
                for (int i = 1; i < line.Count - 1; i++)
                {
                    var (from, control) = (i == 1 ? line[0] : Middle(line[i - 1], line[i]), line[i]);
                    var to = i == line.Count - 2 ? line[i + 1] : Middle(line[i], line[i + 1]);
                    content.Append($"{N((from.X + 2 * control.X) / 3)} {N((from.Y + 2 * control.Y) / 3)} {N((to.X + 2 * control.X) / 3)} {N((to.Y + 2 * control.Y) / 3)} {N(to.X)} {N(to.Y)} c\n");
                }

                if (line.Count <= 2) content.Append($"{N(line[^1].X)} {N(line[^1].Y)} l\n");
            }

            content.Append('S');
            var points = lines.SelectMany(l => l).ToList();
            var bounds = new SKRect(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
            bounds.Inflate((float)thickness / unit, (float)thickness / unit);
            var annotation = CreateAnnotation("Ink", bounds, author);
            annotation.Set("InkList", lines.ConvertAll(l => (object?)l.SelectMany(p => new object?[] { Math.Round(p.X, 3), Math.Round(p.Y, 3) }).ToList()));
            annotation.Set("C", color.ToList());
            annotation.Set("CA", opacity);
            var style = new Dict(XRef);
            style.Set("W", thickness / unit);
            annotation.Set("BS", style);
            result = Add(annotation, new Core.Stream(Encoding.Latin1.GetBytes(content.ToString()), CreateForm(bounds, opacity, false)));
        });
        return result!;
        static SKPoint Middle(SKPoint a, SKPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
    }

    /// <summary>Writes text on the page. Long lines are broken to fit the width.</summary>
    /// <param name="bounds">The area, in points from the top left of the page as it is displayed.</param>
    /// <param name="text">The text.</param>
    /// <param name="color">The color.</param>
    /// <param name="fontSize">The size in points, or 0 to make the text fit the area.</param>
    /// <param name="author">Who it is from.</param>
    public PdfAnnotation AddText(PdfRectangle bounds, string text, PdfColor color, double fontSize = 12, string? author = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        ArgumentOutOfRangeException.ThrowIfNegative(fontSize);
        PdfAnnotation? result = null;
        document.Change([Index], () =>
        {
            var annotation = CreateAnnotation("FreeText", ToPageRect(bounds), author);
            annotation.Set("Contents", PdfText.Encode(text));
            annotation.Set("DA", $"/Helv {N(fontSize / unit)} Tf {color.ToOperator(true)}");
            if (Rotation != 0) annotation.Set("Rotate", Rotation);
            var form = document.Context.CreateTextAppearance(annotation, out bool isPortable);
            // Without a font for it in the file, each viewer has to draw it with its own.
            result = Add(annotation, isPortable ? form : null);
        });
        return result!;
    }

    /// <summary>Puts an image on the page.</summary>
    /// <param name="bounds">The area, in points from the top left of the page as it is displayed. The image is stretched to fill it.</param>
    /// <param name="image">The contents of an image file, such as a PNG or JPEG.</param>
    /// <param name="author">Who it is from.</param>
    /// <exception cref="ArgumentException">The image cannot be read.</exception>
    public PdfAnnotation AddImage(PdfRectangle bounds, byte[] image, string? author = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var bitmap = SKBitmap.Decode(image, new SKImageInfo(0, 0)) is { } probe && probe.Width > 0 ? probe : SKBitmap.Decode(image);
        if (bitmap is null) throw new ArgumentException("The image cannot be read.", nameof(image));
        using var pixels = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        if (!bitmap.CopyTo(pixels, SKColorType.Rgba8888)) throw new ArgumentException("The image cannot be read.", nameof(image));
        PdfAnnotation? result = null;
        document.Change([Index], () =>
        {
            int count = pixels.Width * pixels.Height;
            var colors = new byte[count * 3];
            var alpha = new byte[count];
            var all = pixels.GetPixelSpan();
            bool isPremultiplied = pixels.AlphaType == SKAlphaType.Premul;
            for (int i = 0; i < count; i++)
            {
                alpha[i] = pixels.AlphaType == SKAlphaType.Opaque ? (byte)255 : all[i * 4 + 3];
                for (int c = 0; c < 3; c++)
                    colors[i * 3 + c] = isPremultiplied && alpha[i] is > 0 and < 255 ? (byte)Math.Min(255, (all[i * 4 + c] * 255 + alpha[i] / 2) / alpha[i]) : all[i * 4 + c];
            }

            Dict CreateImage(string space)
            {
                var picture = new Dict(XRef);
                picture.Set("Type", new Name("XObject"));
                picture.Set("Subtype", new Name("Image"));
                picture.Set("Width", pixels.Width);
                picture.Set("Height", pixels.Height);
                picture.Set("ColorSpace", new Name(space));
                picture.Set("BitsPerComponent", 8);
                return picture;
            }

            var main = CreateImage("DeviceRGB");
            if (alpha.AsSpan().ContainsAnyExcept((byte)255)) main.Set("SMask", XRef.AddObject(new Core.Stream(alpha, CreateImage("DeviceGray"))));
            var objects = new Dict(XRef);
            objects.Set("Im0", XRef.AddObject(new Core.Stream(colors, main)));

            var form = CreateForm(new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height), 1, false);
            form.GetDict("Resources")!.Set("XObject", objects);
            // Turned the other way than the page, it is upright again.
            if (Rotation != 0) form.Set("Matrix", Rotation switch { 90 => new List<object?> { 0, 1, -1, 0, 0, 0 }, 180 => [-1, 0, 0, -1, 0, 0], _ => [0, -1, 1, 0, 0, 0] });
            result = Add(CreateAnnotation("Stamp", ToPageRect(bounds), author),
                new Core.Stream(Encoding.Latin1.GetBytes($"q {N(bounds.Width)} 0 0 {N(bounds.Height)} 0 0 cm /Im0 Do Q"), form));
        });
        return result!;
    }
}
