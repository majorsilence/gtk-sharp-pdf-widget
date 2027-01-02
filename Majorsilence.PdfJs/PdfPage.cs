using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Rendering;
using SkiaSharp;

namespace Majorsilence.PdfJs;

/// <summary>A page of a document.</summary>
public sealed partial class PdfPage
{
    private const int MaxDimension = 32767;

    private readonly PdfDocument document;
    private readonly Dict dict;
    private readonly SKRect box;
    private readonly float unit;
    private List<TextCharacter>? characters;
    private PdfPageLayout? layout;

    internal PdfPage(PdfDocument document, Dict dict, int index)
    {
        Index = index;
        this.document = document;
        this.dict = dict;
        var media = GetBox("MediaBox") ?? new SKRect(0, 0, 612, 792);
        box = media;
        if (GetBox("CropBox") is { } crop && crop.IntersectsWith(media))
        {
            crop.Intersect(media);
            if (crop.Width > 0 && crop.Height > 0) box = crop;
        }

        int rotation = (int)dict.GetNumber("Rotate") % 360;
        Rotation = rotation % 90 == 0 ? (rotation + 360) % 360 : 0;
        bool sideways = Rotation is 90 or 270;
        // Large pages can be measured in units of more than a point.
        unit = dict.GetNumber("UserUnit", 1) is > 0 and <= 75000 and var size ? (float)size : 1;
        Width = (sideways ? box.Height : box.Width) * (double)unit;
        Height = (sideways ? box.Width : box.Height) * (double)unit;
    }

    /// <summary>The width in points, as the page is displayed.</summary>
    public double Width { get; }

    /// <summary>The height in points, as the page is displayed.</summary>
    public double Height { get; }

    /// <summary>How far the page is turned clockwise for display: 0, 90, 180 or 270 degrees.</summary>
    public int Rotation { get; }

    private SKRect? GetBox(string key)
    {
        if (!dict.TryGetNumbers(key, 4, out var n)) return null;
        var rect = new SKRect((float)n[0], (float)n[1], (float)n[2], (float)n[3]).Standardized;
        return rect.Width > 0 && rect.Height > 0 ? rect : null;
    }

    // Takes page coordinates to pixels, with y pointing down.
    private SKMatrix GetMatrix(float scaleX, float scaleY)
    {
        var turn = Rotation switch
        {
            90 => new SKMatrix(0, 1, -box.Top, 1, 0, -box.Left, 0, 0, 1),
            180 => new SKMatrix(-1, 0, box.Right, 0, 1, -box.Top, 0, 0, 1),
            270 => new SKMatrix(0, -1, box.Bottom, -1, 0, box.Right, 0, 0, 1),
            _ => new SKMatrix(1, 0, -box.Left, 0, -1, box.Bottom, 0, 0, 1)
        };
        return SKMatrix.Concat(SKMatrix.CreateScale(scaleX * unit, scaleY * unit), turn);
    }

    /// <summary>Draws the page and its annotations on a white background.</summary>
    /// <param name="scale">The number of pixels for each point. 1 is 72 dots per inch.</param>
    public PdfBitmap Render(double scale = 1)
    {
        if (!(scale > 0)) throw new ArgumentOutOfRangeException(nameof(scale));
        double width = Math.Max(1, Math.Round(Width * scale)), height = Math.Max(1, Math.Round(Height * scale));
        if (width > MaxDimension || height > MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(scale), "The page would be too large at this scale.");

        var bitmap = new PdfBitmap((int)width, (int)height);
        lock (document.Lock)
        {
            ObjectDisposedException.ThrowIf(document.IsDisposed, document);
            using var surface = Renderer.CreateSurface(bitmap.Width, bitmap.Height);
            surface.Canvas.Clear(SKColors.White);
            surface.Canvas.SetMatrix(GetMatrix((float)(width / Width), (float)(height / Height)));
            using (var renderer = new Renderer(document.Context, surface.Canvas, bitmap.Width, bitmap.Height, opaque: true)) renderer.DrawPage(dict);
            surface.Flush();
            using var pixmap = surface.PeekPixels();
            var source = pixmap.GetPixelSpan<byte>();
            for (int y = 0; y < bitmap.Height; y++)
                source.Slice(y * pixmap.RowBytes, bitmap.Stride).CopyTo(bitmap.Pixels.AsSpan(y * bitmap.Stride));
        }

        return bitmap;
    }

    internal PdfDestination CreateDestination(int index, PdfDestinationFit fit, double? x, double? y, double? right, double? bottom, double? zoom)
    {
        var matrix = GetMatrix(1, 1);
        if (fit == PdfDestinationFit.Rectangle)
        {
            var area = matrix.MapRect(new SKRect((float)x!, (float)bottom!, (float)right!, (float)y!).Standardized);
            return new PdfDestination(index, fit, area.Left, area.Top, area.Width, area.Height, null);
        }

        // What is not given is found from the corner of the page that is at the top left.
        var point = matrix.MapPoint((float)(x ?? 0), (float)(y ?? 0));
        bool sideways = Rotation is 90 or 270;
        var (hasLeft, hasTop) = sideways ? (y is not null, x is not null) : (x is not null, y is not null);
        double Limit(float value, double size) => Math.Clamp(value, 0, size);
        return new PdfDestination(index, fit, hasLeft ? Limit(point.X, Width) : null, hasTop ? Limit(point.Y, Height) : null, null, null, zoom);
    }

    internal IEnumerable<Dict> ReadAnnotations()
    {
        var list = dict.Get("Annots") as List<object?> ?? [];
        foreach (var item in list.ToArray())
        {
            Dict? annotation = null;
            try
            {
                annotation = document.Context.XRef.FetchIfRef(item) as Dict;
            }
            catch (Exception ex) when (XRef.IsRecoverable(ex))
            {
                // Leave it out.
            }

            if (annotation is not null) yield return annotation;
        }
    }

    private static PdfRectangle ToRectangle(SKRect r) => new(r.Left, r.Top, r.Width, r.Height);

    internal SKRect? GetBounds(Dict annotation) => annotation.TryGetNumbers("Rect", 4, out var r)
        ? GetMatrix(1, 1).MapRect(new SKRect((float)r[0], (float)r[1], (float)r[2], (float)r[3]).Standardized) : null;

    private const int Hidden = 2;

    /// <summary>Gets the links on the page, from the bottom one to the top one.</summary>
    public IReadOnlyList<PdfLink> GetLinks()
    {
        lock (document.Lock)
        {
            ObjectDisposedException.ThrowIf(document.IsDisposed, document);
            var links = new List<PdfLink>();
            foreach (var annotation in ReadAnnotations())
            {
                try
                {
                    if (annotation.GetName("Subtype") != "Link" || (annotation.GetInt("F") & Hidden) != 0 || GetBounds(annotation) is not { } bounds) continue;
                    if (document.Catalog.ReadTarget(annotation) is not { } target) continue;
                    var areas = new List<PdfRectangle>();
                    var quads = annotation.GetArray("QuadPoints");
                    for (int i = 0; quads is not null && i + 7 < quads.Count; i += 8)
                    {
                        var corners = Enumerable.Range(0, 4).Select(c => GetMatrix(1, 1).MapPoint(
                            (float)Primitives.ToNumber(quads[i + c * 2]), (float)Primitives.ToNumber(quads[i + c * 2 + 1]))).ToList();
                        var area = new SKRect(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Max(c => c.X), corners.Max(c => c.Y));
                        // Those that lie outside are to be ignored.
                        if (SKRect.Inflate(bounds, 1, 1).Contains(area)) areas.Add(ToRectangle(area));
                    }

                    links.Add(new PdfLink(ToRectangle(bounds), areas.Count > 0 ? areas : [ToRectangle(bounds)], target));
                }
                catch (Exception ex) when (Renderer.IsContentError(ex))
                {
                    // Leave it out.
                }
            }

            return links;
        }
    }

    /// <summary>Gets the files that are attached to places on the page.</summary>
    public IReadOnlyList<(PdfRectangle Bounds, PdfAttachment File)> GetAttachments()
    {
        lock (document.Lock)
        {
            ObjectDisposedException.ThrowIf(document.IsDisposed, document);
            return ReadAnnotations().Select(a => (GetBounds(a), document.Catalog.ReadAttachment(a)))
                .Where(a => a is ({ }, { })).Select(a => (ToRectangle(a.Item1!.Value), a.Item2!)).ToList();
        }
    }

    internal void ForgetText() => (characters, layout) = (null, null);

    /// <summary>Gets where the text and images are, for selecting them.</summary>
    public PdfPageLayout GetLayout()
    {
        GetCharacters();
        return layout!;
    }

    private List<TextCharacter> GetCharacters()
    {
        lock (document.Lock)
        {
            if (characters is not null) return characters;
            ObjectDisposedException.ThrowIf(document.IsDisposed, document);
            var found = new List<TextCharacter>();
            var images = new List<PlacedImage>();
            int width = (int)Math.Clamp(Math.Ceiling(Width), 1, MaxDimension), height = (int)Math.Clamp(Math.Ceiling(Height), 1, MaxDimension);
            using var canvas = new SKNoDrawCanvas(width, height);
            canvas.SetMatrix(GetMatrix(1, 1));
            using (var renderer = new Renderer(document.Context, canvas, width, height, found) { Images = images }) renderer.DrawPage(dict);
            TextExtractor.RemoveRepeats(found);
            TextExtractor.PutInReadingOrder(found);
            layout = new PdfPageLayout(document, found, images);
            return characters = found;
        }
    }

    /// <summary>Gets all of the page's text, in the order it was written in the file.</summary>
    public string GetText() => TextExtractor.Join(GetCharacters());

    /// <summary>Gets the text whose middle is in an area.</summary>
    /// <param name="x">The left of the area in points, in the page's own coordinates.</param>
    /// <param name="y">The bottom of the area. The y axis points up.</param>
    /// <param name="width">The width of the area.</param>
    /// <param name="height">The height of the area.</param>
    public string GetText(double x, double y, double width, double height)
    {
        var area = GetMatrix(1, 1).MapRect(new SKRect((float)x, (float)y, (float)(x + width), (float)(y + height)).Standardized);
        return TextExtractor.Join(GetCharacters().Where(c => area.Contains(c.Bounds.MidX, c.Bounds.MidY)));
    }
}
