using System.Runtime.InteropServices;

namespace Paperwright.Core;

public sealed class PdfPasswordException(bool wrongPassword)
    : Exception(wrongPassword ? "That password is not correct." : "This PDF needs a password.");

public sealed class PdfException(string message) : Exception(message);

/// <summary>Page size in points (1/72 inch), as the reader sees the page, after any page rotation.</summary>
public readonly record struct PageSize(double Width, double Height);

/// <summary>A page of the arranged document: a page of an open PDF, with a number of quarter turns clockwise.</summary>
public sealed record PageSource(PdfFile File, int Number, int Turns = 0)
{
    public PageSize Size => File.Pages[Number] is var size && Turns % 2 == 0 ? size : new PageSize(size.Height, size.Width);
}

/// <summary>An open PDF, held in memory so the file on disk is never locked. It is never changed: see <see cref="Compose"/>.</summary>
public sealed unsafe partial class PdfFile : IDisposable
{
    private readonly byte[] _bytes;
    private readonly string? _password;
    private GCHandle _pin;
    private nint _document, _form;
    private void* _formInfo;
    private readonly Dictionary<int, IReadOnlyList<Field>> _fields = [];

    public IReadOnlyList<PageSize> Pages { get; }
    /// <summary>False when the author of a protected PDF does not allow changes to it.</summary>
    public bool MayModify { get; }
    public bool MayFill { get; }
    /// <summary>Whether comments may be added and removed.</summary>
    public bool MayAnnotate { get; }
    public bool MayPrint { get; }
    /// <summary>Whether pages may be moved, turned, removed and added.</summary>
    public bool MayArrange { get; }
    /// <summary>Whether pages may be put into another PDF.</summary>
    public bool MayCopy { get; }
    /// <summary>True when the file is encrypted, also if it opens without a password.</summary>
    public bool IsEncrypted { get; }
    /// <summary>True for a form in a format (dynamic XFA) that few programs can show.</summary>
    public bool HasUnsupportedForm { get; }
    /// <summary>True when the PDF carries a certificate-based signature, which any change will affect.</summary>
    public bool HasDigitalSignature { get; }

    public PdfFile(byte[] bytes, string? password = null)
    {
        _bytes = bytes;
        _password = password;
        lock (Pdfium.Gate)
        {
            _pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            _document = Pdfium.FPDF_LoadMemDocument64((void*)_pin.AddrOfPinnedObject(), (nuint)bytes.Length, password);
            if (_document == 0)
            {
                var error = Pdfium.LastError;
                _pin.Free();
                throw error switch
                {
                    Pdfium.ErrorPassword => new PdfPasswordException(password is not null),
                    Pdfium.ErrorSecurity => new PdfException("This PDF uses a kind of protection that Paperwright does not support."),
                    _ => new PdfException("This file is damaged or is not a PDF."),
                };
            }

            var pages = new PageSize[Pdfium.FPDF_GetPageCount(_document)];
            for (var i = 0; i < pages.Length; i++)
            {
                Pdfium.Size size;
                pages[i] = Pdfium.FPDF_GetPageSizeByIndexF(_document, i, &size) != 0 && size is { Width: > 0, Height: > 0 }
                    ? new PageSize(size.Width, size.Height)
                    : new PageSize(612, 792);
            }
            Pages = pages;
            MayModify = Pdfium.Allows(_document, Pdfium.PermissionModify);
            MayFill = Pdfium.Allows(_document, Pdfium.PermissionModify | Pdfium.PermissionAnnotate | Pdfium.PermissionFillForms);
            MayAnnotate = Pdfium.Allows(_document, Pdfium.PermissionModify | Pdfium.PermissionAnnotate);
            MayPrint = Pdfium.Allows(_document, Pdfium.PermissionPrint);
            MayArrange = Pdfium.Allows(_document, Pdfium.PermissionModify | Pdfium.PermissionArrangePages);
            MayCopy = Pdfium.Allows(_document, Pdfium.PermissionCopy);
            IsEncrypted = Pdfium.FPDF_GetSecurityHandlerRevision(_document) >= 0;
            HasUnsupportedForm = Pdfium.FPDF_GetFormType(_document) == Pdfium.FormXfa;
            HasDigitalSignature = Pdfium.FPDF_GetSignatureCount(_document) > 0;
        }
        if (Pages.Count == 0)
        {
            Dispose();
            throw new PdfException("This PDF has no pages.");
        }
    }

    /// <summary>Draws a page into a 32-bit BGRX buffer on white.</summary>
    /// <param name="quarterTurns">How far to turn the page clockwise. The width and height are those after turning.</param>
    public void Render(int pageIndex, nint pixels, int width, int height, int stride, int quarterTurns = 0, bool forPrinting = false)
    {
        lock (Pdfium.Gate)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);
            var bitmap = Pdfium.FPDFBitmap_CreateEx(width, height, Pdfium.BitmapBgrx, (void*)pixels, stride);
            if (bitmap == 0) throw new PdfException("Not enough memory to draw this page.");
            try
            {
                Pdfium.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, new CULong(0xFFFFFFFF));
                var page = Pdfium.FPDF_LoadPage(_document, pageIndex);
                if (page == 0) return; // A damaged page stays blank; the others still work.
                var flags = Pdfium.RenderAnnotations | (forPrinting ? Pdfium.RenderForPrinting : 0);
                Pdfium.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, quarterTurns, flags);
                if (OpenForm() is var form and not 0) Pdfium.FPDF_FFLDraw(form, bitmap, page, 0, 0, width, height, quarterTurns, flags);
                Pdfium.FPDF_ClosePage(page);
            }
            finally { Pdfium.FPDFBitmap_Destroy(bitmap); }
        }
    }

    /// <summary>PDFium draws form fields separately from the page, through this handle. Zero when there is no form.</summary>
    private nint OpenForm()
    {
        if (_form != 0 || Pdfium.FPDF_GetFormType(_document) == 0) return _form;
        _formInfo = NativeMemory.AllocZeroed(Pdfium.FormInfoSize);
        *(int*)_formInfo = 1; // Version
        _form = Pdfium.FPDFDOC_InitFormFillEnvironment(_document, _formInfo);
        if (_form != 0) Pdfium.FPDF_SetFormFieldHighlightAlpha(_form, 0);
        return _form;
    }

    /// <summary>The form fields on a page that can be filled in, in the order of the file.</summary>
    public IReadOnlyList<Field> FieldsOn(int pageIndex)
    {
        lock (Pdfium.Gate)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);
            if (_fields.TryGetValue(pageIndex, out var known)) return known;
            var fields = new List<Field>();
            if (MayFill && !HasUnsupportedForm && OpenForm() is var form and not 0 && Pdfium.FPDF_LoadPage(_document, pageIndex) is var page and not 0)
            {
                for (var i = 0; i < Pdfium.FPDFPage_GetAnnotCount(page); i++)
                {
                    var annotation = Pdfium.FPDFPage_GetAnnot(page, i);
                    if (annotation == 0) continue;
                    if (ReadField(form, page, annotation, pageIndex, i) is { } field) fields.Add(field);
                    Pdfium.FPDFPage_CloseAnnot(annotation);
                }
                Pdfium.FPDF_ClosePage(page);
            }
            return _fields[pageIndex] = fields;
        }
    }

    private Field? ReadField(nint form, nint page, nint annotation, int pageIndex, int index)
    {
        if (Pdfium.FPDFAnnot_GetSubtype(annotation) != Pdfium.AnnotationWidget) return null;
        FieldKind? kind = Pdfium.FPDFAnnot_GetFormFieldType(form, annotation) switch
        {
            Pdfium.FieldText => FieldKind.Text,
            Pdfium.FieldCheckBox => FieldKind.CheckBox,
            Pdfium.FieldRadio => FieldKind.Radio,
            Pdfium.FieldDropDown => FieldKind.DropDown,
            Pdfium.FieldList => FieldKind.List,
            _ => null, // Buttons that do something, and digital signatures.
        };
        var flags = Pdfium.FPDFAnnot_GetFormFieldFlags(form, annotation);
        var name = Pdfium.ReadName(form, annotation);
        Pdfium.Rect rect;
        if (kind is null || name.Length == 0 || (flags & Pdfium.FlagReadOnly) != 0
            || kind == FieldKind.Text && (flags & (Pdfium.FlagPassword | Pdfium.FlagFile)) != 0
            || (Pdfium.FPDFAnnot_GetFlags(annotation) & (Pdfium.AnnotationHidden | Pdfium.AnnotationNoView | Pdfium.AnnotationReadOnly)) != 0
            || Pdfium.FPDFAnnot_GetRect(annotation, &rect) == 0) return null;

        var size = Pages[pageIndex];
        var (x1, y1) = FromPdf(page, size, rect.Left, rect.Bottom);
        var (x2, y2) = FromPdf(page, size, rect.Right, rect.Top);
        if (Math.Abs(x1 - x2) < 1 || Math.Abs(y1 - y2) < 1) return null;

        string[] options = kind is FieldKind.DropDown or FieldKind.List
            ? [.. Enumerable.Range(0, Pdfium.FPDFAnnot_GetOptionCount(form, annotation)).Select(i => Pdfium.OptionLabel(form, annotation, i))] : [];
        var chosen = options.Where((_, i) => Pdfium.FPDFAnnot_IsOptionSelected(form, annotation, i) != 0);
        var text = kind switch
        {
            FieldKind.Text => Pdfium.ReadText(form, annotation).ReplaceLineEndings("\n"),
            FieldKind.List => string.Join('\n', chosen),
            FieldKind.DropDown => chosen.FirstOrDefault() ?? Pdfium.ReadText(form, annotation),
            _ => "",
        };
        float fontSize = 0, limit = 0;
        Pdfium.FPDFAnnot_GetFontSize(form, annotation, &fontSize);
        Pdfium.FPDFAnnot_GetNumberValue(annotation, "MaxLen", &limit);
        return new Field(name, kind.Value, pageIndex, index, Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x1 - x2), Math.Abs(y1 - y2),
            text, kind is FieldKind.CheckBox or FieldKind.Radio && Pdfium.ReadValue(annotation, "AS") is not ("" or "Off"), options, fontSize)
        {
            IsMultiline = kind == FieldKind.Text && (flags & Pdfium.FlagMultiline) != 0,
            IsEditable = kind == FieldKind.DropDown && (flags & Pdfium.FlagEditable) != 0,
            HasManyChoices = kind == FieldKind.List && (flags & Pdfium.FlagManyChoices) != 0,
            CanClear = kind == FieldKind.CheckBox || (flags & Pdfium.FlagNoToggle) == 0,
            MaxLength = kind == FieldKind.Text ? Math.Max(0, (int)limit) : 0,
            IsCalculated = Pdfium.HasScript(form, annotation, Pdfium.ScriptCalculate),
        };
    }

    /// <summary>This PDF with other values in its form and without some annotations, to show on the screen. It is not checked, so save with <see cref="Compose"/>.</summary>
    public PdfFile With(IReadOnlyDictionary<string, FieldValue> fields, IReadOnlyCollection<RemovedRemark> hidden)
    {
        var additions = new Additions(new Dictionary<int, List<Drawing>>(), new HashSet<int>(), fields) { Hidden = hidden };
        return new PdfFile(PdfAppender.Append(_bytes, Pages.Count, additions) ?? Write(additions, Pdfium.SaveFull)
            ?? throw new PdfException(fields.Count > 0 ? "This field could not be filled in." : "This comment could not be removed."), _password);
    }

    /// <summary>Returns a new PDF: this one, with things drawn into its pages and form fields filled in.</summary>
    public byte[] Compose(IReadOnlyList<Placement> placements, IReadOnlyDictionary<string, FieldValue>? fields = null)
    {
        fields ??= new Dictionary<string, FieldValue>();
        if (placements.Count == 0 && fields.Count == 0) return _bytes;
        var onPage = placements.Where(p => p.Content is not Remark).ToList();
        if (onPage.Count > 0 && !MayModify || onPage.Count < placements.Count && !MayAnnotate || fields.Count > 0 && !MayFill)
            throw new PdfException("The author of this PDF does not allow changes to it.");

        var drawings = Prepare(onPage, out var covered);
        var remarks = Prepare([.. placements.Where(p => p.Content is Remark)], out _);
        // PDFium has no simple way to add letters of our font, so there they become pictures.
        var pictures = new Lazy<SortedDictionary<int, List<Drawing>>>(() => new(drawings.ToDictionary(d => d.Key, d => d.Value.Select(AsPicture).ToList())));
        // Our own code adds only what is new. PDFium takes over for protected and damaged files, where it stores everything again:
        // after the original bytes if a digital signature depends on them, and otherwise in place of them.
        uint[] fallbacks = HasDigitalSignature ? [Pdfium.SaveIncremental, Pdfium.SaveFull] : [Pdfium.SaveFull, Pdfium.SaveIncremental];
        return Try(drawings, additions => PdfAppender.Append(_bytes, Pages.Count, additions), 20)
            ?? Try(pictures.Value, additions => Write(additions, fallbacks[0]), int.MaxValue)
            ?? Try(pictures.Value, additions => Write(additions, fallbacks[1]), int.MaxValue)
            ?? throw new PdfException("Your changes could not be added without changing something else in this PDF, so nothing was saved.");

        byte[]? Try(SortedDictionary<int, List<Drawing>> items, Func<Additions, byte[]?> write, int pagesToCompare)
        {
            var asStamps = new HashSet<int>(covered);
            while (true)
            {
                var additions = new Additions(items, asStamps, fields) { Remarks = remarks };
                var result = write(additions);
                if (result is null || FindProblems(result, additions, pagesToCompare) is not { } problems) return null;
                if (problems.Count == 0) return result;
                // Some pages end with a clip or scale still switched on, which would also apply to anything drawn after it.
                // There the additions go in as a locked stamp, which such leftovers cannot reach.
                var before = asStamps.Count;
                asStamps.UnionWith(problems);
                if (asStamps.Count == before) return null;
            }
        }
    }

    private static Drawing AsPicture(Drawing item) =>
        item.Content is Outlined outlined ? item with { Content = outlined.ToImage(Math.Sqrt(item.C * item.C + item.D * item.D)) } : item;

    /// <summary>Makes a new PDF of these pages. The bookmarks, form and properties are those of <paramref name="main"/>. It has no password.</summary>
    public static byte[] Arrange(PdfFile main, IReadOnlyList<PageSource> pages)
    {
        const int pagesToCompare = 20;
        List<PdfFile> files = [main, .. pages.Select(p => p.File).Distinct().Where(f => f != main)];
        if (!main.MayArrange || files.Skip(1).Any(f => !f.MayCopy)) throw new PdfException("The author of this PDF does not allow changes to its pages.");
        var arranged = pages.Select(p => new ArrangedPage(files.IndexOf(p.File), p.Number, p.Turns)).ToList();
        // Protected and damaged files are first stored in a plain way by PDFium.
        foreach (var plain in (bool[])[false, true])
        {
            byte[] result;
            try { result = PdfArranger.Arrange([.. files.Select(f => plain || !f.IsPlain() ? f.ToPlain() : f._bytes)], arranged); }
            catch (FormatException) { continue; }
            if (IsRight(result, plain)) return result;
        }
        throw new PdfException("The pages could not be arranged without changing how they look, so nothing was saved.");

        bool IsRight(byte[] result, bool plain)
        {
            try
            {
                using var check = new PdfFile(result);
                if (check.Pages.Count != pages.Count) return false;
                for (var i = 0; i < pages.Count; i++)
                    if (Math.Abs(check.Pages[i].Width - pages[i].Size.Width) > 0.01 || Math.Abs(check.Pages[i].Height - pages[i].Size.Height) > 0.01) return false;
                var step = Math.Max(1, (double)pages.Count / pagesToCompare);
                for (double i = 0; i < pages.Count; i += step)
                    {
                    var expected = pages[(int)i];
                    // PDFium draws the edges and arrows of empty fields a little differently once they are pictures.
                    var ignored = plain && expected.File != main ? expected.File.FieldsOn(expected.Number).Where(f => f.Text.Length == 0 || f.Kind == FieldKind.DropDown) : [];
                    if (!LooksLike(check, (int)i, expected, [.. ignored.Select(f => f.Turned(expected.Turns, expected.File.Pages[expected.Number]))])) return false;
                }
                return true;
            }
            catch (Exception e) when (e is PdfException or PdfPasswordException) { return false; }
        }
    }

    private static bool LooksLike(PdfFile result, int number, PageSource expected, List<Field> ignored)
    {
        const int longestSide = 900, visible = 64;
        var (width, height) = PixelSize(expected.Size, longestSide);
        byte[] before = new byte[width * height * 4], after = new byte[before.Length];
        fixed (byte* data = before) expected.File.Render(expected.Number, (nint)data, width, height, width * 4, expected.Turns);
        fixed (byte* data = after) result.Render(number, (nint)data, width, height, width * 4);
        // A turned page is drawn in another order, which moves some edges by a hair.
        var allowed = expected.Turns == 0 ? 3 : width * height / 200;
        var different = 0;
        var scale = width / expected.Size.Width;
        for (var i = 0; i < before.Length; i += 4)
            if (Math.Abs(before[i] - after[i]) > visible || Math.Abs(before[i + 1] - after[i + 1]) > visible || Math.Abs(before[i + 2] - after[i + 2]) > visible)
            {
                double x = i / 4 % width / scale, y = i / 4 / width / scale;
                const double edge = 2;
                if (!ignored.Any(f => x > f.X - edge && x < f.X + f.Width + edge && y > f.Y - edge && y < f.Y + f.Height + edge) && ++different > allowed) return false;
            }
        return true;
    }

    private static (int Width, int Height) PixelSize(PageSize size, int longestSide)
    {
        var scale = longestSide / Math.Max(size.Width, size.Height);
        return (Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
    }

    /// <summary>Whether our own code reads this file, and in the same way as PDFium.</summary>
    private bool IsPlain()
    {
        try { return new PdfObjects(_bytes).ReadPages().Count == Pages.Count; }
        catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException or ArgumentException
            or KeyNotFoundException or InvalidOperationException or InvalidDataException) { return false; }
    }

    private byte[] ToPlain()
    {
        lock (Pdfium.Gate)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);
            return Pdfium.Save(_document, Pdfium.SaveWithoutPassword) ?? throw new PdfException("This PDF is too damaged to arrange its pages.");
        }
    }

    /// <summary>Works out where each image goes in PDF space, which handles rotated and cropped pages.</summary>
    /// <param name="covered">Pages where a form field or note would hide part of an image, unless the image is a stamp above it.</param>
    private SortedDictionary<int, List<Drawing>> Prepare(IReadOnlyList<Placement> placements, out HashSet<int> covered)
    {
        var drawings = new SortedDictionary<int, List<Drawing>>();
        covered = [];
        lock (Pdfium.Gate)
        {
            foreach (var group in placements.GroupBy(p => p.Page))
            {
                var page = Pdfium.FPDF_LoadPage(_document, group.Key);
                if (page == 0) throw new PdfException($"Page {group.Key + 1} is damaged and cannot be changed.");
                try
                {
                    var items = drawings[group.Key] = [.. group.Select(p => ToDrawing(page, Pages[group.Key], p))];
                    if (HasOverlap(page, items)) covered.Add(group.Key);
                }
                finally { Pdfium.FPDF_ClosePage(page); }
            }
        }
        return drawings;
    }

    private static Drawing ToDrawing(nint page, PageSize size, Placement p)
    {
        (double X, double Y) Corner(double across, double down)
        {
            var (x, y) = p.PointAt(across, down);
            return ToPdf(page, size, x, y);
        }
        var origin = Corner(0, 1);
        var right = Corner(1, 1);
        var top = Corner(0, 0);
        var far = Corner(1, 0);
        double[] xs = [origin.X, right.X, top.X, far.X], ys = [origin.Y, right.Y, top.Y, far.Y];
        return new Drawing(p.Content, right.X - origin.X, right.Y - origin.Y, top.X - origin.X, top.Y - origin.Y, origin.X, origin.Y,
            new Pdfium.Rect { Left = (float)xs.Min(), Bottom = (float)ys.Min(), Right = (float)xs.Max(), Top = (float)ys.Max() });
    }

    private static bool HasOverlap(nint page, List<Drawing> items)
    {
        for (var i = Pdfium.FPDFPage_GetAnnotCount(page) - 1; i >= 0; i--)
        {
            var annotation = Pdfium.FPDFPage_GetAnnot(page, i);
            if (annotation == 0) continue;
            Pdfium.Rect found = default;
            var counts = Pdfium.FPDFAnnot_GetSubtype(annotation) is not (Pdfium.AnnotationLink or Pdfium.AnnotationPopup)
                && Pdfium.FPDFAnnot_GetRect(annotation, &found) != 0;
            Pdfium.FPDFPage_CloseAnnot(annotation);
            var area = found;
            if (counts && items.Any(d => d.Bounds.Left < Math.Max(area.Left, area.Right) && d.Bounds.Right > Math.Min(area.Left, area.Right)
                && d.Bounds.Bottom < Math.Max(area.Bottom, area.Top) && d.Bounds.Top > Math.Min(area.Bottom, area.Top))) return true;
        }
        return false;
    }

    /// <summary>Reopens a result and returns the pages where an addition is not where it should be or something else changed.</summary>
    /// <returns>Null if the result cannot be read.</returns>
    private HashSet<int>? FindProblems(byte[] bytes, Additions additions, int pagesToCompare)
    {
        try
        {
            using var check = new PdfFile(bytes, _password);
            if (!check.Pages.SequenceEqual(Pages)) return null;
            foreach (var value in additions.Fields.Values)
                if (check.FieldsOn(value.Page).FirstOrDefault(f => f.Index == value.Index)?.Value != value) return null;

            foreach (var (number, expected) in additions.Remarks)
            {
                lock (Pdfium.Gate)
                {
                    var page = Pdfium.FPDF_LoadPage(check._document, number);
                    if (page == 0) return null;
                    // They come after everything else.
                    var first = Pdfium.FPDFPage_GetAnnotCount(page) - expected.Count;
                    var right = first >= 0 && expected.Select((r, i) => IsRemarkAt(page, first + i, r)).All(r => r);
                    Pdfium.FPDF_ClosePage(page);
                    if (!right) return null;
                }
            }

            var problems = new HashSet<int>();
            foreach (var (number, expected) in additions.Drawings)
            {
                lock (Pdfium.Gate)
                {
                    var page = Pdfium.FPDF_LoadPage(check._document, number);
                    if (page == 0) return null;
                    var stamps = additions.AsStamps.Contains(number);
                    // What was added comes last.
                    var next = stamps ? Pdfium.FPDFPage_GetAnnotCount(page) - expected.Count - (additions.Remarks.GetValueOrDefault(number)?.Count ?? 0) : Pdfium.FPDFPage_CountObjects(page) - expected.Sum(e => e.ObjectCount);
                    if (next < 0) problems.Add(number);
                    else foreach (var item in expected)
                        for (var i = stamps ? 1 : item.ObjectCount; i > 0; i--, next++)
                            if (!(stamps ? IsStampAt(page, next, item) : IsDrawnAt(page, next, item))) problems.Add(number);
                    Pdfium.FPDF_ClosePage(page);
                }
            }
            // Drawing every page of a long document takes too long, so compare some that are spread over it.
            var pages = additions.Drawings.Keys.Union(additions.Remarks.Keys).Union(additions.Fields.Values.Select(f => f.Page)).Order().ToList();
            var step = Math.Max(1, (double)pages.Count / pagesToCompare);
            for (double i = 0; i < pages.Count; i += step)
            {
                var number = pages[(int)i];
                var filled = FieldsOn(number).Where(f => additions.Fields.ContainsKey(f.Name));
                if (LooksDifferent(check, number, [.. (additions.Drawings.GetValueOrDefault(number) ?? []).Concat(additions.Remarks.GetValueOrDefault(number) ?? []).Select(d => d.Bounds)], filled)) problems.Add(number);
            }
            return problems;
        }
        catch (Exception e) when (e is PdfException or PdfPasswordException) { return null; }
    }

    private static bool IsDrawnAt(nint page, int index, Drawing expected)
    {
        var item = Pdfium.FPDFPage_GetObject(page, index);
        Pdfium.Rect found;
        if (Pdfium.FPDFClipPath_CountPaths(Pdfium.FPDFPageObj_GetClipPath(item)) > 0
            || Pdfium.FPDFPageObj_GetBounds(item, &found.Left, &found.Bottom, &found.Right, &found.Top) == 0) return false;
        // An image fills its place. Letters and marks lie somewhere in it.
        return expected.Content is StampImage
            ? Pdfium.FPDFPageObj_GetType(item) == Pdfium.ObjectImage && Matches(found, expected.Bounds)
            : Pdfium.FPDFPageObj_GetType(item) == (expected.Content is StampText ? Pdfium.ObjectText : Pdfium.ObjectPath)
                && (found.Left + found.Right) / 2 is var x && x >= expected.Bounds.Left && x <= expected.Bounds.Right
                && (found.Bottom + found.Top) / 2 is var y && y >= expected.Bounds.Bottom && y <= expected.Bounds.Top;
    }

    private static bool IsStampAt(nint page, int index, Drawing expected)
    {
        var annotation = Pdfium.FPDFPage_GetAnnot(page, index);
        if (annotation == 0) return false;
        Pdfium.Rect found;
        var result = Pdfium.FPDFAnnot_GetSubtype(annotation) is Pdfium.AnnotationStamp or Pdfium.AnnotationWidget
            && Pdfium.FPDFAnnot_GetRect(annotation, &found) != 0 && Matches(found, expected.Bounds);
        Pdfium.FPDFPage_CloseAnnot(annotation);
        return result;
    }

    private static bool Matches(Pdfium.Rect a, Pdfium.Rect b)
    {
        const double tolerance = 0.1;
        return Math.Abs(a.Left - b.Left) < tolerance && Math.Abs(a.Right - b.Right) < tolerance
            && Math.Abs(a.Bottom - b.Bottom) < tolerance && Math.Abs(a.Top - b.Top) < tolerance;
    }

    /// <summary>Draws a page of both files and compares everything around what was added or filled in.</summary>
    private bool LooksDifferent(PdfFile other, int page, List<Pdfium.Rect> added, IEnumerable<Field> filled)
    {
        const int longestSide = 900, visible = 48, allowed = 3;
        var size = Pages[page];
        var scale = longestSide / Math.Max(size.Width, size.Height);
        int width = Math.Max(1, (int)(size.Width * scale)), height = Math.Max(1, (int)(size.Height * scale));
        byte[] before = Draw(this), after = Draw(other);

        // Blank the places of the changes in both.
        lock (Pdfium.Gate)
        {
            var handle = Pdfium.FPDF_LoadPage(_document, page);
            foreach (var (left, top, right, bottom) in added.Select(d => OnScreen(handle, d)).Concat(filled.Select(OfField)))
                for (var y = Math.Max(0, top - 2); y < Math.Min(height, bottom + 2); y++)
                {
                    int start = Math.Clamp(left - 2, 0, width), end = Math.Clamp(right + 2, start, width);
                    before.AsSpan((y * width + start) * 4, (end - start) * 4).Clear();
                    after.AsSpan((y * width + start) * 4, (end - start) * 4).Clear();
                }
            Pdfium.FPDF_ClosePage(handle);
        }
        var different = 0;
        for (var i = 0; i < before.Length; i += 4)
            if (Math.Abs(before[i] - after[i]) > visible || Math.Abs(before[i + 1] - after[i + 1]) > visible || Math.Abs(before[i + 2] - after[i + 2]) > visible)
                if (++different > allowed) return true;
        return false;

        byte[] Draw(PdfFile file)
        {
            var pixels = new byte[width * height * 4];
            fixed (byte* data = pixels) file.Render(page, (nint)data, width, height, width * 4);
            return pixels;
        }

        (int Left, int Top, int Right, int Bottom) OfField(Field f) =>
            ((int)(f.X * scale), (int)(f.Y * scale), (int)Math.Ceiling((f.X + f.Width) * scale), (int)Math.Ceiling((f.Y + f.Height) * scale));

        (int Left, int Top, int Right, int Bottom) OnScreen(nint handle, Pdfium.Rect r)
        {
            int x1, y1, x2, y2;
            Pdfium.FPDF_PageToDevice(handle, 0, 0, width, height, 0, r.Left, r.Bottom, &x1, &y1);
            Pdfium.FPDF_PageToDevice(handle, 0, 0, width, height, 0, r.Right, r.Top, &x2, &y2);
            return (Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
        }
    }

    private byte[]? Write(Additions additions, uint flags)
    {
        // Work on a second copy so the open document stays as it was.
        using var copy = new PdfFile(_bytes, _password);
        lock (Pdfium.Gate)
        {
            copy.Remove(additions);
            foreach (var group in additions.Fields.Values.GroupBy(f => f.Page)) copy.Fill(group.Key, [.. group]);
            foreach (var (number, items) in additions.Drawings)
            {
                var page = Pdfium.FPDF_LoadPage(copy._document, number);
                if (page == 0) throw new PdfException($"Page {number + 1} is damaged and cannot be changed.");
                try
                {
                    var asStamp = additions.AsStamps.Contains(number);
                    foreach (var item in items) Insert(copy._document, page, item, asStamp);
                    if (!asStamp && Pdfium.FPDFPage_GenerateContent(page) == 0)
                        throw new PdfException($"The image could not be added to page {number + 1}.");
                }
                finally { Pdfium.FPDF_ClosePage(page); }
            }
            foreach (var (number, items) in additions.Remarks)
            {
                var page = Pdfium.FPDF_LoadPage(copy._document, number);
                foreach (var item in items) InsertRemark(page, item);
                Pdfium.FPDF_ClosePage(page);
            }
            var saved = Pdfium.Save(copy._document, flags);
            return saved is not null && flags == Pdfium.SaveIncremental ? AppendedIndex.Complete(saved) : saved;
        }
    }

    /// <summary>Lets PDFium fill in fields as if someone typed and clicked there.</summary>
    private void Fill(int number, List<FieldValue> values)
    {
        var fields = FieldsOn(number);
        var form = OpenForm();
        var page = Pdfium.FPDF_LoadPage(_document, number);
        if (page == 0 || form == 0) throw new PdfException($"Page {number + 1} is damaged and cannot be changed.");
        Pdfium.FORM_OnAfterLoadPage(page, form);
        foreach (var value in values)
        {
            if (fields.FirstOrDefault(f => f.Index == value.Index) is not { } field) continue; // The check afterwards finds that it is missing.
            var annotation = Pdfium.FPDFPage_GetAnnot(page, value.Index);
            if (field.IsButton)
            {
                Pdfium.Rect rect;
                if (field.IsOn != value.IsOn && Pdfium.FPDFAnnot_GetRect(annotation, &rect) != 0)
                {
                    double x = (rect.Left + rect.Right) / 2, y = (rect.Top + rect.Bottom) / 2;
                    Pdfium.FORM_OnLButtonDown(form, page, 0, x, y);
                    Pdfium.FORM_OnLButtonUp(form, page, 0, x, y);
                }
            }
            else
            {
                Pdfium.FORM_SetFocusedAnnot(form, annotation);
                if (field.Kind == FieldKind.List)
                    for (var i = 0; i < field.Options.Count; i++)
                        Pdfium.FORM_SetIndexSelected(form, page, i, value.Text.Split('\n').Contains(field.Options[i]) ? 1 : 0);
                else if (field.Kind == FieldKind.DropDown && field.Options.ToList().IndexOf(value.Text) is var option and >= 0)
                    Pdfium.FORM_SetIndexSelected(form, page, option, 1);
                else
                {
                    Pdfium.FORM_SelectAllText(form, page);
                    var typed = value.Text.Replace("\n", "\r\n");
                    if (field.Kind == FieldKind.DropDown)
                    {
                        // Only a key press makes PDFium let go of the option chosen before.
                        const int backspace = 8;
                        Pdfium.FORM_OnChar(form, page, typed.Length > 0 ? typed[0] : backspace, 0);
                        typed = typed.Length > 0 ? typed[1..] : "";
                    }
                    if (typed.Length > 0 || field.Kind == FieldKind.Text) Pdfium.FORM_ReplaceSelection(form, page, typed);
                }
            }
            Pdfium.FORM_ForceToKillFocus(form);
            Pdfium.FPDFPage_CloseAnnot(annotation);
        }
        Pdfium.FORM_OnBeforeClosePage(page, form);
        Pdfium.FPDF_ClosePage(page);
        _fields.Remove(number);
    }

    private static void Insert(nint document, nint page, Drawing item, bool asStamp)
    {
        var (pixels, width, height) = ((StampImage)item.Content).DecodeBgra();
        var image = Pdfium.FPDFPageObj_NewImageObj(document);
        var inserted = false;
        try
        {
            fixed (byte* data = pixels)
            {
                var bitmap = Pdfium.FPDFBitmap_CreateEx(width, height, Pdfium.BitmapBgra, data, width * 4);
                if (bitmap == 0) throw new PdfException("Not enough memory to add the image.");
                var ok = Pdfium.FPDFImageObj_SetBitmap(&page, 1, image, bitmap) != 0;
                Pdfium.FPDFBitmap_Destroy(bitmap);
                if (!ok) throw new PdfException("The image could not be added to the PDF.");
            }
            Pdfium.FPDFImageObj_SetMatrix(image, item.A, item.B, item.C, item.D, item.E, item.F);
            if (asStamp)
            {
                var annotation = Pdfium.FPDFPage_CreateAnnot(page, Pdfium.AnnotationStamp);
                var bounds = item.Bounds;
                inserted = Pdfium.FPDFAnnot_SetRect(annotation, &bounds) != 0 && Pdfium.FPDFAnnot_AppendObject(annotation, image) != 0;
                Pdfium.FPDFAnnot_SetFlags(annotation, Pdfium.AnnotationPrint | Pdfium.AnnotationReadOnly | Pdfium.AnnotationLocked);
                Pdfium.FPDFPage_CloseAnnot(annotation);
                if (!inserted) throw new PdfException("The image could not be added to the PDF.");
            }
            else
            {
                Pdfium.FPDFPage_InsertObject(page, image);
                inserted = true;
            }
        }
        finally { if (!inserted) Pdfium.FPDFPageObj_Destroy(image); }
    }

    private static (double X, double Y) FromPdf(nint page, PageSize size, double x, double y)
    {
        const int precision = 1000;
        int viewX, viewY;
        Pdfium.FPDF_PageToDevice(page, 0, 0, (int)Math.Round(size.Width * precision), (int)Math.Round(size.Height * precision), 0, x, y, &viewX, &viewY);
        return ((double)viewX / precision, (double)viewY / precision);
    }

    private static (double X, double Y) ToPdf(nint page, PageSize size, double x, double y)
    {
        const int precision = 1000; // The API takes whole numbers, so work in thousandths of a point.
        double pdfX, pdfY;
        Pdfium.FPDF_DeviceToPage(page, 0, 0, (int)Math.Round(size.Width * precision), (int)Math.Round(size.Height * precision), 0,
            (int)Math.Round(x * precision), (int)Math.Round(y * precision), &pdfX, &pdfY);
        return (pdfX, pdfY);
    }

    public void Dispose()
    {
        lock (Pdfium.Gate)
        {
            if (_document == 0) return;
            if (_form != 0) Pdfium.FPDFDOC_ExitFormFillEnvironment(_form);
            NativeMemory.Free(_formInfo);
            _form = 0;
            _formInfo = null;
            Pdfium.FPDF_CloseDocument(_document);
            _document = 0;
            _pin.Free();
        }
    }
}
