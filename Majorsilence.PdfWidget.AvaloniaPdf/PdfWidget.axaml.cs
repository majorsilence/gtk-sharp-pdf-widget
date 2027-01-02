using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Majorsilence.PdfJs;

namespace Majorsilence.PdfWidget.AvaloniaPdf
{
    public partial class PdfWidget : UserControl, IDisposable
    {
        private PdfDocument? pdf;
        private PdfSelection? selection;
        private PdfActions? actions;
        private PdfAnnotation? menuAnnotation;
        private Popup? editor;
        private readonly MenuItem highlightItem = new() { Header = "Highlight" };
        private readonly MenuItem removeItem = new() { Header = "Remove annotation" };
        private readonly MenuItem copyItem = new() { Header = "Copy" };
        private readonly MenuItem saveImageItem = new() { Header = "Save image as..." };
        private readonly MenuFlyout pageMenu = new();
        private int pageCount = 0;
        private int currentPage = 0; // zero-based
        private double zoom = 1.0; // 1.0 == 100%

        private CancellationTokenSource? renderCts;

        // Simple in-memory cache: key = pageIndex + "@" + zoomKey
        private readonly ConcurrentDictionary<string, WriteableBitmap> bitmapCache = new();

        public PdfWidget()
        {
            InitializeComponent();

            OpenButton.Click += OpenButton_Click;
            ZoomInButton.Click += ZoomInButton_Click;
            ZoomOutButton.Click += ZoomOutButton_Click;
            PreviousButton.Click += PreviousButton_Click;
            NextButton.Click += NextButton_Click;

            var selectAllItem = new MenuItem { Header = "Select all text" };
            copyItem.Click += async (_, _) => await CopySelectionAsync();
            saveImageItem.Click += async (_, _) => await SaveImageAsync();
            selectAllItem.Click += (_, _) => SelectAll();
            pageMenu.Items.Add(copyItem);
            pageMenu.Items.Add(saveImageItem);
            pageMenu.Items.Add(selectAllItem);
            highlightItem.Click += (_, _) => HighlightSelection();
            removeItem.Click += (_, _) => menuAnnotation?.Remove();
            pageMenu.Items.Add(highlightItem);
            pageMenu.Items.Add(removeItem);
            FindBox.KeyDown += FindBox_KeyDown;
            SaveButton.Click += async (_, _) => await SaveWithDialogAsync();
            Scroller.KeyDown += Scroller_KeyDown;

            // initialize UI
            PageInfo.Text = string.Empty;
        }

        private async void OpenButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose the PDF file",
                AllowMultiple = false,
                FileTypeFilter = new[] { FilePickerFileTypes.Pdf }
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (path != null)
            {
                await OpenAsync(path);
            }
        }

        private async Task OpenAsync(string path)
        {
            CancelRendering();
            ClearUiPages();

            // Support http(s) by downloading to temp file
            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                // quick download
                var httpClient = new System.Net.Http.HttpClient();
                var data = await httpClient.GetByteArrayAsync(path);
                var tmp = Path.GetTempFileName();
                await File.WriteAllBytesAsync(tmp, data);
                path = tmp;
            }

            pdf = PdfDocument.Load(path);
            selection = new PdfSelection(pdf);
            actions = new PdfActions(pdf, selection);
            pdf.Changed += OnDocumentChanged;
            pageCount = pdf.PageCount;
            currentPage = 0;
            UpdatePageInfo();

            // populate placeholders for pages
            for (int i = 0; i < pageCount; i++)
            {
                var img = new PageImage(i)
                {
                    PageWidth = pdf.GetPage(i).Width,
                    GetHighlights = page => selection?.GetHighlights(page) ?? []
                };
                img.PointerPressed += Page_PointerPressed;
                img.PointerMoved += Page_PointerMoved;
                img.PointerReleased += Page_PointerReleased;

                img.Width = 100; // placeholder until rendered
                img.Height = 100;
                img.Tag = i;
                PagesPanel.Children.Add(img);
            }

            // start rendering visible pages (simple: render all pages in background but sequentially)
            renderCts = new CancellationTokenSource();
            await Task.Run(async () =>
            {
                // first low-res quick pass, then high-res
                for (int pass = 0; pass < 2; pass++)
                {
                    if (renderCts.IsCancellationRequested) break;
                    for (int i = 0; i < pageCount; i++)
                    {
                        if (renderCts.IsCancellationRequested) break;
                        double targetZoom = (pass == 0) ? Math.Min(zoom, 0.25) : zoom;
                        try
                        {
                            var bmp = await RenderPageAsync(i, targetZoom, renderCts.Token).ConfigureAwait(false);
                            if (bmp != null)
                            {
                                // apply to UI
                                await Dispatcher.UIThread.InvokeAsync(() =>
                                {
                                    if (i < PagesPanel.Children.Count)
                                    {
                                        var img = PagesPanel.Children[i] as PageImage;
                                        if (img != null)
                                        {
                                            img.Source = bmp;
                                            img.Width = bmp.PixelSize.Width / bmp.Dpi.X * 96; // approximate device units
                                            img.Height = bmp.PixelSize.Height / bmp.Dpi.Y * 96;
                                        }
                                    }
                                });
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // ignore
                            break;
                        }
                        catch (Exception ex)
                        {
                            // avoid crashing UI thread; report on UI
                            await Dispatcher.UIThread.InvokeAsync(() => PageInfo.Text = "Render error: " + ex.Message);
                        }
                    }
                }
            }).ConfigureAwait(false);
        }

        private void ClearUiPages()
        {
            if (editor != null) editor.IsOpen = false;
            PagesPanel.Children.Clear();
            bitmapCache.Clear();
            actions = null;
            selection = null;
            pdf = null;
            pageCount = 0;
            currentPage = 0;
            PageInfo.Text = string.Empty;
        }

        private void CancelRendering()
        {
            try
            {
                renderCts?.Cancel();
                renderCts?.Dispose();
            }
            catch { }
            renderCts = null;
        }

        private async Task<WriteableBitmap?> RenderPageAsync(int pageIndex, double targetZoom, CancellationToken ct)
        {
            if (pdf == null) return null;
            string key = pageIndex + "@" + (int)(targetZoom * 1000);
            if (bitmapCache.TryGetValue(key, out var existing) && existing != null)
                return existing;

            return await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();

                var page = pdf.GetPage(pageIndex).Render(targetZoom);

                // create WriteableBitmap on UI thread because framebuffer locks may require UI thread
                WriteableBitmap? wb = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    wb = CreateBitmap(page);

                    // add to cache
                    bitmapCache[key] = wb!;
                });

                return wb;
            }, ct).ConfigureAwait(false);
        }

        /// <summary>The selected text, or an empty string.</summary>
        public string SelectedText => selection?.GetText() ?? string.Empty;

        /// <summary>Gets a copy of the selected image, or null.</summary>
        public Bitmap? GetSelectedImage()
        {
            return selection?.Image?.GetBitmap() is { } image ? CreateBitmap(image) : null;
        }

        private static WriteableBitmap CreateBitmap(PdfBitmap image)
        {
            var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using var frame = bitmap.Lock();
            for (int y = 0; y < image.Height; y++)
                Marshal.Copy(image.Pixels, y * image.Stride, frame.Address + y * frame.RowBytes, image.Stride);
            return bitmap;
        }

        /// <summary>The loaded document, or null. Changes to its form fields and annotations show at once.</summary>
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
            if (actions == null || await actions.FindAsync(text, options, backwards, currentPage) is not var (page, area) || pdf != document) return false;
            ShowArea(page, area.Y);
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
                PageInfo.Text = "Highlight error: " + ex.Message;
            }
        }

        private async void FindBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            try
            {
                bool found = await FindAsync(FindBox.Text ?? "", PdfFindOptions.None, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                if (found) UpdatePageInfo();
                else PageInfo.Text = "Not found";
            }
            catch (Exception ex)
            {
                PageInfo.Text = "Search error: " + ex.Message;
            }
        }

        private async Task SaveWithDialogAsync()
        {
            if (pdf == null || TopLevel.GetTopLevel(this) is not { } topLevel) return;
            try
            {
                var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Save File As",
                    DefaultExtension = "pdf",
                    FileTypeChoices = new[] { FilePickerFileTypes.Pdf }
                });
                if (file == null) return;
                var data = pdf.ToArray();
                await using var stream = await file.OpenWriteAsync();
                await stream.WriteAsync(data);
            }
            catch (Exception ex)
            {
                PageInfo.Text = "Save error: " + ex.Message;
            }
        }

        // Scrolls to a place on a page, leaving some of what is above it in view.
        private void ShowArea(int page, double y)
        {
            if (PagesPanel.Children.ElementAtOrDefault(page) is not PageImage image) return;
            currentPage = page;
            UpdatePageInfo();
            double top = image.Bounds.Y + y * image.PixelsPerPoint - (y > 0 ? Scroller.Viewport.Height / 4 : 0);
            Scroller.Offset = new Vector(Scroller.Offset.X, Math.Clamp(top, 0, Math.Max(0, Scroller.Extent.Height - Scroller.Viewport.Height)));
        }

        // Draws the pages that look different now.
        private async void OnDocumentChanged(object? sender, PdfChangedEventArgs e)
        {
            try
            {
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (sender != pdf) return;
                    selection?.Forget(e.Pages);
                    foreach (int page in e.Pages)
                    {
                        foreach (string key in bitmapCache.Keys.Where(k => k.StartsWith(page + "@", StringComparison.Ordinal)).ToList()) bitmapCache.TryRemove(key, out _);
                        var picture = await RenderPageAsync(page, zoom, CancellationToken.None);
                        if (sender == pdf && PagesPanel.Children.ElementAtOrDefault(page) is PageImage image) image.Source = picture;
                    }
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => PageInfo.Text = "Render error: " + ex.Message);
            }
        }

        private async Task FollowLinkAsync(PdfLinkTarget target)
        {
            if (actions!.GetTarget(target, currentPage) is var (page, y))
            {
                ShowArea(page, y);
                return;
            }

            var args = new PdfLinkEventArgs(target);
            LinkClicked?.Invoke(this, args);
            if (args.Handled || PdfActions.GetWebAddress(target) is not { } address || TopLevel.GetTopLevel(this) is not { } topLevel) return;
            try
            {
                await topLevel.Launcher.LaunchUriAsync(address);
            }
            catch (Exception ex)
            {
                PageInfo.Text = "Link error: " + ex.Message;
            }
        }

        private static Rect GetArea(PageImage image, PdfFormWidget widget)
        {
            var (area, size) = (widget.Bounds, image.PixelsPerPoint);
            return new Rect(area.X * size, area.Y * size, area.Width * size, area.Height * size);
        }

        private void UseField(PageImage image, PdfFormWidget widget)
        {
            var field = widget.Field;
            if (field.Type is PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton)
            {
                widget.Click();
                return;
            }

            if (field.Type == PdfFormFieldType.Text)
            {
                ShowEditor(image, widget);
                return;
            }

            var menu = new MenuFlyout();
            void Add(string text, bool isChosen, Action action)
            {
                // As a control, the text does not lose its underscores.
                var item = new MenuItem { Header = new TextBlock { Text = text }, ToggleType = MenuItemToggleType.CheckBox, IsChecked = isChosen };
                item.Click += (_, _) => action();
                menu.Items.Add(item);
            }

            foreach (var (option, isChosen) in PdfActions.GetChoices(field)) Add(option.Label, isChosen, () => PdfActions.Choose(field, option));
            if (field.IsEditable) Add("Other...", false, () => ShowEditor(image, widget));
            menu.ShowAt(image, true);
        }

        // A text box over the field, which changes the field when it is closed.
        private void ShowEditor(PageImage image, PdfFormWidget widget)
        {
            if (editor != null) editor.IsOpen = false;
            var field = widget.Field;
            var area = GetArea(image, widget);
            string before = field.Value.ReplaceLineEndings("\n");
            bool keep = true;
            var text = new TextBox
            {
                Text = before, AcceptsReturn = field.IsMultiline, TextWrapping = field.IsMultiline ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap,
                MinWidth = Math.Max(40, area.Width), MaxWidth = Math.Max(200, area.Width), MinHeight = Math.Max(0, area.Height), MaxLength = Math.Max(0, field.MaxLength),
                PasswordChar = field.IsPassword ? '*' : default
            };
            var popup = editor = new Popup
            {
                Child = text, PlacementTarget = image, Placement = PlacementMode.AnchorAndGravity, PlacementRect = area,
                PlacementAnchor = PopupAnchor.TopLeft, PlacementGravity = PopupGravity.BottomRight, IsLightDismissEnabled = true
            };
            text.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key != Key.Escape && (e.Key != Key.Enter || field.IsMultiline)) return;
                keep = e.Key == Key.Enter;
                e.Handled = true;
                popup.IsOpen = false;
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            popup.Closed += (_, _) =>
            {
                if (editor == popup) editor = null;
                ((ISetLogicalParent)popup).SetParent(null);
                string value = (text.Text ?? "").ReplaceLineEndings("\n");
                if (!keep || value == before) return;
                try
                {
                    field.Value = value;
                }
                catch (Exception ex)
                {
                    PageInfo.Text = "Form error: " + ex.Message;
                }
            };
            ((ISetLogicalParent)popup).SetParent(this);
            popup.IsOpen = true;
            text.Focus();
            text.SelectAll();
        }

        /// <summary>Selects the text of every page.</summary>
        public void SelectAll()
        {
            selection?.SelectAll();
            InvalidatePages();
        }

        /// <summary>Copies the selected text or image to the clipboard.</summary>
        public async Task CopySelectionAsync()
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            try
            {
                if (GetSelectedImage() is { } image) await clipboard.SetBitmapAsync(image);
                else if (SelectedText is { Length: > 0 } text) await clipboard.SetTextAsync(text);
            }
            catch (Exception ex)
            {
                PageInfo.Text = "Copy error: " + ex.Message;
            }
        }

        private async Task SaveImageAsync()
        {
            if (TopLevel.GetTopLevel(this) is not { } topLevel) return;
            try
            {
                using var image = GetSelectedImage();
                if (image == null) return;
                var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Save Image As",
                    DefaultExtension = "png",
                    FileTypeChoices = new[] { FilePickerFileTypes.ImagePng }
                });
                if (file == null) return;
                await using var stream = await file.OpenWriteAsync();
                image.Save(stream);
            }
            catch (Exception ex)
            {
                PageInfo.Text = "Save error: " + ex.Message;
            }
        }

        private void InvalidatePages()
        {
            foreach (var page in PagesPanel.Children) page.InvalidateVisual();
        }

        // Finds the page under the pointer, which stays with the page it was pressed on, and the point on it.
        private (int Page, double X, double Y)? GetPagePoint(PointerEventArgs e)
        {
            var point = e.GetPosition(PagesPanel);
            PageImage? found = null;
            foreach (var child in PagesPanel.Children)
            {
                if (child is not PageImage page) continue;
                found = page;
                if (point.Y < page.Bounds.Bottom + PagesPanel.Spacing / 2) break;
            }

            if (found == null) return null;
            return (found.Page, (point.X - found.Bounds.X) / found.PixelsPerPoint, (point.Y - found.Bounds.Y) / found.PixelsPerPoint);
        }

        private void Page_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (selection == null || sender is not PageImage image || GetPagePoint(e) is not var (page, x, y)) return;
            Scroller.Focus();
            var buttons = e.GetCurrentPoint(image).Properties;
            if (buttons.IsRightButtonPressed)
            {
                selection.SelectForMenu(page, x, y);
                copyItem.Header = selection.Image == null ? "Copy" : "Copy image";
                copyItem.IsEnabled = selection.Image != null || selection.HasText;
                saveImageItem.IsEnabled = selection.Image != null;
                menuAnnotation = actions!.CanAnnotate ? actions.GetAnnotation(page, x, y) : null;
                highlightItem.IsEnabled = selection.HasText && actions.CanAnnotate;
                removeItem.IsEnabled = menuAnnotation != null;
                pageMenu.ShowAt(image, true);
            }
            else if (buttons.IsLeftButtonPressed && actions!.GetField(page, x, y) is { } field)
            {
                UseField(image, field);
            }
            else if (buttons.IsLeftButtonPressed)
            {
                actions!.PressLink(page, x, y);
                selection.Press(page, x, y, (e.ClickCount - 1) % 3 + 1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            }

            InvalidatePages();
            e.Handled = true;
        }

        private void Page_PointerMoved(object? sender, PointerEventArgs e)
        {
            if (selection == null || sender is not PageImage image || GetPagePoint(e) is not var (page, x, y)) return;
            if (selection.IsSelecting)
            {
                selection.Drag(page, x, y);
                InvalidatePages();
            }
            else
            {
                image.Cursor = actions!.IsClickable(page, x, y) ? HandCursor : selection.IsText(page, x, y) ? TextCursor : Cursor.Default;
            }
        }

        private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
        private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);

        private async void Page_PointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (selection is not { IsSelecting: true } || e.InitialPressMouseButton != MouseButton.Left) return;
            selection.Release();
            InvalidatePages();
            if (GetPagePoint(e) is var (page, x, y) && actions!.ReleaseLink(page, x, y) is { } link)
            {
                await FollowLinkAsync(link.Target);
                return;
            }

            if (selection.HasText) await CopySelectionAsync();
        }

        private async void Scroller_KeyDown(object? sender, KeyEventArgs e)
        {
            if (selection == null || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0) return;
            if (e.Key == Key.F)
            {
                e.Handled = true;
                FindBox.Focus();
            }
            else if (e.Key == Key.A)
            {
                e.Handled = true;
                SelectAll();
            }
            else if (e.Key == Key.C)
            {
                e.Handled = true;
                await CopySelectionAsync();
            }
        }

        private async void ZoomInButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            zoom *= 1.25;
            await ReRenderAllAsync();
        }

        private async void ZoomOutButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            zoom /= 1.25;
            if (zoom < 0.1) zoom = 0.1;
            await ReRenderAllAsync();
        }

        private async Task ReRenderAllAsync()
        {
            if (pdf == null) return;
            CancelRendering();
            // clear cached zoomed images (simple: clear all cache)
            bitmapCache.Clear();

            renderCts = new CancellationTokenSource();
            var ct = renderCts.Token;

            await Task.Run(async () =>
            {
                for (int i = 0; i < pageCount; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        var bmp = await RenderPageAsync(i, zoom, ct).ConfigureAwait(false);
                        if (bmp != null)
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                if (i < PagesPanel.Children.Count)
                                {
                                    var img = PagesPanel.Children[i] as PageImage;
                                    if (img != null)
                                    {
                                        img.Source = bmp;
                                        img.Width = bmp.PixelSize.Width / bmp.Dpi.X * 96;
                                        img.Height = bmp.PixelSize.Height / bmp.Dpi.Y * 96;
                                    }
                                }
                            });
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => PageInfo.Text = "Render error: " + ex.Message);
                    }
                }
            });
        }

        private void PreviousButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (pageCount == 0) return;
            currentPage = Math.Max(0, currentPage - 1);
            UpdatePageInfo();
            BringPageIntoView(currentPage);
        }

        private void NextButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (pageCount == 0) return;
            currentPage = Math.Min(pageCount - 1, currentPage + 1);
            UpdatePageInfo();
            BringPageIntoView(currentPage);
        }

        private void UpdatePageInfo()
        {
            PageInfo.Text = $"Page {currentPage + 1} / {Math.Max(1, pageCount)}  (Zoom {(int)(zoom * 100)}%)";
        }

        private void BringPageIntoView(int pageIndex)
        {
            if (pageIndex < 0 || pageIndex >= PagesPanel.Children.Count) return;
            var control = PagesPanel.Children[pageIndex] as Control;
            control?.BringIntoView();
        }

        public void Dispose()
        {
            CancelRendering();
            bitmapCache.Clear();
            selection = null;
            pdf = null;
        }
    }
}
