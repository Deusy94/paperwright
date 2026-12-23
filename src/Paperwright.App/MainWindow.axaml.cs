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
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".heic", ".heif"];
    private static readonly FilePickerFileType ImageType = new("Images") { Patterns = [.. ImageExtensions.Select(e => "*" + e)], MimeTypes = ["image/*"] };

    private readonly ImageLibrary _library;
    private readonly RecentFiles _recent;
    private readonly string? _recoveryFolder;
    private readonly Recovery? _recovery;
    private readonly List<Bitmap> _thumbnails = [];
    private bool _fitWidth = true, _closing, _saving, _printing, _showingError;

    public MainWindow() : this(new ImageLibrary(ImageLibrary.DefaultFolder), new RecentFiles(RecentFiles.DefaultPath)) { } // For the XAML previewer.

    /// <param name="recoveryFolder">Where to note unsaved work, or null not to.</param>
    public MainWindow(ImageLibrary library, RecentFiles recent, string? recoveryFolder = null)
    {
        _recoveryFolder = recoveryFolder;
        _recovery = recoveryFolder is null ? null : new Recovery(recoveryFolder);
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
        PrintButton.Click += async (_, _) => await PrintAsync();
        TextButton.Click += (_, _) => Document.StartPlacingText();
        DateButton.Click += (_, _) => Document.StartPlacingDate();
        TickButton.Click += (_, _) => Document.StartPlacingMark(MarkKind.Tick);
        CrossButton.Click += (_, _) => Document.StartPlacingMark(MarkKind.Cross);
        SmallerButton.Click += (_, _) => ChangeTextSize(-1);
        LargerButton.Click += (_, _) => ChangeTextSize(1);
        foreach (var (name, colour) in ((string, Ink)[])[("Black", Ink.Black), ("Blue", Ink.BlueInk), ("Red", Ink.RedInk)])
        {
            var swatch = new Button { Classes = { "swatch" }, Tag = colour, Content = new Border { Background = DocumentView.ToBrush(colour), CornerRadius = new CornerRadius(9) } };
            ToolTip.SetTip(swatch, name);
            AutomationProperties.SetName(swatch, name);
            swatch.Click += (_, _) => { Document.SetColour(colour); Document.Focus(); };
            Swatches.Children.Add(swatch);
        }
        SignButton.Click += async (_, _) => await PlaceSignatureAsync();
        AddImageButton.Click += async (_, _) => await ChooseImageAsync();
        LibraryButton.Click += (_, _) => LibraryMenu().ShowAt(LibraryButton);
        UnlockButton.Click += async (_, _) => await UnlockAsync();
        // Another window may have changed the library meanwhile.
        Activated += (_, _) => { if (_library.Reload()) ShowLibrary(); };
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
        Document.CharactersMissing += missing => ShowNotice($"Paperwright cannot write these characters, so they were left out: {missing}");
        Document.FieldFailed += message => ShowNotice(message);
        Document.FieldEntered += field =>
        {
            if (field.IsCalculated) ShowNotice("This form normally works out this value by itself. Paperwright does not do that, so please check the totals.");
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
        Closed += (_, _) => _recovery?.Dispose();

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
        session.Changed += () => _recovery?.Update(session);
        _recovery?.Update(session); // The work on the previous document was saved or given up.
        Document.Load(session);
        previous?.Dispose();
        Scroller.Offset = default;
        FitWidth();
        Document.Focus();
        var notice = !session.Pdf.MayModify
                ? session.Pdf.MayFill ? "The author of this PDF does not allow changes to it, except filling in its form." : "The author of this PDF does not allow changes to it, so you can read it here but not sign it."
            : session.Pdf.HasDigitalSignature ? "This PDF already has a certificate-based digital signature. Other programs may report it as changed if you add something."
            : session.Pdf.HasUnsupportedForm ? "This form uses a format (XFA) that only Adobe programs show in full. It cannot be filled in here."
            : null;
        if (notice is null) Notice.IsVisible = false;
        else ShowNotice(notice);
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        Notice.IsVisible = true;
    }

    /// <returns>True when the document was saved.</returns>
    private async Task<bool> SaveAsync(bool chooseName)
    {
        Document.FinishEditing();
        if (Document.Session is not { } session || _saving) return false;
        var path = session.OutputPath;
        if (chooseName || path is null)
        {
            var folder = await StorageProvider.TryGetFolderFromPathAsync(Path.GetDirectoryName(path ?? session.SourcePath)!);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the PDF",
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
        Document.FinishEditing();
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
        if (_saving || _printing) return false;
        Document.FinishEditing();
        if (Document.Session is not { IsDirty: true } session) return true;
        var answer = await MessageDialog.ShowAsync(this, "Save your changes?",
            $"Your changes to {Path.GetFileName(session.SourcePath)} are not saved yet.", "Save", "Don't save", "Cancel");
        return answer switch { 0 => await SaveAsync(false), 1 => true, _ => false };
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        Document.FinishEditing();
        if (_closing || Document.Session is not { IsDirty: true } && !_saving && !_printing) return;
        e.Cancel = true;
        if (!await ConfirmLeaveAsync()) return;
        _closing = true;
        Close();
    }

    /// <summary>Prints the document as it is on the screen, saved or not.</summary>
    private async Task PrintAsync()
    {
        Document.FinishEditing();
        if (Document.Session is not { Pdf.MayPrint: true } session || _saving || _printing || !OperatingSystem.IsWindows()) return;
        _printing = true;
        UpdateState();
        var done = "";
        try
        {
            using var pdf = session.IsPlain ? null : session.OpenComposed(await session.ComposeAsync());
            using var job = PrintJob.Ask(TryGetPlatformHandle()?.Handle ?? 0, Path.GetFileName(session.OutputPath ?? session.SourcePath), session.Pdf.Pages.Count);
            if (job is null) return;
            var count = job.PageCount;
            var progress = new Progress<int>(page => { if (_printing) StatusText.Text = $"Printing page {page} of {count}…"; });
            StatusText.Text = "Printing…";
            await Task.Run(() => { if (OperatingSystem.IsWindows()) job.Print(pdf ?? session.Pdf, ((IProgress<int>)progress).Report); });
            done = count == 1 ? "1 page was sent to the printer." : $"{count} pages were sent to the printer.";
        }
        catch (PdfException e) { await MessageDialog.ShowAsync(this, "The PDF could not be printed", e.Message); }
        finally
        {
            _printing = false;
            UpdateState();
            if (done.Length > 0) StatusText.Text = done;
        }
    }

    /// <summary>Offers to put back unsaved work after the app stopped unexpectedly.</summary>
    public async Task OfferRecoveryAsync()
    {
        if (_recoveryFolder is null || Recovery.Take(_recoveryFolder) is not { } work) return;
        int count = work.Items.Length, filled = work.Fields?.Count ?? 0;
        var had = string.Join(" and ", ((string[])[count == 0 ? "" : count == 1 ? "1 item on its pages" : $"{count} items on its pages",
            filled == 0 ? "" : filled == 1 ? "1 filled-in field" : $"{filled} filled-in fields"]).Where(t => t.Length > 0));
        if (await MessageDialog.ShowAsync(this, "Restore your unsaved work?",
            $"Paperwright stopped before {Path.GetFileName(work.Source)} was saved. It had {had}.", "Restore", "Discard") != 0) return;
        await OpenDocumentAsync(work.Source);
        if (Document.Session is not { } session || session.SourcePath != work.Source) return;
        if (work.Items.Any(i => i.ImageId is not null) && !await UnlockAsync()) return;
        var images = _library.Items.ToDictionary(i => i.Image.Id, i => i.Image);
        session.Restore(work.Items.Select(i => i.ToPlacement(images.GetValueOrDefault)).OfType<Placement>(), work.Fields);
        var missing = count - session.Placements.Count;
        if (missing > 0) StatusText.Text = $"{missing} of {count} images are no longer in the library and could not be put back.";
    }

    public async void ShowUnexpectedError(Exception error)
    {
        if (_showingError || !IsVisible) return;
        _showingError = true;
        try
        {
            await MessageDialog.ShowAsync(this, "Something went wrong",
                $"{error.Message}\n\nYou can carry on, but save your work soon. Details are in {ErrorLog.Path}.");
        }
        catch (InvalidOperationException) { } // The window is closing.
        finally { _showingError = false; }
    }

    // ---- Library

    /// <returns>True when the library can be used.</returns>
    private async Task<bool> UnlockAsync()
    {
        var message = "Enter the password of your image library.";
        while (_library.IsLocked)
        {
            if (await MessageDialog.AskPasswordAsync(this, "Unlock your images", message, "Unlock") is not { } password) return false;
            if (!_library.Unlock(password)) message = "That password is not correct.";
        }
        ShowLibrary();
        return true;
    }

    private async Task ProtectAsync()
    {
        const string title = "Protect your images";
        var message = "Choose a password. You will enter it once each time you start Paperwright. If you forget it, the images cannot be recovered.";
        while (true)
        {
            if (await MessageDialog.AskPasswordAsync(this, title, message, "Next") is not { } password) return;
            if (password.Length == 0) { message = "The password cannot be empty. Choose a password."; continue; }
            if (await MessageDialog.AskPasswordAsync(this, title, "Enter the same password again.", "Protect") is not { } repeated) return;
            if (repeated != password) { message = "The two passwords were different. Choose a password."; continue; }
            _library.Protect(password);
            ShowLibrary();
            StatusText.Text = "Your images are now encrypted.";
            return;
        }
    }

    private async Task UnprotectAsync()
    {
        if (!await UnlockAsync()) return;
        if (await MessageDialog.ShowAsync(this, "Remove the password?", "Anyone who can use your Windows account will be able to copy your images.", "Remove password", "Cancel") != 0) return;
        _library.Unprotect();
        ShowLibrary();
    }

    private MenuFlyout LibraryMenu()
    {
        var protect = new MenuItem { Header = _library.IsProtected ? "Remove the password…" : "Protect with a password…" };
        protect.Click += async (_, _) => await (_library.IsProtected ? UnprotectAsync() : ProtectAsync());
        return new MenuFlyout { Items = { protect }, Placement = PlacementMode.BottomEdgeAlignedRight };
    }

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
        if (!await UnlockAsync()) return;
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
        if (!await UnlockAsync()) return;
        if (_library.Items is [var latest, ..]) Document.StartPlacing(latest);
        else await ChooseImageAsync();
    }

    private void ShowLibrary()
    {
        LibraryPanel.Children.Clear();
        foreach (var thumbnail in _thumbnails) thumbnail.Dispose();
        _thumbnails.Clear();
        foreach (var item in _library.Items) LibraryPanel.Children.Add(LibraryCard(item));
        LockedLibrary.IsVisible = _library.IsLocked;
        EmptyLibrary.IsVisible = _library.Items.Count == 0 && !_library.IsLocked;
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
            if (Document.Placing?.Content == item.Image) Document.StopPlacing();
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
            var typing = PageBox.IsFocused || Document.IsTyping; // The text box has its own undo and paste.
            Action? action = e.Key switch
            {
                Key.O => async () => await ChooseDocumentAsync(),
                Key.S => async () => await SaveAsync(shift),
                Key.P when !shift => async () => await PrintAsync(),
                Key.T when !shift => Document.StartPlacingText,
                Key.V when !shift && !typing => async () => await PasteAsync(),
                Key.D when !shift && !typing => Document.DuplicateSelected,
                Key.G => async () => await PlaceSignatureAsync(),
                Key.Z when !shift && !typing => () => Document.Session?.Undo(),
                Key.Y or Key.Z when !typing => () => Document.Session?.Redo(),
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
        PrintButton.IsVisible = OperatingSystem.IsWindows();
        PrintButton.IsEnabled = session?.Pdf.MayPrint == true && !_saving && !_printing;
        SelectionPanel.IsVisible = Document.Selected is not null;
        SelectionTitle.Text = Document.Selected?.Content switch { StampText => "Selected text", StampMark => "Selected mark", _ => "Selected image" };
        var style = Document.Style;
        StylePanel.IsVisible = style is not null;
        SizePanel.IsVisible = style?.Size is not null;
        SizeLabel.Text = $"{style?.Size:0.#} pt";
        foreach (var swatch in Swatches.Children) swatch.Classes.Set("chosen", swatch.Tag is Ink colour && colour == style?.Colour);
        EveryPageButton.IsVisible = session?.Pdf.Pages.Count > 1;
        UndoButton.IsEnabled = session?.CanUndo == true;
        RedoButton.IsEnabled = session?.CanRedo == true;
        ZoomInButton.IsEnabled = ZoomOutButton.IsEnabled = FitButton.IsEnabled = open;
        SignButton.IsEnabled = TextButton.IsEnabled = DateButton.IsEnabled = TickButton.IsEnabled = CrossButton.IsEnabled = session?.Pdf.MayModify == true;
        ZoomLabel.Text = open ? $"{Document.Zoom * 100:0}%" : "";
        Title = open ? $"{(session!.IsDirty ? "• " : "")}{Path.GetFileName(session.OutputPath ?? session.SourcePath)} - Paperwright" : "Paperwright";
        StatusText.Text = !open ? "No document open"
            : _saving ? "Saving…"
            : Document.IsTyping ? "Type, then click elsewhere to finish. Tab goes to the next form field, Esc cancels."
            : Document.Placing is { } placing ? placing.Content switch
            {
                null => "Click the page where the text should start. Press Esc to cancel.",
                StampMark => $"Click every box that needs {placing.Name}. Press Esc when you are done.",
                StampText => $"Click the page to place {placing.Name}. Press Esc to cancel.",
                _ => $"Click the page to place “{placing.Name}”. Press Esc to cancel.",
            }
            : session!.OutputPath is { } saved && !session.IsDirty ? $"Saved to {saved}"
            : Document.Selected is { Content: StampText } ? "Double-click to change the text. Drag to move, a corner to resize, or the round handle to turn. Delete removes."
            : Document.Selected is not null ? "Drag to move, a corner to resize, or the round handle to turn. Arrow keys move in small steps, Delete removes."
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

    // ---- What is selected

    private void ChangeTextSize(int step)
    {
        if (Document.Style?.Size is not { } size) return;
        Document.SetTextSize(step > 0 ? Math.Floor(size) + 1 : Math.Ceiling(size) - 1);
        Document.Focus();
    }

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
        var turn = new MenuItem { Header = "Turn right" };
        turn.Click += (_, _) => Document.TurnSelected(Document.Selected!.Angle + 90);
        var straighten = new MenuItem { Header = "Straighten", IsEnabled = Document.Selected!.Angle != 0 };
        straighten.Click += (_, _) => Document.TurnSelected(0);
        return new MenuFlyout { Items = { everyPage, duplicate, turn, straighten, remove } };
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
