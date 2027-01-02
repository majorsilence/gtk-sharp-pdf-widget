/* This file is part of Majorsilence.PdfJs, which is licensed under the Apache License, Version 2.0. */
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs;

/// <summary>What the author of a protected document lets others do with it. This is for programs to respect, and is not enforced here.</summary>
[Flags]
public enum PdfPermissions
{
    /// <summary>Nothing but reading.</summary>
    None = 0,
    /// <summary>Printing, though perhaps not in the best quality.</summary>
    Print = 1 << 2,
    /// <summary>Changing the contents.</summary>
    Modify = 1 << 3,
    /// <summary>Copying text and images.</summary>
    Copy = 1 << 4,
    /// <summary>Adding annotations and filling in forms.</summary>
    Annotate = 1 << 5,
    /// <summary>Filling in forms.</summary>
    FillForms = 1 << 8,
    /// <summary>Copying text so that it can be read aloud.</summary>
    CopyForAccessibility = 1 << 9,
    /// <summary>Adding, removing and turning pages.</summary>
    Assemble = 1 << 10,
    /// <summary>Printing in the best quality.</summary>
    PrintHighQuality = 1 << 11,
    /// <summary>Everything, as in documents that are not protected.</summary>
    All = Print | Modify | Copy | Annotate | FillForms | CopyForAccessibility | Assemble | PrintHighQuality
}

/// <summary>What a document says about itself. Anything that it does not say is null.</summary>
public sealed class PdfDocumentInfo
{
    internal PdfDocumentInfo()
    {
    }

    /// <summary>The title.</summary>
    public string? Title { get; internal init; }
    /// <summary>Who wrote it.</summary>
    public string? Author { get; internal init; }
    /// <summary>What it is about.</summary>
    public string? Subject { get; internal init; }
    /// <summary>Words to find it by.</summary>
    public string? Keywords { get; internal init; }
    /// <summary>The program that it was written in.</summary>
    public string? Creator { get; internal init; }
    /// <summary>The program that made a PDF of it.</summary>
    public string? Producer { get; internal init; }
    /// <summary>When it was made. Without a time zone in the file, this is taken to be UTC.</summary>
    public DateTimeOffset? CreationDate { get; internal init; }
    /// <summary>When it was last changed.</summary>
    public DateTimeOffset? ModificationDate { get; internal init; }
    /// <summary>The version of the PDF format, such as 1.7.</summary>
    public string? Version { get; internal init; }
    /// <summary>The language of the text, such as en-US.</summary>
    public string? Language { get; internal init; }
    /// <summary>Whether the file is encrypted.</summary>
    public bool IsEncrypted { get; internal init; }
    /// <summary>What the author permits.</summary>
    public PdfPermissions Permissions { get; internal init; } = PdfPermissions.All;
    /// <summary>The XMP metadata, which is XML.</summary>
    public string? Metadata { get; internal init; }
    /// <summary>Entries that are not among the usual ones.</summary>
    public IReadOnlyDictionary<string, string> Custom { get; internal init; } = new Dictionary<string, string>();
}

/// <summary>An entry of a document's outline, also known as its bookmarks.</summary>
public sealed class PdfOutlineItem
{
    internal PdfOutlineItem()
    {
    }

    /// <summary>The text to show.</summary>
    public string Title { get; internal init; } = "";
    /// <summary>Where it leads, or null if that is nowhere.</summary>
    public PdfLinkTarget? Target { get; internal init; }
    /// <summary>The entries below this one.</summary>
    public IReadOnlyList<PdfOutlineItem> Children { get; internal init; } = [];
    /// <summary>Whether the text is bold.</summary>
    public bool IsBold { get; internal init; }
    /// <summary>Whether the text is italic.</summary>
    public bool IsItalic { get; internal init; }
    /// <summary>Whether the entries below are to be shown at first.</summary>
    public bool IsOpen { get; internal init; }
}

/// <summary>Where a link leads. One of the properties is set.</summary>
public sealed class PdfLinkTarget
{
    internal PdfLinkTarget()
    {
    }

    /// <summary>A place in the same document.</summary>
    public PdfDestination? Destination { get; internal init; }
    /// <summary>
    /// A web address. It comes from the document, so check that it is of a kind you want before opening it.
    /// </summary>
    public string? Uri { get; internal init; }
    /// <summary>The path of another file. It comes from the document, and could be a program.</summary>
    public string? File { get; internal init; }
    /// <summary>The <see cref="PdfAttachment.Key"/> of a file inside the document.</summary>
    public string? Attachment { get; internal init; }
    /// <summary>A command, such as NextPage, PrevPage, FirstPage, LastPage or Print.</summary>
    public string? NamedAction { get; internal init; }
}

/// <summary>What a destination wants to have fill the window.</summary>
public enum PdfDestinationFit
{
    /// <summary>Nothing in particular: <see cref="PdfDestination.Zoom"/> says how large to show the page.</summary>
    None,
    /// <summary>The whole page.</summary>
    Page,
    /// <summary>The width of the page.</summary>
    Width,
    /// <summary>The height of the page.</summary>
    Height,
    /// <summary>The area from X and Y that has the size of Width and Height.</summary>
    Rectangle
}

/// <summary>A place in a document. Coordinates are points from the top left of the page as it is displayed.</summary>
/// <param name="PageIndex">The number of the page, starting from zero.</param>
/// <param name="Fit">What to have fill the window.</param>
/// <param name="X">How far from the left, or null to leave that as it is.</param>
/// <param name="Y">How far from the top, or null to leave that as it is.</param>
/// <param name="Width">The width of the area, if it is to fill the window.</param>
/// <param name="Height">The height of the area, if it is to fill the window.</param>
/// <param name="Zoom">How large to show the page, where 1 is its real size, or null to leave that as it is.</param>
public sealed record PdfDestination(int PageIndex, PdfDestinationFit Fit, double? X, double? Y, double? Width, double? Height, double? Zoom);

/// <summary>A link on a page.</summary>
/// <param name="Bounds">The area, in points from the top left of the page as it is displayed.</param>
/// <param name="Areas">The parts of the area that can be clicked, such as one for each line of text.</param>
/// <param name="Target">Where it leads.</param>
public sealed record PdfLink(PdfRectangle Bounds, IReadOnlyList<PdfRectangle> Areas, PdfLinkTarget Target);

/// <summary>A file inside a document.</summary>
public sealed class PdfAttachment
{
    private readonly PdfDocument document;
    private readonly Func<byte[]> read;

    internal PdfAttachment(PdfDocument document, Func<byte[]> read) => (this.document, this.read) = (document, read);

    /// <summary>The name of the file, without a folder. It comes from the document, so do not rely on it being valid or safe.</summary>
    public string Name { get; internal init; } = "";
    /// <summary>What the document calls it. This is empty for files that are attached to a place on a page.</summary>
    public string Key { get; internal init; } = "";
    /// <summary>What it is. Empty if the document does not say.</summary>
    public string Description { get; internal init; } = "";

    /// <summary>Reads the file.</summary>
    /// <exception cref="PdfFormatException">The file is damaged.</exception>
    /// <exception cref="PdfPasswordException">The file needs a password.</exception>
    public byte[] GetContent()
    {
        lock (document.Lock) return read();
    }
}

/// <summary>Tells which pages look different after a change.</summary>
public sealed class PdfChangedEventArgs(IReadOnlyList<int> pages) : EventArgs
{
    /// <summary>The numbers of the pages, starting from zero.</summary>
    public IReadOnlyList<int> Pages { get; } = pages;
}

/// <summary>Tells that somebody clicked a link that leads out of the document.</summary>
public sealed class PdfLinkEventArgs(PdfLinkTarget target) : EventArgs
{
    /// <summary>Where the link leads.</summary>
    public PdfLinkTarget Target { get; } = target;
    /// <summary>Set this to keep the viewer from opening the link itself.</summary>
    public bool Handled { get; set; }
}
