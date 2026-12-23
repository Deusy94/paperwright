using Paperwright.Core;
using SkiaSharp;

namespace Paperwright.Tests;

/// <summary>Reading and finding text, highlights and comments.</summary>
public sealed class ReviewTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("paperwright").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private static readonly DateTimeOffset Made = new(2026, 12, 23, 10, 0, 0, TimeSpan.FromHours(1));

    private static PageText Text(string text) => new([.. text.Select((c, i) => new Letter(c, new Box(i * 10, 0, 10, 12), 0, c >= ' '))]);

    private static Box Where(PdfFile pdf, int page, string text)
    {
        var there = pdf.TextOn(page);
        var (start, end) = there.Find(PageText.Fold(text))[0];
        return Assert.Single(there.Lines(start, end));
    }

    /// <summary>A highlight on the first match, and a note.</summary>
    private static List<Placement> Remarks(PdfFile pdf, int page, string text) =>
    [
        StampHighlight.Place(page, [Where(pdf, page, text)], StampHighlight.Yellow, text, "Ada", Made),
        new Placement(Guid.NewGuid(), page, 30, 40, StampNote.Size, StampNote.Size, new StampNote("Perché così?\nПривет 你好", "Ada", Made)),
    ];

    [Fact]
    public void Letters_are_where_they_are_seen_on_turned_pages()
    {
        using var pdf = new PdfFile(Samples.Bytes("rotated.pdf"));
        for (var page = 0; page < pdf.Pages.Count; page++)
        {
            var box = Where(pdf, page, "upright TEXT");
            using var picture = Samples.Render(pdf, page);
            var ink = SKRectI.Empty;
            for (var y = 0; y < picture.Height; y++)
                for (var x = 0; x < picture.Width; x++)
                    if (picture.GetPixel(x, y).Red < 128) ink = ink.IsEmpty ? new SKRectI(x, y, x + 1, y + 1) : SKRectI.Union(ink, new SKRectI(x, y, x + 1, y + 1));
            Assert.InRange(ink.Left, box.X - 2, box.X + 6);
            Assert.InRange(ink.Right, box.Right - 6, box.Right + 2);
            Assert.InRange(ink.Top, box.Y - 2, box.Y + 6);
            Assert.InRange(ink.Bottom, box.Bottom - 6, box.Bottom + 2);
        }
    }

    [Theory]
    [InlineData("Un CAFÉ caldo", "café", "CAFÉ")]
    [InlineData("Un CAFÉ caldo", "cafe", "CAFÉ")]
    [InlineData("one\r\n  two", "one two", "one\n  two")]
    [InlineData("a hy\x02\r\nphen", "hyphen", "hy-\nphen")]
    [InlineData("the ﬁrst", "first", "ﬁrst")]
    [InlineData("it’s “so”", "it's \"so\"", "it’s “so”")]
    public void Search_forgives_capitals_accents_and_line_ends(string page, string search, string expected)
    {
        var text = Text(page);
        var (start, end) = Assert.Single(text.Find(PageText.Fold(search)));
        Assert.Equal(expected, text.Between(start, end).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Search_goes_through_all_pages_in_their_present_order()
    {
        using var session = new SigningSession(Samples.Path("contract.pdf"));
        var search = new TextSearch(session);
        var all = search.Find(session.Arrangement, "sample PARAGRAPH", _ => { }, TestContext.Current.CancellationToken);
        Assert.True(all.Count > 20);
        Assert.Equal([0, 1, 2], all.Select(m => m.Page).Distinct());
        session.RemovePages(new HashSet<int> { 0 });
        Assert.Equal(all.Count(m => m.Page > 0), search.Find(session.Arrangement, "sample paragraph", _ => { }, TestContext.Current.CancellationToken).Count);
        Assert.Empty(search.Find(session.Arrangement, "nowhere", _ => { }, TestContext.Current.CancellationToken));
        Assert.True(search.HasText);
    }

    [Theory]
    [InlineData("contract.pdf", null, "Service agreement")]
    [InlineData("rotated.pdf", null, "Upright text")]
    [InlineData("cropped.pdf", null, null)]
    [InlineData("compressed.pdf", null, null)]
    [InlineData("broken-xref.pdf", null, null)]
    [InlineData("password.pdf", "open", null)] // PDFium writes these two.
    [InlineData("password-compressed.pdf", "open", null)]
    public async Task Highlights_and_comments_are_saved_as_such_and_can_be_removed_later(string name, string? password, string? text)
    {
        using var session = new SigningSession(Samples.Path(name), password);
        var before = session.Pdf;
        for (var page = 0; page < before.Pages.Count; page++)
        {
            var first = text ?? new string([.. before.TextOn(page).Letters.SkipWhile(l => !l.IsDrawn || l.Character == ' ').TakeWhile(l => l.IsDrawn).Select(l => l.Character)]);
            if (page > 0 && before.TextOn(page).Find(PageText.Fold(first)).Count == 0) continue;
            session.Add(Remarks(before, page, first));
            var saved = Path.Combine(_folder, $"{page}.pdf");
            await session.SaveAsync(saved);

            using var again = new SigningSession(saved, password);
            var remarks = again.Pdf.RemarksOn(page);
            Assert.Equal(["Highlight", "Note"], remarks.Select(r => r.Kind));
            Assert.All(remarks, r => Assert.Equal(("Ada", true), (r.Author, r.CanRemove)));
            Assert.Equal("Perché così?\nПривет 你好", remarks[1].Comment);
            var marked = session.Placements[^2];
            Assert.InRange(remarks[0].Box.CentreX, marked.CentreX - 2, marked.CentreX + 2);
            Assert.InRange(remarks[0].Box.CentreY, marked.CentreY - 2, marked.CentreY + 2);

            // The colour is there, and the text still shows through.
            using var picture = Samples.Render(again.Pdf, page, 2);
            int dark = 0, yellow = 0;
            for (var y = (int)(marked.Y * 2) + 1; y < (marked.Y + marked.Height) * 2 - 1; y++)
                for (var x = (int)(marked.X * 2) + 1; x < (marked.X + marked.Width) * 2 - 1; x++)
                {
                    var pixel = picture.GetPixel(x, y);
                    if (pixel.Red < 100) dark++;
                    else if (pixel.Red > 240 && pixel.Blue < 90) yellow++;
                }
            Assert.True(dark > 20 && yellow > dark, $"{dark} {yellow}");

            foreach (var remark in remarks) again.Remove(remark);
            using var clean = new PdfFile(await again.ComposeAsync(), password);
            Assert.Empty(clean.RemarksOn(page));
            using SKBitmap was = Samples.Render(before, page), now = Samples.Render(clean, page);
            Assert.Equal(0, Samples.DifferencesOutside(was, now, SKRectI.Empty));
        }
    }

    [Theory]
    [InlineData("fields.pdf", null)]
    [InlineData("fields-password.pdf", "open")]
    public async Task Comment_is_removed_while_the_form_is_filled_in_and_pages_are_moved(string name, string? password)
    {
        var commented = Path.Combine(_folder, "commented.pdf");
        using (var session = new SigningSession(Samples.Path(name), password))
        {
            session.Add(Remarks(session.Pdf, 0, new string([.. session.Pdf.TextOn(0).Letters.TakeWhile(l => l.IsDrawn).Select(l => l.Character)])));
            await session.SaveAsync(commented);
        }
        using var again = new SigningSession(commented, password);
        var field = again.Pdf.FieldsOn(0).First(f => f.Kind == FieldKind.Text);
        again.Fill(field.Name, new FieldValue(field.Page, field.Index, "Grace", false));
        again.Remove(again.Pdf.RemarksOn(0)[0]);
        foreach (var turn in (bool[])[false, true])
        {
            if (turn) again.TurnPages(new HashSet<int> { 0 }, 1);
            using var saved = turn ? new PdfFile(await again.ComposeAsync()) : new PdfFile(await again.ComposeAsync(), password);
            Assert.Equal("Note", Assert.Single(saved.RemarksOn(0)).Kind);
            Assert.Equal("Grace", saved.FieldsOn(0).First(f => f.Name == field.Name).Text);
        }
        again.Undo();
        again.Undo();
        Assert.Empty(again.Removed);
    }

    [Fact]
    public async Task Comments_follow_their_pages_and_come_back_after_a_crash()
    {
        var commented = Path.Combine(_folder, "commented.pdf");
        using (var session = new SigningSession(Samples.Path("contract.pdf")))
        {
            session.Add(Remarks(session.Pdf, 0, "Service agreement"));
            await session.SaveAsync(commented);
        }
        using var work = new SigningSession(commented);
        work.Remove(work.Pdf.RemarksOn(0)[1]);
        work.Add(Remarks(work.Pdf, 1, "Sample paragraph"));
        work.MovePages(new HashSet<int> { 1 }, 0);
        work.TurnPages(new HashSet<int> { 0 }, 1);

        using var restored = new SigningSession(commented);
        var noted = System.Text.Json.JsonSerializer.Deserialize<Recovery.Work>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Recovery.Describe(work)))!;
        var (placements, pages, _) = noted.ToState(restored, _ => null);
        restored.Restore(placements, noted.Fields, pages, noted.Removed);
        foreach (var session in (SigningSession[])[work, restored])
        {
            using var saved = new PdfFile(await session.ComposeAsync());
            Assert.Equal(["Highlight", "Note"], saved.RemarksOn(0).Select(r => r.Kind));
            Assert.Equal(["Highlight"], saved.RemarksOn(1).Select(r => r.Kind));
            // PDFium may read the lines of a turned page in another order.
            var mark = saved.RemarksOn(0)[0].Box;
            var there = saved.TextOn(0);
            var line = there.Find("sample paragraph").Select(f => there.Lines(f.Start, f.End)[0]).MinBy(b => Math.Abs(b.CentreX - mark.CentreX));
            Assert.InRange(mark.CentreX, line.CentreX - 2, line.CentreX + 2);
            Assert.InRange(mark.CentreY, line.CentreY - 2, line.CentreY + 2);
            Assert.InRange(mark.CentreX, saved.Pages[0].Width - 200, saved.Pages[0].Width); // The first line is at the right now.
        }
    }

    [Fact]
    public void Comments_are_refused_where_the_author_does_not_allow_them()
    {
        using var session = new SigningSession(Samples.Path("restricted.pdf"));
        Assert.False(session.Pdf.MayAnnotate);
        Assert.Throws<PdfException>(() => PdfComposer(session));

        static void PdfComposer(SigningSession session)
        {
            session.Add(new Placement(Guid.NewGuid(), 0, 30, 40, StampNote.Size, StampNote.Size, new StampNote("No", "", Made)));
            session.ComposeAsync().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void Preferences_are_kept()
    {
        var path = Path.Combine(_folder, "deep", "preferences.json");
        Assert.Equal(("", StampHighlight.Yellow), (new Preferences(path).Author, new Preferences(path).Highlight));
        _ = new Preferences(path) { Author = " Ada ", Highlight = StampHighlight.Pink };
        Assert.Equal(("Ada", StampHighlight.Pink), (new Preferences(path).Author, new Preferences(path).Highlight));
        File.WriteAllText(path, "{");
        Assert.Equal("", new Preferences(path).Author);
    }
}
