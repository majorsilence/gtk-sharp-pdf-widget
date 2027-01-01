using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Rendering;
using SkiaSharp;

namespace Majorsilence.PdfJs;

/// <summary>A page of a document.</summary>
public sealed class PdfPage
{
    private const int MaxDimension = 32767;

    private readonly PdfDocument document;
    private readonly Dict dict;
    private readonly SKRect box;
    private List<TextCharacter>? characters;
    private PdfPageLayout? layout;

    internal PdfPage(PdfDocument document, Dict dict)
    {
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
        Width = sideways ? box.Height : box.Width;
        Height = sideways ? box.Width : box.Height;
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
        return SKMatrix.Concat(SKMatrix.CreateScale(scaleX, scaleY), turn);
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
