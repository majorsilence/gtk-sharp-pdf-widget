namespace Majorsilence.PdfWidget.AvaloniaPdf;

/// <summary>The library that reads and draws PDF files.</summary>
public enum PdfBackend
{
    /// <summary>Pdfium, a native library. This is the default.</summary>
    Pdfium,

    /// <summary>Majorsilence.PdfJs, a C# port of Mozilla's pdf.js that draws with SkiaSharp.</summary>
    PdfJs
}
