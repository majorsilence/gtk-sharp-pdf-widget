using System.Drawing;
using System.Runtime.InteropServices;
using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using Majorsilence.Forms.Drawing.Imaging;
using Majorsilence.Forms.Printing;

namespace Majorsilence.PdfWidget.FormsPdf;

/// <summary>
/// A PDF viewer control for Majorsilence.Forms: open, save, print, zoom, page navigation,
/// and copying text and images.
/// </summary>
public class PdfWidget : UserControl
{
    private const int PageSpacing = 16;
    private const int ToolbarHeight = 48;
    private const float MinZoom = 0.25f;
    private const float MaxZoom = 5f;
    private const float PrintDpi = 200f;

    private readonly Panel toolbar;
    private readonly Panel viewer;
    private readonly TextBox pageNumber;
    private readonly Label pageCountLabel;
    private readonly Label zoomLabel;
    private readonly ToolTip toolTip = new();
    private readonly List<ToolbarButton> documentButtons = new();
    private readonly List<PictureBox> pageBoxes = new();
    private readonly List<string> downloads = new();

    private PdfSource? pdf;
    private int currentPage;

    // Not every way of scrolling raises an event (the mouse wheel raises none), so the position is polled.
    private readonly Majorsilence.Forms.Timer scrollWatcher = new() { Interval = 100 };
    private int lastScroll;

    private readonly Control[] leftGroup;
    private readonly Control[] centerGroup;
    private readonly Control[] endButtons;
    private readonly Control[] rightGroup;

    // Selects along the text, and images. Pdfium only has the rectangle below.
    private PdfSelection? selection;
    private readonly ContextMenuStrip pageMenu = new();
    private readonly MenuItem copyItem, saveImageItem;
    private (PictureBox? Box, Point Location, DateTime Time, int Count) lastClick;

    private PictureBox? selectionBox;
    private Point selectionStart;
    private Point selectionEnd;
    private bool selecting;

    /// <summary>Creates an empty viewer. Use the Open button or <see cref="LoadPdf"/> to show a document.</summary>
    public PdfWidget()
    {
        viewer = new ViewerPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(0, 0, PageSpacing, PageSpacing) };
        viewer.BackColor = Palette.Canvas;
        viewer.Paint += OnViewerPaint;
        viewer.SizeChanged += (_, _) => ArrangePages();

        toolbar = new Panel { Dock = DockStyle.Top, Height = ToolbarHeight };
        toolbar.BackColor = Palette.Toolbar;
        toolbar.SizeChanged += (_, _) => ArrangeToolbar();
        toolbar.Paint += (_, e) =>
        {
            using var pen = new Pen(Palette.Border);
            e.Graphics.DrawLine(pen, 0, toolbar.Height - 1, toolbar.Width, toolbar.Height - 1);
        };

        var open = AddButton(ToolbarIcon.Open, "Open", async () => await OpenWithDialogAsync(), needsDocument: false);
        var save = AddButton(ToolbarIcon.Save, "Save", async () => await SaveWithDialogAsync());
        var print = AddButton(ToolbarIcon.Print, "Print", Print);
        var first = AddButton(ToolbarIcon.First, "First page", () => CurrentPage = 0);
        var previous = AddButton(ToolbarIcon.Previous, "Previous page", () => CurrentPage--);
        var next = AddButton(ToolbarIcon.Next, "Next page", () => CurrentPage++);
        var last = AddButton(ToolbarIcon.Last, "Last page", () => CurrentPage = PageCount - 1);
        var zoomOut = AddButton(ToolbarIcon.ZoomOut, "Zoom out", ZoomOut);
        var zoomIn = AddButton(ToolbarIcon.ZoomIn, "Zoom in", ZoomIn);

        pageNumber = new TextBox { Size = new Size(48, 28), TextAlign = HorizontalAlignment.Center, Enabled = false, AccessibleName = "Page number" };
        pageNumber.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            CommitPageNumber();
        };
        pageNumber.LostFocus += (_, _) => CommitPageNumber();

        pageCountLabel = CreateLabel(0, ContentAlignment.MiddleLeft);
        zoomLabel = CreateLabel(52, ContentAlignment.MiddleCenter);
        zoomLabel.Text = "100%";
        toolbar.Controls.Add(pageNumber);

        leftGroup = [open, save, print];
        centerGroup = [first, previous, pageNumber, pageCountLabel, next, last];
        endButtons = [first, last];
        rightGroup = [zoomOut, zoomLabel, zoomIn];

        copyItem = pageMenu.Items.Add("Copy", null, (_, _) => CopySelection());
        saveImageItem = pageMenu.Items.Add("Save image as...", null, async (_, _) => await SaveImageWithDialogAsync());
        pageMenu.Items.Add("Select all text", null, (_, _) => SelectAll());
        viewer.KeyDown += OnViewerKeyDown;

        scrollWatcher.Tick += (_, _) => OnScrolled();
        scrollWatcher.Start();

        // Docking is applied from the last control added to the first.
        Controls.Add(viewer);
        Controls.Add(toolbar);
        ArrangeToolbar();
    }

    /// <summary>The library to read PDF files with. A change applies to the next document that is loaded.</summary>
    public PdfBackend Backend { get; set; }

    /// <summary>The number of pages in the loaded document, or 0 when nothing is loaded.</summary>
    public int PageCount => pageBoxes.Count;

    /// <summary>The zero-based index of the current page. Values outside the document are clamped.</summary>
    public int CurrentPage
    {
        get => currentPage;
        set
        {
            if (PageCount == 0) return;
            SetCurrentPage(Math.Clamp(value, 0, PageCount - 1));
            ScrollToPage(currentPage);
        }
    }

    /// <summary>The zoom factor, where 1 is 100%.</summary>
    public float Zoom { get; private set; } = 1f;

    /// <summary>Loads a PDF from a file path or an http(s) URL, blocking until it is shown.</summary>
    public void LoadPdf(string pdfFileName)
    {
        if (IsUrl(pdfFileName))
        {
            // Download off the UI thread so that waiting here cannot deadlock.
            pdfFileName = Task.Run(() => DownloadPdfAsync(pdfFileName)).GetAwaiter().GetResult();
            downloads.Add(pdfFileName);
        }

        Show(OpenDocument(pdfFileName));
    }

    private PdfSource OpenDocument(string fileName) => PdfSource.Load(fileName, Backend == PdfBackend.PdfJs);

    /// <summary>Loads a PDF from a file path or an http(s) URL.</summary>
    public async Task LoadPdfAsync(string pdfFileName)
    {
        if (IsUrl(pdfFileName))
        {
            pdfFileName = await DownloadPdfAsync(pdfFileName);
            downloads.Add(pdfFileName);
        }

        Show(OpenDocument(pdfFileName));
    }

    /// <summary>Saves a copy of the loaded document.</summary>
    public void SavePdf(string fileName)
    {
        if (pdf is null) throw new InvalidOperationException("No PDF is loaded.");
        if (!pdf.Save(fileName)) throw new IOException($"Could not save the PDF to {fileName}.");
    }

    /// <summary>The selected text, or an empty string. Only <see cref="PdfBackend.PdfJs"/> keeps a selection.</summary>
    public string SelectedText => selection?.GetText() ?? string.Empty;

    /// <summary>Gets a copy of the selected image, or null. Only <see cref="PdfBackend.PdfJs"/> can select images.</summary>
    public Bitmap? GetSelectedImage()
    {
        if (selection?.Image?.GetBitmap() is not { } image) return null;
        return CreateBitmap(image.Pixels, image.Width, image.Height);
    }

    /// <summary>Selects the text of every page. This needs <see cref="PdfBackend.PdfJs"/>.</summary>
    public void SelectAll()
    {
        selection?.SelectAll();
        InvalidatePages();
    }

    /// <summary>Copies the selected text or image to the clipboard.</summary>
    public void CopySelection()
    {
        if (selection is null) return;
        try
        {
            if (GetSelectedImage() is { } image) Clipboard.SetImage(image);
            else if (SelectedText is { Length: > 0 } text) Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            ShowError("Error copying.", ex);
        }
    }

    /// <summary>Makes the pages larger.</summary>
    public void ZoomIn() => SetZoom(Zoom + 0.25f);

    /// <summary>Makes the pages smaller.</summary>
    public void ZoomOut() => SetZoom(Zoom - 0.25f);

    /// <summary>Shows the print dialog and prints the loaded document.</summary>
    public void Print()
    {
        if (pdf is null) return;

        try
        {
            using var document = CreatePrintDocument();
            using var dialog = new PrintDialog { Document = document };
            if (dialog.ShowDialog(FindForm()!) == DialogResult.OK) document.Print();
        }
        catch (Exception ex)
        {
            ShowError("Error printing PDF.", ex);
        }
    }

    /// <summary>Creates a print document that draws every page of the loaded PDF, one per sheet.</summary>
    public PrintDocument CreatePrintDocument()
    {
        var source = pdf ?? throw new InvalidOperationException("No PDF is loaded.");
        var document = new PrintDocument { DocumentName = "PDF document" };
        int index = 0, last = 0;

        document.BeginPrint += (_, _) =>
        {
            var settings = document.PrinterSettings;
            bool range = settings.PrintRange == PrintRange.SomePages;
            index = range ? Math.Clamp(settings.FromPage - 1, 0, source.Pages - 1) : 0;
            last = range ? Math.Clamp(settings.ToPage - 1, index, source.Pages - 1) : source.Pages - 1;
        };

        document.PrintPage += (_, e) =>
        {
            using var image = RenderPage(source, index, PrintDpi / 72f);
            var bounds = e.PageBounds;
            float fit = Math.Min((float)bounds.Width / image.Width, (float)bounds.Height / image.Height);
            e.Graphics!.DrawImage(image, new Rectangle(bounds.X, bounds.Y,
                (int)(image.Width * fit), (int)(image.Height * fit)));
            e.HasMorePages = index++ < last;
        };

        return document;
    }

    // An ordinary panel cannot have the focus, which it needs for the copy and select all keys.
    private sealed class ViewerPanel : Panel
    {
        public ViewerPanel() => SetStyle(ControlStyles.Selectable, true);
    }

    private ToolbarButton AddButton(ToolbarIcon icon, string description, Action action, bool needsDocument = true)
    {
        var button = new ToolbarButton(icon, description) { Enabled = !needsDocument };
        button.Click += (_, _) => action();
        if (needsDocument) documentButtons.Add(button);
        toolTip.SetToolTip(button, description);
        toolbar.Controls.Add(button);
        return button;
    }

    private Label CreateLabel(int width, ContentAlignment alignment)
    {
        var label = new Label { Size = new Size(width, 28), TextAlign = alignment };
        label.BackColor = Palette.Toolbar;
        label.ForeColor = Palette.Text;
        toolbar.Controls.Add(label);
        return label;
    }

    // File actions on the left, page navigation in the middle, zoom on the right.
    private void ArrangeToolbar()
    {
        const int margin = 8, gap = 4;
        static int WidthOf(IEnumerable<Control> group) => group.Sum(c => c.Width + gap) - gap;

        void Place(IEnumerable<Control> group, int x)
        {
            foreach (var control in group)
            {
                control.Location = new Point(x, (ToolbarHeight - 1 - control.Height) / 2);
                x += control.Width + gap;
            }
        }

        // A narrow window does without the first and last page buttons, so that zoom stays in view.
        bool compact = toolbar.Width < WidthOf(leftGroup) + WidthOf(centerGroup) + WidthOf(rightGroup) + margin * 4;
        foreach (var button in endButtons) button.Visible = !compact;
        var middle = compact ? centerGroup.Except(endButtons).ToArray() : centerGroup;

        // The groups follow one another when there is no room to center the middle one.
        int leftEnd = margin + WidthOf(leftGroup) + margin;
        int center = Math.Max(leftEnd, (toolbar.Width - WidthOf(middle)) / 2);
        int right = Math.Max(center + WidthOf(middle) + margin, toolbar.Width - margin - WidthOf(rightGroup));

        Place(leftGroup, margin);
        Place(middle, center);
        Place(rightGroup, right);
    }

    private void SetCurrentPage(int page)
    {
        currentPage = page;
        pageNumber.Text = (page + 1).ToString();
    }

    private void CommitPageNumber()
    {
        if (PageCount == 0) return;

        if (int.TryParse(pageNumber.Text, out int page) && page - 1 != currentPage)
            CurrentPage = Math.Clamp(page, 1, PageCount) - 1;
        else
            SetCurrentPage(currentPage);
    }

    // Centers each page, keeping the current scroll position.
    private void ArrangePages()
    {
        if (pageBoxes.Count == 0) return;

        var scroll = viewer.AutoScrollPosition;
        int width = viewer.ClientSize.Width - (viewer.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0);
        int top = PageSpacing;

        foreach (var box in pageBoxes)
        {
            int left = Math.Max(PageSpacing, (width - box.Width) / 2);
            box.Location = new Point(left + scroll.X, top + scroll.Y);
            top += box.Height + PageSpacing;
        }

        viewer.Invalidate();
    }

    // A soft shadow under each page.
    private void OnViewerPaint(object? sender, PaintEventArgs e)
    {
        using var near = new SolidBrush(Color.FromArgb(26, 15, 23, 42));
        using var far = new SolidBrush(Color.FromArgb(12, 15, 23, 42));

        foreach (var box in pageBoxes)
        {
            var page = box.Bounds;
            e.Graphics.FillRectangle(far, page.X - 3, page.Y - 1, page.Width + 6, page.Height + 6);
            e.Graphics.FillRectangle(near, page.X - 1, page.Y, page.Width + 2, page.Height + 2);
        }
    }

    private async Task OpenWithDialogAsync()
    {
        using var dialog = new OpenFileDialog { Title = "Choose the PDF file", Filter = "PDF files|*.pdf" };
        if (await dialog.ShowDialogAsync(FindForm()!) != DialogResult.OK) return;

        try
        {
            await LoadPdfAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            ShowError("Error opening PDF.", ex);
        }
    }

    private async Task SaveWithDialogAsync()
    {
        using var dialog = new SaveFileDialog { Title = "Save File As", Filter = "PDF files|*.pdf", DefaultExt = "pdf" };
        if (await dialog.ShowDialogAsync(FindForm()!) != DialogResult.OK) return;

        try
        {
            SavePdf(dialog.FileName);
        }
        catch (Exception ex)
        {
            ShowError("Error saving copy of PDF.", ex);
        }
    }

    private async Task SaveImageWithDialogAsync()
    {
        using var dialog = new SaveFileDialog { Title = "Save Image As", Filter = "PNG images|*.png", DefaultExt = "png" };
        try
        {
            using var image = GetSelectedImage();
            if (image is null || await dialog.ShowDialogAsync(FindForm()!) != DialogResult.OK) return;
            image.Save(dialog.FileName, ImageFormat.Png);
        }
        catch (Exception ex)
        {
            ShowError("Error saving the image.", ex);
        }
    }

    private static void ShowError(string message, Exception ex) =>
        MessageBox.Show(message + Environment.NewLine + ex.Message);

    private void Show(PdfSource document)
    {
        var previous = pdf;
        pdf = document;
        selection = document.HasLayout ? new PdfSelection(document) : null;
        RenderPages();
        previous?.Dispose();

        pageNumber.Enabled = true;
        SetCurrentPage(0);
        pageCountLabel.Text = "/ " + document.Pages;
        pageCountLabel.Width = TextRenderer.MeasureText(pageCountLabel.Text, pageCountLabel.Font).Width + 8;
        ArrangeToolbar();
        foreach (var button in documentButtons) button.Enabled = true;
        ScrollToPage(0);
    }

    private void SetZoom(float zoom)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (pdf is null || zoom == Zoom) return;

        int page = CurrentPage;
        Zoom = zoom;
        zoomLabel.Text = $"{Math.Round(zoom * 100)}%";
        RenderPages();
        CurrentPage = page;
    }

    private void RenderPages()
    {
        ClearPages();

        for (int i = 0; i < pdf!.Pages; i++)
        {
            var image = RenderPage(pdf, i, Zoom);
            var box = new PictureBox
            {
                Image = image,
                BackColor = Color.White,
                Size = new Size(image.Width, image.Height),
                Tag = i
            };
            box.MouseDown += OnPageMouseDown;
            box.MouseMove += OnPageMouseMove;
            box.MouseUp += OnPageMouseUp;
            box.Paint += OnPagePaint;
            pageBoxes.Add(box);
            viewer.Controls.Add(box);
        }

        ArrangePages();
        // The first pass can bring up a scroll bar, which changes the width to center in.
        ArrangePages();
    }

    private void ClearPages()
    {
        selectionBox = null;
        selecting = false;
        viewer.AutoScrollPosition = Point.Empty;

        foreach (var box in pageBoxes)
        {
            viewer.Controls.Remove(box);
            box.Image?.Dispose();
            box.Dispose();
        }

        pageBoxes.Clear();
    }

    private static Bitmap RenderPage(PdfSource document, int index, float scale)
    {
        var size = document.GetPageSize(index);
        int width = Math.Max(1, (int)(size.Width * scale));
        int height = Math.Max(1, (int)(size.Height * scale));
        var pixels = document.Render(index, scale, width, height);

        return CreateBitmap(pixels, width, height);
    }

    private static Bitmap CreateBitmap(byte[] pixels, int width, int height)
    {
        // Format32bppArgb is BGRA in memory, as the pixels are.
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++) Marshal.Copy(pixels, y * width * 4, data.Scan0 + y * data.Stride, width * 4);

        bitmap.UnlockBits(data);
        return bitmap;
    }

    private void ScrollToPage(int index)
    {
        if (index < 0 || index >= pageBoxes.Count) return;

        int offset = pageBoxes[index].Top - pageBoxes[0].Top;
        viewer.AutoScrollPosition = new Point(-viewer.AutoScrollPosition.X, offset);

        // The requested page stays current even when the view cannot scroll all the way to it.
        lastScroll = viewer.AutoScrollPosition.Y;
    }

    private void OnScrolled()
    {
        if (pageBoxes.Count == 0 || viewer.AutoScrollPosition.Y == lastScroll) return;
        lastScroll = viewer.AutoScrollPosition.Y;

        // The current page is the last one starting above the middle of the view.
        int middle = viewer.Height / 2;
        int index = Math.Max(0, pageBoxes.FindLastIndex(box => box.Top <= middle));

        SetCurrentPage(index);
    }

    // Finds a page and a point on it from a point on one of the boxes, which gets the mouse even outside itself while it is held.
    private (int Page, double X, double Y) GetPagePoint(PictureBox box, Point point)
    {
        int y = box.Top + point.Y;
        int index = pageBoxes.FindIndex(b => y < b.Bottom + PageSpacing / 2);
        if (index < 0) index = pageBoxes.Count - 1;
        var page = pageBoxes[index];
        return (index, (box.Left + point.X - page.Left) / (double)Zoom, (y - page.Top) / (double)Zoom);
    }

    private void InvalidatePages()
    {
        foreach (var box in pageBoxes) box.Invalidate();
    }

    private void OnViewerKeyDown(object? sender, KeyEventArgs e)
    {
        if (selection is null || !e.Control || e.KeyCode is not (Keys.C or Keys.A)) return;
        if (e.KeyCode == Keys.C) CopySelection();
        else SelectAll();
        e.Handled = e.SuppressKeyPress = true;
    }

    private void OnSelectionMouseDown(PictureBox box, MouseEventArgs e)
    {
        var (page, x, y) = GetPagePoint(box, e.Location);
        viewer.Focus();
        if (e.Button == MouseButtons.Right)
        {
            selection!.SelectForMenu(page, x, y);
            InvalidatePages();
            copyItem.Text = selection.Image is null ? "Copy" : "Copy image";
            copyItem.Enabled = selection.Image is not null || selection.HasText;
            saveImageItem.Enabled = selection.Image is not null;
            pageMenu.Show(box, e.Location);
            return;
        }

        if (e.Button != MouseButtons.Left) return;

        // Counted here because there is no event for a third click.
        bool again = lastClick.Box == box && DateTime.UtcNow - lastClick.Time < TimeSpan.FromMilliseconds(SystemInformation.DoubleClickTime) &&
            Math.Abs(lastClick.Location.X - e.X) < 4 && Math.Abs(lastClick.Location.Y - e.Y) < 4;
        lastClick = (box, e.Location, DateTime.UtcNow, again ? lastClick.Count % 3 + 1 : 1);
        selection!.Press(page, x, y, lastClick.Count, ModifierKeys.HasFlag(Keys.Shift));
        InvalidatePages();
    }

    private void OnSelectionMouseMove(PictureBox box, MouseEventArgs e)
    {
        var (page, x, y) = GetPagePoint(box, e.Location);
        if (selection!.IsSelecting)
        {
            selection.Drag(page, x, y);
            InvalidatePages();
        }
        else
        {
            box.Cursor = selection.IsText(page, x, y) ? Cursors.IBeam : Cursors.Default;
        }
    }

    private void OnSelectionMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !selection!.IsSelecting) return;
        selection.Release();
        InvalidatePages();
        if (selection.HasText) CopySelection();
    }

    private void OnPageMouseDown(object? sender, MouseEventArgs e)
    {
        if (selection is not null)
        {
            if (sender is PictureBox page) OnSelectionMouseDown(page, e);
            return;
        }

        if (e.Button != MouseButtons.Left || sender is not PictureBox box) return;

        selectionBox?.Invalidate();
        selectionBox = box;
        selectionStart = selectionEnd = e.Location;
        selecting = true;
    }

    private void OnPageMouseMove(object? sender, MouseEventArgs e)
    {
        if (selection is not null)
        {
            if (sender is PictureBox page) OnSelectionMouseMove(page, e);
            return;
        }

        if (!selecting || sender != selectionBox) return;

        selectionEnd = e.Location;
        selectionBox!.Invalidate();
    }

    private void OnPageMouseUp(object? sender, MouseEventArgs e)
    {
        if (selection is not null)
        {
            OnSelectionMouseUp(e);
            return;
        }

        if (!selecting || sender != selectionBox || e.Button != MouseButtons.Left) return;

        selecting = false;
        selectionEnd = e.Location;
        selectionBox!.Invalidate();

        string text = GetSelectedText();
        if (text.Length > 0) Clipboard.SetText(text);
    }

    private void OnPagePaint(object? sender, PaintEventArgs e)
    {
        using var brush = new SolidBrush(Palette.Selection);
        if (selection is not null)
        {
            if (sender is not PictureBox { Tag: int page }) return;
            foreach (var area in selection.GetHighlights(page))
                e.Graphics.FillRectangle(brush, (float)area.X * Zoom, (float)area.Y * Zoom, (float)area.Width * Zoom, (float)area.Height * Zoom);
            return;
        }

        if (sender != selectionBox) return;

        e.Graphics.FillRectangle(brush, Selection);
    }

    private Rectangle Selection => Rectangle.FromLTRB(
        Math.Min(selectionStart.X, selectionEnd.X), Math.Min(selectionStart.Y, selectionEnd.Y),
        Math.Max(selectionStart.X, selectionEnd.X), Math.Max(selectionStart.Y, selectionEnd.Y));

    private string GetSelectedText()
    {
        var area = Selection;
        if (pdf is null || selectionBox?.Tag is not int index || area.Width == 0 || area.Height == 0)
            return string.Empty;

        // PDF coordinates start at the bottom left of the page; the screen's start at the top left.
        return pdf.GetText(index, area.Left / Zoom, pdf.GetPageSize(index).Height - area.Bottom / Zoom, area.Width / Zoom, area.Height / Zoom);
    }

    private static bool IsUrl(string path) =>
        path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> DownloadPdfAsync(string url)
    {
        using var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Majorsilence.PdfWidget)");
        using var response = await client.GetAsync(url).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        string directory = Path.Combine(Path.GetTempPath(), "majorsilence", "pdfwidget");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, Path.GetRandomFileName() + ".pdf");

        await using var stream = File.Create(file);
        await response.Content.CopyToAsync(stream).ConfigureAwait(false);
        return file;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            scrollWatcher.Dispose();
            toolTip.Dispose();
            pageMenu.Dispose();
            selection = null;
            ClearPages();
            pdf?.Dispose();
            pdf = null;

            foreach (var file in downloads)
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // Left in the temp folder.
                }
            }

            downloads.Clear();
        }

        base.Dispose(disposing);
    }
}
