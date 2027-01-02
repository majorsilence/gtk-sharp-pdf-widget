using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Forms;
using Majorsilence.PdfJs.Rendering;

namespace Majorsilence.PdfJs;

/// <summary>An open PDF file. Documents can be used from several threads, which take turns.</summary>
public sealed class PdfDocument : IDisposable
{
    private readonly byte[] data;
    private readonly DocumentReader reader;
    private readonly PdfPage?[] pages;

    private PdfDocument(byte[] data, string? password)
    {
        this.data = data;
        reader = new DocumentReader(data, password);
        Context = new RenderContext(reader.XRef);
        pages = new PdfPage?[reader.Pages.Count];
    }

    internal RenderContext Context { get; }
    internal object Lock { get; } = new();
    internal bool IsDisposed { get; private set; }

    private Catalog? catalog;
    private PdfDocumentInfo? info;
    private IReadOnlyList<PdfOutlineItem>? outline;
    private IReadOnlyList<PdfAttachment>? attachments;
    private string[]? labels;
    private bool hasLabels;

    internal Catalog Catalog => catalog ??= new Catalog(this, reader.XRef, reader.Pages);

    internal T Read<T>(Func<T> read)
    {
        lock (Lock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return read();
        }
    }

    /// <summary>What the document says about itself, such as its title.</summary>
    public PdfDocumentInfo Info => Read(() => info ??= Catalog.ReadInfo());

    /// <summary>The outline, also known as bookmarks. Empty if there is none.</summary>
    public IReadOnlyList<PdfOutlineItem> Outline => Read(() => outline ??= Catalog.ReadOutline());

    /// <summary>The files inside the document, apart from those that are attached to a place on a page.</summary>
    public IReadOnlyList<PdfAttachment> Attachments => Read(() => attachments ??= Catalog.ReadAttachments());

    /// <summary>Finds a place by the name that the document gives it, or returns null.</summary>
    /// <param name="name">The name.</param>
    public PdfDestination? FindDestination(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Read(() => Catalog.ReadDestination(PdfText.Encode(name)));
    }

    /// <summary>Gets what a page is called, such as iv, which is its number unless the document says otherwise.</summary>
    /// <param name="index">The number of the page, starting from zero.</param>
    public string GetPageLabel(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, PageCount);
        return Read(() =>
        {
            if (!hasLabels) (labels, hasLabels) = (Catalog.ReadPageLabels(), true);
            return labels?[index] is { Length: > 0 } label ? label : (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        });
    }

    /// <summary>The number of pages.</summary>
    public int PageCount => pages.Length;

    /// <summary>Opens a file.</summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="password">The user or owner password, if the file needs one.</param>
    /// <exception cref="PdfFormatException">The file is not a PDF, or is too damaged to open.</exception>
    /// <exception cref="PdfPasswordException">The file needs a password, or a different one.</exception>
    public static PdfDocument Load(string path, string? password = null) => new(File.ReadAllBytes(path), password);

    /// <summary>Opens a PDF that is in memory. The array must not be changed afterwards.</summary>
    /// <param name="data">The contents of the file.</param>
    /// <param name="password">The user or owner password, if the file needs one.</param>
    /// <exception cref="PdfFormatException">The data is not a PDF, or is too damaged to open.</exception>
    /// <exception cref="PdfPasswordException">The file needs a password, or a different one.</exception>
    public static PdfDocument Load(byte[] data, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new PdfDocument(data, password);
    }

    /// <summary>Gets a page.</summary>
    /// <param name="index">The number of the page, starting from zero.</param>
    public PdfPage GetPage(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, PageCount);
        lock (Lock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return pages[index] ??= new PdfPage(this, reader.Pages[index], index);
        }
    }

    /// <summary>The appearances that were made here, and so can be replaced.</summary>
    internal HashSet<Ref> OwnObjects { get; } = [];

    /// <summary>Raised after a form field or an annotation was changed, so that pages can be drawn again.</summary>
    public event EventHandler<PdfChangedEventArgs>? Changed;

    /// <summary>Whether something was changed since the file was opened. <see cref="Save"/> does not reset this.</summary>
    public bool HasChanges => Read(() => reader.XRef.Changes.Count > 0);

    internal void Change(IReadOnlyList<int> changed, Action change)
    {
        lock (Lock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            change();
            Context.ClearFieldAppearances();
            foreach (var page in pages) page?.ForgetText();
        }

        Changed?.Invoke(this, new PdfChangedEventArgs(changed));
    }

    /// <summary>Notes that something on a page is to be saved.</summary>
    internal void MarkChanged(Dict dict, int pageIndex)
    {
        var xref = reader.XRef;
        if (xref.MarkChanged(dict)) return;
        // It is part of the page, or of the page's list of annotations.
        var page = reader.Pages[pageIndex];
        if (page.GetRaw("Annots") is Ref list) xref.SetObject(list, xref.Fetch(list));
        else xref.MarkChanged(page);
    }

    private void ChangeForm(Action<Dict> change)
    {
        var xref = reader.XRef;
        if (xref.Root.GetDict("AcroForm") is not { } form) return;
        change(form);
        if (!xref.MarkChanged(form)) xref.MarkChanged(xref.Root);
    }

    internal void RequireAppearances() => ChangeForm(form => form.Set("NeedAppearances", true));

    private IReadOnlyList<PdfFormField>? fields;

    /// <summary>The fields of the document's form, in the order of the pages. Empty if there are none.</summary>
    /// <remarks>Scripts are not run, so fields that are computed from others do not change with them.</remarks>
    public IReadOnlyList<PdfFormField> FormFields => Read(() => fields ??= ReadFields());

    private List<PdfFormField> ReadFields()
    {
        var found = new List<PdfFormField>();
        var byName = new Dictionary<string, PdfFormField>();
        var form = reader.XRef.Root.GetDict("AcroForm");
        for (int i = 0; i < PageCount; i++)
        {
            var page = pages[i] ??= new PdfPage(this, reader.Pages[i], i);
            foreach (var annotation in page.ReadAnnotations())
            {
                try
                {
                    if (annotation.GetName("Subtype") != "Widget" || page.GetBounds(annotation) is not { } bounds) continue;
                    var source = new FormField(reader.XRef, annotation, form);
                    string name = source.FullName;
                    // Fields of the same name are one, unless they are of different kinds.
                    string key = $"{source.Kind} {name}";
                    if (name.Length == 0 || !byName.TryGetValue(key, out var field))
                    {
                        field = new PdfFormField(this, name);
                        found.Add(field);
                        if (name.Length > 0) byName[key] = field;
                    }

                    field.Add(new PdfFormWidget(field, source, i, new PdfRectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height)));
                }
                catch (Exception ex) when (Renderer.IsContentError(ex))
                {
                    // Leave it out.
                }
            }
        }

        return found;
    }

    /// <summary>Finds a form field by its name, or returns null.</summary>
    /// <param name="name">The name, with the names of the fields it is part of before it and dots between.</param>
    public PdfFormField? FindFormField(string name) => FormFields.FirstOrDefault(f => f.Name == name);

    /// <summary>Writes the file with the changes that were made to it.</summary>
    /// <remarks>
    /// The original contents stay in the file, with the changes after them. That also means that what was replaced can still be found in it.
    /// Signatures stay valid for the part that they cover. Encrypted files stay encrypted, with the same password.
    /// </remarks>
    /// <param name="path">Where to write it. An existing file is replaced, and can be the one that was opened.</param>
    public void Save(string path) => File.WriteAllBytes(path, ToArray());

    /// <summary>Gets the contents that <see cref="Save"/> would write.</summary>
    public byte[] ToArray() => Read(() =>
    {
        if (reader.XRef.Changes.Count == 0) return (byte[])data.Clone();
        // Viewers that know XFA would show the old values from there.
        if (reader.XRef.Root.GetDict("AcroForm")?.Has("XFA") == true && fields is not null && OwnsFieldChanges) ChangeForm(form => form.Remove("XFA"));
        return FileWriter.Write(reader.XRef, data);
    });

    // Whether any field was changed, rather than only annotations.
    private bool OwnsFieldChanges => fields!.Any(f => f.Widgets.Any(w => Ref.Parse(w.Source.Widget.ObjId) is { } own && reader.XRef.Changes.Any(c => c.Ref == own)));

    /// <summary>Releases the fonts and images that were kept for drawing.</summary>
    public void Dispose()
    {
        lock (Lock)
        {
            if (IsDisposed) return;
            IsDisposed = true;
            Context.Dispose();
        }
    }
}
