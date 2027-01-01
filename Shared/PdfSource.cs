using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using DtronixPdf;

namespace Majorsilence.PdfWidget;

/// <summary>An open document, read by whichever library was chosen. Each widget compiles its own copy of this file.</summary>
internal abstract class PdfSource : IDisposable
{
    /// <param name="fileName">The path of the file.</param>
    /// <param name="usePdfJs">Whether to use the managed port of pdf.js rather than Pdfium.</param>
    public static PdfSource Load(string fileName, bool usePdfJs) =>
        usePdfJs ? new PdfJsSource(PdfJs.PdfDocument.Load(fileName)) : new PdfiumSource(PdfDocument.Load(fileName, null));

    /// <summary>The number of pages.</summary>
    public abstract int Pages { get; }

    /// <summary>Gets the size of a page in points.</summary>
    public abstract (float Width, float Height) GetPageSize(int index);

    /// <summary>Draws a page into rows of BGRA pixels with nothing between them.</summary>
    public abstract byte[] Render(int index, float scale, int width, int height);

    /// <summary>Gets the text in an area, in points from the bottom left of the page.</summary>
    public abstract string GetText(int index, float x, float y, float width, float height);

    /// <summary>Gets where the text and images are, or null if only <see cref="GetText"/> is supported.</summary>
    public virtual PdfJs.PdfPageLayout? GetLayout(int index) => null;

    /// <summary>Whether <see cref="GetLayout"/> is supported.</summary>
    public virtual bool HasLayout => false;

    /// <summary>Writes a copy of the document. Returns false if that fails.</summary>
    public abstract bool Save(string fileName);

    public abstract void Dispose();

    private sealed class PdfiumSource(PdfDocument document) : PdfSource
    {
        public override int Pages => document.Pages;

        public override (float Width, float Height) GetPageSize(int index)
        {
            using var page = document.GetPage(index);
            return (page.Width, page.Height);
        }

        public override unsafe byte[] Render(int index, float scale, int width, int height)
        {
            using var page = document.GetPage(index);
            using var rendered = page.Render(new PdfPageRenderConfig
            {
                Scale = scale,
                Viewport = Vector128.Create(0f, 0f, width, height)
            });
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                Marshal.Copy(new IntPtr((byte*)rendered.Pointer + (long)y * rendered.Stride), pixels, y * width * 4, width * 4);
            return pixels;
        }

        public override string GetText(int index, float x, float y, float width, float height)
        {
            using var page = document.GetPage(index);
            return page.GetText(x, y, width, height);
        }

        public override bool Save(string fileName) => document.Save(fileName);
        public override void Dispose() => document.Dispose();
    }

    private sealed class PdfJsSource(PdfJs.PdfDocument document) : PdfSource
    {
        public override int Pages => document.PageCount;

        public override (float Width, float Height) GetPageSize(int index)
        {
            var page = document.GetPage(index);
            return ((float)page.Width, (float)page.Height);
        }

        public override byte[] Render(int index, float scale, int width, int height)
        {
            var bitmap = document.GetPage(index).Render(scale);
            // The sizes can differ by a pixel, as not every caller rounds the same way.
            var pixels = new byte[width * height * 4];
            pixels.AsSpan().Fill(255);
            int rowBytes = Math.Min(width, bitmap.Width) * 4;
            for (int y = 0; y < Math.Min(height, bitmap.Height); y++)
                bitmap.Pixels.AsSpan(y * bitmap.Stride, rowBytes).CopyTo(pixels.AsSpan(y * width * 4));
            return pixels;
        }

        public override string GetText(int index, float x, float y, float width, float height) =>
            document.GetPage(index).GetText(x, y, width, height);

        public override bool HasLayout => true;
        public override PdfJs.PdfPageLayout GetLayout(int index) => document.GetPage(index).GetLayout();

        public override bool Save(string fileName)
        {
            document.Save(fileName);
            return true;
        }

        public override void Dispose() => document.Dispose();
    }
}
