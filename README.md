# GTK Sharp PDF Widget

This is a GTK PDF viewer. It demonstrates using C# with .NET to load a PDF into a GTK widget.
Pages are drawn by Pdfium, or optionally by a [C# port of pdf.js](#backends).

## Features

- Load and display PDF files in a GTK widget.
- Built with C# for .NET 8, .NET 10 and .NET 11.
- Utilizes Pdfium for PDF rendering, or the managed Majorsilence.PdfJs.

## Usuage

```bash
dotnet add package Majorsilence.PdfWidget.GtkPdf --version 2.1.1
```

See the PdfWidget.sln for a working example.

### Minimal example

Add the pdf widget to another.   It is empty, the user can use the open button to select a pdf.

```cs
var window = // ... GtkWindow, HBox, VBox, whatever gtk widet 

var pdfWidget = new Majorsilence.PdfWidget.GtkPdf.PdfWidget();
window.Add(pdfWidget);
window.ShowAll();
```


### larger example, preload pdf into widget without user interaction

Add the pdf widget to another.  Load a pdf without user interaction.  The other can load a different pdf with the open button.

```cs
var window = // ... GtkWindow, HBox, VBox, whatever gtk widet 

var pdfWidget = new Majorsilence.PdfWidget.GtkPdf.PdfWidget();
window.Add(pdfWidget);
window.ShowAll();
await pdfWidget.LoadPdfAsync("https://www.gnu.org/licenses/quick-guide-gplv3.pdf");
```


## Majorsilence.Forms

`Majorsilence.PdfWidget.FormsPdf` is the same viewer as a [Majorsilence.Forms](https://github.com/majorsilence/Majorsilence.Forms) control.
It offers open, save, print, zoom, page navigation and drag to copy text.

![The Majorsilence.Forms PDF widget showing a sample document](https://raw.githubusercontent.com/majorsilence/gtk-sharp-pdf-widget/master/docs/images/forms-pdfwidget.png)

```cs
var pdfWidget = new Majorsilence.PdfWidget.FormsPdf.PdfWidget { Dock = DockStyle.Fill };
form.Controls.Add(pdfWidget);
await pdfWidget.LoadPdfAsync("https://www.gnu.org/licenses/quick-guide-gplv3.pdf");
```

The application also needs a Majorsilence.Forms backend, such as `Majorsilence.Forms.Avalonia`.
See PdfWidget.Forms for a working example:

```bash
dotnet run --project PdfWidget.Forms -f net10.0 -- path/or/url/to/file.pdf
```

## Backends

Every widget has a `Backend` property that chooses the library for the next document it loads:

```cs
var pdfWidget = new Majorsilence.PdfWidget.GtkPdf.PdfWidget { Backend = PdfBackend.PdfJs };
```

- `PdfBackend.Pdfium` is the default, and uses the native Pdfium library.
- `PdfBackend.PdfJs` uses `Majorsilence.PdfJs`, a C# port of Mozilla's [pdf.js](https://github.com/mozilla/pdf.js).
  It reads the files itself and draws with SkiaSharp.

To try it, add `--pdfjs` when running the PdfWidget.Forms sample.

### Selecting text and images

With `PdfBackend.PdfJs`, every widget can select text and images:

- Drag to select along the text, also from one page to another. The text is copied when the button is released.
- Double-click for a word and triple-click for a line. Shift and click extends the selection.
- Click an image to select it. Copy it with Ctrl+C, or save it from the right-click menu.
- Ctrl+A selects the text of every page.

The widgets have `SelectedText`, `GetSelectedImage()`, `SelectAll()` and `CopySelection()` (`CopySelectionAsync()` in Avalonia) for doing this in code.
Pdfium copies the text in a rectangle, as before, in the GTK and Majorsilence.Forms widgets.

### Majorsilence.PdfJs

The library can also be used without a widget:

```cs
using var document = Majorsilence.PdfJs.PdfDocument.Load("file.pdf", password: null);
var page = document.GetPage(0);
var bitmap = page.Render(scale: 2); // BGRA pixels
string text = page.GetText();
var layout = page.GetLayout(); // where the text and images are
```

It does not include pdf.js's interactive parts, such as form filling, scripting and annotation editing. It also differs in these ways:

- Form fields and links without an appearance of their own are not drawn.
- ICC profiles are not applied. The color space that the file gives as an alternative is used instead.
- Knockout groups are drawn as ordinary ones, and UserUnit is ignored.
- Some rarely used JPEG 2000 coding options are not supported.

### Development

### Requirements

- .NET 11 SDK (builds the net8.0, net10.0 and net11.0 targets)
- GTK 3

### NuGet Packages

This project references the following NuGet packages:

- [GtkSharp](https://www.nuget.org/packages/GtkSharp)
    - GTK 3
- [DtronixPdf](https://www.nuget.org/packages/DtronixPdf/)
    - Pdfium support
- [SkiaSharp](https://www.nuget.org/packages/SkiaSharp)
    - Drawing in Majorsilence.PdfJs

### Getting Started

1. Clone the repository:
    ```sh
    git clone https://github.com/majorsilence/gtk-sharp-pdf-widget.git
    ```
2. Navigate to the project directory:
    ```sh
    cd gtk-sharp-pdf-widget
    ```
3. Restore the NuGet packages:
    ```sh
    dotnet restore
    ```
4. Build the project:
    ```sh
    dotnet build
    ```
5. Run the application:
    ```sh
    dotnet run --project PdfWidget -f net10.0
    ```

## Releasing

1. Set `<Version>` in `Directory.Build.props` and merge to master.
2. Tag that commit and push the tag: `git tag v2.1.1 && git push origin v2.1.1`.
3. The Release workflow builds, packs and creates a draft GitHub release.
4. Publish the draft. That pushes the packages to nuget.org with trusted publishing.

## License

Dual license.

This project has no defined license other than:  You can use this in any software with any license you want. See the [LICENSE](LICENSE) file for details.

If you require a license; MIT License.

Majorsilence.PdfJs is the exception. It is derived from pdf.js and keeps that project's Apache License 2.0.
See its [NOTICE](Majorsilence.PdfJs/NOTICE.md), which also lists the fonts and character maps it contains.

## Contributing

Contributions are welcome! Please open an issue or submit a pull request.

## Acknowledgements

- [pdf.js](https://github.com/mozilla/pdf.js)
- [GtkSharp](https://www.nuget.org/packages/GtkSharp)
- [DtronixPdf](https://www.nuget.org/packages/DtronixPdf/)