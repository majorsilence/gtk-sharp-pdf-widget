using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Majorsilence.PdfJs;

namespace Majorsilence.PdfWidget.AvaloniaPdf;

/// <summary>The picture of a page, with what is selected on it.</summary>
internal sealed class PageImage(int page) : Control
{
    private static readonly IBrush Highlight = new SolidColorBrush(Color.FromArgb(70, 37, 99, 235)).ToImmutable();

    private IImage? source;

    public int Page { get; } = page;

    public IImage? Source
    {
        get => source;
        set
        {
            source = value;
            InvalidateVisual();
        }
    }

    /// <summary>The width of the page in points. The picture can have any size while it is being drawn.</summary>
    public double PageWidth { get; init; }

    public Func<int, IReadOnlyList<PdfRectangle>>? GetHighlights { get; init; }

    public double PixelsPerPoint => Bounds.Width > 0 && PageWidth > 0 ? Bounds.Width / PageWidth : 1;

    public override void Render(DrawingContext context)
    {
        if (source is not null) context.DrawImage(source, new Rect(Bounds.Size));
        double scale = PixelsPerPoint;
        foreach (var area in GetHighlights?.Invoke(Page) ?? [])
            context.FillRectangle(Highlight, new Rect(area.X * scale, area.Y * scale, area.Width * scale, area.Height * scale));
    }
}
