# Majorsilence.PdfWidget

PDF viewer widgets for .NET, for [Majorsilence.Forms](https://github.com/majorsilence/Majorsilence.Forms), GTK 3 and Avalonia.
Documents are read by a C# port of Mozilla's [pdf.js](https://github.com/mozilla/pdf.js) and drawn with SkiaSharp.

**One control, many platforms.** The Majorsilence.Forms widget works with any Majorsilence.Forms backend, so the same viewer can be
used with Avalonia, Uno, GTK 4, WPF, WinForms, WebAssembly and even a terminal. See [where it runs](#where-it-runs).

Version 2 used Pdfium. It is on the [2.x branch](https://github.com/majorsilence/Majorsilence.PdfWidget/tree/2.x).

![The Majorsilence.Forms PDF widget showing a sample document](https://raw.githubusercontent.com/majorsilence/Majorsilence.PdfWidget/main/docs/images/forms-pdfwidget.png)

| Project | What it is | NuGet package |
| --- | --- | --- |
| `Majorsilence.PdfWidget.GtkPdf` | GTK 3 widget | [Majorsilence.PdfWidget.GtkPdf](https://www.nuget.org/packages/Majorsilence.PdfWidget.GtkPdf) |
| `Majorsilence.PdfWidget.FormsPdf` | Majorsilence.Forms control, for [many platforms](#where-it-runs) | [Majorsilence.PdfWidget.FormsPdf](https://www.nuget.org/packages/Majorsilence.PdfWidget.FormsPdf) |
| `Majorsilence.PdfWidget.AvaloniaPdf` | Avalonia viewer application | None, run it from source |
| `Majorsilence.PdfJs` | PDF library without a user interface | Majorsilence.PdfJs, from version 27 |

## Features

- Open PDF files from disk, zoom and move between pages.
- Save, and print in the GTK and Majorsilence.Forms widgets.
- Load from a file path or web address in code, in the GTK and Majorsilence.Forms widgets.
- [Select and copy text and images](#selecting-text-and-images).
- [Find text, follow links, fill in forms and highlight](#finding-filling-in-and-highlighting).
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

The application also needs one of the Majorsilence.Forms backends [below](#where-it-runs), such as `Majorsilence.Forms.Avalonia`.

```cs
var pdfWidget = new Majorsilence.PdfWidget.FormsPdf.PdfWidget { Dock = DockStyle.Fill };
form.Controls.Add(pdfWidget);
await pdfWidget.LoadPdfAsync("https://www.gnu.org/licenses/quick-guide-gplv3.pdf");
```

The `PdfWidget.Forms` project is a working example:

```bash
dotnet run --project PdfWidget.Forms -f net10.0 -- path/or/url/to/file.pdf
```

#### Where it runs

The widget only uses Majorsilence.Forms, and the application chooses the backend that shows it:

| Backend package | Shows the widget with |
| --- | --- |
| `Majorsilence.Forms.Avalonia` | Avalonia, on Windows, macOS and Linux. Also WebAssembly, Android and iOS |
| `Majorsilence.Forms.Uno` | Uno Platform, on the desktop, WebAssembly, Android and iOS |
| `Majorsilence.Forms.Gtk4` | A GTK 4 window |
| `Majorsilence.Forms.Terminal` | A terminal, with Kitty graphics, Sixel or Unicode blocks (experimental) |
| `Majorsilence.Forms.Wpf` | WPF, on Windows |
| `Majorsilence.Forms.WinForms` | Windows Forms, on Windows |

The widget is mainly tested with the Avalonia backend on the desktop. Backends differ in how mature they are: see the
[Majorsilence.Forms backends](https://forms.majorsilence.com/backends/) for their status, and for any that are newer than this list.

### Avalonia

The Avalonia viewer is an application rather than a package. Documents are opened with its Open button.

```bash
dotnet run --project Majorsilence.PdfWidget.AvaloniaPdf -f net10.0
```

## Selecting text and images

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

## Finding, filling in and highlighting

| To | Do this |
| --- | --- |
| Find text | Ctrl+F, type it and press Enter. Shift+Enter goes back |
| Follow a link | Click it. Web and mail addresses open in the browser or mail program |
| Fill in a form | Click a field. Enter or a click elsewhere keeps the text, Esc drops it |
| Highlight | Select text and use the right-click menu |
| Remove a highlight or other annotation | The right-click menu |

Saving keeps all of these changes. In code, use `FindAsync()`, `HighlightSelection()` and the `LinkClicked` event. `Document` gives
the document that is shown, for [everything else](#majorsilencepdfjs), and changes made to it show at once.

## Upgrading from version 2

- Pdfium and the DtronixPdf dependency are gone. The methods for loading, saving and printing are the same.
- Dragging selects along the text instead of in a rectangle.
- Some documents can look different. See the limits [below](#majorsilencepdfjs).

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

It also finds text, fills in forms, adds annotations and saves the result:

```cs
foreach (var (start, end) in layout.Find("invoice", PdfFindOptions.WholeWords))
{
    page.AddHighlight(layout.GetRectangles(start, end), new PdfColor(255, 235, 60));
}

document.FindFormField("name")!.Value = "Ada";
page.AddText(new PdfRectangle(50, 50, 200, 30), "Approved", new PdfColor(200, 0, 0));
document.Save("filled.pdf");
```

| Member | Gives |
| --- | --- |
| `PdfDocument.FormFields` | The fields of a form, to read, fill in or reset |
| `PdfPage.AddHighlight`, `AddInk`, `AddText`, `AddImage` | New annotations |
| `PdfPage.GetAnnotations` | The annotations of a page, to read or remove |
| `PdfDocument.Info`, `Outline`, `Attachments`, `GetPageLabel` | What the document says about itself |
| `PdfPage.GetLinks` | Links, and where they lead |
| `PdfPage.GetStructure` | Headings, tables and alternative text, for accessibility |

Changes are added to the end of the file and the original contents stay in it, so what was replaced can still be recovered.
Encrypted files stay encrypted with the same password.

Limits:

- Scripts in documents are not run, so fields that are computed from others do not change with them.
- XFA forms are not supported. Most of them also contain an ordinary form, which is used instead.
- Signatures are shown but not checked, and documents cannot be signed.
- Text in letters that the form's own font and Helvetica lack is saved without an appearance, and each viewer draws it with a font of its own.
- Small differences in color from other viewers are possible, as DeviceCMYK is converted with a color profile like in pdf.js.

## Development

Building needs the .NET 11 SDK, which builds the net8.0, net10.0 and net11.0 targets. The GTK widget also needs GTK 3.

```bash
git clone https://github.com/majorsilence/Majorsilence.PdfWidget.git
cd Majorsilence.PdfWidget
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
| The widgets, samples and everything else not listed below | Any license you want, or the MIT License. See [License](https://github.com/majorsilence/Majorsilence.PdfWidget/blob/main/License) |
| `Majorsilence.PdfJs` | [Apache License 2.0](https://github.com/majorsilence/Majorsilence.PdfWidget/blob/main/Majorsilence.PdfJs/LICENSE-pdfjs.txt), because it is derived from pdf.js |
| Fonts, character maps, Unicode tables and the color profile in `Majorsilence.PdfJs` | BSD 3-Clause, SIL Open Font License 1.1, Unicode License v3 and CC0 1.0. See [NOTICE](https://github.com/majorsilence/Majorsilence.PdfWidget/blob/main/Majorsilence.PdfJs/NOTICE.md) |

The widget packages depend on `Majorsilence.PdfJs`. An application that is distributed with it has to include
its licenses and notice, which are in the `Majorsilence.PdfJs` package.

## Acknowledgements

- [pdf.js](https://github.com/mozilla/pdf.js)
- [SkiaSharp](https://www.nuget.org/packages/SkiaSharp)
- [GtkSharp](https://www.nuget.org/packages/GtkSharp)
- [Avalonia](https://www.nuget.org/packages/Avalonia)
