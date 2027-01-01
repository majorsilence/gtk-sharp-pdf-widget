# GTK Sharp PDF Widget

PDF viewer widgets for .NET, for GTK 3, [Majorsilence.Forms](https://github.com/majorsilence/Majorsilence.Forms) and Avalonia.
Pages are drawn by Pdfium, or by a C# port of Mozilla's pdf.js.

![The Majorsilence.Forms PDF widget showing a sample document](https://raw.githubusercontent.com/majorsilence/gtk-sharp-pdf-widget/main/docs/images/forms-pdfwidget.png)

| Project | What it is | NuGet package |
| --- | --- | --- |
| `Majorsilence.PdfWidget.GtkPdf` | GTK 3 widget | [Majorsilence.PdfWidget.GtkPdf](https://www.nuget.org/packages/Majorsilence.PdfWidget.GtkPdf) |
| `Majorsilence.PdfWidget.FormsPdf` | Majorsilence.Forms control | [Majorsilence.PdfWidget.FormsPdf](https://www.nuget.org/packages/Majorsilence.PdfWidget.FormsPdf) |
| `Majorsilence.PdfWidget.AvaloniaPdf` | Avalonia viewer application | None, run it from source |
| `Majorsilence.PdfJs` | PDF library without a user interface | From the first release after 2.1.1 |

## Features

- Open PDF files from disk, zoom and move between pages.
- Save and print, in the GTK and Majorsilence.Forms widgets.
- Load from a file path or web address in code, in the GTK and Majorsilence.Forms widgets.
- Copy text, and [select text and images](#selecting-text-and-images) with the pdf.js backend.
- Targets .NET 8, .NET 10 and .NET 11.
- The Majorsilence.Forms widget and Majorsilence.PdfJs are compatible with native AOT.

## Usage

### GTK

```bash
dotnet add package Majorsilence.PdfWidget.GtkPdf
```

Add the widget to a window or container. It starts empty, and the user can choose a file with the Open button.

```cs
var window = new Gtk.Window("PDF viewer");
var pdfWidget = new Majorsilence.PdfWidget.GtkPdf.PdfWidget();
window.Add(pdfWidget);
window.ShowAll();

// Optional: show a document right away, from a path or a web address.
await pdfWidget.LoadPdfAsync("https://www.gnu.org/licenses/quick-guide-gplv3.pdf");
```

The `PdfWidget` project is a working example:

```bash
dotnet run --project PdfWidget -f net10.0
```

### Majorsilence.Forms

```bash
dotnet add package Majorsilence.PdfWidget.FormsPdf
```

The application also needs a Majorsilence.Forms backend, such as `Majorsilence.Forms.Avalonia`.

```cs
var pdfWidget = new Majorsilence.PdfWidget.FormsPdf.PdfWidget { Dock = DockStyle.Fill };
form.Controls.Add(pdfWidget);
await pdfWidget.LoadPdfAsync("https://www.gnu.org/licenses/quick-guide-gplv3.pdf");
```

The `PdfWidget.Forms` project is a working example. Add `--pdfjs` to use the pdf.js backend:

```bash
dotnet run --project PdfWidget.Forms -f net10.0 -- path/or/url/to/file.pdf --pdfjs
```

### Avalonia

The Avalonia viewer is an application rather than a package. Documents are opened with its Open button.

```bash
dotnet run --project Majorsilence.PdfWidget.AvaloniaPdf -f net10.0
```

## Backends

Every widget has a `Backend` property that chooses the library for the next document it loads.
This needs a version after 2.1.1.

```cs
using Majorsilence.PdfWidget.GtkPdf;

var pdfWidget = new PdfWidget { Backend = PdfBackend.PdfJs };
```

| | `PdfBackend.Pdfium` (default) | `PdfBackend.PdfJs` |
| --- | --- | --- |
| Library | Pdfium, a native library | `Majorsilence.PdfJs`, a C# port of [pdf.js](https://github.com/mozilla/pdf.js) |
| Drawing | Pdfium | SkiaSharp |
| Selecting text | A rectangle, in the GTK and Majorsilence.Forms widgets | Along the text and across pages |
| Selecting images | No | Yes |

### Selecting text and images

With `PdfBackend.PdfJs`, every widget can select text and images:

| To | Do this |
| --- | --- |
| Select text | Drag along it. It is copied when the button is released |
| Select a word or a line | Double-click or triple-click |
| Extend the selection | Shift and click |
| Select an image | Click it |
| Copy | Ctrl+C, or the right-click menu |
| Save an image | The right-click menu |
| Select the text of every page | Ctrl+A |

In code, use `SelectedText`, `GetSelectedImage()`, `SelectAll()` and `CopySelection()`, which is `CopySelectionAsync()` in Avalonia.

## Majorsilence.PdfJs

The pdf.js port can also be used without a widget:

```cs
using Majorsilence.PdfJs;

using var document = PdfDocument.Load("file.pdf", password: null);
var page = document.GetPage(0);

PdfBitmap bitmap = page.Render(scale: 2); // BGRA pixels
string text = page.GetText();

// Where the text and images are, in points from the top left of the page.
PdfPageLayout layout = page.GetLayout();
foreach (PdfImage image in layout.Images)
{
    PdfBitmap pixels = image.GetBitmap();
}
```

It reads and draws documents. The interactive parts of pdf.js, such as form filling, scripting and annotation editing, are not included.
Other limits:

- Form fields and links without an appearance of their own are not drawn.
- ICC profiles are not applied. The color space that the file gives as an alternative is used instead.
- Knockout groups are drawn as ordinary ones, and UserUnit is ignored.
- Some rarely used JPEG 2000 coding options are not supported.

## Development

Building needs the .NET 11 SDK, which builds the net8.0, net10.0 and net11.0 targets. The GTK widget also needs GTK 3.

```bash
git clone https://github.com/majorsilence/gtk-sharp-pdf-widget.git
cd gtk-sharp-pdf-widget
dotnet build PdfWidget.sln
dotnet test Majorsilence.PdfJs.Tests -f net11.0
```

### Releasing

1. Set `<Version>` in `Directory.Build.props` and merge to main.
2. Tag that commit with the same version and push the tag: `git tag vX.Y.Z && git push origin vX.Y.Z`.
3. The release workflow builds, packs and creates a draft GitHub release.
4. Publish the draft. That pushes the packages to nuget.org with trusted publishing.

## Contributing

Contributions are welcome! Please open an issue or submit a pull request.

## License

| Part | License |
| --- | --- |
| The widgets, samples and everything else not listed below | Any license you want, or the MIT License. See [License](https://github.com/majorsilence/gtk-sharp-pdf-widget/blob/main/License) |
| `Majorsilence.PdfJs` | [Apache License 2.0](https://github.com/majorsilence/gtk-sharp-pdf-widget/blob/main/Majorsilence.PdfJs/LICENSE-pdfjs.txt), because it is derived from pdf.js |
| Fonts and character maps in `Majorsilence.PdfJs` | BSD 3-Clause and SIL Open Font License 1.1. See [NOTICE](https://github.com/majorsilence/gtk-sharp-pdf-widget/blob/main/Majorsilence.PdfJs/NOTICE.md) |

The widget packages depend on `Majorsilence.PdfJs`, also when they use Pdfium. An application that is distributed with it has to include
its licenses and notice, which are in the `Majorsilence.PdfJs` package.

## Acknowledgements

- [pdf.js](https://github.com/mozilla/pdf.js)
- [DtronixPdf](https://www.nuget.org/packages/DtronixPdf/), for Pdfium
- [SkiaSharp](https://www.nuget.org/packages/SkiaSharp)
- [GtkSharp](https://www.nuget.org/packages/GtkSharp)
- [Avalonia](https://www.nuget.org/packages/Avalonia)
