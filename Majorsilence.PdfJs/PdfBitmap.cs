namespace Majorsilence.PdfJs;

/// <summary>The pixels of a page or an image.</summary>
public sealed class PdfBitmap
{
    internal PdfBitmap(int width, int height)
    {
        Width = width;
        Height = height;
        Pixels = new byte[checked(Stride * height)];
    }

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>The number of bytes in each row.</summary>
    public int Stride => Width * 4;

    /// <summary>The rows from top to bottom, with blue, green, red and alpha bytes for each pixel. Every pixel of a page is opaque. Colors are not multiplied by alpha.</summary>
    public byte[] Pixels { get; }
}
