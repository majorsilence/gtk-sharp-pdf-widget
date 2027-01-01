using Majorsilence.PdfJs.Core;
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
            return pages[index] ??= new PdfPage(this, reader.Pages[index]);
        }
    }

    /// <summary>Writes an unchanged copy of the file.</summary>
    /// <param name="path">Where to write it. An existing file is replaced.</param>
    public void Save(string path) => File.WriteAllBytes(path, data);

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
