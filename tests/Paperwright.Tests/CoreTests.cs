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
            Assert.True(p.Width >= Placement.MinimumWidth);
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
}
