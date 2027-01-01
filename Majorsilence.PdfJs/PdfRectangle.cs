namespace Majorsilence.PdfJs;

/// <summary>An area of a page as it is displayed, in points from its top left corner.</summary>
/// <param name="X">The distance of the left side.</param>
/// <param name="Y">The distance of the top.</param>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public readonly record struct PdfRectangle(double X, double Y, double Width, double Height)
{
    /// <summary>Whether a point is inside.</summary>
    public bool Contains(double x, double y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}
