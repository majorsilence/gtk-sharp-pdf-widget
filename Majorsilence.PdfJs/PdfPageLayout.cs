using Majorsilence.PdfJs.Rendering;
using SkiaSharp;

namespace Majorsilence.PdfJs;

/// <summary>
/// Where a page's text and images are, for selecting them. Coordinates are points from the top left of the page as it is displayed.
/// A position in the text is between two characters: 0 is before the first, and <see cref="Length"/> is after the last.
/// </summary>
public sealed partial class PdfPageLayout
{
    // A wider gap than this many times the text size, such as between columns, separates pieces of a line.
    private const float PieceGap = 1.5f;

    private readonly List<TextCharacter> characters;
    // What goes before each character: a line break, a space or nothing.
    private readonly char[] separators;
    private readonly List<Piece> pieces = new();

    private readonly record struct Piece(int Start, int End, SKRect Bounds);

    internal PdfPageLayout(PdfDocument document, List<TextCharacter> found, List<PlacedImage> images)
    {
        characters = found.FindAll(c => c.Text.Length > 0);
        separators = new char[characters.Count];
        for (int i = 1; i < separators.Length; i++) separators[i] = TextExtractor.GetSeparator(characters[i - 1], characters[i]);
        Images = images.ConvertAll(i => new PdfImage(document, i));

        for (int i = 0, start = 0; i < characters.Count; i++)
        {
            if (i + 1 < characters.Count && !StartsPiece(i + 1)) continue;
            pieces.Add(new Piece(start, i + 1, GetBounds(start, i + 1)));
            start = i + 1;
        }
    }

    /// <summary>The number of characters.</summary>
    public int Length => characters.Count;

    /// <summary>The images, from the bottom one to the top one.</summary>
    public IReadOnlyList<PdfImage> Images { get; }

    private bool StartsPiece(int index)
    {
        if (separators[index] == '\n') return true;
        var (last, next) = (characters[index - 1], characters[index]);
        // Text that turns around is not in order along the line.
        var (one, other) = (last.End - last.Start, next.End - next.Start);
        if (one.X * other.X + one.Y * other.Y < 0) return true;
        return SKPoint.Distance(last.End, next.Start) > Math.Max(last.Size, next.Size) * PieceGap;
    }

    private SKRect GetBounds(int start, int end)
    {
        var bounds = characters[start].Bounds;
        for (int i = start + 1; i < end; i++)
        {
            var next = characters[i].Bounds;
            bounds = new SKRect(Math.Min(bounds.Left, next.Left), Math.Min(bounds.Top, next.Top),
                Math.Max(bounds.Right, next.Right), Math.Max(bounds.Bottom, next.Bottom));
        }

        return bounds;
    }

    /// <summary>Whether there is text at a point.</summary>
    public bool IsText(double x, double y) => FindCharacter(x, y) >= 0;

    private int FindCharacter(double x, double y)
    {
        foreach (var piece in pieces)
        {
            if (!piece.Bounds.Contains((float)x, (float)y)) continue;
            for (int i = piece.Start; i < piece.End; i++)
                if (characters[i].Bounds.Contains((float)x, (float)y)) return i;
            // Between two words.
            if (IsStraight(piece)) return GetPosition(piece, x, y) is var position && position < piece.End ? position : piece.End - 1;
        }

        return -1;
    }

    // Whether the text runs along or up the page rather than at an angle.
    private bool IsStraight(Piece piece)
    {
        var line = characters[piece.End - 1].End - characters[piece.Start].Start;
        return Math.Min(Math.Abs(line.X), Math.Abs(line.Y)) <= 0.02f * Math.Max(Math.Abs(line.X), Math.Abs(line.Y));
    }

    /// <summary>Gets the position in the text that is nearest to a point.</summary>
    public int GetPosition(double x, double y)
    {
        int over = FindCharacter(x, y);
        if (over >= 0)
        {
            var piece = pieces.Find(p => over >= p.Start && over < p.End);
            return GetPosition(piece, x, y);
        }

        Piece? nearest = null;
        double distance = double.MaxValue;
        foreach (var piece in pieces)
        {
            var b = piece.Bounds;
            // To the side of a line counts as nearer than above or below another one.
            bool sideways = Math.Abs(characters[piece.Start].End.Y - characters[piece.Start].Start.Y) >
                Math.Abs(characters[piece.Start].End.X - characters[piece.Start].Start.X);
            double dx = Math.Max(0, Math.Max(b.Left - x, x - b.Right)), dy = Math.Max(0, Math.Max(b.Top - y, y - b.Bottom));
            double d = sideways ? dy + dx * 8 : dx + dy * 8;
            if (d >= distance) continue;
            (nearest, distance) = (piece, d);
        }

        return nearest is { } found ? GetPosition(found, x, y) : 0;
    }

    private int GetPosition(Piece piece, double x, double y)
    {
        var direction = characters[piece.End - 1].End - characters[piece.Start].Start;
        float Along(SKPoint p) => p.X * direction.X + p.Y * direction.Y;
        float point = Along(new SKPoint((float)x, (float)y));
        for (int i = piece.Start; i < piece.End; i++)
            if (point < (Along(characters[i].Start) + Along(characters[i].End)) / 2) return i;
        return piece.End;
    }

    /// <summary>Gets the word at a point, or an empty range at the nearest position if there is no text there.</summary>
    public (int Start, int End) GetWord(double x, double y)
    {
        int index = FindCharacter(x, y);
        if (index < 0) return (GetPosition(x, y), GetPosition(x, y));
        int kind = GetKind(index), start = index, end = index + 1;
        while (start > 0 && separators[start] == '\0' && GetKind(start - 1) == kind) start--;
        while (end < Length && separators[end] == '\0' && GetKind(end) == kind) end++;
        return (start, end);
    }

    private int GetKind(int index)
    {
        char c = characters[index].Text[0];
        return char.IsWhiteSpace(c) ? 0 : char.IsLetterOrDigit(c) || char.IsSurrogate(c) || char.IsControl(c) || c is '_' or '\'' or '\u2019' or '\u00ad' ||
            char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark ? 1 : 2;
    }

    /// <summary>Gets the line at a point, or an empty range at the nearest position if there is no text there.</summary>
    public (int Start, int End) GetLine(double x, double y)
    {
        int index = FindCharacter(x, y);
        if (index < 0) return (GetPosition(x, y), GetPosition(x, y));
        int start = index, end = index + 1;
        while (start > 0 && separators[start] != '\n') start--;
        while (end < Length && separators[end] != '\n') end++;
        return (start, end);
    }

    /// <summary>Gets the text between two positions.</summary>
    public string GetText(int start, int end)
    {
        CheckRange(start, end);
        return TextExtractor.Join(characters.GetRange(start, end - start));
    }

    /// <summary>Gets the areas that the text between two positions covers, such as for highlighting it.</summary>
    public IReadOnlyList<PdfRectangle> GetRectangles(int start, int end)
    {
        CheckRange(start, end);
        var result = new List<PdfRectangle>();
        void Add(SKRect r) => result.Add(new PdfRectangle(r.Left, r.Top, r.Width, r.Height));
        foreach (var piece in pieces)
        {
            int from = Math.Max(start, piece.Start), to = Math.Min(end, piece.End);
            if (from >= to) continue;
            if (IsStraight(piece)) Add(GetBounds(from, to));
            else for (int i = from; i < to; i++) Add(characters[i].Bounds);
        }

        return result;
    }

    private void CheckRange(int start, int end)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(end, Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start, end);
    }

    /// <summary>Gets the topmost image at a point, or null.</summary>
    public PdfImage? GetImage(double x, double y)
    {
        for (int i = Images.Count - 1; i >= 0; i--)
            if (Images[i].Bounds.Contains(x, y)) return Images[i];
        return null;
    }
}
