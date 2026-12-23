using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Paperwright.Core;

namespace Paperwright.App;

public partial class MainWindow : Window
{
    private static readonly FilePickerFileType PdfType = new("PDF documents") { Patterns = ["*.pdf"], MimeTypes = ["application/pdf"] };
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"];
    private static readonly FilePickerFileType ImageType = new("Images") { Patterns = [.. ImageExtensions.Select(e => "*" + e)], MimeTypes = ["image/*"] };

    private readonly ImageLibrary _library;
    private readonly RecentFiles _recent;
    private readonly List<Bitmap> _thumbnails = [];
    private bool _fitWidth = true, _closing, _saving;

    public MainWindow() : this(new ImageLibrary(ImageLibrary.DefaultFolder), new RecentFiles(RecentFiles.DefaultPath)) { } // For the XAML previewer.

    public MainWindow(ImageLibrary library, RecentFiles recent)
    {
        _library = library;
        _recent = recent;
        InitializeComponent();

        OpenButton.Click += async (_, _) => await ChooseDocumentAsync();
        WelcomeOpenButton.Click += async (_, _) => await ChooseDocumentAsync();
        SaveButton.Click += async (_, _) => await SaveAsync(false);
        SaveAsButton.Click += async (_, _) => await SaveAsync(true);
        UndoButton.Click += (_, _) => Document.Session?.Undo();
        RedoButton.Click += (_, _) => Document.Session?.Redo();
        ZoomInButton.Click += (_, _) => ZoomBy(1.2);
        ZoomOutButton.Click += (_, _) => ZoomBy(1 / 1.2);
        FitButton.Click += (_, _) => FitWidth();
        SignButton.Click += async (_, _) => await PlaceSignatureAsync();
        AddImageButton.Click += async (_, _) => await ChooseImageAsync();
        RecentButton.Click += (_, _) => RecentMenu().ShowAt(RecentButton);
        EveryPageButton.Click += (_, _) => RepeatOnEveryPage();
        DuplicateButton.Click += (_, _) => { Document.DuplicateSelected(); Document.Focus(); };
        RemoveButton.Click += (_, _) => { Document.DeleteSelected(); Document.Focus(); };
        PageBox.KeyDown += OnPageBoxKey;
        PageBox.LostFocus += (_, _) => UpdatePageNumber();
        PageBox.GotFocus += (_, _) => PageBox.SelectAll();
        Document.ContextRequested += (_, e) =>
        {
            if (Document.Selected is null || Document.Placing is not null) return;
            SelectionMenu().ShowAt(Document, true);
            e.Handled = true;
        };
        NoticeClose.Click += (_, _) => Notice.IsVisible = false;

        Document.StateChanged += UpdateState;
        Document.ImageUsed += (image, width) =>
        {
            _library.Used(image.Id, width);
            ShowLibrary();
        };
        Scroller.ScrollChanged += (_, _) => UpdatePageNumber();
        Scroller.SizeChanged += (_, _) => { if (_fitWidth) FitWidth(); };
        Scroller.AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DroppedFile(e) is null ? DragDropEffects.None : DragDropEffects.Copy);
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            if (DroppedFile(e) is not { } path) return;
            if (IsPdf(path)) await OpenDocumentAsync(path);
            else await ImportImageAsync(path);
        });
        Closing += OnClosing;

        ShowLibrary();
        ShowRecent();
        UpdateState();
    }

    private static bool IsPdf(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    private static string? DroppedFile(DragEventArgs e)
    {
        var path = e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath();
        return path is not null && (IsPdf(path) || ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) ? path : null;
    }

    // ---- Documents

    private async Task ChooseDocumentAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open a PDF", FileTypeFilter = [PdfType] });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await OpenDocumentAsync(path);
    }

    public async Task OpenDocumentAsync(string path)
    {
        if (!await ConfirmLeaveAsync()) return;
        SigningSession session;
        string? password = null;
        while (true)
        {
            try
            {
                session = await Task.Run(() => new SigningSession(path, password));
                break;
            }
            catch (PdfPasswordException e)
            {
                password = await MessageDialog.AskPasswordAsync(this, Path.GetFileName(path), e.Message);
                if (password is null) return;
            }
            catch (Exception e) when (e is PdfException or IOException or UnauthorizedAccessException)
            {
                await MessageDialog.ShowAsync(this, "This PDF could not be opened", e.Message);
                return;
            }
        }

        _recent.Add(session.SourcePath);
        ShowRecent();
        var previous = Document.Session;
        Document.Load(session);
        previous?.Dispose();
        Scroller.Offset = default;
        FitWidth();
        Document.Focus();
        NoticeText.Text = !session.Pdf.MayModify
            ? "The author of this PDF does not allow changes to it, so you can read it here but not sign it."
            : "This PDF already has a certificate-based digital signature. Other programs may report it as changed if you add an image.";
        Notice.IsVisible = !session.Pdf.MayModify || session.Pdf.HasDigitalSignature;
    }

    /// <returns>True when the document was saved.</returns>
    private async Task<bool> SaveAsync(bool chooseName)
    {
        if (Document.Session is not { } session || _saving) return false;
        var path = session.OutputPath;
        if (chooseName || path is null)
        {
            var folder = await StorageProvider.TryGetFolderFromPathAsync(Path.GetDirectoryName(path ?? session.SourcePath)!);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the signed PDF",
                SuggestedStartLocation = folder,
                SuggestedFileName = path is null ? session.SuggestedName : Path.GetFileName(path),
                DefaultExtension = "pdf",
                FileTypeChoices = [PdfType],
                ShowOverwritePrompt = true,
            });
            path = file?.TryGetLocalPath();
            if (path is null) return false;
        }
        return await SaveToAsync(path);
    }

    public async Task<bool> SaveToAsync(string path)
    {
        _saving = true;
        UpdateState();
        try
        {
            await Document.Session!.SaveAsync(path);
            _recent.Add(Path.GetFullPath(path));
            ShowRecent();
            return true;
        }
        catch (Exception e) when (e is PdfException or IOException or UnauthorizedAccessException)
        {
            await MessageDialog.ShowAsync(this, "The PDF could not be saved",
                e is PdfException ? e.Message : $"{e.Message}\n\nIf the file is open in another program, close it there or save under another name.");
            return false;
        }
        finally
        {
            _saving = false;
            UpdateState();
        }
    }

    /// <summary>Offers to save unsaved work. Returns false when the user wants to stay.</summary>
    private async Task<bool> ConfirmLeaveAsync()
    {
        if (_saving) return false;
        if (Document.Session is not { IsDirty: true } session) return true;
        var answer = await MessageDialog.ShowAsync(this, "Save your changes?",
            $"The images you placed on {Path.GetFileName(session.SourcePath)} are not saved yet.", "Save", "Don't save", "Cancel");
        return answer switch { 0 => await SaveAsync(false), 1 => true, _ => false };
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing || Document.Session is not { IsDirty: true } && !_saving) return;
        e.Cancel = true;
        if (!await ConfirmLeaveAsync()) return;
        _closing = true;
        Close();
    }

    // ---- Library

    private async Task ChooseImageAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add an image", FileTypeFilter = [ImageType] });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await ImportImageAsync(path);
    }

    public Task ImportImageAsync(string path) => ImportImageAsync(() => File.ReadAllBytes(path), Path.GetFileNameWithoutExtension(path));

    /// <summary>Adds an image, or opens a PDF, that was copied in another program.</summary>
    private async Task PasteAsync()
    {
        if (Clipboard is not { } clipboard) return;
        var file = (await clipboard.TryGetFilesAsync())?.FirstOrDefault()?.TryGetLocalPath();
        if (file is not null && IsPdf(file)) await OpenDocumentAsync(file);
        else if (file is not null && ImageExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) await ImportImageAsync(file);
        else if (await clipboard.TryGetBitmapAsync() is { } bitmap)
        {
            using var png = new MemoryStream();
            using (bitmap) bitmap.Save(png, new PngBitmapEncoderOptions());
            await ImportImageAsync(png.ToArray, "Signature");
        }
        else StatusText.Text = "There is no image to paste. Copy one first, then press Ctrl+V.";
    }

    private async Task ImportImageAsync(Func<byte[]> read, string name)
    {
        try
        {
            var preparer = await Task.Run(() => new ImagePreparer(read()));
            var dialog = new ImportDialog(preparer, name);
            if (await dialog.ShowDialog<PreparedImage?>(this) is not { } prepared) return;
            var item = _library.Add(dialog.ImageName, prepared);
            ShowLibrary();
            Document.StartPlacing(item);
        }
        catch (Exception e) when (e is PdfException or IOException or UnauthorizedAccessException)
        {
            await MessageDialog.ShowAsync(this, "This image could not be added", e.Message);
        }
    }

    private async Task PlaceSignatureAsync()
    {
        if (_library.Items is [var latest, ..]) Document.StartPlacing(latest);
        else await ChooseImageAsync();
    }

    private void ShowLibrary()
    {
        LibraryPanel.Children.Clear();
        foreach (var thumbnail in _thumbnails) thumbnail.Dispose();
        _thumbnails.Clear();
        foreach (var item in _library.Items) LibraryPanel.Children.Add(LibraryCard(item));
        EmptyLibrary.IsVisible = _library.Items.Count == 0;
    }

    private Control LibraryCard(LibraryItem item)
    {
        using var stream = new MemoryStream(item.Image.Png);
        var thumbnail = Bitmap.DecodeToWidth(stream, Math.Min(400, item.Image.PixelWidth));
        _thumbnails.Add(thumbnail);

        var place = new Button
        {
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Content = new Border
            {
                Background = Brushes.White,
                BorderBrush = (IBrush)this.FindResource("Line")!,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Height = 92,
                Padding = new Thickness(12),
                Child = new Image { Source = thumbnail, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly },
            },
        };
        ToolTip.SetTip(place, "Click, then click the page where it should go");
        AutomationProperties.SetName(place, "Place " + item.Image.Name);
        place.Click += async (_, _) =>
        {
            if (Document.Session is null) await MessageDialog.ShowAsync(this, "Open a PDF first", "Then choose this image again and click the page where it should go.");
            else Document.StartPlacing(item);
        };

        var rename = new MenuItem { Header = "Rename…" };
        rename.Click += async (_, _) =>
        {
            if (await MessageDialog.AskTextAsync(this, "Rename image", "Name", item.Image.Name) is not { } name) return;
            _library.Rename(item.Image.Id, name);
            ShowLibrary();
        };
        var remove = new MenuItem { Header = "Delete from library…" };
        remove.Click += async (_, _) =>
        {
            if (await MessageDialog.ShowAsync(this, $"Delete “{item.Image.Name}”?", "It is removed from your library. PDFs that already use it do not change.", "Delete", "Cancel") != 0) return;
            _library.Remove(item.Image.Id);
            if (Document.Placing?.Image.Id == item.Image.Id) Document.StopPlacing();
            ShowLibrary();
        };
        var more = new Button
        {
            Classes = { "tool" },
            Height = 28,
            MinWidth = 32,
            Padding = new Thickness(6, 0),
            Content = new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Data = (Geometry)this.FindResource("IconMore")!, StrokeThickness = 2.6 },
            Flyout = new MenuFlyout { Items = { rename, remove }, Placement = PlacementMode.BottomEdgeAlignedRight },
        };
        AutomationProperties.SetName(more, "Options for " + item.Image.Name);
        Grid.SetColumn(more, 1);
        var name = new TextBlock
        {
            Text = item.Image.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0),
        };
        return new StackPanel { Children = { place, new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { name, more } } } };
    }

    // ---- View

    private void FitWidth()
    {
        if (Document.Session is null) return;
        ChangeZoom(Math.Min(2, Document.ZoomToFitWidth(Scroller.Bounds.Width - 18)), new Point(0, 0));
        _fitWidth = true;
    }

    private void ZoomBy(double factor) => ChangeZoom(Document.Zoom * factor, new Point(Scroller.Bounds.Width / 2, Scroller.Bounds.Height / 2));

    /// <summary>Changes the zoom while keeping what is at <paramref name="anchor"/> in the window where it is.</summary>
    private void ChangeZoom(double zoom, Point anchor)
    {
        if (Document.Session is null) return;
        _fitWidth = false;
        var page = Document.PageAt(Scroller.Offset.Y + anchor.Y);
        var before = Document.PageRect(page);
        var x = (Scroller.Offset.X + anchor.X - before.X) / before.Width;
        var y = (Scroller.Offset.Y + anchor.Y - before.Y) / before.Height;
        Document.SetZoom(zoom);
        Scroller.UpdateLayout();
        var after = Document.PageRect(page);
        Scroller.Offset = new Vector(Math.Max(0, after.X + x * after.Width - anchor.X), Math.Max(0, after.Y + y * after.Height - anchor.Y));
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        ChangeZoom(Document.Zoom * Math.Pow(1.15, e.Delta.Y), e.GetPosition(Scroller));
        e.Handled = true;
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (e.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
        {
            Action? action = e.Key switch
            {
                Key.O => async () => await ChooseDocumentAsync(),
                Key.S => async () => await SaveAsync(shift),
                Key.V when !shift && !PageBox.IsFocused => async () => await PasteAsync(),
                Key.D when !shift => Document.DuplicateSelected,
                Key.G => async () => await PlaceSignatureAsync(),
                Key.Z when !shift && !PageBox.IsFocused => () => Document.Session?.Undo(),
                Key.Y or Key.Z => () => Document.Session?.Redo(),
                Key.OemPlus or Key.Add => () => ZoomBy(1.2),
                Key.OemMinus or Key.Subtract => () => ZoomBy(1 / 1.2),
                Key.D0 or Key.NumPad0 => FitWidth,
                _ => null,
            };
            if (action is null) return;
            e.Handled = true;
            action();
        }
        else if (e.Key == Key.Escape && Document.Placing is not null)
        {
            Document.StopPlacing(); // Works wherever the focus is.
            e.Handled = true;
        }
    }

    private void UpdateState()
    {
        var session = Document.Session;
        var open = session is not null;
        Welcome.IsVisible = !open;
        SaveButton.IsEnabled = open && session!.IsDirty && !_saving;
        SaveAsButton.IsEnabled = open && !_saving;
        SelectionPanel.IsVisible = Document.Selected is not null;
        EveryPageButton.IsVisible = session?.Pdf.Pages.Count > 1;
        UndoButton.IsEnabled = session?.CanUndo == true;
        RedoButton.IsEnabled = session?.CanRedo == true;
        ZoomInButton.IsEnabled = ZoomOutButton.IsEnabled = FitButton.IsEnabled = open;
        SignButton.IsEnabled = session?.Pdf.MayModify == true;
        ZoomLabel.Text = open ? $"{Document.Zoom * 100:0}%" : "";
        Title = open ? $"{(session!.IsDirty ? "• " : "")}{Path.GetFileName(session.OutputPath ?? session.SourcePath)} - Paperwright" : "Paperwright";
        StatusText.Text = !open ? "No document open"
            : _saving ? "Saving…"
            : Document.Placing is { } placing ? $"Click the page to place “{placing.Image.Name}”. Press Esc to cancel."
            : session!.OutputPath is { } saved && !session.IsDirty ? $"Saved to {saved}"
            : Document.Selected is not null ? "Drag to move, drag a corner to resize, use the arrow keys for small steps, or press Delete to remove it."
            : session!.SourcePath;
        UpdatePageNumber();
    }

    private int CurrentPage => Document.PageAt(Scroller.Offset.Y + Scroller.Bounds.Height / 2);

    private void UpdatePageNumber()
    {
        PagePanel.IsVisible = Document.Session is not null;
        if (Document.Session is not { } session) return;
        PageCount.Text = $"of {session.Pdf.Pages.Count}";
        if (!PageBox.IsFocused) PageBox.Text = (CurrentPage + 1).ToString();
    }

    private void OnPageBoxKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || Document.Session is not { } session) return;
        if (e.Key == Key.Enter && int.TryParse(PageBox.Text, out var number))
        {
            var page = Math.Clamp(number, 1, session.Pdf.Pages.Count) - 1;
            Scroller.Offset = new Vector(Scroller.Offset.X, Math.Max(0, Document.PageTop(page) - 12));
        }
        e.Handled = true;
        Document.Focus();
        UpdatePageNumber();
    }

    // ---- The selected image

    private void RepeatOnEveryPage()
    {
        var added = Document.RepeatSelectedOnEveryPage();
        Document.Focus();
        StatusText.Text = added switch
        {
            0 => "It is already on every page.",
            1 => "Added to 1 more page. Undo removes it.",
            _ => $"Added to {added} more pages. Undo removes them all.",
        };
    }

    private MenuFlyout SelectionMenu()
    {
        var everyPage = new MenuItem { Header = "Put on every page", IsEnabled = Document.Session!.Pdf.Pages.Count > 1 };
        everyPage.Click += (_, _) => RepeatOnEveryPage();
        var duplicate = new MenuItem { Header = "Duplicate", InputGesture = new KeyGesture(Key.D, KeyModifiers.Control) };
        duplicate.Click += (_, _) => Document.DuplicateSelected();
        var remove = new MenuItem { Header = "Remove", InputGesture = new KeyGesture(Key.Delete) };
        remove.Click += (_, _) => Document.DeleteSelected();
        return new MenuFlyout { Items = { everyPage, duplicate, remove } };
    }

    // ---- Recent files

    private MenuFlyout RecentMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var file in _recent.Files)
        {
            // A TextBlock, because plain text headers treat "_" as a keyboard hint.
            var item = new MenuItem { Header = new TextBlock { Text = Path.GetFileName(file) } };
            ToolTip.SetTip(item, file);
            item.Click += async (_, _) => await OpenRecentAsync(file);
            menu.Items.Add(item);
        }
        if (_recent.Files.Count == 0) menu.Items.Add(new MenuItem { Header = "No recent PDFs", IsEnabled = false });
        else
        {
            var clear = new MenuItem { Header = "Clear this list" };
            clear.Click += (_, _) => { _recent.Clear(); ShowRecent(); };
            menu.Items.Add(new Separator());
            menu.Items.Add(clear);
        }
        return menu;
    }

    private void ShowRecent()
    {
        RecentPanel.Children.Clear();
        if (_recent.Files.Count == 0) return;
        RecentPanel.Children.Add(new TextBlock { Text = "Recent", FontWeight = FontWeight.SemiBold, Margin = new Thickness(10, 0, 0, 4) });
        foreach (var file in _recent.Files.Take(5))
        {
            var text = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = Path.GetFileName(file), TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = Path.GetDirectoryName(file), TextTrimming = TextTrimming.PathSegmentEllipsis, FontSize = 12, Foreground = (IBrush)this.FindResource("Muted")! },
                },
            };
            var button = new Button
            {
                Classes = { "tool" },
                Height = 48,
                Padding = new Thickness(10, 0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Content = text,
            };
            AutomationProperties.SetName(button, "Open " + Path.GetFileName(file));
            button.Click += async (_, _) => await OpenRecentAsync(file);
            RecentPanel.Children.Add(button);
        }
    }

    private async Task OpenRecentAsync(string file)
    {
        if (File.Exists(file))
        {
            await OpenDocumentAsync(file);
            return;
        }
        _recent.Remove(file);
        ShowRecent();
        await MessageDialog.ShowAsync(this, "This PDF is no longer there", $"{file}\n\nIt may have been moved, renamed or deleted.");
    }
}
