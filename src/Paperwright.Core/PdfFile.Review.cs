namespace Paperwright.Core;

/// <summary>Reading text, and highlights and comments.</summary>
public sealed unsafe partial class PdfFile
{
    /// <summary>The text of a page in reading order. It is empty for a scan.</summary>
    public PageText TextOn(int pageIndex)
    {
        lock (Pdfium.Gate)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);
            var page = Pdfium.FPDF_LoadPage(_document, pageIndex);
            if (page == 0) return new PageText([]);
            var text = Pdfium.FPDFText_LoadPage(page);
            try { return new PageText(text == 0 ? [] : ReadLetters(page, text, Pages[pageIndex])); }
            finally
            {
                if (text != 0) Pdfium.FPDFText_ClosePage(text);
                Pdfium.FPDF_ClosePage(page);
            }
        }
    }

    private static List<Letter> ReadLetters(nint page, nint text, PageSize size)
    {
        // From PDF space to the page as it is seen. Asking PDFium for every corner would take far longer.
        const double far = 1000;
        var (originX, originY) = FromPdf(page, size, 0, 0);
        var (rightX, rightY) = FromPdf(page, size, far, 0);
        var (upX, upY) = FromPdf(page, size, 0, far);
        double a = (rightX - originX) / far, b = (rightY - originY) / far, c = (upX - originX) / far, d = (upY - originY) / far;

        var count = Pdfium.FPDFText_CountChars(text);
        var letters = new List<Letter>(Math.Max(0, count));
        for (var i = 0; i < count; i++)
        {
            var unicode = Pdfium.FPDFText_GetUnicode(text, i);
            var drawn = Pdfium.FPDFText_IsGenerated(text, i) != 1;
            Box box = default;
            var direction = 0;
            double left, right, bottom, top;
            if (drawn && Pdfium.FPDFText_GetCharBox(text, i, &left, &right, &bottom, &top) != 0)
            {
                Pdfium.Matrix matrix;
                Pdfium.Rect loose;
                if (Pdfium.FPDFText_GetMatrix(text, i, &matrix) == 0) matrix = new Pdfium.Matrix { A = 1, D = 1 };
                const double upright = 0.02, tallest = 4;
                // The whole height of the line, where PDFium knows it. Some fonts claim to be absurdly tall.
                if (Math.Abs(matrix.B) <= Math.Abs(matrix.A) * upright && matrix.A > 0 && Pdfium.FPDFText_GetLooseCharBox(text, i, &loose) != 0
                    && Math.Abs(loose.Top - loose.Bottom) is var height && height > 0 && height < tallest * Math.Max(top - bottom, right - left))
                    (left, right, bottom, top) = (Math.Min(left, loose.Left), Math.Max(right, loose.Right), Math.Min(bottom, loose.Bottom), Math.Max(top, loose.Top));
                box = Box.Between(a * left + c * bottom + originX, b * left + d * bottom + originY, a * right + c * top + originX, b * right + d * top + originY);
                double alongX = a * matrix.A + c * matrix.B, alongY = b * matrix.A + d * matrix.B;
                direction = Math.Abs(alongX) >= Math.Abs(alongY) ? alongX >= 0 ? 0 : 2 : alongY >= 0 ? 1 : 3;
            }
            else drawn = false;
            if (unicode is > char.MaxValue and <= 0x10FFFF)
                foreach (var half in char.ConvertFromUtf32((int)unicode)) letters.Add(new Letter(half, box, direction, drawn));
            else letters.Add(new Letter((char)unicode, box, direction, drawn));
        }
        return letters;
    }

    /// <summary>What reviewers have added to a page: notes, marked text and drawings.</summary>
    public IReadOnlyList<ExistingRemark> RemarksOn(int pageIndex)
    {
        lock (Pdfium.Gate)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);
            var page = Pdfium.FPDF_LoadPage(_document, pageIndex);
            if (page == 0) return [];
            try
            {
                var count = Pdfium.FPDFPage_GetAnnotCount(page);
                var windows = new Dictionary<int, int>();
                var answers = new Dictionary<int, int>(); // To which other remark.
                var found = new List<ExistingRemark>();
                for (var i = 0; i < count; i++)
                {
                    var annotation = Pdfium.FPDFPage_GetAnnot(page, i);
                    if (annotation == 0) continue;
                    if (Linked("IRT") is { } question) answers[i] = question;
                    if (Linked("Popup") is { } window) windows[i] = window;
                    if (ReadRemark(page, annotation, pageIndex, i) is { } remark) found.Add(remark);
                    Pdfium.FPDFPage_CloseAnnot(annotation);

                    int? Linked(string key)
                    {
                        var other = Pdfium.FPDFAnnot_GetLinkedAnnot(annotation, key);
                        if (other == 0) return null;
                        var index = Pdfium.FPDFPage_GetAnnotIndex(page, other);
                        Pdfium.FPDFPage_CloseAnnot(other);
                        return index >= 0 && index != i ? index : null;
                    }
                }
                return [.. found.Select(r => r with { IsAnswer = answers.ContainsKey(r.Index), Together = Together(r.Index) })];

                List<int> Together(int index)
                {
                    var all = new List<int> { index };
                    for (var i = 0; i < all.Count; i++)
                    {
                        if (windows.TryGetValue(all[i], out var window) && !all.Contains(window)) all.Add(window);
                        all.AddRange(answers.Where(a => a.Value == all[i] && !all.Contains(a.Key)).Select(a => a.Key).ToList());
                    }
                    return all;
                }
            }
            finally { Pdfium.FPDF_ClosePage(page); }
        }
    }

    private ExistingRemark? ReadRemark(nint page, nint annotation, int pageIndex, int index)
    {
        var kind = Pdfium.FPDFAnnot_GetSubtype(annotation) switch
        {
            Pdfium.AnnotationNote => "Note",
            3 => "Text box",
            >= 4 and <= 8 => "Drawing",
            Pdfium.AnnotationHighlight => "Highlight",
            10 or 11 => "Underline",
            12 => "Strikethrough",
            Pdfium.AnnotationStamp => "Stamp",
            14 => "Insertion",
            15 => "Drawing",
            _ => null,
        };
        var flags = Pdfium.FPDFAnnot_GetFlags(annotation);
        Pdfium.Rect rect;
        if (kind is null || (flags & (Pdfium.AnnotationHidden | Pdfium.AnnotationNoView)) != 0 || Pdfium.FPDFAnnot_GetRect(annotation, &rect) == 0) return null;
        // Someone's “accepted” or “done” is stored as a note too.
        if (Pdfium.ReadValue(annotation, "StateModel").Length > 0) return null;
        var comment = Pdfium.ReadValue(annotation, "Contents").ReplaceLineEndings("\n").Trim();
        if (kind == "Stamp" && comment.Length == 0) return null; // Pictures and signatures.
        var (x1, y1) = FromPdf(page, Pages[pageIndex], rect.Left, rect.Bottom);
        var (x2, y2) = FromPdf(page, Pages[pageIndex], rect.Right, rect.Top);
        return new ExistingRemark(pageIndex, index, kind, Pdfium.ReadValue(annotation, "T").Trim(), comment, Box.Between(x1, y1, x2, y2),
            false, MayAnnotate && (flags & (Pdfium.AnnotationReadOnly | Pdfium.AnnotationLocked)) == 0, [index]);
    }

    /// <summary>Returns a new PDF without some annotations. The others get new numbers.</summary>
    public byte[] Without(IReadOnlyCollection<RemovedRemark> removed)
    {
        if (removed.Count == 0) return _bytes;
        if (!MayAnnotate) throw new PdfException("The author of this PDF does not allow changes to it.");
        var additions = new Additions(new Dictionary<int, List<Drawing>>(), new HashSet<int>(), new Dictionary<string, FieldValue>()) { Removed = removed };
        foreach (var write in (Func<byte[]?>[])[() => PdfAppender.Append(_bytes, Pages.Count, additions), () => Write(additions, Pdfium.SaveFull), () => Write(additions, Pdfium.SaveIncremental)])
            if (write() is { } result && IsWithout(result, removed)) return result;
        throw new PdfException("The comments could not be removed without changing something else in this PDF, so nothing was saved.");
    }

    private bool IsWithout(byte[] result, IReadOnlyCollection<RemovedRemark> removed)
    {
        const int pagesToCompare = 20;
        try
        {
            using var check = new PdfFile(result, _password);
            if (!check.Pages.SequenceEqual(Pages)) return false;
            var groups = removed.GroupBy(r => r.Page).ToList();
            foreach (var group in groups) if (check.CountAnnotations(group.Key) != CountAnnotations(group.Key) - group.Count()) return false;
            var step = Math.Max(1, (double)groups.Count / pagesToCompare);
            for (double i = 0; i < groups.Count; i += step)
                if (LooksDifferent(check, groups[(int)i].Key, AreasOf(groups[(int)i]), [])) return false;
            return true;
        }
        catch (Exception e) when (e is PdfException or PdfPasswordException) { return false; }
    }

    private int CountAnnotations(int number)
    {
        lock (Pdfium.Gate)
        {
            var page = Pdfium.FPDF_LoadPage(_document, number);
            if (page == 0) return 0;
            var count = Pdfium.FPDFPage_GetAnnotCount(page);
            Pdfium.FPDF_ClosePage(page);
            return count;
        }
    }

    private List<Pdfium.Rect> AreasOf(IEnumerable<RemovedRemark> remarks)
    {
        lock (Pdfium.Gate)
        {
            var areas = new List<Pdfium.Rect>();
            foreach (var group in remarks.GroupBy(r => r.Page))
            {
                var page = Pdfium.FPDF_LoadPage(_document, group.Key);
                foreach (var remark in group)
                {
                    var annotation = Pdfium.FPDFPage_GetAnnot(page, remark.Index);
                    if (annotation == 0) continue;
                    Pdfium.Rect rect;
                    // Lines may reach over the edge, and notes keep their size and are drawn from their corner.
                    const float reach = 24;
                    if (Pdfium.FPDFAnnot_GetRect(annotation, &rect) != 0)
                        areas.Add(new Pdfium.Rect { Left = rect.Left - reach, Right = rect.Right + reach, Top = rect.Top + reach, Bottom = rect.Bottom - reach });
                    Pdfium.FPDFPage_CloseAnnot(annotation);
                }
                Pdfium.FPDF_ClosePage(page);
            }
            return areas;
        }
    }

    /// <summary>Lets PDFium take annotations out, or hide them.</summary>
    private void Remove(Additions additions)
    {
        foreach (var group in additions.Removed.GroupBy(r => r.Page))
        {
            var page = Pdfium.FPDF_LoadPage(_document, group.Key);
            foreach (var remark in group.OrderByDescending(r => r.Index)) Pdfium.FPDFPage_RemoveAnnot(page, remark.Index);
            Pdfium.FPDF_ClosePage(page);
        }
        foreach (var remark in additions.Hidden)
        {
            var page = Pdfium.FPDF_LoadPage(_document, remark.Page);
            var annotation = Pdfium.FPDFPage_GetAnnot(page, remark.Index);
            Pdfium.FPDFAnnot_SetFlags(annotation, Pdfium.FPDFAnnot_GetFlags(annotation) | Pdfium.AnnotationHidden);
            Pdfium.FPDFPage_CloseAnnot(annotation);
            Pdfium.FPDF_ClosePage(page);
        }
    }

    private static void InsertRemark(nint page, Drawing item)
    {
        var remark = (Remark)item.Content;
        var highlight = remark as StampHighlight;
        var annotation = Pdfium.FPDFPage_CreateAnnot(page, highlight is null ? Pdfium.AnnotationNote : Pdfium.AnnotationHighlight);
        if (annotation == 0) throw new PdfException("The comment could not be added to the PDF.");
        var bounds = item.Bounds;
        Pdfium.FPDFAnnot_SetRect(annotation, &bounds);
        Pdfium.FPDFAnnot_SetFlags(annotation, Pdfium.AnnotationPrint);
        var colour = highlight?.Colour ?? StampNote.Fill;
        Pdfium.FPDFAnnot_SetColor(annotation, 0, colour.Red, colour.Green, colour.Blue, 255);
        foreach (var line in highlight?.Lines ?? [])
        {
            var (a, b, c, d) = (item.At(line.X, line.Y), item.At(line.Right, line.Y), item.At(line.X, line.Bottom), item.At(line.Right, line.Bottom));
            var corners = new Pdfium.Quad
            {
                X1 = (float)a.X, Y1 = (float)a.Y, X2 = (float)b.X, Y2 = (float)b.Y, X3 = (float)c.X, Y3 = (float)c.Y, X4 = (float)d.X, Y4 = (float)d.Y,
            };
            Pdfium.FPDFAnnot_AppendAttachmentPoints(annotation, &corners);
        }
        Pdfium.SetValue(annotation, "NM", $"Paperwright-{Guid.NewGuid():N}");
        Pdfium.SetValue(annotation, "M", PdfAppender.Date(remark.Made));
        if (remark.Author.Length > 0) Pdfium.SetValue(annotation, "T", remark.Author);
        if (remark.Comment.Length > 0) Pdfium.SetValue(annotation, "Contents", remark.Comment.Replace('\n', '\r'));
        // A highlight needs a way to blend that cannot be given here. Readers draw it from its corners themselves.
        if (highlight is null) Pdfium.SetLook(annotation, PdfAppender.Look(item));
        Pdfium.FPDFPage_CloseAnnot(annotation);
    }

    private static bool IsRemarkAt(nint page, int index, Drawing expected)
    {
        var annotation = Pdfium.FPDFPage_GetAnnot(page, index);
        if (annotation == 0) return false;
        Pdfium.Rect found;
        var remark = (Remark)expected.Content;
        var result = Pdfium.FPDFAnnot_GetSubtype(annotation) == (remark is StampHighlight ? Pdfium.AnnotationHighlight : Pdfium.AnnotationNote)
            && Pdfium.FPDFAnnot_GetRect(annotation, &found) != 0 && Matches(found, expected.Bounds)
            && Pdfium.ReadValue(annotation, "Contents").ReplaceLineEndings("\n") == remark.Comment && Pdfium.ReadValue(annotation, "T") == remark.Author;
        Pdfium.FPDFPage_CloseAnnot(annotation);
        return result;
    }
}
