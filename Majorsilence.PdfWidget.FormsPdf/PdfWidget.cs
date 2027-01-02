using System.Drawing;
using System.Runtime.InteropServices;
using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using Majorsilence.Forms.Drawing.Imaging;
using Majorsilence.Forms.Printing;
using Majorsilence.PdfJs;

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

    private PdfDocument? pdf;
    private int currentPage;

    // Not every way of scrolling raises an event (the mouse wheel raises none), so the position is polled.
    private readonly Majorsilence.Forms.Timer scrollWatcher = new() { Interval = 100 };
    private int lastScroll;

    private readonly Control[] leftGroup;
    private readonly Control[] centerGroup;
    private readonly Control[] endButtons;
    private readonly Control[] rightGroup;
    private readonly Control[] findControls;

    private PdfSelection? selection;
    private PdfActions? actions;
    private readonly TextBox findBox;
    private TextBox? editor;
    private readonly ContextMenuStrip pageMenu = new();
    private readonly MenuItem copyItem, saveImageItem, highlightItem, removeItem;
    private PdfAnnotation? menuAnnotation;
    private (PictureBox? Box, Point Location, DateTime Time, int Count) lastClick;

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
        findBox = new TextBox { Size = new Size(120, 28), Enabled = false, AccessibleName = "Text to find" };
        findBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.Handled = e.SuppressKeyPress = true;
            await FindFromToolbarAsync(e.Shift);
        };
        toolbar.Controls.Add(findBox);
        var find = AddButton(ToolbarIcon.Find, "Find next", async () => await FindFromToolbarAsync(false));
        rightGroup = [findBox, find, zoomOut, zoomLabel, zoomIn];
        findControls = [findBox, find];

        copyItem = pageMenu.Items.Add("Copy", null, (_, _) => CopySelection());
        saveImageItem = pageMenu.Items.Add("Save image as...", null, async (_, _) => await SaveImageWithDialogAsync());
        pageMenu.Items.Add("Select all text", null, (_, _) => SelectAll());
        highlightItem = pageMenu.Items.Add("Highlight", null, (_, _) => HighlightSelection());
        removeItem = pageMenu.Items.Add("Remove annotation", null, (_, _) => menuAnnotation?.Remove());
        viewer.KeyDown += OnViewerKeyDown;

        scrollWatcher.Tick += (_, _) => OnScrolled();
        scrollWatcher.Start();

        // Docking is applied from the last control added to the first.
        Controls.Add(viewer);
        Controls.Add(toolbar);
        ArrangeToolbar();
    }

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

    /// <summary>The loaded document, or null. Changes to its form fields and annotations show at once. Loading another document disposes it.</summary>
    public PdfDocument? Document => pdf;

    /// <summary>Raised when a link that leads out of the document is clicked. Web and mail addresses are opened unless this is handled.</summary>
    public event EventHandler<PdfLinkEventArgs>? LinkClicked;

    /// <summary>Selects the next place where some text is, and shows it.</summary>
    /// <param name="text">What to look for.</param>
    /// <param name="options">How to look for it.</param>
    /// <param name="backwards">Whether to look for the place before instead.</param>
    /// <returns>Whether it was found.</returns>
    public async Task<bool> FindAsync(string text, PdfFindOptions options = PdfFindOptions.None, bool backwards = false)
    {
        var document = pdf;
        if (actions is null || await actions.FindAsync(text, options, backwards, currentPage) is not var (page, area) || pdf != document) return false;
        SetCurrentPage(page);
        ScrollToArea(page, area.Y);
        InvalidatePages();
        return true;
    }

    /// <summary>Adds a highlight to the document over the selected text.</summary>
    public void HighlightSelection()
    {
        try
        {
            actions?.HighlightSelection();
        }
        catch (Exception ex)
        {
            ShowError("Error highlighting.", ex);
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

        Show(PdfDocument.Load(pdfFileName));
    }

    /// <summary>Loads a PDF from a file path or an http(s) URL.</summary>
    public async Task LoadPdfAsync(string pdfFileName)
    {
        if (IsUrl(pdfFileName))
        {
            pdfFileName = await DownloadPdfAsync(pdfFileName);
            downloads.Add(pdfFileName);
        }

        Show(PdfDocument.Load(pdfFileName));
    }

    /// <summary>Saves a copy of the loaded document.</summary>
    public void SavePdf(string fileName)
    {
        if (pdf is null) throw new InvalidOperationException("No PDF is loaded.");
        pdf.Save(fileName);
    }

    /// <summary>The selected text, or an empty string.</summary>
    public string SelectedText => selection?.GetText() ?? string.Empty;

    /// <summary>Gets a copy of the selected image, or null.</summary>
    public Bitmap? GetSelectedImage()
    {
        if (selection?.Image?.GetBitmap() is not { } image) return null;
        return CreateBitmap(image.Pixels, image.Width, image.Height);
    }

    /// <summary>Selects the text of every page.</summary>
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
            index = range ? Math.Clamp(settings.FromPage - 1, 0, source.PageCount - 1) : 0;
            last = range ? Math.Clamp(settings.ToPage - 1, index, source.PageCount - 1) : source.PageCount - 1;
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
        // The search box is the first to go.
        bool noFind = toolbar.Width < WidthOf(leftGroup) + WidthOf(centerGroup) + WidthOf(this.rightGroup) + margin * 4;
        foreach (var control in findControls) control.Visible = !noFind;
        var rightGroup = noFind ? this.rightGroup.Except(findControls).ToArray() : this.rightGroup;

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

    private void Show(PdfDocument document)
    {
        var previous = pdf;
        pdf = document;
        selection = new PdfSelection(document);
        actions = new PdfActions(document, selection);
        document.Changed += OnDocumentChanged;
        RenderPages();
        previous?.Dispose();

        pageNumber.Enabled = findBox.Enabled = true;
        SetCurrentPage(0);
        pageCountLabel.Text = "/ " + document.PageCount;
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

        for (int i = 0; i < pdf!.PageCount; i++)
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
        CloseEditor(true);
        viewer.AutoScrollPosition = Point.Empty;

        foreach (var box in pageBoxes)
        {
            viewer.Controls.Remove(box);
            box.Image?.Dispose();
            box.Dispose();
        }

        pageBoxes.Clear();
    }

    private static Bitmap RenderPage(PdfDocument document, int index, float scale)
    {
        var page = document.GetPage(index).Render(scale);
        return CreateBitmap(page.Pixels, page.Width, page.Height);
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

    private void ScrollToArea(int page, double y)
    {
        int offset = pageBoxes[page].Top - pageBoxes[0].Top + (int)(y * Zoom);
        // Some of what is above it stays in view.
        viewer.AutoScrollPosition = new Point(-viewer.AutoScrollPosition.X, Math.Max(0, offset - (y > 0 ? viewer.Height / 4 : 0)));
        lastScroll = viewer.AutoScrollPosition.Y;
    }

    private async Task FindFromToolbarAsync(bool backwards)
    {
        try
        {
            bool found = await FindAsync(findBox.Text, PdfFindOptions.None, backwards);
            findBox.ForeColor = found || findBox.Text.Length == 0 ? Palette.Text : Color.Firebrick;
        }
        catch (Exception ex)
        {
            ShowError("Error searching.", ex);
        }
    }

    // Draws the pages that look different now.
    private void OnDocumentChanged(object? sender, PdfChangedEventArgs e)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => OnDocumentChanged(sender, e));
            return;
        }

        if (sender != pdf) return;
        selection?.Forget(e.Pages);
        foreach (int page in e.Pages.Where(p => p < pageBoxes.Count))
        {
            var box = pageBoxes[page];
            var previous = box.Image;
            box.Image = RenderPage(pdf!, page, Zoom);
            previous?.Dispose();
        }
    }

    private void FollowLink(PdfLinkTarget target)
    {
        if (actions!.GetTarget(target, currentPage) is var (page, y))
        {
            SetCurrentPage(page);
            ScrollToArea(page, y);
            return;
        }

        var args = new PdfLinkEventArgs(target);
        LinkClicked?.Invoke(this, args);
        if (args.Handled || PdfActions.GetWebAddress(target) is not { } address || OperatingSystem.IsBrowser()) return;
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError("Error opening the link.", ex);
        }
    }

    private void UseField(PictureBox box, PdfFormWidget widget)
    {
        var field = widget.Field;
        if (field.Type is PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton)
        {
            widget.Click();
        }
        else if (field.Type == PdfFormFieldType.Text)
        {
            ShowEditor(box, widget);
        }
        else
        {
            var menu = new ContextMenuStrip();
            foreach (var (option, isChosen) in PdfActions.GetChoices(field))
                menu.Items.Add((isChosen ? "\u2713 " : "") + option.Label, null, (_, _) => PdfActions.Choose(field, option));
            if (field.IsEditable) menu.Items.Add("Other...", null, (_, _) => ShowEditor(box, widget));
            menu.Show(box, new Point((int)(widget.Bounds.X * Zoom), (int)((widget.Bounds.Y + widget.Bounds.Height) * Zoom)));
        }
    }

    // A text box over the field, which changes the field when it is left.
    private void ShowEditor(PictureBox box, PdfFormWidget widget)
    {
        CloseEditor(true);
        var area = widget.Bounds;
        var text = editor = new TextBox
        {
            Text = widget.Field.Value.ReplaceLineEndings(Environment.NewLine),
            Multiline = widget.Field.IsMultiline,
            Location = new Point(box.Left + (int)(area.X * Zoom), box.Top + (int)(area.Y * Zoom)),
            Size = new Size(Math.Max(40, (int)(area.Width * Zoom)), Math.Max(24, (int)(area.Height * Zoom))),
            Tag = widget.Field,
            AccessibleName = widget.Field.Description is { Length: > 0 } description ? description : widget.Field.Name
        };
        if (widget.Field.IsPassword) text.PasswordChar = '*';
        if (widget.Field.MaxLength > 0) text.MaxLength = widget.Field.MaxLength;
        text.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape && (e.KeyCode != Keys.Enter || text.Multiline)) return;
            e.Handled = e.SuppressKeyPress = true;
            CloseEditor(e.KeyCode == Keys.Enter);
            viewer.Focus();
        };
        text.LostFocus += (_, _) =>
        {
            if (editor == text) CloseEditor(true);
        };
        viewer.Controls.Add(text);
        text.BringToFront();
        text.Focus();
        text.SelectAll();
    }

    private void CloseEditor(bool keep)
    {
        if (editor is not { } text) return;
        editor = null;
        string value = text.Text.ReplaceLineEndings("\n");
        viewer.Controls.Remove(text);
        text.Dispose();
        if (!keep || text.Tag is not PdfFormField field || field.Value.ReplaceLineEndings("\n") == value) return;
        try
        {
            field.Value = value;
        }
        catch (Exception ex)
        {
            ShowError("Error filling in the field.", ex);
        }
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
        if (selection is null || !e.Control || e.KeyCode is not (Keys.C or Keys.A or Keys.F)) return;
        if (e.KeyCode == Keys.F) findBox.Focus();
        else if (e.KeyCode == Keys.C) CopySelection();
        else SelectAll();
        e.Handled = e.SuppressKeyPress = true;
    }

    private void OnPageMouseDown(object? sender, MouseEventArgs e)
    {
        if (selection is null || sender is not PictureBox box) return;
        var (page, x, y) = GetPagePoint(box, e.Location);
        CloseEditor(true);
        viewer.Focus();
        if (e.Button == MouseButtons.Right)
        {
            selection.SelectForMenu(page, x, y);
            InvalidatePages();
            copyItem.Text = selection.Image is null ? "Copy" : "Copy image";
            copyItem.Enabled = selection.Image is not null || selection.HasText;
            saveImageItem.Enabled = selection.Image is not null;
            bool canAnnotate = actions!.CanAnnotate;
            menuAnnotation = canAnnotate ? actions.GetAnnotation(page, x, y) : null;
            highlightItem.Enabled = canAnnotate && selection.HasText;
            removeItem.Enabled = menuAnnotation is not null;
            pageMenu.Show(box, e.Location);
            return;
        }

        if (e.Button != MouseButtons.Left) return;
        if (actions!.GetField(page, x, y) is { } field)
        {
            UseField(box, field);
            return;
        }

        actions.PressLink(page, x, y);

        // Counted here because there is no event for a third click.
        bool again = lastClick.Box == box && DateTime.UtcNow - lastClick.Time < TimeSpan.FromMilliseconds(SystemInformation.DoubleClickTime) &&
            Math.Abs(lastClick.Location.X - e.X) < 4 && Math.Abs(lastClick.Location.Y - e.Y) < 4;
        lastClick = (box, e.Location, DateTime.UtcNow, again ? lastClick.Count % 3 + 1 : 1);
        selection.Press(page, x, y, lastClick.Count, ModifierKeys.HasFlag(Keys.Shift));
        InvalidatePages();
    }

    private void OnPageMouseMove(object? sender, MouseEventArgs e)
    {
        if (selection is null || sender is not PictureBox box) return;
        var (page, x, y) = GetPagePoint(box, e.Location);
        if (selection.IsSelecting)
        {
            selection.Drag(page, x, y);
            InvalidatePages();
        }
        else
        {
            box.Cursor = actions!.IsClickable(page, x, y) ? Cursors.Hand : selection.IsText(page, x, y) ? Cursors.IBeam : Cursors.Default;
        }
    }

    private void OnPageMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || selection is not { IsSelecting: true } || sender is not PictureBox box) return;
        selection.Release();
        var (page, x, y) = GetPagePoint(box, e.Location);
        if (actions!.ReleaseLink(page, x, y) is { } link)
        {
            InvalidatePages();
            FollowLink(link.Target);
            return;
        }

        InvalidatePages();
        if (selection.HasText) CopySelection();
    }

    private void OnPagePaint(object? sender, PaintEventArgs e)
    {
        if (selection is null || sender is not PictureBox { Tag: int page }) return;
        using var brush = new SolidBrush(Palette.Selection);
        foreach (var area in selection.GetHighlights(page))
            e.Graphics.FillRectangle(brush, (float)area.X * Zoom, (float)area.Y * Zoom, (float)area.Width * Zoom, (float)area.Height * Zoom);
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
