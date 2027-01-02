using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Majorsilence.PdfJs;

namespace Majorsilence.PdfWidget;

/// <summary>
/// What can be done with a document besides selecting: following links, finding text, filling in forms and highlighting.
/// Each widget compiles its own copy of this file. Points are in points from the top left of a page.
/// </summary>
internal sealed class PdfActions(PdfDocument document, PdfSelection selection)
{
    private sealed record Places(IReadOnlyList<PdfLink> Links, List<PdfFormWidget> Fields);

    private readonly ConcurrentDictionary<int, Task<Places>> places = new();

    private Places Read(int page)
    {
        var fields = document.FormFields.Where(f => !f.IsReadOnly && f.Type is PdfFormFieldType.Text or PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton
            or PdfFormFieldType.ComboBox or PdfFormFieldType.ListBox).SelectMany(f => f.Widgets).Where(w => w.PageIndex == page && !w.Field.IsReadOnly).ToList();
        return new Places(document.GetPage(page).GetLinks(), fields);
    }

    // There is only one thread in a browser, which cannot wait for another.
    private Task<Places> Load(int page) =>
        places.GetOrAdd(page, p => OperatingSystem.IsBrowser() ? Task.FromResult(Read(p)) : Task.Run(() => Read(p)));

    private Places? Get(int page)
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

    private static PdfFormWidget? FindField(Places? found, double x, double y) => found?.Fields.FindLast(w => w.Bounds.Contains(x, y));
    private static PdfLink? FindLink(Places? found, double x, double y) => found?.Links.LastOrDefault(l => l.Areas.Any(a => a.Contains(x, y)));

    /// <summary>Gets the form field to fill in at a point.</summary>
    public PdfFormWidget? GetField(int page, double x, double y) => FindField(Get(page), x, y);

    /// <summary>Gets the link at a point.</summary>
    public PdfLink? GetLink(int page, double x, double y) => FindLink(Get(page), x, y);

    /// <summary>Whether a click at a point does something. Says no while the page is still being read, rather than wait for it.</summary>
    public bool IsClickable(int page, double x, double y) =>
        Load(page) is { IsCompletedSuccessfully: true, Result: var found } && (FindField(found, x, y) is not null || FindLink(found, x, y) is not null);

    /// <summary>Finds the page that a link leads to, and the distance from its top, or returns null if it leads elsewhere.</summary>
    public (int Page, double Y)? GetTarget(PdfLinkTarget target, int currentPage)
    {
        int last = document.PageCount - 1;
        if (target.Destination is { } place) return (Math.Clamp(place.PageIndex, 0, last), Math.Max(0, place.Y ?? 0));
        return target.NamedAction switch
        {
            "NextPage" => (Math.Min(currentPage + 1, last), 0),
            "PrevPage" => (Math.Max(currentPage - 1, 0), 0),
            "FirstPage" => (0, 0),
            "LastPage" => (last, 0),
            _ => null
        };
    }

    /// <summary>Gets the address that a link leads to, if it is of a kind that is safe to open.</summary>
    public static Uri? GetWebAddress(PdfLinkTarget target) =>
        Uri.TryCreate(target.Uri, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" ? uri : null;

    private PdfLink? pressedLink;

    /// <summary>Remembers the link that the mouse button went down on.</summary>
    public void PressLink(int page, double x, double y) => pressedLink = GetLink(page, x, y);

    /// <summary>Gets the link that was clicked, when the button goes up. Dragging from a link selects text instead.</summary>
    public PdfLink? ReleaseLink(int page, double x, double y)
    {
        var pressed = pressedLink;
        pressedLink = null;
        if (pressed is null || selection.HasText || !ReferenceEquals(GetLink(page, x, y), pressed)) return null;
        // An image below the link is not what was meant.
        selection.Clear();
        return pressed;
    }

    private int lastSearch;

    /// <summary>Selects the next place with some text, going on from the other end of the document after the last one.</summary>
    /// <returns>The place, or null if there is none or another search was started before this one ended.</returns>
    public async Task<(int Page, PdfRectangle Area)?> FindAsync(string text, PdfFindOptions options, bool backwards, int currentPage)
    {
        int search = ++lastSearch, count = document.PageCount;
        if (count == 0 || string.IsNullOrWhiteSpace(text)) return null;
        var range = selection.Range;
        int from = range is { } known ? backwards ? known.Start.Page : known.End.Page : currentPage;
        // The first page comes again at the end, for the part that was left out.
        for (int i = 0; i <= count; i++)
        {
            int page = ((from + (backwards ? -i : i)) % count + count) % count;
            if (await selection.GetLayoutAsync(page) is not { } layout) continue;
            if (search != lastSearch) return null;
            var found = layout.Find(text, options).AsEnumerable();
            if (i == 0 && range is { } own)
                found = backwards ? found.Where(f => f.End <= own.Start.Position) : found.Where(f => f.Start >= own.End.Position);
            var all = found.ToList();
            if (all.Count == 0) continue;
            var (start, end) = backwards ? all[^1] : all[0];
            selection.Select(page, start, end);
            return (page, layout.GetRectangles(start, end).FirstOrDefault());
        }

        return null;
    }

    /// <summary>Whether the document allows what is said to be changed.</summary>
    public bool CanAnnotate => (document.Info.Permissions & (PdfPermissions.Annotate | PdfPermissions.Modify)) != 0;

    /// <summary>Highlights the selected text, and then selects nothing.</summary>
    public void HighlightSelection()
    {
        if (selection.Range is not { } range) return;
        var areas = Enumerable.Range(range.Start.Page, range.End.Page - range.Start.Page + 1).Select(p => (Page: p, Areas: selection.GetHighlights(p))).ToList();
        selection.Clear();
        foreach (var (page, rectangles) in areas)
            if (rectangles.Count > 0) document.GetPage(page).AddHighlight(rectangles, new PdfColor(255, 235, 60));
    }

    /// <summary>Gets the highlight or other annotation at a point.</summary>
    public PdfAnnotation? GetAnnotation(int page, double x, double y) => document.GetPage(page).GetAnnotations().LastOrDefault(a => a.Bounds.Contains(x, y));

    /// <summary>Gets the choices for a list, and whether each is chosen.</summary>
    public static IEnumerable<(PdfFormOption Option, bool IsChosen)> GetChoices(PdfFormField field)
    {
        var values = field.Values;
        return field.Options.Select(o => (o, values.Contains(o.Value)));
    }

    /// <summary>Chooses from a list, or takes the choice back if several can be chosen.</summary>
    public static void Choose(PdfFormField field, PdfFormOption option)
    {
        if (!field.AllowsMultiple) field.Value = option.Value;
        else if (field.Values.Contains(option.Value)) field.SetValues(field.Values.Where(v => v != option.Value).ToList());
        else field.SetValues([.. field.Values, option.Value]);
    }
}
