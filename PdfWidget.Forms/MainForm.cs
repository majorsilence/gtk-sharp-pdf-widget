using System.Drawing;
using Majorsilence.Forms;
using Majorsilence.PdfWidget.FormsPdf;

namespace PdfWidget.Forms;

public class MainForm : Form
{
    public MainForm(string? pdfFileName = null, bool usePdfJs = false)
    {
        Text = "PDF Widget";
        Size = new Size(1000, 800);

        var pdfWidget = new Majorsilence.PdfWidget.FormsPdf.PdfWidget
        {
            Dock = DockStyle.Fill,
            Backend = usePdfJs ? PdfBackend.PdfJs : PdfBackend.Pdfium
        };
        Controls.Add(pdfWidget);

        if (pdfFileName is not null)
        {
            Shown += async (_, _) =>
            {
                try
                {
                    await pdfWidget.LoadPdfAsync(pdfFileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Error opening PDF." + Environment.NewLine + ex.Message);
                }
            };
        }
    }
}
