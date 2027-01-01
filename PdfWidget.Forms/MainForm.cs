using System.Drawing;
using Majorsilence.Forms;

namespace PdfWidget.Forms;

public class MainForm : Form
{
    public MainForm(string? pdfFileName = null)
    {
        Text = "PDF Widget";
        Size = new Size(1000, 800);

        var pdfWidget = new Majorsilence.PdfWidget.FormsPdf.PdfWidget { Dock = DockStyle.Fill };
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
