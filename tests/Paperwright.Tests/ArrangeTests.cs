using System.Text;
using Paperwright.Core;
using SkiaSharp;

namespace Paperwright.Tests;

/// <summary>Moving, turning, removing and adding pages.</summary>
public sealed class ArrangeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("paperwright").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private static HashSet<int> Set(params int[] pages) => [.. pages];

    private static void AssertLooksLike(PdfFile expected, int page, int turns, PdfFile actual, int at)
    {
        var size = new PageSource(expected, page, turns).Size;
        using var before = new SKBitmap((int)Math.Round(size.Width), (int)Math.Round(size.Height), SKColorType.Bgra8888, SKAlphaType.Opaque);
        expected.Render(page, before.GetPixels(), before.Width, before.Height, before.RowBytes, turns);
        using var after = Samples.Render(actual, at);
        // Text that is turned may be smoothed a little differently.
        Assert.InRange(Samples.DifferencesOutside(before, after, SKRectI.Empty), 0, before.Width * before.Height / 100);
    }

    [Theory]
    [InlineData("contract.pdf", null)]
    [InlineData("rotated.pdf", null)]
    [InlineData("cropped.pdf", null)]
    [InlineData("compressed.pdf", null)]
    [InlineData("linearized.pdf", null)]
    [InlineData("broken-xref.pdf", null)]
    [InlineData("inherited-fonts.pdf", null)]
    [InlineData("password-compressed.pdf", "open")]
    [InlineData("fields-password.pdf", "open")]
    public void Pages_keep_their_looks_when_reversed_and_turned_and_another_pdf_is_added(string name, string? password)
    {
        using var main = new PdfFile(Samples.Bytes(name), password);
        using var other = new PdfFile(Samples.Bytes("rotated.pdf"));
        List<PageSource> pages = [.. Enumerable.Range(0, main.Pages.Count).Reverse().Select(i => new PageSource(main, i, i % 4)), new(other, 1), new(other, 2, 3)];
        using var result = new PdfFile(PdfFile.Arrange(main, pages)); // Opens without a password.
        Assert.Equal(pages.Count, result.Pages.Count);
        for (var i = 0; i < pages.Count; i++) AssertLooksLike(pages[i].File, pages[i].Number, pages[i].Turns, result, i);
    }

    [Fact]
    public void Removed_page_is_really_gone_from_the_file()
    {
        // Three pages, each with a line of text, not compressed.
        var text = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        void Object(string body) { offsets.Add(text.Length); text.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        Object("<</Type/Catalog/Pages 2 0 R/Outlines 10 0 R>>");
        Object("<</Type/Pages/Count 3/Kids[3 0 R 4 0 R 5 0 R]/MediaBox[0 0 300 300]/Resources<</Font<</F 9 0 R>>>>>>");
        for (var i = 0; i < 3; i++) Object($"<</Type/Page/Parent 2 0 R/Contents {6 + i} 0 R>>");
        for (var i = 0; i < 3; i++)
        {
            var content = $"BT /F 20 Tf 40 150 Td (SECRET{i}) Tj ET";
            Object($"<</Length {content.Length}>>stream\n{content}\nendstream");
        }
        Object("<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>");
        Object("<</Type/Outlines/First 11 0 R/Last 11 0 R/Count 1>>");
        Object("<</Title(CHAPTER)/Parent 10 0 R/Dest[4 0 R/Fit]>>");
        var xref = text.Length;
        text.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) text.Append($"{offset:D10} 00000 n \n");
        text.Append($"trailer<</Size {offsets.Count + 1}/Root 1 0 R>>\nstartxref\n{xref}\n%%EOF\n");

        using var main = new PdfFile(Encoding.Latin1.GetBytes(text.ToString()));
        var bytes = PdfFile.Arrange(main, [new(main, 2), new(main, 0)]);
        var written = Encoding.Latin1.GetString(bytes);
        Assert.Contains("SECRET0", written);
        Assert.Contains("SECRET2", written);
        Assert.DoesNotContain("SECRET1", written);
    }

    [Fact]
    public async Task What_is_placed_goes_along_with_its_page()
    {
        using var session = new SigningSession(Samples.Path("contract.pdf"));
        var placed = new Placement(Guid.NewGuid(), 0, 100, 300, 160, 80, Samples.Quarters());
        session.Add(placed);
        session.Add(placed with { Id = Guid.NewGuid(), Page = 2 });

        Assert.Equal([2], session.MovePages(Set(0), 3));
        Assert.Equal([2, 1], session.Placements.Select(p => p.Page));
        session.RemovePages(Set(1));
        Assert.Equal(1, Assert.Single(session.Placements).Page);
        session.TurnPages(Set(1), 1);
        var size = session.Pages[1];
        Assert.True(size.Width > size.Height);
        var turned = session.Placements[0];
        Assert.Equal((90d, size.Width - 340, 180d), (turned.Angle, turned.CentreX, turned.CentreY));

        using (var saved = new PdfFile(await session.ComposeAsync()))
        using (var page = Samples.Render(saved, 1))
        {
            Assert.Equal(2, saved.Pages.Count);
            // The red quarter was on the top left, so now it is on the top right.
            int x = (int)size.Width - 320;
            Assert.Equal(SKColors.Red, page.GetPixel(x, 120));
            Assert.Equal(SKColors.Lime, page.GetPixel(x, 240));
            Assert.Equal(SKColors.Blue, page.GetPixel(x - 40, 120));
        }
        session.TurnPages(Set(1), -1);
        Assert.Equal(0, session.Placements[0].Angle);
        Assert.Equal((placed.X, placed.Y), (session.Placements[0].X, session.Placements[0].Y));

        while (session.CanUndo) session.Undo();
        Assert.False(session.IsArranged || session.IsDirty);
        session.RemovePages(Set(0, 1, 2));
        Assert.Equal(3, session.Pages.Count); // One has to stay.
    }

    [Fact]
    public async Task Pages_of_another_pdf_are_added_and_some_are_saved_on_their_own()
    {
        using var session = new SigningSession(Samples.Path("fields.pdf"));
        session.Fill("Name", new FieldValue(0, 0, "Ada Lovelace", false));
        session.AddPages(new PdfFile(Samples.Bytes("contract.pdf")), Samples.Path("contract.pdf"), 0);
        var first = session.Pages.Count - 3;
        Assert.Equal(3, session.Pages.Count - session.Pdf.Pages.Count);
        session.Add(new Placement(Guid.NewGuid(), 1, 100, 300, 160, 80, Samples.Quarters()));

        using var all = new PdfFile(await session.ComposeAsync());
        Assert.Equal(first + 3, all.Pages.Count);
        Assert.Equal("Ada Lovelace", all.FieldsOn(3)[0].Text); // Still a form.

        using var some = new PdfFile(await session.ComposePagesAsync([1]));
        Assert.Single(some.Pages);
        using var picture = Samples.Render(some, 0);
        Assert.Equal(SKColors.Red, picture.GetPixel(120, 320));
        Assert.Equal(first + 3, session.Pages.Count);
    }

    [Fact]
    public void Pages_of_restricted_documents_stay_as_they_are()
    {
        using var restricted = new PdfFile(Samples.Bytes("restricted.pdf"));
        Assert.False(restricted.MayArrange);
        Assert.Throws<PdfException>(() => PdfFile.Arrange(restricted, [new(restricted, 0)]));
    }

    [Fact]
    public void Changed_pages_are_put_back_after_a_crash()
    {
        var added = Path.Combine(_folder, "added.pdf");
        File.Copy(Samples.Path("rotated.pdf"), added);
        Recovery.Work work;
        using (var session = new SigningSession(Samples.Path("contract.pdf")))
        {
            session.AddPages(new PdfFile(File.ReadAllBytes(added)), added, 1);
            session.TurnPages(Set(1), 1);
            session.Add(new Placement(Guid.NewGuid(), 0, 10, 10, 20, 20, new StampMark(MarkKind.Tick, Ink.Black)));
            session.Add(new Placement(Guid.NewGuid(), 6, 10, 10, 20, 20, new StampMark(MarkKind.Cross, Ink.Black)));
            work = Recovery.Describe(session);
        }
        var note = Path.Combine(_folder, "recovery-1.json");
        File.WriteAllBytes(note, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(work));
        work = Recovery.Take(_folder)!;
        using (var session = new SigningSession(work.Source))
        {
            var (placements, pages, missing) = work.ToState(session, _ => null);
            session.Restore(placements, work.Fields, pages);
            Assert.Equal((0, 7, 1), (missing, session.Pages.Count, session.Arrangement[1].Turns));
            Assert.Equal([0, 6], session.Placements.Select(p => p.Page));
        }

        // Without the added file only its pages are left out.
        File.Delete(added);
        using (var session = new SigningSession(work.Source))
        {
            var (placements, pages, missing) = work.ToState(session, _ => null);
            session.Restore(placements, work.Fields, pages);
            Assert.Equal((4, 3), (missing, session.Pages.Count));
            Assert.Equal([0, 2], session.Placements.Select(p => p.Page));
        }
    }
}
