using System.Runtime.InteropServices;

namespace Paperwright.Core;

public sealed class PdfPasswordException(bool wrongPassword)
    : Exception(wrongPassword ? "That password is not correct." : "This PDF needs a password.");

public sealed class PdfException(string message) : Exception(message);

/// <summary>Page size in points (1/72 inch), as the reader sees the page, after any page rotation.</summary>
public readonly record struct PageSize(double Width, double Height);

/// <summary>An open PDF, held in memory so the file on disk is never locked. It is never changed: see <see cref="Compose"/>.</summary>
public sealed unsafe class PdfFile : IDisposable
{
    private readonly byte[] _bytes;
    private readonly string? _password;
    private GCHandle _pin;
    private nint _document, _form;
    private void* _formInfo;

    public IReadOnlyList<PageSize> Pages { get; }
    /// <summary>False when the author of a protected PDF does not allow changes to it.</summary>
    public bool MayModify { get; }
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
            MayModify = Pdfium.MayModify(_document);
            HasDigitalSignature = Pdfium.FPDF_GetSignatureCount(_document) > 0;
        }
        if (Pages.Count == 0)
        {
            Dispose();
            throw new PdfException("This PDF has no pages.");
        }
    }

    /// <summary>Draws a page into a 32-bit BGRX buffer on white.</summary>
    public void Render(int pageIndex, nint pixels, int width, int height, int stride)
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
                Pdfium.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, Pdfium.RenderAnnotations);
                if (OpenForm() is var form and not 0) Pdfium.FPDF_FFLDraw(form, bitmap, page, 0, 0, width, height, 0, Pdfium.RenderAnnotations);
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

    /// <summary>Returns a new PDF: this one, with the images drawn into its pages.</summary>
    public byte[] Compose(IReadOnlyList<Placement> placements)
    {
        if (placements.Count == 0) return _bytes;
        if (!MayModify) throw new PdfException("The author of this PDF does not allow changes to it.");

        var drawings = Prepare(placements, out var covered);
        // Our own code adds only what is new. PDFium takes over for protected and damaged files, where it stores everything again:
        // after the original bytes if a digital signature depends on them, and otherwise in place of them.
        uint[] fallbacks = HasDigitalSignature ? [Pdfium.SaveIncremental, Pdfium.SaveFull] : [Pdfium.SaveFull, Pdfium.SaveIncremental];
        return Try(asStamps => SignatureAppender.Append(_bytes, Pages.Count, drawings, asStamps), 20)
            ?? Try(asStamps => Write(drawings, asStamps, fallbacks[0]), int.MaxValue)
            ?? Try(asStamps => Write(drawings, asStamps, fallbacks[1]), int.MaxValue)
            ?? throw new PdfException("The images could not be added without changing something else in this PDF, so nothing was saved.");

        byte[]? Try(Func<HashSet<int>, byte[]?> write, int pagesToCompare)
        {
            var asStamps = new HashSet<int>(covered);
            while (true)
            {
                var result = write(asStamps);
                if (result is null || FindProblems(result, drawings, asStamps, pagesToCompare) is not { } problems) return null;
                if (problems.Count == 0) return result;
                // Some pages end with a clip or scale still switched on, which would also apply to anything drawn after it.
                // There the image goes in as a locked stamp, which such leftovers cannot reach.
                var before = asStamps.Count;
                asStamps.UnionWith(problems);
                if (asStamps.Count == before) return null;
            }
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
        return new Drawing(p.Image, right.X - origin.X, right.Y - origin.Y, top.X - origin.X, top.Y - origin.Y, origin.X, origin.Y,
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

    /// <summary>Reopens a result and returns the pages where an image is not where it should be or something else changed.</summary>
    /// <returns>Null if the result cannot be read.</returns>
    private HashSet<int>? FindProblems(byte[] bytes, SortedDictionary<int, List<Drawing>> drawings, HashSet<int> asStamps, int pagesToCompare)
    {
        try
        {
            using var check = new PdfFile(bytes, _password);
            if (!check.Pages.SequenceEqual(Pages)) return null;
            var problems = new HashSet<int>();
            foreach (var (number, expected) in drawings)
            {
                lock (Pdfium.Gate)
                {
                    var page = Pdfium.FPDF_LoadPage(check._document, number);
                    if (page == 0) return null;
                    var stamps = asStamps.Contains(number);
                    // What was added comes last.
                    var first = (stamps ? Pdfium.FPDFPage_GetAnnotCount(page) : Pdfium.FPDFPage_CountObjects(page)) - expected.Count;
                    for (var i = 0; i < expected.Count; i++)
                        if (first < 0 || !(stamps ? IsStampAt(page, first + i, expected[i]) : IsDrawnAt(page, first + i, expected[i])))
                            problems.Add(number);
                    Pdfium.FPDF_ClosePage(page);
                }
            }
            // Drawing every page of a long document takes too long, so compare some that are spread over it.
            var pages = drawings.Keys.ToList();
            var step = Math.Max(1, (double)pages.Count / pagesToCompare);
            for (double i = 0; i < pages.Count; i += step)
                if (LooksDifferent(check, pages[(int)i], drawings[pages[(int)i]])) problems.Add(pages[(int)i]);
            return problems;
        }
        catch (Exception e) when (e is PdfException or PdfPasswordException) { return null; }
    }

    private static bool IsDrawnAt(nint page, int index, Drawing expected)
    {
        var image = Pdfium.FPDFPage_GetObject(page, index);
        Pdfium.Rect found;
        return Pdfium.FPDFPageObj_GetType(image) == Pdfium.ObjectImage
            && Pdfium.FPDFClipPath_CountPaths(Pdfium.FPDFPageObj_GetClipPath(image)) <= 0
            && Pdfium.FPDFPageObj_GetBounds(image, &found.Left, &found.Bottom, &found.Right, &found.Top) != 0
            && Matches(found, expected.Bounds);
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

    /// <summary>Draws a page of both files and compares everything around the added images.</summary>
    private bool LooksDifferent(PdfFile other, int page, List<Drawing> added)
    {
        const int longestSide = 900, visible = 48, allowed = 3;
        var size = Pages[page];
        var scale = longestSide / Math.Max(size.Width, size.Height);
        int width = Math.Max(1, (int)(size.Width * scale)), height = Math.Max(1, (int)(size.Height * scale));
        byte[] before = Draw(this), after = Draw(other);

        // Blank the places of the images in both.
        lock (Pdfium.Gate)
        {
            var handle = Pdfium.FPDF_LoadPage(_document, page);
            foreach (var (left, top, right, bottom) in added.Select(d => OnScreen(handle, d.Bounds)))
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

        (int Left, int Top, int Right, int Bottom) OnScreen(nint handle, Pdfium.Rect r)
        {
            int x1, y1, x2, y2;
            Pdfium.FPDF_PageToDevice(handle, 0, 0, width, height, 0, r.Left, r.Bottom, &x1, &y1);
            Pdfium.FPDF_PageToDevice(handle, 0, 0, width, height, 0, r.Right, r.Top, &x2, &y2);
            return (Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
        }
    }

    private byte[]? Write(SortedDictionary<int, List<Drawing>> drawings, HashSet<int> asStamps, uint flags)
    {
        // Work on a second copy so the open document stays as it was.
        using var copy = new PdfFile(_bytes, _password);
        lock (Pdfium.Gate)
        {
            foreach (var (number, items) in drawings)
            {
                var page = Pdfium.FPDF_LoadPage(copy._document, number);
                if (page == 0) throw new PdfException($"Page {number + 1} is damaged and cannot be changed.");
                try
                {
                    var asStamp = asStamps.Contains(number);
                    foreach (var item in items) Insert(copy._document, page, item, asStamp);
                    if (!asStamp && Pdfium.FPDFPage_GenerateContent(page) == 0)
                        throw new PdfException($"The image could not be added to page {number + 1}.");
                }
                finally { Pdfium.FPDF_ClosePage(page); }
            }
            var saved = Pdfium.Save(copy._document, flags);
            return saved is not null && flags == Pdfium.SaveIncremental ? AppendedIndex.Complete(saved) : saved;
        }
    }

    private static void Insert(nint document, nint page, Drawing item, bool asStamp)
    {
        var (pixels, width, height) = item.Image.DecodeBgra();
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
