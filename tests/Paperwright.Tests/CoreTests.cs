using Paperwright.Core;
using SkiaSharp;

namespace Paperwright.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("paperwright").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void Paper_is_removed_from_an_unevenly_lit_photo_and_ink_is_kept()
    {
        var preparer = new ImagePreparer(Samples.PhotoOfSignature());
        Assert.True(preparer.LooksLikeInkOnPaper);
        var result = preparer.Prepare(true);
        // Trimmed to the strokes, which run from about (296, 270) to (935, 525).
        Assert.InRange(result.Width, 620, 680);
        Assert.InRange(result.Height, 220, 300);
        using var bitmap = SKBitmap.Decode(result.Png);
        var pixels = bitmap.Pixels;
        Assert.True(pixels.Count(p => p.Alpha == 0) > pixels.Length * 0.8);
        var ink = pixels.Where(p => p.Alpha > 250).ToList();
        Assert.True(ink.Count > 5000);
        Assert.True(ink.Average(p => p.Blue) > ink.Average(p => p.Red) + 60, "Blue ink stays blue.");
    }

    [Fact]
    public void Image_with_transparency_is_left_alone()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(100, 100, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        bitmap.Erase(SKColors.Transparent);
        for (var i = 30; i < 60; i++) for (var j = 40; j < 50; j++) bitmap.SetPixel(i, j, SKColors.White);
        var preparer = new ImagePreparer(Samples.Encode(bitmap, SKEncodedImageFormat.Png));
        Assert.False(preparer.LooksLikeInkOnPaper);
        var result = preparer.Prepare(false);
        Assert.Equal((34, 14), (result.Width, result.Height));
    }

    [Fact]
    public void Blank_paper_and_broken_files_are_reported()
    {
        using var bitmap = new SKBitmap(200, 100);
        bitmap.Erase(SKColors.White);
        var preparer = new ImagePreparer(Samples.Encode(bitmap, SKEncodedImageFormat.Png));
        Assert.Throws<PdfException>(() => preparer.Prepare(true));
        Assert.Throws<PdfException>(() => new ImagePreparer([1, 2, 3]));
    }

    [Fact]
    public void Library_survives_a_restart()
    {
        var library = new ImageLibrary(_folder);
        var prepared = new ImagePreparer(Samples.PhotoOfSignature(600, 400)).Prepare(true);
        var first = library.Add("Mine", prepared);
        library.Add("Logo", prepared);
        library.Used(first.Image.Id, 200);
        library.Rename(first.Image.Id, "Full signature");

        var reopened = new ImageLibrary(_folder);
        Assert.Equal(["Full signature", "Logo"], reopened.Items.Select(i => i.Image.Name));
        Assert.Equal(200, reopened.Items[0].PlacedWidth);
        Assert.Equal(prepared.Png, reopened.Items[0].Image.Png);

        reopened.Remove(first.Image.Id);
        Assert.Single(new ImageLibrary(_folder).Items);
        Assert.Single(Directory.GetFiles(_folder, "*.png"));
    }

    [Fact]
    public void Two_windows_do_not_lose_each_others_images()
    {
        var prepared = new ImagePreparer(Samples.PhotoOfSignature(600, 400)).Prepare(true);
        var one = new ImageLibrary(_folder);
        var first = one.Add("First", prepared);
        var two = new ImageLibrary(_folder);
        two.Add("Second", prepared);
        one.Used(first.Image.Id, 150);
        Assert.Equal(["First", "Second"], new ImageLibrary(_folder).Items.Select(i => i.Image.Name));
        Assert.True(two.Reload());
        Assert.Equal(150, two.Items[0].PlacedWidth);
        Assert.False(two.Reload());

        Parallel.For(0, 12, i => new ImageLibrary(_folder).Add("Image " + i, prepared));
        Assert.Equal(14, new ImageLibrary(_folder).Items.Count);
    }

    [Fact]
    public void Image_missing_from_the_list_is_brought_back()
    {
        var library = new ImageLibrary(_folder);
        var item = library.Add("Mine", new ImagePreparer(Samples.PhotoOfSignature(600, 400)).Prepare(true));
        File.WriteAllText(Path.Combine(_folder, "library.json"), "[]");
        var found = Assert.Single(new ImageLibrary(_folder).Items).Image;
        Assert.Equal((item.Image.Id, item.Image.PixelWidth, item.Image.PixelHeight), (found.Id, found.PixelWidth, found.PixelHeight));
    }

    [Fact]
    public void Password_encrypts_the_images()
    {
        var prepared = new ImagePreparer(Samples.PhotoOfSignature(600, 400)).Prepare(true);
        var library = new ImageLibrary(_folder);
        var item = library.Add("Mine", prepared);
        var other = new ImageLibrary(_folder);
        library.Protect("segreto è");
        library.Add("Second", prepared);
        Assert.Empty(Directory.GetFiles(_folder, "*.png"));
        Assert.All(Directory.GetFiles(_folder, "*.bin"), f => Assert.Equal(-1, File.ReadAllBytes(f).AsSpan().IndexOf("PNG"u8)));

        Assert.True(other.Reload());
        Assert.True(other.IsLocked);
        Assert.Empty(other.Items);
        other.Used(item.Image.Id, 99); // A locked window must not empty the list.
        Assert.Throws<PdfException>(() => other.Add("No", prepared));
        Assert.False(other.Unlock("wrong"));
        Assert.True(other.Unlock("segreto è"));
        Assert.Equal(["Second", "Mine"], other.Items.Select(i => i.Image.Name));
        Assert.Equal(prepared.Png, other.Items[1].Image.Png);

        other.Unprotect();
        var plain = new ImageLibrary(_folder);
        Assert.False(plain.IsProtected);
        Assert.Equal(2, plain.Items.Count);
        Assert.Empty(Directory.GetFiles(_folder, "*.bin"));
    }

    [Fact]
    public void Unsaved_work_is_noted_until_it_is_saved()
    {
        using var session = new SigningSession(Samples.Path("contract.pdf"));
        var recovery = new Recovery(_folder);
        session.Changed += () => recovery.Update(session);
        session.Add(new Placement(Guid.NewGuid(), 1, 100, 300, 160, 80, Samples.Quarters(), 30));
        Assert.Null(Recovery.Take(_folder)); // Its window is still running.
        Assert.Single(Directory.GetFiles(_folder));
        session.Undo();
        Assert.Empty(Directory.GetFiles(_folder));

        // What a stopped window leaves behind.
        var source = new FileInfo(session.SourcePath);
        var work = new Recovery.Work(session.SourcePath, source.Length, source.LastWriteTimeUtc, [new Recovery.Item(1, 100, 300, 160, 80, 30, "quarters")]);
        void Leave(Recovery.Work left) => File.WriteAllBytes(Path.Combine(_folder, $"recovery-{Guid.NewGuid():N}.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(left));
        Leave(work);
        Assert.Equal(30, Recovery.Take(_folder)!.Items[0].Angle);
        Leave(work with { Length = 1 }); // The PDF has changed since.
        Assert.Null(Recovery.Take(_folder));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Turning_the_photo_moves_the_top_to_the_right()
    {
        using var bitmap = new SKBitmap(60, 40);
        bitmap.Erase(SKColors.White);
        for (var x = 0; x < 60; x++) bitmap.SetPixel(x, 0, SKColors.Red);
        var turned = new ImagePreparer(Samples.Encode(bitmap, SKEncodedImageFormat.Png)).Turned().Prepare(false);
        using var result = SKBitmap.Decode(turned.Png);
        Assert.Equal((40, 60), (result.Width, result.Height));
        Assert.Equal((SKColors.Red, SKColors.White), (result.GetPixel(39, 30), result.GetPixel(0, 30)));
    }

    [Theory]
    [InlineData(30), InlineData(90), InlineData(200)]
    public void Turned_image_keeps_its_corner_and_stays_on_the_page(double angle)
    {
        var size = new PageSize(400, 600);
        var start = new Placement(Guid.NewGuid(), 0, 150, 250, 100, 50, Samples.Quarters(), angle);
        foreach (var (left, top) in ((bool, bool)[])[(false, false), (true, false), (false, true), (true, true)])
        foreach (var (x, y) in ((double, double)[])[(170, 230), (-500, -500), (5000, 5000), (300, 300)])
        {
            var p = start.DragCorner(left, top, x, y, size);
            var (wantedX, wantedY) = start.PointAt(left ? 1 : 0, top ? 1 : 0);
            var (keptX, keptY) = p.PointAt(left ? 1 : 0, top ? 1 : 0);
            Assert.True(Math.Abs(wantedX - keptX) < 1e-6 && Math.Abs(wantedY - keptY) < 1e-6);
            Assert.Equal(2, p.Width / p.Height, 6);
            Assert.True(p.CentreX - p.OuterWidth / 2 >= -1e-6 && p.CentreX + p.OuterWidth / 2 <= 400 + 1e-6);
            Assert.True(p.CentreY - p.OuterHeight / 2 >= -1e-6 && p.CentreY + p.OuterHeight / 2 <= 600 + 1e-6);
        }
        var edge = (start with { X = 390, Y = -40 }).KeepInside(size);
        Assert.Equal(400, edge.CentreX + edge.OuterWidth / 2, 6);
        Assert.Equal(0, edge.CentreY - edge.OuterHeight / 2, 6);
    }

    [Fact]
    public void Tiff_is_read_with_the_decoder_in_Windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs Windows.");
        // 2 x 1 pixels, uncompressed RGB: red, blue.
        byte[] tiff = [0x49, 0x49, 42, 0, 14, 0, 0, 0, 255, 0, 0, 0, 0, 255, 8, 0,
            .. Tag(256, 3, 1, 2), .. Tag(257, 3, 1, 1), .. Tag(258, 3, 1, 8), .. Tag(259, 3, 1, 1), .. Tag(262, 3, 1, 2), .. Tag(273, 4, 1, 8), .. Tag(277, 3, 1, 3), .. Tag(279, 4, 1, 6), 0, 0, 0, 0];
        using var result = SKBitmap.Decode(new ImagePreparer(tiff).Prepare(false).Png);
        Assert.Equal((SKColors.Red, SKColors.Blue), (result.GetPixel(0, 0), result.GetPixel(1, 0)));

        static byte[] Tag(ushort id, ushort type, uint count, uint value) =>
            [(byte)id, (byte)(id >> 8), (byte)type, 0, (byte)count, 0, 0, 0, (byte)value, (byte)(value >> 8), 0, 0];
    }

    [Theory, InlineData("quarters.heic"), InlineData("quarters.tiff")]
    public void Iphone_photo_and_tiff_are_read_with_the_libraries_on_linux(string name)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Needs Linux.");
        SKBitmap picture;
        try { picture = LinuxImages(name); }
        catch (PdfException e) when (e.Message.Contains("Install the package")) { Assert.Skip(e.Message); return; }
        using (picture)
        {
            Assert.Equal((320, 160), (picture.Width, picture.Height));
            Assert.True(picture.GetPixel(40, 40) is { Red: > 230, Green: < 30, Blue: < 30 });
            Assert.True(picture.GetPixel(280, 40) is { Red: < 30, Green: > 230, Blue: < 30 });
            Assert.True(picture.GetPixel(40, 120) is { Red: < 30, Green: < 30, Blue: > 230 });
        }

        static SKBitmap LinuxImages(string name) => SKBitmap.Decode(new ImagePreparer(Samples.Bytes(name)).Prepare(false).Png);
    }

    [Fact]
    public void Printed_pages_are_pictures_on_the_paper_of_the_printer()
    {
        using var pdf = new PdfFile(Samples.Bytes("rotated.pdf"));
        using var target = new MemoryStream();
        var pages = new List<int>();
        var paper = new Paper(2480, 3508, 50, 50, 2380, 3408, 300, 300); // A4
        CupsPrinter.WritePages(pdf, new PrintChoice(new CupsPrinter("Test", "Test", true), 1, 2, 1, Sides.One), paper, target, pages.Add);
        Assert.Equal([1, 2], pages);
        using var printed = new PdfFile(target.ToArray());
        Assert.Equal(2, printed.Pages.Count);
        Assert.All(printed.Pages, p => Assert.Equal((595, 842), (Math.Round(p.Width), Math.Round(p.Height))));
    }

    [Fact]
    public void Damaged_library_list_does_not_stop_the_app()
    {
        File.WriteAllText(Path.Combine(_folder, "library.json"), "{oops");
        Assert.Empty(new ImageLibrary(_folder).Items);
        Assert.True(File.Exists(Path.Combine(_folder, "library.json.damaged")));
    }

    [Theory]
    [InlineData(false, false), InlineData(true, false), InlineData(false, true), InlineData(true, true)]
    public void Corner_drag_keeps_shape_anchor_and_page_limits(bool left, bool top)
    {
        var size = new PageSize(400, 600);
        var start = new Placement(Guid.NewGuid(), 0, 100, 200, 100, 50, Samples.Quarters());
        foreach (var (x, y) in ((double, double)[])[(170, 230), (-500, -500), (5000, 5000), (90, 190), (250, 300)])
        {
            var p = start.DragCorner(left, top, x, y, size);
            Assert.Equal(2, p.Width / p.Height, 6);
            Assert.Equal(left ? 200 : 100, left ? p.X + p.Width : p.X, 6);
            Assert.Equal(top ? 250 : 200, top ? p.Y + p.Height : p.Y, 6);
            Assert.True(p.X >= -1e-9 && p.Y >= -1e-9 && p.X + p.Width <= 400 + 1e-9 && p.Y + p.Height <= 600 + 1e-9);
            Assert.True(p.Width >= p.Content.MinimumWidth);
        }
    }

    [Fact]
    public async Task Undo_and_repeated_saves_do_not_stack_images()
    {
        using var session = new SigningSession(Samples.Path("contract.pdf"));
        var output = Path.Combine(_folder, "out.pdf");
        var placement = new Placement(Guid.NewGuid(), 0, 100, 300, 160, 80, Samples.Quarters());
        session.Add(placement);
        Assert.True(session.IsDirty);
        await session.SaveAsync(output);
        Assert.False(session.IsDirty);

        session.Replace(placement with { X = 300 });
        await session.SaveAsync(output);
        using (var saved = new PdfFile(File.ReadAllBytes(output)))
        using (var page = Samples.Render(saved, 0))
        {
            Assert.Equal(SKColors.Red, page.GetPixel(320, 320));
            Assert.NotEqual(SKColors.Red, page.GetPixel(120, 320));
        }
        session.Undo();
        Assert.Equal(100, session.Placements[0].X);
        Assert.True(session.IsDirty);
        session.Redo();
        Assert.False(session.IsDirty);
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Repeating_on_a_page_of_another_size_keeps_the_corner()
    {
        var from = new PageSize(600, 800);
        var corner = new Placement(Guid.NewGuid(), 0, 500, 750, 100, 50, Samples.Quarters());
        var wide = corner.OnPage(1, from, new PageSize(800, 600));
        Assert.Equal((700, 550, 100, 50), (wide.X, wide.Y, wide.Width, wide.Height));
        var tiny = corner.OnPage(2, from, new PageSize(50, 50));
        Assert.Equal((0, 25, 50, 25), (tiny.X, tiny.Y, tiny.Width, tiny.Height));
    }

    [Fact]
    public void Recent_files_are_newest_first_without_repeats()
    {
        var path = Path.Combine(_folder, "sub", "recent.json");
        var recent = new RecentFiles(path);
        for (var i = 0; i < 12; i++) recent.Add($"file{i}.pdf");
        recent.Add("FILE9.pdf");
        var files = new RecentFiles(path).Files;
        Assert.Equal(8, files.Count);
        Assert.Equal(["FILE9.pdf", "file11.pdf", "file10.pdf", "file8.pdf"], files.Take(4));
    }

    [Fact]
    public void Text_keeps_its_corner_and_size_when_it_changes()
    {
        var size = new PageSize(600, 800);
        var first = new Placement(Guid.NewGuid(), 0, 50, 60, 1, 1, new StampText("", Ink.Black)).WithText(new StampText("Hello", Ink.Black), 11, size);
        Assert.Equal(11, first.FontSize!.Value, 6);
        Assert.Equal(11 * 1.15, first.Height, 6);
        var longer = first.WithText(new StampText("Hello there\nand more", Ink.Black), 11, size);
        Assert.Equal((50, 60), (Math.Round(longer.X, 6), Math.Round(longer.Y, 6)));
        Assert.Equal(first.Height * 2, longer.Height, 6);
        var turned = first.Turned(90, size);
        var (x, y) = turned.PointAt(0, 0);
        var (newX, newY) = turned.WithText(new StampText("Something longer", Ink.Black), 14, size).PointAt(0, 0);
        Assert.Equal((Math.Round(x, 6), Math.Round(y, 6)), (Math.Round(newX, 6), Math.Round(newY, 6)));
    }

    [Fact]
    public void Text_is_wrapped_and_cleaned()
    {
        Assert.Equal("one two\nthree", StampText.Wrap("one two three", 10, 45));
        Assert.Equal("short\n\nlines", StampText.Wrap("short\n\nlines", 10, 500));
        Assert.All(StampText.Wrap("Donaudampfschifffahrt", 10, 40).Split('\n'), line => Assert.True(new StampText(line, Ink.Black).AspectRatio * 11.5 <= 40.01));
        Assert.Equal("Città €\nb", StampText.Clean("Città €😀漢\r\nb", out var missing));
        Assert.Equal("😀漢", missing);
    }

    [Theory]
    [InlineData(595, 842, 0, 0.96)] // A4 on A4, made a little smaller for the edges that the printer cannot reach.
    [InlineData(842, 595, 1, 0.96)] // Lying pages are turned.
    [InlineData(300, 400, 0, 1.0)]
    [InlineData(2384, 3370, 0, 0.24)]
    public void Printed_page_fits_the_paper(double width, double height, int turns, double scale)
    {
        var paper = new Paper(4960, 7016, 100, 100, 4760, 6816, 600, 600);
        var layout = PrintLayout.Fit(new PageSize(width, height), paper);
        Assert.Equal(turns, layout.QuarterTurns);
        Assert.Equal(scale, layout.Width / 600.0 * 72 / (turns == 0 ? width : height), 1.5e-2);
        Assert.Equal(width / height, turns == 0 ? (double)layout.Width / layout.Height : (double)layout.Height / layout.Width, 2e-3);
        Assert.InRange(layout.X, 0, 4760 - layout.Width);
        Assert.InRange(layout.Y, 0, 6816 - layout.Height);
        Assert.InRange(layout.X + layout.Width / 2 + 100, 2479, 2481); // In the middle of the sheet.
    }

    [Fact]
    public void Form_values_are_undone_and_only_count_as_changes_when_they_differ()
    {
        using var session = new SigningSession(Samples.Path("fields.pdf"));
        session.Fill("Name", new FieldValue(0, 0, "", false));
        Assert.False(session.CanUndo);
        session.Fill("Name", new FieldValue(0, 0, "Ada", false));
        Assert.True(session.IsDirty);
        Assert.Equal("fields-filled.pdf", session.SuggestedName);
        session.Fill("Name", new FieldValue(0, 0, "", false));
        Assert.False(session.IsDirty);
        session.Undo();
        Assert.Equal("Ada", session.Fields["Name"].Text);
        session.Undo();
        Assert.Empty(session.Fields);
    }
}
