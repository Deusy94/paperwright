using System.Text;
using Paperwright.Core;
using SkiaSharp;

namespace Paperwright.Tests;

public class PdfFileTests
{
    public static TheoryData<string, int, string?> Pages()
    {
        var data = new TheoryData<string, int, string?>();
        for (var i = 0; i < 4; i++) data.Add("rotated.pdf", i, null);
        for (var i = 0; i < 2; i++) data.Add("cropped.pdf", i, null);
        foreach (var name in (string[])["contract.pdf", "open-state.pdf", "form.pdf", "compressed.pdf", "linearized.pdf", "broken-xref.pdf", "inherited-fonts.pdf"]) data.Add(name, 0, null);
        data.Add("contract.pdf", 2, null);
        data.Add("password.pdf", 1, "open");
        data.Add("password-compressed.pdf", 1, "open");
        return data;
    }

    [Theory, MemberData(nameof(Pages))]
    public void Image_lands_where_it_was_placed_and_nothing_else_changes(string file, int page, string? password)
    {
        using var original = new PdfFile(Samples.Bytes(file), password);
        var signed = original.Compose([new Placement(Guid.NewGuid(), page, 100, 300, 160, 80, Samples.Quarters())]);
        using var reopened = new PdfFile(signed, password);
        Assert.Equal(original.Pages, reopened.Pages);

        using var after = Samples.Render(reopened, page);
        Assert.Equal(SKColors.Red, after.GetPixel(120, 320));
        Assert.Equal(SKColors.Lime, after.GetPixel(240, 320));
        Assert.Equal(SKColors.Blue, after.GetPixel(120, 360));
        Assert.Equal(SKColors.Black, after.GetPixel(240, 360));

        for (var i = 0; i < original.Pages.Count; i++)
        {
            using var before = Samples.Render(original, i);
            using var now = Samples.Render(reopened, i);
            Assert.Equal(0, Samples.DifferencesOutside(before, now, i == page ? new SKRectI(99, 299, 261, 381) : SKRectI.Empty));
        }
    }

    [Theory, MemberData(nameof(Pages))]
    public void Text_and_marks_land_where_they_were_placed_and_nothing_else_changes(string file, int page, string? password)
    {
        using var original = new PdfFile(Samples.Bytes(file), password);
        var size = original.Pages[page];
        var text = new Placement(Guid.NewGuid(), page, 100, 300, 1, 1, new StampText("", Ink.RedInk)).WithText(new StampText("HÀ, Łódź €\n\nEE", Ink.RedInk), 20, size);
        var tick = new Placement(Guid.NewGuid(), page, 210, 300, 30, 30, new StampMark(MarkKind.Tick, Ink.RedInk));
        using var written = new PdfFile(original.Compose([text, tick, text.Turned(90, size) with { Id = Guid.NewGuid() }]), password);
        using var before = Samples.Render(original, page);
        using var after = Samples.Render(written, page);
        // The turned copy has the same middle.
        int left = (int)Math.Min(text.X, text.CentreX - text.Height / 2) - 1, top = (int)(text.CentreY - text.Width / 2) - 1;
        Assert.Equal(0, Samples.DifferencesOutside(before, after, new SKRectI(left, Math.Min(top, 299), 241, 386)));

        bool IsRed(double x, double y) => after.GetPixel((int)x, (int)y) is { Red: > 150, Green: < 110, Blue: < 110 };
        bool AnyRed(double x, double y, double width, double height) =>
            Enumerable.Range((int)x, (int)width).Any(i => Enumerable.Range((int)y, (int)height).Any(j => IsRed(i, j)));
        Assert.True(AnyRed(100, 304, 16, 16), "first line");
        Assert.True(AnyRed(100, 350, 26, 16), "third line");
        Assert.True(IsRed(222, 324), "tick");
    }

    public static TheoryData<string, string?> Forms => new() { { "fields.pdf", null }, { "fields-password.pdf", "open" } }; // PDFium writes the second.

    [Theory, MemberData(nameof(Forms))]
    public void Form_fields_are_filled_in(string file, string? password)
    {
        using var form = new PdfFile(Samples.Bytes(file), password);
        var fields = form.FieldsOn(0);
        Assert.Equal(["Name", "Code", "Notes", "Agree", "Answer", "Answer", "Country", "Days", "Total"], fields.Select(f => f.Name));
        Assert.Equal((FieldKind.Text, 140, 90, 200, 18), (fields[0].Kind, fields[0].X, fields[0].Y, fields[0].Width, fields[0].Height));
        Assert.Equal((8, true, true, false, true), (fields[1].MaxLength, fields[2].IsMultiline, fields[3].CanClear, fields[4].CanClear, fields[8].IsCalculated));
        Assert.Equal(("Italy", true, "Italy|Switzerland|Austria"), (fields[6].Text, fields[6].IsEditable, string.Join('|', fields[6].Options)));
        Assert.True(fields[7].HasManyChoices);

        string[] texts = ["Zoë (née Ø)", "AB12", "one\ntwo", "", "", "", "Austria", "Monday\nThursday", "12.50"];
        var values = fields.Where((_, i) => i != 4).ToDictionary(f => f.Name, f => new FieldValue(0, f.Index, texts[fields.ToList().IndexOf(f)], f.IsButton));
        var bytes = form.Compose([], values);
        Assert.Equal(password is null, bytes.AsSpan().StartsWith(Samples.Bytes(file)));

        using var filled = new PdfFile(bytes, password);
        var after = filled.FieldsOn(0);
        Assert.Equal(texts, after.Select(f => f.Text));
        Assert.Equal([3, 5], after.Where(f => f.IsOn).Select(f => f.Index));
        // The values can be seen, and only the fields changed.
        using var before = Samples.Render(form, 0);
        using var now = Samples.Render(filled, 0);
        foreach (var field in after.Where(f => f.Index != 4))
        {
            var place = new SKRectI((int)field.X + 1, (int)field.Y + 1, (int)(field.X + field.Width), (int)(field.Y + field.Height));
            Assert.True(Samples.DifferencesOutside(before, now, SKRectI.Empty) - Samples.DifferencesOutside(before, now, place) > 15, field.Name);
        }
        Assert.Equal(0, Samples.DifferencesOutside(before, now, new SKRectI(139, 89, 341, 499)));

        // It can be changed back.
        using var emptied = new PdfFile(filled.Compose([], new Dictionary<string, FieldValue>
        {
            ["Agree"] = new(0, 3, "", false), ["Answer"] = new(0, 4, "", true), ["Name"] = new(0, 0, "", false), ["Country"] = new(0, 6, "Elsewhere", false),
        }), password);
        Assert.Equal(["", "Elsewhere"], emptied.FieldsOn(0).Where(f => f.Name is "Name" or "Country").Select(f => f.Text));
        Assert.Equal([4], emptied.FieldsOn(0).Where(f => f.IsOn).Select(f => f.Index));
    }

    [Theory, MemberData(nameof(Forms))]
    public void Signature_and_text_on_a_field_that_is_filled_in_lie_above_it(string file, string? password)
    {
        using var form = new PdfFile(Samples.Bytes(file), password);
        using var filled = new PdfFile(form.Compose(
            [new Placement(Guid.NewGuid(), 0, 150, 85, 80, 40, Samples.Quarters()), new Placement(Guid.NewGuid(), 0, 142, 263, 10, 10, new StampMark(MarkKind.Cross, Ink.RedInk))],
            new Dictionary<string, FieldValue> { ["Name"] = new(0, 0, "MMMMMMMMMM", false), ["Place"] = new(1, 0, "Milano", false) }), password);
        using var page = Samples.Render(filled, 0);
        // PDFium always draws field values last, so in a protected file they stay visible through the signature.
        if (password is null) Assert.Equal((SKColors.Red, SKColors.Black), (page.GetPixel(160, 100), page.GetPixel(220, 110)));
        Assert.True(page.GetPixel(147, 268) is { Red: > 150, Green: < 80 });
        Assert.Equal(("MMMMMMMMMM", "Milano"), (filled.FieldsOn(0)[0].Text, filled.FieldsOn(1)[0].Text));
    }

    [Fact]
    public void Transparent_parts_let_the_page_show_through()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(40, 40, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        bitmap.Erase(SKColors.Transparent);
        for (var y = 0; y < 40; y++)
        for (var x = 0; x < 20; x++) bitmap.SetPixel(x, y, SKColors.Blue);
        var image = new StampImage("half", "Half", Samples.Encode(bitmap, SKEncodedImageFormat.Png), 40, 40);
        using var original = new PdfFile(Samples.Bytes("contract.pdf"));
        using var signed = new PdfFile(original.Compose([new Placement(Guid.NewGuid(), 0, 60, 110, 200, 200, image)]));
        using var before = Samples.Render(original, 0);
        using var after = Samples.Render(signed, 0);
        Assert.Equal(SKColors.Blue, after.GetPixel(100, 200));
        Assert.Equal(0, Samples.DifferencesOutside(before, after, new SKRectI(59, 109, 162, 311)));
    }

    [Fact]
    public void Original_bytes_are_kept_and_the_change_is_appended()
    {
        var bytes = Samples.Bytes("contract.pdf");
        using var pdf = new PdfFile(bytes);
        var signed = pdf.Compose([new Placement(Guid.NewGuid(), 0, 10, 10, 80, 40, Samples.Quarters())]);
        Assert.True(signed.AsSpan().StartsWith(bytes));
    }

    [Theory]
    [InlineData("contract.pdf"), InlineData("compressed.pdf"), InlineData("linearized.pdf"), InlineData("form.pdf"), InlineData("rotated.pdf"), InlineData("inherited-fonts.pdf")]
    public void Only_what_is_new_is_added_and_the_image_is_stored_once(string file)
    {
        var bytes = Samples.Bytes(file);
        using var pdf = new PdfFile(bytes);
        var first = new Placement(Guid.NewGuid(), 0, 100, 300, 160, 80, Samples.Quarters());
        var signed = pdf.Compose([first, .. Enumerable.Range(1, pdf.Pages.Count - 1).Select(p => first.OnPage(p, pdf.Pages[0], pdf.Pages[p]))]);
        Assert.True(signed.AsSpan().StartsWith(bytes));
        var added = Encoding.Latin1.GetString(signed.AsSpan(bytes.Length));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(added, "/Subtype/Image"));
        Assert.True(added.Length < 1500 + 700 * pdf.Pages.Count, $"{added.Length} bytes added");

        // What was signed can be signed again.
        using var once = new PdfFile(signed);
        using var twice = new PdfFile(once.Compose([first with { Y = 100 }]));
        using var page = Samples.Render(twice, 0);
        Assert.Equal((SKColors.Red, SKColors.Red), (page.GetPixel(120, 120), page.GetPixel(120, 320)));
    }

    [Fact]
    public void Signature_on_a_filled_form_field_lies_above_it()
    {
        using var original = new PdfFile(Samples.Bytes("form.pdf"));
        using var signed = new PdfFile(original.Compose([new Placement(Guid.NewGuid(), 0, 150, 120, 80, 40, Samples.Quarters())]));
        using var page = Samples.Render(signed, 0);
        Assert.Equal((SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.Black),
            (page.GetPixel(160, 135), page.GetPixel(220, 135), page.GetPixel(160, 145), page.GetPixel(220, 145)));
        using var before = Samples.Render(original, 0);
        Assert.Equal(0, Samples.DifferencesOutside(before, page, new SKRectI(149, 119, 231, 161)));
    }

    [Theory]
    [InlineData("contract.pdf", 0), InlineData("rotated.pdf", 1), InlineData("rotated.pdf", 2), InlineData("cropped.pdf", 0), InlineData("form.pdf", 0)]
    public void Turned_image_lands_where_it_was_shown(string file, int number)
    {
        using var original = new PdfFile(Samples.Bytes(file));
        foreach (var angle in (double[])[90, 30, 215])
        {
            var placement = new Placement(Guid.NewGuid(), number, 100, 280, 160, 80, Samples.Quarters(), angle);
            using var signed = new PdfFile(original.Compose([placement]));
            using var page = Samples.Render(signed, number);
            foreach (var (across, down, colour) in ((double, double, SKColor)[])[(.1, .2, SKColors.Red), (.9, .2, SKColors.Lime), (.1, .8, SKColors.Blue), (.9, .8, SKColors.Black)])
            {
                var (x, y) = placement.PointAt(across, down);
                var found = page.GetPixel((int)x, (int)y);
                // Turning mixes neighbouring pixels, which rounds the colours a little.
                Assert.True(Math.Abs(found.Red - colour.Red) < 6 && Math.Abs(found.Green - colour.Green) < 6 && Math.Abs(found.Blue - colour.Blue) < 6, $"{angle}: {found}, not {colour}");
            }
        }
    }

    [Fact]
    public void Appended_index_stream_is_complete()
    {
        var bytes = Samples.Bytes("compressed.pdf");
        using var pdf = new PdfFile(bytes);
        var signed = pdf.Compose([new Placement(Guid.NewGuid(), 0, 10, 10, 80, 40, Samples.Quarters())]);
        Assert.True(signed.AsSpan().StartsWith(bytes));
        var text = Encoding.Latin1.GetString(signed);
        var index = text[int.Parse(text[(text.LastIndexOf("startxref") + 9)..text.LastIndexOf("%%EOF")])..];
        Assert.Matches(@"(?s)^\d+ 0 obj\s*<<.*?/Type\s*/XRef.*?>>\s*stream", index);
        Assert.Matches(@"endstream\s+endobj\s+startxref", index);
    }

    [Fact]
    public void Password_is_asked_for_and_still_needed_after_signing()
    {
        var bytes = Samples.Bytes("password.pdf");
        Assert.Throws<PdfPasswordException>(() => new PdfFile(bytes));
        Assert.Throws<PdfPasswordException>(() => new PdfFile(bytes, "wrong"));
        using var pdf = new PdfFile(bytes, "open");
        var signed = pdf.Compose([new Placement(Guid.NewGuid(), 0, 10, 10, 80, 40, Samples.Quarters())]);
        Assert.Throws<PdfPasswordException>(() => new PdfFile(signed));
    }

    [Fact]
    public void Restricted_document_is_not_changed()
    {
        using var pdf = new PdfFile(Samples.Bytes("restricted.pdf"));
        Assert.False(pdf.MayModify);
        Assert.Throws<PdfException>(() => pdf.Compose([new Placement(Guid.NewGuid(), 0, 10, 10, 80, 40, Samples.Quarters())]));
    }

    [Fact]
    public void Not_a_pdf_is_reported() => Assert.Throws<PdfException>(() => new PdfFile(Encoding.ASCII.GetBytes("hello")));

    [Fact]
    public void Form_values_are_shown()
    {
        using var pdf = new PdfFile(Samples.Bytes("form.pdf"));
        using var page = Samples.Render(pdf, 0);
        var dark = 0;
        for (var y = 842 - 712; y < 842 - 692; y++)
        for (var x = 123; x < 200; x++)
            if (page.GetPixel(x, y).Red < 110) dark++;
        Assert.True(dark > 40, $"{dark} dark pixels");
    }
}
