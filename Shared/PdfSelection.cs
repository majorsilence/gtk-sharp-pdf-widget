using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Majorsilence.PdfJs;

namespace Majorsilence.PdfWidget;

/// <summary>
/// The selected text or image of a document. Points are in points from the top left of a page.
/// Each widget compiles its own copy of this file, and passes on what the mouse does.
/// </summary>
internal sealed class PdfSelection(PdfDocument document)
{
    private readonly record struct TextRange(int Page, int Start, int End);

    // Searching does not stay on one thread.
    private readonly ConcurrentDictionary<int, Task<PdfPageLayout>> layouts = new();
    private TextRange anchor, focus;
    private int clicks;
    private (int Page, double X, double Y) pressed;

    /// <summary>Whether the mouse button is down, so that moving extends the selection.</summary>
    public bool IsSelecting { get; private set; }

    /// <summary>The selected image, if an image is selected rather than text.</summary>
    public PdfImage? Image { get; private set; }

    private int imagePage;

    /// <summary>Whether any text is selected.</summary>
    public bool HasText => Image is null && (anchor != focus || anchor.Start != anchor.End);

    // There is only one thread in a browser, which cannot wait for another.
    private Task<PdfPageLayout> Read(int page) => OperatingSystem.IsBrowser()
        ? Task.FromResult(document.GetPage(page).GetLayout())
        : Task.Run(() => document.GetPage(page).GetLayout());

    private Task<PdfPageLayout> Load(int page)
    {
        return layouts.GetOrAdd(page, Read);
    }

    // A page that cannot be read has nothing to select.
    private PdfPageLayout? GetLayout(int page)
    {
        try
        {
            return Load(page).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Whether there is text at a point. Says no while the page is still being read, rather than wait for it.</summary>
    public bool IsText(int page, double x, double y) =>
        Load(page) is { IsCompletedSuccessfully: true, Result: { } layout } && layout.IsText(x, y);

    private TextRange GetRange(int page, double x, double y)
    {
        if (GetLayout(page) is not { } layout) return new TextRange(page, 0, 0);
        int position = layout.GetPosition(x, y);
        var (start, end) = clicks switch
        {
            2 => layout.GetWord(x, y),
            >= 3 => layout.GetLine(x, y),
            _ => (position, position)
        };
        return new TextRange(page, start, end);
    }

    /// <summary>Starts a selection.</summary>
    /// <param name="page">The page.</param>
    /// <param name="x">The distance from its left.</param>
    /// <param name="y">The distance from its top.</param>
    /// <param name="count">1 selects by character, 2 by word and 3 by line.</param>
    /// <param name="extend">Whether to keep the start of the last selection, as when Shift is held.</param>
    public void Press(int page, double x, double y, int count = 1, bool extend = false)
    {
        extend &= HasText;
        Image = null;
        clicks = count;
        pressed = (page, x, y);
        focus = GetRange(page, x, y);
        if (!extend) anchor = focus;
        IsSelecting = true;
    }

    /// <summary>Extends the selection to a point.</summary>
    public void Drag(int page, double x, double y)
    {
        if (!IsSelecting) return;
        // A hand that is not quite still is still clicking.
        if (clicks == 1 && !HasText && page == pressed.Page && Math.Abs(x - pressed.X) < 2 && Math.Abs(y - pressed.Y) < 2) return;
        focus = GetRange(page, x, y);
    }

    /// <summary>Ends the selection. A click that selected no text selects the image below it.</summary>
    public void Release()
    {
        if (!IsSelecting) return;
        IsSelecting = false;
        if (!HasText) SelectImage(pressed.Page, pressed.X, pressed.Y);
    }

    /// <summary>Selects what a menu opened at a point should apply to, unless that is selected already.</summary>
    public void SelectForMenu(int page, double x, double y)
    {
        if (GetHighlights(page).Any(r => r.Contains(x, y))) return;
        if (GetLayout(page) is { } layout && !layout.IsText(x, y) && layout.GetImage(x, y) is not null) SelectImage(page, x, y);
    }

    private void SelectImage(int page, double x, double y)
    {
        if (GetLayout(page) is not { } layout || layout.IsText(x, y)) return;
        Clear();
        Image = layout.GetImage(x, y);
        imagePage = page;
    }

    /// <summary>Selects the text of every page.</summary>
    public void SelectAll()
    {
        Clear();
        anchor = new TextRange(0, 0, 0);
        int last = document.PageCount - 1, length = GetLayout(last)?.Length ?? 0;
        focus = new TextRange(last, length, length);
    }

    /// <summary>Selects part of the text of a page.</summary>
    public void Select(int page, int start, int end)
    {
        Clear();
        anchor = new TextRange(page, start, start);
        focus = new TextRange(page, end, end);
    }

    /// <summary>Where the selection starts and ends, or null without one.</summary>
    public ((int Page, int Position) Start, (int Page, int Position) End)? Range
    {
        get
        {
            if (!HasText) return null;
            var all = new[] { (anchor.Page, anchor.Start), (anchor.Page, anchor.End), (focus.Page, focus.Start), (focus.Page, focus.End) };
            return (all.Min(), all.Max());
        }
    }

    /// <summary>Gets the text of a page without waiting for it, or null if it cannot be read.</summary>
    public async Task<PdfPageLayout?> GetLayoutAsync(int page)
    {
        try
        {
            return await Load(page).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads the pages again the next time that they are needed, as their text may be another.</summary>
    public void Forget(IEnumerable<int> pages)
    {
        foreach (int page in pages) layouts.TryRemove(page, out _);
    }

    /// <summary>Selects nothing.</summary>
    public void Clear()
    {
        IsSelecting = false;
        Image = null;
        anchor = focus = default;
    }

    // The part of the selection that is on a page.
    private (int Start, int End) GetPart(int page, PdfPageLayout layout)
    {
        bool forward = (anchor.Page, anchor.Start).CompareTo((focus.Page, focus.Start)) <= 0;
        var (first, last) = forward ? (anchor, focus) : (focus, anchor);
        if (!HasText || page < first.Page || page > last.Page) return (0, 0);
        int start = page == first.Page ? first.Start : 0;
        int end = page == last.Page ? Math.Max(last.End, first.Page == last.Page ? first.End : 0) : layout.Length;
        return (start, end);
    }

    /// <summary>Gets the areas of a page to highlight.</summary>
    public IReadOnlyList<PdfRectangle> GetHighlights(int page)
    {
        if (Image is not null) return page == imagePage ? [Image.Bounds] : [];
        // Only read the pages that the selection touches.
        if (!HasText || page < Math.Min(anchor.Page, focus.Page) || page > Math.Max(anchor.Page, focus.Page)) return [];
        if (GetLayout(page) is not { } layout) return [];
        var (start, end) = GetPart(page, layout);
        return layout.GetRectangles(start, end);
    }

    /// <summary>Gets the selected text, or an empty string.</summary>
    public string GetText()
    {
        if (!HasText) return string.Empty;
        var text = new StringBuilder();
        for (int page = Math.Min(anchor.Page, focus.Page); page <= Math.Max(anchor.Page, focus.Page); page++)
        {
            if (GetLayout(page) is not { } layout) continue;
            var (start, end) = GetPart(page, layout);
            if (start == end) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(layout.GetText(start, end));
        }

        return text.ToString();
    }
}
