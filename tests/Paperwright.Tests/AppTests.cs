using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Paperwright.App;
using Paperwright.Core;
using Paperwright.Tests;
using SkiaSharp;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace Paperwright.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Drives the real windows with a simulated mouse and keyboard.</summary>
public sealed class AppTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("paperwright").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private MainWindow NewWindow(string library) => new(new ImageLibrary(library), new RecentFiles(Path.Combine(_folder, "recent.json")),
        certificates: new CertificateList(Path.Combine(_folder, "certificates")));

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("Timed out.");
    }

    /// <summary>Set PAPERWRIGHT_SHOTS to a folder to keep pictures of each step.</summary>
    private static async Task Shot(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("PAPERWRIGHT_SHOTS") is not { } folder) return;
        for (var i = 0; i < 25; i++) { window.CaptureRenderedFrame(); Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
        window.CaptureRenderedFrame()!.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private static T Get<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    private static void Click(Window window, Point at)
    {
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, Control control)
    {
        Dispatcher.UIThread.RunJobs(); // It may still have to move to its place.
        Click(window, control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value);
    }

    private static void DragMouse(Window window, Point from, Point to)
    {
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + (to - from) / 2);
        window.MouseMove(to);
        window.MouseUp(to, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Add_a_signature_once_and_sign_two_documents()
    {
        var photo = Path.Combine(_folder, "My signature.jpg");
        File.WriteAllBytes(photo, Samples.PhotoOfSignature());
        var library = Path.Combine(_folder, "library");
        var window = NewWindow(library);
        window.Show();
        await Shot(window, "1-welcome");
        var view = Get<DocumentView>(window, "Document");

        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, view.Session!.Pdf.Pages.Count);

        // Add it through the import window.
        var importing = window.ImportImageAsync(photo);
        await Until(() => window.OwnedWindows.Count == 1);
        var dialog = (ImportDialog)window.OwnedWindows[0];
        await Until(() => Get<Button>(dialog, "AddButton").IsEnabled);
        Assert.True(Get<CheckBox>(dialog, "ClearPaper").IsChecked);
        Assert.Equal("My signature", dialog.ImageName);
        await Shot(dialog, "2-import");
        Click(dialog, Get<Button>(dialog, "AddButton"));
        await importing;
        Assert.NotNull(view.Placing);

        // Click the page to place it.
        Point OnPage(int page, double x, double y)
        {
            var rect = view.PageRect(page);
            var scale = rect.Width / view.Session!.Pages[page].Width;
            return view.TranslatePoint(new Point(rect.X + x * scale, rect.Y + y * scale), window)!.Value;
        }
        window.MouseMove(OnPage(0, 300, 200));
        await Shot(window, "3-placing");
        Click(window, OnPage(0, 300, 200));
        var placed = Assert.Single(view.Session.Placements);
        Assert.Null(view.Placing);
        Assert.Equal(300, placed.X + placed.Width / 2, 0);
        Assert.Equal(200, placed.Y + placed.Height / 2, 0);
        Assert.Equal(ImageLibrary.DefaultWidth, placed.Width, 3);

        // Move it, make it larger, nudge it.
        DragMouse(window, OnPage(0, 300, 200), OnPage(0, 350, 260));
        var moved = view.Session.Placements[0];
        Assert.Equal(placed.X + 50, moved.X, 0);
        Assert.Equal(placed.Y + 60, moved.Y, 0);
        DragMouse(window, OnPage(0, moved.X + moved.Width, moved.Y + moved.Height), OnPage(0, moved.X + 180, moved.Y + 40));
        var resized = view.Session.Placements[0];
        Assert.Equal(180, resized.Width, 0);
        Assert.Equal(moved.X, resized.X, 3);
        Assert.Equal(moved.Width / moved.Height, resized.Width / resized.Height, 3);
        window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        Assert.Equal(resized.X + 1, view.Session.Placements[0].X, 3);
        await Shot(window, "4-placed");

        // Delete and undo.
        window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        Assert.Empty(view.Session.Placements);
        window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
        var final = Assert.Single(view.Session.Placements);

        var output = Path.Combine(_folder, "signed.pdf");
        Assert.True(await window.SaveToAsync(output));
        Assert.False(view.Session.IsDirty);
        AssertInk(output, final);
        window.Close();

        // Start again: the signature is in the library, at the size used last, and needs one click.
        window = NewWindow(library);
        window.Show();
        view = Get<DocumentView>(window, "Document");
        await window.OpenDocumentAsync(Samples.Path("rotated.pdf"));
        Dispatcher.UIThread.RunJobs();
        Click(window, Get<Button>(window, "SignButton"));
        Assert.Equal("My signature", view.Placing?.Name);
        Click(window, OnPage(0, 200, 100));
        Assert.Equal(180, view.Session!.Placements[0].Width, 0);
        output = Path.Combine(_folder, "second.pdf");
        Assert.True(await window.SaveToAsync(output));
        AssertInk(output, view.Session.Placements[0]);
        window.Close();
    }

    private static void AssertInk(string path, Placement p)
    {
        using var pdf = new PdfFile(File.ReadAllBytes(path));
        using var page = Samples.Render(pdf, p.Page, 2);
        var ink = 0;
        for (var y = (int)(p.Y * 2); y < (p.Y + p.Height) * 2; y++)
        for (var x = (int)(p.X * 2); x < (p.X + p.Width) * 2; x++)
            if (page.GetPixel(x, y) is var c && c.Blue > c.Red + 50) ink++;
        Assert.True(ink > 300, $"{ink} ink pixels");
    }

    [AvaloniaFact]
    public async Task Closing_with_unsaved_changes_asks_first()
    {
        var window = NewWindow(_folder);
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Get<DocumentView>(window, "Document").Session!.Add(new Placement(Guid.NewGuid(), 0, 10, 10, 80, 40, Samples.Quarters()));
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        await Until(() => window.OwnedWindows.Count == 1);
        await Shot(window.OwnedWindows[0], "5-unsaved");
        window.OwnedWindows[0].Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(closed);

        window.Close();
        await Until(() => window.OwnedWindows.Count == 1);
        ((MessageDialog)window.OwnedWindows[0]).Close(1);
        await Until(() => closed);
    }

    [AvaloniaFact]
    public async Task Zooming_keeps_the_point_under_the_mouse()
    {
        var window = NewWindow(_folder);
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Dispatcher.UIThread.RunJobs();
        var view = Get<DocumentView>(window, "Document");
        var scroller = Get<ScrollViewer>(window, "Scroller");
        scroller.Offset = new Vector(0, view.PageTop(1) + 100);
        Dispatcher.UIThread.RunJobs();
        var mouse = scroller.TranslatePoint(new Point(400, 300), window)!.Value;
        (double, double) Under()
        {
            var at = window.TranslatePoint(mouse, view)!.Value;
            var rect = view.PageRect(1);
            return ((at.X - rect.X) / rect.Width, (at.Y - rect.Y) / rect.Height);
        }
        var before = Under();
        for (var i = 0; i < 4; i++) window.MouseWheel(mouse, new Vector(0, 1), RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        Assert.True(view.Zoom > 1.5);
        var after = Under();
        Assert.Equal(before.Item1, after.Item1, 2);
        Assert.Equal(before.Item2, after.Item2, 2);
        await Shot(window, "6-zoomed");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Restricted_document_can_be_read_but_not_signed()
    {
        var window = NewWindow(_folder);
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("restricted.pdf"));
        Dispatcher.UIThread.RunJobs();
        Assert.False(Get<Button>(window, "SignButton").IsEnabled);
        Assert.True(Get<Border>(window, "Notice").IsVisible);
        await Shot(window, "7-restricted");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Selected_image_is_put_on_every_page_and_undone_in_one_step()
    {
        var window = NewWindow(_folder);
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Dispatcher.UIThread.RunJobs();
        var view = Get<DocumentView>(window, "Document");
        Assert.False(Get<StackPanel>(window, "SelectionPanel").IsVisible);
        view.Session!.Add(new Placement(Guid.NewGuid(), 0, 300, 150, 120, 60, Samples.Quarters()));
        Dispatcher.UIThread.RunJobs();
        var rect = view.ToView(view.Session.Placements[0]);
        Click(window, view.TranslatePoint(rect.Center, window)!.Value);
        Assert.True(Get<StackPanel>(window, "SelectionPanel").IsVisible);
        await Shot(window, "8-selected");

        Click(window, Get<Button>(window, "EveryPageButton"));
        Assert.Equal([0, 1, 2], view.Session.Placements.Select(p => p.Page));
        Click(window, Get<Button>(window, "EveryPageButton"));
        Assert.Equal(3, view.Session.Placements.Count);
        window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
        Assert.Single(view.Session.Placements);

        window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, null);
        Assert.Equal(2, view.Session.Placements.Count);
        Assert.Equal(view.Session.Placements[1], view.Selected);
        Click(window, Get<Button>(window, "RemoveButton"));
        Assert.Equal(300, Assert.Single(view.Session.Placements).X);
    }

    [AvaloniaFact]
    public async Task Round_handle_turns_the_image_and_it_can_be_resized_and_moved_while_turned()
    {
        var window = NewWindow(_folder);
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Dispatcher.UIThread.RunJobs();
        var view = Get<DocumentView>(window, "Document");
        view.Session!.Add(new Placement(Guid.NewGuid(), 0, 250, 200, 120, 60, Samples.Quarters()));
        Dispatcher.UIThread.RunJobs();
        Point InWindow(Point p) => view.TranslatePoint(p, window)!.Value;
        var rect = view.ToView(view.Session.Placements[0]);
        Click(window, InWindow(rect.Center));
        var handle = new Point(rect.Center.X, rect.Top - 26);
        DragMouse(window, InWindow(handle), InWindow(new Point(rect.Center.X + 100, rect.Center.Y - 100)));
        var turned = view.Session.Placements[0];
        Assert.Equal(45, turned.Angle, 1);
        await Shot(window, "10-turned");

        // The corner follows the mouse.
        var scale = rect.Width / 120;
        Point OnView((double X, double Y) p) => new(rect.X + (p.X - 250) * scale, rect.Y + (p.Y - 200) * scale);
        DragMouse(window, InWindow(OnView(turned.PointAt(1, 1))), InWindow(OnView(turned.PointAt(1.5, 1.5))));
        var larger = view.Session.Placements[0];
        Assert.Equal(180, larger.Width, 0);
        Assert.Equal(turned.PointAt(0, 0).X, larger.PointAt(0, 0).X, 3);
        DragMouse(window, InWindow(OnView((larger.CentreX, larger.CentreY))), InWindow(OnView((larger.CentreX + 30, larger.CentreY + 40))));
        var moved = view.Session.Placements[0];
        Assert.Equal((45, larger.CentreX + 30), (moved.Angle, moved.CentreX), (a, b) => Math.Abs(a.Item1 - b.Item1) < 0.1 && Math.Abs(a.Item2 - b.Item2) < 0.5);
        view.TurnSelected(0);
        Assert.Equal(0, view.Session.Placements[0].Angle);
        view.Session.Undo();
        Assert.Equal(moved, view.Session.Placements[0]);
    }

    private static Point OnPage(Window window, int page, double x, double y)
    {
        var view = Get<DocumentView>(window, "Document");
        var rect = view.PageRect(page);
        var scale = rect.Width / view.Session!.Pages[page].Width;
        return view.TranslatePoint(new Point(rect.X + x * scale, rect.Y + y * scale), window)!.Value;
    }

    private static void Press(Window window, Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physical, null);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Write_text_a_date_and_ticks()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Dispatcher.UIThread.RunJobs();
        var view = Get<DocumentView>(window, "Document");

        Click(window, Get<Button>(window, "TextButton"));
        Click(window, OnPage(window, 0, 200, 300));
        Assert.True(view.IsTyping);
        window.KeyTextInput("Milano è 漢");
        await Shot(window, "20-typing");
        Click(window, OnPage(window, 0, 500, 380)); // Clicking elsewhere keeps it.
        var text = Assert.Single(view.Session!.Placements);
        Assert.Equal(new StampText("Milano è", Ink.Black), text.Content);
        Assert.Equal((200, 300, 11), (Math.Round(text.X), Math.Round(text.CentreY), Math.Round(text.FontSize!.Value, 3)));
        Assert.Contains("漢", Get<TextBlock>(window, "NoticeText").Text);

        // Change its size and colour, and then the words.
        Click(window, OnPage(window, 0, 210, 300));
        Assert.True(Get<Control>(window, "StylePanel").IsVisible);
        Click(window, Get<Button>(window, "LargerButton"));
        Click(window, (Button)Get<StackPanel>(window, "Swatches").Children[1]);
        text = view.Session.Placements[0];
        Assert.Equal((12, Ink.BlueInk), (Math.Round(text.FontSize!.Value, 3), ((StampText)text.Content).Colour));
        Click(window, OnPage(window, 0, 210, 300));
        Click(window, OnPage(window, 0, 210, 300));
        Assert.True(view.IsTyping);
        window.KeyTextInput("Roma");
        Press(window, Key.Escape, PhysicalKey.Escape); // Gives up the change.
        Assert.Equal("Milano è", ((StampText)view.Session.Placements[0].Content).Text);
        Press(window, Key.Enter, PhysicalKey.Enter);
        window.KeyTextInput("Roma");
        Press(window, Key.Enter, PhysicalKey.Enter);
        window.KeyTextInput("Italia");
        Press(window, Key.Enter, PhysicalKey.Enter, RawInputModifiers.Control);
        Assert.Equal("Roma\nItalia", ((StampText)view.Session.Placements[0].Content).Text);
        Assert.Equal((text.X, text.Y), (view.Session.Placements[0].X, view.Session.Placements[0].Y));

        Click(window, Get<Button>(window, "DateButton"));
        Click(window, OnPage(window, 0, 400, 300));
        Assert.Equal(DateTime.Today.ToString("d"), ((StampText)view.Session.Placements[1].Content).Text);
        Click(window, Get<Button>(window, "TickButton"));
        Click(window, OnPage(window, 0, 100, 400));
        Click(window, OnPage(window, 0, 100, 430));
        Assert.NotNull(view.Placing);
        await Shot(window, "21-ticks");
        Press(window, Key.Escape, PhysicalKey.Escape);
        Assert.Equal(4, view.Session.Placements.Count);

        // Saving while typing keeps the text too.
        Press(window, Key.T, PhysicalKey.T, RawInputModifiers.Control);
        Click(window, OnPage(window, 0, 100, 60));
        window.KeyTextInput("Last");
        Assert.True(await window.SaveToAsync(Path.Combine(_folder, "text.pdf")));
        Assert.Equal(5, view.Session.Placements.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Fill_in_a_form_with_mouse_and_keyboard()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("fields.pdf"));
        var view = Get<DocumentView>(window, "Document");
        async Task Drawn() { for (var i = 0; i < 30; i++) { window.CaptureRenderedFrame(); Dispatcher.UIThread.RunJobs(); await Task.Delay(10); } }
        await Drawn();
        await Shot(window, "22-form");

        Click(window, OnPage(window, 0, 200, 99));
        Assert.True(view.IsTyping);
        window.KeyTextInput("Ada Lovelace");
        await Shot(window, "23-field");
        Press(window, Key.Tab, PhysicalKey.Tab);
        window.KeyTextInput("ABCDEFGHIJ"); // No more than 8 fit.
        Press(window, Key.Tab, PhysicalKey.Tab);
        window.KeyTextInput("one");
        Press(window, Key.Enter, PhysicalKey.Enter);
        window.KeyTextInput("two");
        Press(window, Key.Tab, PhysicalKey.Tab);
        Assert.False(view.IsTyping); // At the box to tick.
        Press(window, Key.Space, PhysicalKey.Space);
        await Drawn();
        Click(window, OnPage(window, 0, 187, 309));
        await Drawn();
        var fields = view.Session!.Fields;
        Assert.Equal(("Ada Lovelace", "ABCDEFGH", "one\ntwo"), (fields["Name"].Text, fields["Code"].Text, fields["Notes"].Text));
        Assert.Equal((true, 5), (fields["Agree"].IsOn, fields["Answer"].Index));
        Click(window, OnPage(window, 0, 200, 349)); // A list opens.
        await Shot(window, "24-choices");
        Press(window, Key.Down, PhysicalKey.ArrowDown);
        Press(window, Key.Down, PhysicalKey.ArrowDown);
        Press(window, Key.Enter, PhysicalKey.Enter);
        await Drawn();
        Press(window, Key.Tab, PhysicalKey.Tab);
        Press(window, Key.Tab, PhysicalKey.Tab); // Below the window, so it scrolls there.
        Assert.True(view.IsTyping);
        Assert.Contains("works out this value", Get<TextBlock>(window, "NoticeText").Text);
        Press(window, Key.Escape, PhysicalKey.Escape);
        await Drawn();
        await Shot(window, "25-filled");

        // Clicking a box again clears it, and undo brings it back.
        Click(window, OnPage(window, 0, 147, 269));
        Assert.False(view.Session.Fields.ContainsKey("Agree"));
        Press(window, Key.Z, PhysicalKey.Z, RawInputModifiers.Control);
        Assert.True(view.Session.Fields["Agree"].IsOn);

        var output = Path.Combine(_folder, "filled.pdf");
        Assert.True(await window.SaveToAsync(output));
        using var saved = new PdfFile(File.ReadAllBytes(output));
        Assert.Equal(["Ada Lovelace", "ABCDEFGH", "one\ntwo"], saved.FieldsOn(0).Take(3).Select(f => f.Text));
        Assert.Equal("Austria", saved.FieldsOn(0)[6].Text);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Choose_what_to_print_on_linux()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Needs Linux. On Windows the system's own print dialog is used.");
        var owner = NewWindow(Path.Combine(_folder, "library"));
        owner.Show();
        var window = new PrintWindow([new CupsPrinter("office", "Office printer", true), new CupsPrinter("home", "Home", false)], 12);
        var result = window.ShowDialog<PrintChoice?>(owner);
        await Shot(window, "36-print");
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        var choice = await result;
        Assert.Equal(("office", 0, 11, 1, Sides.One), (choice!.Printer.Name, choice.FirstPage, choice.LastPage, choice.Copies, choice.Sides));
        owner.Close();
    }

    [AvaloniaFact]
    public async Task Move_turn_remove_and_add_pages()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        var view = Get<DocumentView>(window, "Document");
        var strip = Get<PageStrip>(window, "Pages");
        var session = view.Session!;
        async Task Drawn() { for (var i = 0; i < 30; i++) { window.CaptureRenderedFrame(); Dispatcher.UIThread.RunJobs(); await Task.Delay(10); } }
        int[] Order() => [.. session.Arrangement.Select(p => p.Number)];
        Point OnStrip(double page) => strip.TranslatePoint(new Point(80, 4 + page * 182), window)!.Value;

        session.Add(new Placement(Guid.NewGuid(), 0, 100, 300, 160, 80, Samples.Quarters()));
        Press(window, Key.F4, PhysicalKey.F4);
        await Drawn();
        Assert.Equal([0], strip.Selected);
        await Shot(window, "30-pages");

        // Drag the first page to the end.
        window.MouseMove(OnStrip(0.5));
        window.MouseDown(OnStrip(0.5), MouseButton.Left);
        window.MouseMove(OnStrip(1.5));
        window.MouseMove(OnStrip(3));
        await Shot(window, "31-dragging");
        window.MouseUp(OnStrip(3), MouseButton.Left);
        await Drawn();
        Assert.Equal([1, 2, 0], Order());
        Assert.Equal([2], strip.Selected);
        Assert.Equal(2, session.Placements[0].Page);

        Click(window, Get<Button>(window, "TurnRightButton"));
        Assert.Equal(1, session.Arrangement[2].Turns);
        await Drawn();
        await Shot(window, "32-turned");

        // A click shows the page and selects it, and Delete removes it.
        Click(window, OnStrip(0.5));
        Assert.Equal([0], strip.Selected);
        Press(window, Key.Delete, PhysicalKey.Delete);
        Assert.Equal([2, 0], Order());
        Press(window, Key.Down, PhysicalKey.ArrowDown, RawInputModifiers.Control);
        Assert.Equal([0, 2], Order());
        Press(window, Key.Z, PhysicalKey.Z, RawInputModifiers.Control);
        Press(window, Key.Z, PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Equal([1, 2, 0], Order());
        Press(window, Key.A, PhysicalKey.A, RawInputModifiers.Control);
        Assert.Equal(3, strip.Selected.Count);
        Assert.False(Get<Button>(window, "DeletePagesButton").IsEnabled); // Not all of them.

        Assert.Equal(5, await window.AddPagesAsync(Samples.Path("rotated.pdf"), 1));
        await Drawn();
        Assert.Equal([1, 2, 3, 4], strip.Selected);
        await Shot(window, "33-added");
        Assert.True(await window.SaveToAsync(Path.Combine(_folder, "arranged.pdf")));
        using (var saved = new PdfFile(File.ReadAllBytes(Path.Combine(_folder, "arranged.pdf")))) Assert.Equal(session.Pages, saved.Pages);

        var pages = Directory.CreateDirectory(Path.Combine(_folder, "pages")).FullName;
        await window.SplitAsync(pages);
        Assert.Equal(["contract-1.pdf", "contract-7.pdf"], Directory.GetFiles(pages).Select(Path.GetFileName).Order().Where((_, i) => i is 0 or 6));
        Assert.Contains("Saved 7 files", Get<TextBlock>(window, "StatusText").Text);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Form_is_filled_in_on_a_page_that_was_turned_and_moved()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("fields.pdf"));
        var view = Get<DocumentView>(window, "Document");
        async Task Drawn() { for (var i = 0; i < 30; i++) { window.CaptureRenderedFrame(); Dispatcher.UIThread.RunJobs(); await Task.Delay(10); } }
        await window.AddPagesAsync(Samples.Path("contract.pdf"), 0);
        view.Session!.TurnPages(new HashSet<int> { 3 }, 1);
        Get<ScrollViewer>(window, "Scroller").Offset = new Vector(0, view.PageTop(3));
        await Drawn();
        var size = view.Session.Pages[3];
        Click(window, OnPage(window, 3, size.Width - 99, 200));
        Assert.True(view.IsTyping);
        window.KeyTextInput("Ada Lovelace");
        await Shot(window, "34-turned-field");
        Press(window, Key.Tab, PhysicalKey.Tab);
        Press(window, Key.Escape, PhysicalKey.Escape);
        await Drawn();
        Assert.Equal((0, "Ada Lovelace"), (view.Session.Fields["Name"].Page, view.Session.Fields["Name"].Text));
        await Shot(window, "35-turned-form");
        Assert.True(await window.SaveToAsync(Path.Combine(_folder, "filled.pdf")));
        using var saved = new PdfFile(File.ReadAllBytes(Path.Combine(_folder, "filled.pdf")));
        Assert.Equal("Ada Lovelace", saved.FieldsOn(3)[0].Text);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Find_copy_highlight_and_comment()
    {
        var preferences = new Preferences(Path.Combine(_folder, "preferences.json")) { Author = "Ada" };
        var window = new MainWindow(new ImageLibrary(Path.Combine(_folder, "library")), new RecentFiles(Path.Combine(_folder, "recent.json")), null, preferences);
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        var view = Get<DocumentView>(window, "Document");
        var session = view.Session!;
        async Task Drawn() { for (var i = 0; i < 30; i++) { window.CaptureRenderedFrame(); Dispatcher.UIThread.RunJobs(); await Task.Delay(10); } }
        async Task<string?> Copied()
        {
            Press(window, Key.C, PhysicalKey.C, RawInputModifiers.Control);
            await Until(() => Get<TextBlock>(window, "StatusText").Text == "Copied.");
            return await window.Clipboard!.TryGetTextAsync();
        }
        await Drawn();
        Box Line(int page, string text)
        {
            var there = session.Pdf.TextOn(page);
            var (start, end) = there.Find(PageText.Fold(text))[0];
            return there.Lines(start, end)[0];
        }

        // Find.
        Press(window, Key.F, PhysicalKey.F, RawInputModifiers.Control);
        window.KeyTextInput("SAMPLE");
        var result = Get<TextBlock>(window, "FindResult");
        await Until(() => result.Text?.StartsWith("1 of ") == true && !result.Text.EndsWith('…'));
        await Shot(window, "40-find");
        Press(window, Key.Enter, PhysicalKey.Enter);
        Assert.StartsWith("2 of ", result.Text);
        Press(window, Key.F3, PhysicalKey.F3, RawInputModifiers.Shift);
        Press(window, Key.F3, PhysicalKey.F3, RawInputModifiers.Shift);
        Assert.Equal(result.Text!.Split(' ')[0], result.Text.Split(' ')[2]);
        Assert.True(Get<ScrollViewer>(window, "Scroller").Offset.Y > view.PageTop(1));
        window.KeyTextInput("xyz");
        await Until(() => result.Text == "Not found");
        Press(window, Key.Escape, PhysicalKey.Escape);
        Assert.False(Get<Border>(window, "FindBar").IsVisible);
        Get<ScrollViewer>(window, "Scroller").Offset = default;
        await Drawn();

        // Select and copy.
        var title = Line(0, "Service agreement");
        DragMouse(window, OnPage(window, 0, title.X - 25, title.CentreY), OnPage(window, 0, title.Right + 25, title.CentreY));
        await Shot(window, "41-selected");
        Assert.Equal("Service agreement", await Copied());
        Click(window, OnPage(window, 0, 500, 60));
        Assert.False(view.HasMarkedText);
        var word = OnPage(window, 0, Line(0, "agreement").CentreX, title.CentreY);
        Click(window, word);
        Click(window, word);
        Assert.Equal("agreement", await Copied());

        // Highlight it, and undo that.
        Press(window, Key.H, PhysicalKey.H, RawInputModifiers.Control);
        Assert.Equal(("agreement", "Ada"), Assert.Single(session.Placements).Content is StampHighlight h ? (h.Quote, h.Author) : default);
        Press(window, Key.Delete, PhysicalKey.Delete);
        Assert.Empty(session.Placements);
        Press(window, Key.Z, PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Single(session.Placements);
        Press(window, Key.Escape, PhysicalKey.Escape);

        // With the tool on, whatever is selected gets the colour.
        await Drawn();
        Click(window, Get<Button>(window, "HighlightButton"));
        Assert.True(view.IsHighlighting);
        Click(window, Get<StackPanel>(window, "HighlightSwatches").Children[1]);
        var line = Line(0, "1.2  Sample paragraph used");
        DragMouse(window, OnPage(window, 0, line.X + 1, line.CentreY), OnPage(window, 0, line.Right - 1, line.CentreY + 30));
        Assert.Equal((2, 2), (session.Placements.Count, ((StampHighlight)session.Placements[1].Content).Lines.Count - 1));
        Assert.Equal(StampHighlight.Green, ((StampHighlight)session.Placements[1].Content).Colour);
        Assert.Equal(StampHighlight.Green, new Preferences(Path.Combine(_folder, "preferences.json")).Highlight);
        Press(window, Key.Escape, PhysicalKey.Escape);
        Assert.False(view.IsHighlighting);

        // Comment on the first one with a double click, then at a place of its own.
        Click(window, word);
        Assert.Equal(session.Placements[0].Id, view.Selected?.Id);
        await Drawn();
        Click(window, Get<Button>(window, "EditCommentButton"));
        Assert.True(view.IsCommenting);
        window.KeyTextInput("Which one? 漢");
        await Shot(window, "42-commenting");
        Click(window, OnPage(window, 0, 500, 60));
        Assert.Equal("Which one? 漢", ((Remark)session.Placements[0].Content).Comment);
        Click(window, word);
        Click(window, word);
        Assert.True(view.IsCommenting);
        Press(window, Key.Escape, PhysicalKey.Escape);
        Click(window, Get<Button>(window, "CommentButton"));
        Click(window, OnPage(window, 0, 480, 100));
        Assert.True(view.IsCommenting);
        Assert.Equal(2, session.Placements.Count);
        window.KeyTextInput("Please sign by Friday");
        Press(window, Key.Enter, PhysicalKey.Enter, RawInputModifiers.Control);
        Assert.Equal(3, session.Placements.Count);
        Click(window, Get<Button>(window, "CommentButton"));
        Click(window, OnPage(window, 0, 300, 100));
        Press(window, Key.Escape, PhysicalKey.Escape); // Nothing was written.
        Assert.Equal(3, session.Placements.Count);

        // The note can be moved, the highlight cannot.
        DragMouse(window, OnPage(window, 0, 480, 100), OnPage(window, 0, 520, 140));
        Assert.Equal((520, 140), (Math.Round(session.Placements[2].CentreX), Math.Round(session.Placements[2].CentreY)));

        // The list.
        Press(window, Key.F6, PhysicalKey.F6);
        await Drawn();
        var list = Get<ListBox>(window, "CommentsList");
        await Until(() => list.ItemCount == 3);
        await Shot(window, "43-list");
        var path = Path.Combine(_folder, "reviewed.pdf");
        Assert.True(await window.SaveToAsync(path));

        // Opened again they are listed, shown and can be removed.
        await window.OpenDocumentAsync(path);
        await Until(() => list.ItemCount == 3);
        await Drawn();
        Click(window, list.ContainerFromIndex(0)!);
        await Drawn();
        Assert.Equal("Which one? 漢", view.SelectedRemark?.Comment);
        await Shot(window, "44-existing");
        Click(window, Get<Button>(window, "RemoveButton"));
        await Until(() => list.ItemCount == 2);
        await Drawn();
        await Shot(window, "45-removed");
        Assert.True(await window.SaveToAsync(path));
        using (var saved = new PdfFile(File.ReadAllBytes(path))) Assert.Equal(["Highlight", "Note"], saved.RemarksOn(0).Select(r => r.Kind).Order());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Text_is_selected_over_pages_and_the_view_follows()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        var view = Get<DocumentView>(window, "Document");
        var scroller = Get<ScrollViewer>(window, "Scroller");
        for (var i = 0; i < 30; i++) { window.CaptureRenderedFrame(); Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
        window.MouseMove(OnPage(window, 0, 120, 200));
        window.MouseDown(OnPage(window, 0, 120, 200), MouseButton.Left);
        // Far below, because the view moves faster the farther away the mouse is.
        var below = scroller.TranslatePoint(new Point(300, scroller.Bounds.Height + 200), window)!.Value;
        window.MouseMove(below);
        await Until(() => scroller.Offset.Y > view.PageTop(1));
        window.MouseUp(below, MouseButton.Left);
        var stopped = scroller.Offset.Y;
        Assert.True((await view.MarkedTextAsync()).Length > 1000);
        view.Highlight();
        Assert.Equal([0, 1], view.Session!.Placements.Select(p => p.Page));
        view.Session.Undo();
        Assert.Empty(view.Session.Placements);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(stopped, scroller.Offset.Y);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Unsaved_work_is_offered_after_a_crash()
    {
        var library = new ImageLibrary(Path.Combine(_folder, "library"));
        var item = library.Add("Mine", new ImagePreparer(Samples.PhotoOfSignature(600, 400)).Prepare(true));
        library.Protect("secret");
        var source = new FileInfo(Samples.Path("contract.pdf"));
        var work = new Recovery.Work(source.FullName, source.Length, source.LastWriteTimeUtc,
            [new Recovery.Item(0, 100, 300, 160, 80, 30, item.Image.Id), new Recovery.Item(1, 100, 300, 160, 80, 0, "deleted"), new Recovery.Item(2, 50, 50, 40, 11.5, 0, null, "Rome", null, Ink.BlueInk)]);
        File.WriteAllBytes(Path.Combine(_folder, "recovery-1.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(work));

        var window = new MainWindow(new ImageLibrary(Path.Combine(_folder, "library")), new RecentFiles(Path.Combine(_folder, "recent.json")), _folder);
        window.Show();
        await Shot(window, "11-locked");
        var offer = window.OfferRecoveryAsync();
        await Until(() => window.OwnedWindows.Count == 1);
        await Shot(window.OwnedWindows[0], "12-recovery");
        var question = (MessageDialog)window.OwnedWindows[0];
        question.Close(0);
        await Until(() => window.OwnedWindows.Count == 1 && window.OwnedWindows[0] != question);
        var dialog = window.OwnedWindows[0];
        dialog.KeyTextInput("secret");
        dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await offer;
        Dispatcher.UIThread.RunJobs();
        var session = Get<DocumentView>(window, "Document").Session!;
        Assert.Equal(30, session.Placements[0].Angle);
        Assert.Equal([session.Placements[0].Content, new StampText("Rome", Ink.BlueInk)], session.Placements.Select(p => p.Content));
        Assert.True(session.IsDirty);
        Assert.Single(Directory.GetFiles(_folder, "recovery-*")); // Noted again until it is saved.
        Assert.True(await window.SaveToAsync(Path.Combine(_folder, "saved.pdf")));
        Assert.Empty(Directory.GetFiles(_folder, "recovery-*"));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Page_number_box_jumps_to_a_page()
    {
        var window = NewWindow(_folder);
        window.Show();
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Dispatcher.UIThread.RunJobs();
        var box = Get<TextBox>(window, "PageBox");
        Assert.Equal("1", box.Text);
        foreach (var (typed, shown) in ((string, string)[])[("3", "3"), ("99", "3"), ("x", "3"), ("2", "2")])
        {
            box.Focus();
            box.Text = typed;
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(shown, box.Text);
        }
    }

    [AvaloniaFact]
    public async Task Copied_image_is_pasted_into_the_library()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        using var bitmap = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(Samples.PhotoOfSignature(600, 400)));
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DataFormat.Bitmap, bitmap));
        await window.Clipboard!.SetDataAsync(data);
        window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, null);
        await Until(() => window.OwnedWindows.Count == 1);
        var dialog = (ImportDialog)window.OwnedWindows[0];
        await Until(() => Get<Button>(dialog, "AddButton").IsEnabled);
        Assert.True(Get<CheckBox>(dialog, "ClearPaper").IsChecked);
        Click(dialog, Get<Button>(dialog, "AddButton"));
        await Until(() => new ImageLibrary(Path.Combine(_folder, "library")).Items.Count == 1);
    }

    [AvaloniaFact]
    public async Task Recent_files_are_offered_next_time_and_missing_ones_are_dropped()
    {
        var copy = Path.Combine(_folder, "my_contract.pdf");
        File.Copy(Samples.Path("contract.pdf"), copy);
        var window = NewWindow(_folder);
        window.Show();
        await window.OpenDocumentAsync(copy);
        window.Close();

        window = NewWindow(_folder);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        await Shot(window, "9-recent");
        var panel = Get<StackPanel>(window, "RecentPanel");
        var entry = panel.Children.OfType<Button>().Single();
        Click(window, entry);
        await Until(() => Get<DocumentView>(window, "Document").Session is not null);
        window.Close();

        File.Delete(copy);
        window = NewWindow(_folder);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Click(window, Get<StackPanel>(window, "RecentPanel").Children.OfType<Button>().Single());
        await Until(() => window.OwnedWindows.Count == 1);
        Assert.Empty(new RecentFiles(Path.Combine(_folder, "recent.json")).Files);
    }

    // ---- Certificates

    [AvaloniaFact]
    public async Task Make_a_certificate_sign_with_it_and_see_what_changes_later()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        var view = Get<DocumentView>(window, "Document");
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        Dispatcher.UIThread.RunJobs();
        Assert.False(Get<Button>(window, "SignaturesButton").IsVisible);
        view.Session!.Add(new Placement(Guid.NewGuid(), 0, 100, 500, 80, 40, Samples.Quarters()));

        // Nothing to sign with yet.
        Click(window, Get<Button>(window, "CertificateButton"));
        await Until(() => window.OwnedWindows.Count == 1);
        var dialog = (SignDialog)window.OwnedWindows[0];
        await Shot(dialog, "sign-1-empty");
        Assert.False(Get<Button>(dialog, "SignButton").IsEnabled);
        Click(dialog, Get<Button>(dialog, "CreateButton"));
        await Until(() => dialog.OwnedWindows.Count == 1);
        var creating = (CreateCertificateDialog)dialog.OwnedWindows[0];
        var boxes = creating.GetVisualDescendants().OfType<TextBox>().ToList();
        var create = creating.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CreateButton");
        (boxes[0].Text, boxes[1].Text, boxes[2].Text) = ("Ada Rossi", "secret", "different");
        Click(creating, create);
        await Shot(creating, "sign-2-create");
        Assert.True(creating.IsVisible);
        boxes[2].Text = "secret";
        Click(creating, create);
        await Until(() => Get<Button>(dialog, "SignButton").IsEnabled && dialog.IsEnabled);
        await Shot(dialog, "sign-3-ready");

        // A wrong password is told, and the dialog stays.
        Get<TextBox>(dialog, "PasswordBox").Text = "wrong";
        Click(dialog, Get<Button>(dialog, "SignButton"));
        await Until(() => Get<TextBlock>(dialog, "Problem").IsVisible && dialog.IsEnabled);
        Get<CheckBox>(dialog, "ConfirmTime").IsChecked = true;
        Get<TextBox>(dialog, "AddressBox").Text = "no address";
        await Shot(dialog, "sign-4-wrong");
        Get<TextBox>(dialog, "PasswordBox").Text = "secret";
        Click(dialog, Get<Button>(dialog, "SignButton"));
        Assert.Contains("time service", Get<TextBlock>(dialog, "Problem").Text);
        Get<CheckBox>(dialog, "ConfirmTime").IsChecked = false;
        Click(dialog, Get<Button>(dialog, "SignButton"));
        await Until(() => view.Placing is not null);
        Assert.Null(view.Style); // Its look is fixed.
        Click(window, view.TranslatePoint(new Point(view.PageRect(0).X + 200, view.PageRect(0).Y + 200), window)!.Value);
        await Until(() => view.Placing is null);
        Assert.Single(view.Session.Placements); // It is not something to move about.

        // The rest, without the window of the system that asks for a name.
        var path = Path.Combine(_folder, "contract-signed.pdf");
        var certificates = new CertificateList(Path.Combine(_folder, "certificates"));
        using (var identity = certificates.Open(certificates.Items[0], "secret"))
        {
            var text = PdfFile.SignatureText("Ada Rossi", DateTimeOffset.Now);
            var place = Placement.Centred(text, 0, view.Session.Pages[0], 300, 560, text.HeightAt(9) * text.AspectRatio);
            Assert.True(await window.SignToAsync(path, identity, new SigningOptions { Place = place, Reason = "I agree" }));
        }
        Assert.Equal(path, view.Session!.SourcePath);
        Assert.False(view.Session.IsDirty);
        Assert.Equal("contract-signed-2.pdf", view.Session.SignedName);
        Assert.True(Get<Button>(window, "SignaturesButton").IsVisible);
        Assert.Equal("Signed by Ada Rossi. The PDF has not changed since.", Get<TextBlock>(window, "NoticeText").Text);
        await Shot(window, "sign-5-signed");

        Click(window, Get<Button>(window, "NoticeDetails"));
        await Until(() => window.OwnedWindows.Count == 1);
        await Shot(window.OwnedWindows[0], "sign-6-details");
        Assert.Contains(window.OwnedWindows[0].GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "This is your own certificate.");
        window.OwnedWindows[0].Close();

        // A change is announced, and found when the file is opened again.
        view.Session.Add(new Placement(Guid.NewGuid(), 1, 100, 100, 80, 40, Samples.Quarters()));
        Assert.Contains("added after it", Get<TextBlock>(window, "NoticeText").Text);
        var changed = Path.Combine(_folder, "changed.pdf");
        Assert.True(await window.SaveToAsync(changed));
        await window.OpenDocumentAsync(changed);
        Assert.Contains("something was added or changed", Get<TextBlock>(window, "NoticeText").Text);
        Click(window, Get<Button>(window, "SignaturesButton"));
        await Until(() => window.OwnedWindows.Count == 1);
        await Shot(window.OwnedWindows[0], "sign-7-changed");
        window.OwnedWindows[0].Close();
        Dispatcher.UIThread.RunJobs();
        window.Close();
    }

    [AvaloniaFact]
    public async Task Esc_gives_up_a_certificate_signature()
    {
        var window = NewWindow(Path.Combine(_folder, "library"));
        window.Show();
        var view = Get<DocumentView>(window, "Document");
        await window.OpenDocumentAsync(Samples.Path("contract.pdf"));
        var file = Path.Combine(_folder, "own.p12");
        File.WriteAllBytes(file, SignatureTests.Ada);
        var signing = window.SignWithCertificateAsync();
        await Until(() => window.OwnedWindows.Count == 1);
        var dialog = (SignDialog)window.OwnedWindows[0];
        dialog.UseFile(file);
        Get<TextBox>(dialog, "PasswordBox").Text = "secret";
        Click(dialog, Get<Button>(dialog, "SignButton"));
        await Until(() => view.Placing is not null);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Until(() => signing.IsCompleted);
        await signing;
        Assert.False(view.Session!.IsDirty);
        Assert.Equal(file, Assert.Single(new CertificateList(Path.Combine(_folder, "certificates")).Items).Path);
        window.Close();
    }
}
