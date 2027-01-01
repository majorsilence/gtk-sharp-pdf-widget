using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Images;
using Majorsilence.PdfJs.Rendering;
using SkiaSharp;

namespace Majorsilence.PdfJs;

/// <summary>An image on a page.</summary>
public sealed class PdfImage
{
    private readonly PdfDocument document;
    private readonly PlacedImage placed;

    internal PdfImage(PdfDocument document, PlacedImage placed)
    {
        this.document = document;
        this.placed = placed;
        Bounds = new PdfRectangle(placed.Bounds.Left, placed.Bounds.Top, placed.Bounds.Width, placed.Bounds.Height);
    }

    /// <summary>The part of the page that it covers.</summary>
    public PdfRectangle Bounds { get; }

    /// <summary>Gets the whole image with its own number of pixels, turned the way the page shows it. It can have transparent parts.</summary>
    /// <exception cref="PdfFormatException">The image is damaged.</exception>
    public PdfBitmap GetBitmap()
    {
        lock (document.Lock)
        {
            ObjectDisposedException.ThrowIf(document.IsDisposed, document);
            try
            {
                using var image = placed.IsStencil ? ImageDecoder.DecodeStencil(placed.Stream)
                    : ImageDecoder.Decode(document.Context.XRef, placed.Stream, placed.Resources);
                return Draw(image);
            }
            catch (Exception ex) when (ex is not PdfFormatException && Renderer.IsContentError(ex))
            {
                throw new PdfFormatException("The image could not be read: " + ex.Message);
            }
        }
    }

    private PdfBitmap Draw(SKImage image)
    {
        var m = placed.Matrix;
        // Images are only turned in quarters here, so one that is at an angle on the page comes out straight.
        bool sideways = Math.Abs(m.SkewY) > Math.Abs(m.ScaleX);
        int width = sideways ? image.Height : image.Width, height = sideways ? image.Width : image.Height;
        // The matrix is for a unit square that has the image's first row at the top, where y is 1.
        bool left = (sideways ? m.SkewX : -m.ScaleX) > 0, up = (sideways ? -m.SkewY : m.ScaleY) > 0;
        float x = left ? -1 : 1, y = up ? -1 : 1;
        var turn = sideways
            ? new SKMatrix(0, x, left ? width : 0, y, 0, up ? height : 0, 0, 0, 1)
            : new SKMatrix(x, 0, left ? width : 0, 0, y, up ? height : 0, 0, 0, 1);

        var bitmap = new PdfBitmap(width, height);
        using var surface = Renderer.CreateSurface(width, height);
        surface.Canvas.SetMatrix(turn);
        using var paint = new SKPaint { Color = placed.Color };
        surface.Canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, paint);
        surface.Flush();
        using var result = surface.Snapshot();
        unsafe
        {
            fixed (byte* pixels = bitmap.Pixels)
                result.ReadPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul), (IntPtr)pixels, bitmap.Stride, 0, 0);
        }

        return bitmap;
    }
}
