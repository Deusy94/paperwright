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
        foreach (var name in (string[])["contract.pdf", "open-state.pdf", "form.pdf", "compressed.pdf", "linearized.pdf", "broken-xref.pdf"]) data.Add(name, 0, null);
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

    [Fact]
    public void Appended_index_stream_is_complete()
    {
        var bytes = Samples.Bytes("compressed.pdf");
        using var pdf = new PdfFile(bytes);
        var signed = pdf.Compose([new Placement(Guid.NewGuid(), 0, 10, 10, 80, 40, Samples.Quarters())]);
        Assert.True(signed.AsSpan().StartsWith(bytes));
        var text = Encoding.Latin1.GetString(signed);
        var index = text[int.Parse(text[(text.LastIndexOf("startxref") + 9)..text.LastIndexOf("%%EOF")])..];
        Assert.Matches(@"^\d+ 0 obj\s*<</Type/XRef", index);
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
