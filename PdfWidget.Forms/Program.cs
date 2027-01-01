using Majorsilence.Forms;
using PdfWidget.Forms;

// Optional arguments: a PDF path or URL to open at startup, and --pdfjs to use the managed backend.
Application.Run(new MainForm(args.FirstOrDefault(a => a != "--pdfjs"), args.Contains("--pdfjs")));
