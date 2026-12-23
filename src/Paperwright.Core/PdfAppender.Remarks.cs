using System.Globalization;
using System.Text;

namespace Paperwright.Core;

/// <summary>Highlights and notes, and taking such things away.</summary>
internal sealed partial class PdfAppender
{
    private const int HiddenFlag = 1 << 1;

    private List<string> Annotations(PdfObjects.Page page) =>
        page.Values.TryGetValue("Annots", out var existing) && _objects.Resolve(existing) is not null ? [.. _objects.Array(existing).Select(Source)] : [];

    private void Remove(IEnumerable<RemovedRemark> removed)
    {
        foreach (var group in removed.GroupBy(r => r.Page))
        {
            var page = _pages[group.Key];
            var gone = group.Select(r => r.Index).ToHashSet();
            _edited[page.Id.Number] = (page.Id, page.Values);
            page.Values["Annots"] = Raw.From($"[{string.Join(' ', Annotations(page).Where((_, i) => !gone.Contains(i)))}]");
        }
    }

    /// <summary>Keeps them in the file, so that the numbers of the others stay the same, but no longer shows them.</summary>
    private void Hide(IEnumerable<RemovedRemark> hidden)
    {
        foreach (var remark in hidden)
        {
            var id = PdfObjects.AsReference(Raw.From(Annotations(_pages[remark.Page])[remark.Index])) ?? throw new FormatException("Unusual annotation.");
            var values = Edit(id);
            var flags = values.TryGetValue("F", out var now) && _objects.Resolve(now) is { } number ? PdfObjects.ToInt(number) : 0;
            values["F"] = Raw.From((flags | HiddenFlag).ToString(CultureInfo.InvariantCulture));
        }
    }

    private void AddRemarks(PdfObjects.Page page, List<Drawing> items)
    {
        var annotations = Annotations(page);
        foreach (var item in items)
        {
            var remark = (Remark)item.Content;
            var box = $"[{Number(item.Bounds.Left)} {Number(item.Bounds.Bottom)} {Number(item.Bounds.Right)} {Number(item.Bounds.Top)}]";
            var (kind, resources) = remark is StampHighlight highlight
                ? ($"/Subtype/Highlight/QuadPoints[{string.Join(' ', highlight.Lines.Select(l => Quad(item, l)))}]/C[{Components(highlight.Colour)}]", "/ExtGState<</Blend<</BM/Multiply>>>>")
                : ($"/Subtype/Text/Name/Comment/C[{Components(StampNote.Fill)}]", "");
            var look = Stream($"/Type/XObject/Subtype/Form/BBox{box}/Resources<<{resources}>>", Encoding.ASCII.GetBytes(Look(item)));
            var author = remark.Author.Length > 0 ? $"/T{EncodeString(remark.Author)}" : "";
            var comment = remark.Comment.Length > 0 || remark is StampNote ? $"/Contents{EncodeString(remark.Comment)}" : "";
            var id = Create();
            Object(id, $"<</Type/Annot{kind}/Rect{box}/F {Pdfium.AnnotationPrint}/P {page.Id}/NM(Paperwright-{Guid.NewGuid():N})/M({Date(remark.Made)})/CreationDate({Date(remark.Made)}){author}{comment}/AP<</N {look}>>>>");
            annotations.Add(id.ToString());
        }
        page.Values["Annots"] = Raw.From($"[{string.Join(' ', annotations)}]");
    }

    /// <summary>The PDF instructions that draw a highlight or note.</summary>
    public static string Look(Drawing item)
    {
        if (item.Content is StampHighlight highlight)
            return $"/Blend gs {Components(highlight.Colour)} rg\n" + string.Concat(highlight.Lines.Select(l =>
                $"{Point(item, l.X, l.Y)} m {Point(item, l.Right, l.Y)} l {Point(item, l.Right, l.Bottom)} l {Point(item, l.X, l.Bottom)} l h f\n"));
        var size = Math.Sqrt(item.A * item.A + item.B * item.B);
        var bubble = string.Join(' ', StampNote.Bubble.Select((c, i) => $"{Point(item, c.X, c.Y)} {(i == 0 ? "m" : "l")}"));
        var writing = string.Concat(StampNote.Writing.Select(w => $"{Point(item, w.X1, w.Y)} m {Point(item, w.X2, w.Y)} l S\n"));
        return $"1 j 1 J {Number(StampNote.LineWidth * size)} w {Components(StampNote.Fill)} rg {Components(StampNote.Edge)} RG\n{bubble} h B\n{writing}";
    }

    public static string Date(DateTimeOffset time) =>
        time.ToString("'D:'yyyyMMddHHmmss", CultureInfo.InvariantCulture) + (time.Offset < TimeSpan.Zero ? "-" : "+") + time.Offset.ToString("hh\\'mm\\'", CultureInfo.InvariantCulture);

    /// <summary>The corners in the order that all readers expect: top left, top right, bottom left, bottom right.</summary>
    private static string Quad(Drawing item, Box line) =>
        $"{Point(item, line.X, line.Y)} {Point(item, line.Right, line.Y)} {Point(item, line.X, line.Bottom)} {Point(item, line.Right, line.Bottom)}";

    private static string Point(Drawing item, double across, double down) => $"{Number(item.At(across, down).X)} {Number(item.At(across, down).Y)}";

    private static string Components(Ink colour) => $"{Number(colour.Red / 255.0)} {Number(colour.Green / 255.0)} {Number(colour.Blue / 255.0)}";
}
