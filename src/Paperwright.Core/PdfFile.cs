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

        // Appending keeps every original byte. If the original's structure is too damaged to append to, write it out afresh.
        foreach (var flags in (uint[])[Pdfium.SaveIncremental, Pdfium.SaveFull])
        {
            var asStamps = new HashSet<int>();
            var result = Write(placements, asStamps, flags);
            if (FindMisplaced(result, placements, asStamps) is not { } misplaced) continue;
            if (misplaced.Count == 0) return result!;

            // Some pages end with a clip or scale still switched on, which would also apply to anything drawn after it.
            // There the image goes in as a locked stamp, which those leftovers cannot reach.
            result = Write(placements, misplaced, flags);
            if (FindMisplaced(result, placements, misplaced) is { Count: 0 }) return result!;
        }
        throw new PdfException("The signed PDF could not be written.");
    }

    /// <summary>Reopens a result and returns the pages where an image is not where it should be, or null if it cannot be read.</summary>
    private HashSet<int>? FindMisplaced(byte[]? bytes, IReadOnlyList<Placement> placements, HashSet<int> asStamps)
    {
        if (bytes is null) return null;
        try
        {
            using var check = new PdfFile(bytes, _password);
            if (!check.Pages.SequenceEqual(Pages)) return null;
            var misplaced = new HashSet<int>();
            lock (Pdfium.Gate)
            {
                foreach (var group in placements.GroupBy(p => p.Page))
                {
                    if (asStamps.Contains(group.Key)) continue;
                    var page = Pdfium.FPDF_LoadPage(check._document, group.Key);
                    if (page == 0) return null;
                    var expected = group.ToList();
                    var first = Pdfium.FPDFPage_CountObjects(page) - expected.Count; // Added images are the last objects.
                    for (var i = 0; i < expected.Count; i++)
                        if (first < 0 || !IsDrawnAt(page, Pdfium.FPDFPage_GetObject(page, first + i), Pages[group.Key], expected[i]))
                            misplaced.Add(group.Key);
                    Pdfium.FPDF_ClosePage(page);
                }
            }
            return misplaced;
        }
        catch (Exception e) when (e is PdfException or PdfPasswordException) { return null; }
    }

    private static bool IsDrawnAt(nint page, nint image, PageSize size, Placement placement)
    {
        const double tolerance = 0.1;
        float left, bottom, right, top;
        if (Pdfium.FPDFPageObj_GetType(image) != Pdfium.ObjectImage) return false;
        if (Pdfium.FPDFClipPath_CountPaths(Pdfium.FPDFPageObj_GetClipPath(image)) > 0) return false;
        if (Pdfium.FPDFPageObj_GetBounds(image, &left, &bottom, &right, &top) == 0) return false;
        var expected = PdfBounds(page, size, placement);
        return Math.Abs(left - expected.Left) < tolerance && Math.Abs(right - expected.Right) < tolerance
            && Math.Abs(bottom - expected.Bottom) < tolerance && Math.Abs(top - expected.Top) < tolerance;
    }

    private static Pdfium.Rect PdfBounds(nint page, PageSize size, Placement p)
    {
        var a = ToPdf(page, size, p.X, p.Y);
        var b = ToPdf(page, size, p.X + p.Width, p.Y + p.Height);
        return new Pdfium.Rect
        {
            Left = (float)Math.Min(a.X, b.X), Right = (float)Math.Max(a.X, b.X),
            Bottom = (float)Math.Min(a.Y, b.Y), Top = (float)Math.Max(a.Y, b.Y),
        };
    }

    private byte[]? Write(IReadOnlyList<Placement> placements, HashSet<int> asStamps, uint flags)
    {
        // Work on a second copy so the open document stays as it was.
        using var copy = new PdfFile(_bytes, _password);
        lock (Pdfium.Gate)
        {
            foreach (var group in placements.GroupBy(p => p.Page))
            {
                var page = Pdfium.FPDF_LoadPage(copy._document, group.Key);
                if (page == 0) throw new PdfException($"Page {group.Key + 1} is damaged and cannot be changed.");
                try
                {
                    var asStamp = asStamps.Contains(group.Key);
                    foreach (var placement in group) Insert(copy._document, page, Pages[group.Key], placement, asStamp);
                    if (!asStamp && Pdfium.FPDFPage_GenerateContent(page) == 0)
                        throw new PdfException($"The image could not be added to page {group.Key + 1}.");
                }
                finally { Pdfium.FPDF_ClosePage(page); }
            }
            var saved = Pdfium.Save(copy._document, flags);
            return saved is not null && flags == Pdfium.SaveIncremental ? AppendedIndex.Complete(saved) : saved;
        }
    }

    private static void Insert(nint document, nint page, PageSize size, Placement placement, bool asStamp)
    {
        // Map three corners of the image from what the reader sees to PDF space, which handles rotated and cropped pages.
        var origin = ToPdf(page, size, placement.X, placement.Y + placement.Height);
        var right = ToPdf(page, size, placement.X + placement.Width, placement.Y + placement.Height);
        var top = ToPdf(page, size, placement.X, placement.Y);

        var (pixels, width, height) = placement.Image.DecodeBgra();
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
            Pdfium.FPDFImageObj_SetMatrix(image, right.X - origin.X, right.Y - origin.Y, top.X - origin.X, top.Y - origin.Y, origin.X, origin.Y);
            if (asStamp)
            {
                var annotation = Pdfium.FPDFPage_CreateAnnot(page, Pdfium.AnnotationStamp);
                var bounds = PdfBounds(page, size, placement);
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
