# GTK Sharp PDF Widget

This is a Pdfium-based GTK PDF viewer. It demonstrates using C# with .NET to load a PDF into a GTK widget.

## Features

- Load and display PDF files in a GTK widget.
- Built with C# for .NET 8, .NET 10 and .NET 11.
- Utilizes Pdfium for PDF rendering.

## Usuage

```bash
dotnet add package Majorsilence.PdfWidget.GtkPdf --version 2.1.0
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
2. Tag that commit and push the tag: `git tag v2.1.0 && git push origin v2.1.0`.
3. The Release workflow builds, packs and creates a draft GitHub release.
4. Publish the draft. That pushes the packages to nuget.org with trusted publishing.

## License

Dual license.

This project has no defined license other than:  You can use this in any software with any license you want. See the [LICENSE](LICENSE) file for details.

If you require a license; MIT License.

## Contributing

Contributions are welcome! Please open an issue or submit a pull request.

## Acknowledgements

- [GtkSharp](https://www.nuget.org/packages/GtkSharp)
- [DtronixPdf](https://www.nuget.org/packages/DtronixPdf/)