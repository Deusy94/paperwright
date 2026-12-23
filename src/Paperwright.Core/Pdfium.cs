using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paperwright.Core;

/// <summary>The small part of the PDFium C API that Paperwright uses.</summary>
/// <remarks>PDFium is not thread-safe: hold <see cref="Gate"/> around every call.</remarks>
internal static unsafe partial class Pdfium
{
    private const string Lib = "pdfium";

    public static readonly Lock Gate = new();

    static Pdfium() => FPDF_InitLibrary();

    public const int ErrorPassword = 4;
    public const int ErrorSecurity = 5;
    public const int BitmapBgrx = 3, BitmapBgra = 4;
    public const int RenderAnnotations = 0x01;
    public const int ObjectImage = 3;
    public const int AnnotationLink = 2, AnnotationStamp = 13, AnnotationPopup = 16, AnnotationWidget = 20;
    public const int AnnotationPrint = 1 << 2, AnnotationReadOnly = 1 << 6, AnnotationLocked = 1 << 7;
    /// <summary>More than the size of PDFium's FPDF_FORMFILLINFO, which is all zero here apart from its version: no callbacks.</summary>
    public const int FormInfoSize = 512;
    public const uint SaveIncremental = 1, SaveFull = 2;
    public const uint PermissionModify = 1 << 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct Size { public float Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public float Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileWrite
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<FileWrite*, void*, CULong, int> WriteBlock;
        public nint Target;
    }

    [LibraryImport(Lib)] private static partial void FPDF_InitLibrary();
    [LibraryImport(Lib)] private static partial CULong FPDF_GetLastError();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint FPDF_LoadMemDocument64(void* data, nuint size, string? password);
    [LibraryImport(Lib)] public static partial void FPDF_CloseDocument(nint document);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageCount(nint document);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageSizeByIndexF(nint document, int index, Size* size);
    [LibraryImport(Lib)] public static partial int FPDF_GetSignatureCount(nint document);
    [LibraryImport(Lib)] private static partial CULong FPDF_GetDocPermissions(nint document);

    [LibraryImport(Lib)] public static partial nint FPDF_LoadPage(nint document, int index);
    [LibraryImport(Lib)] public static partial void FPDF_ClosePage(nint page);
    [LibraryImport(Lib)]
    public static partial int FPDF_DeviceToPage(nint page, int startX, int startY, int sizeX, int sizeY, int rotate,
        int deviceX, int deviceY, double* pageX, double* pageY);

    [LibraryImport(Lib)]
    public static partial int FPDF_PageToDevice(nint page, int startX, int startY, int sizeX, int sizeY, int rotate,
        double pageX, double pageY, int* deviceX, int* deviceY);

    [LibraryImport(Lib)] public static partial nint FPDFBitmap_CreateEx(int width, int height, int format, void* scan0, int stride);
    [LibraryImport(Lib)] public static partial void FPDFBitmap_Destroy(nint bitmap);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, CULong color);
    [LibraryImport(Lib)]
    public static partial void FPDF_RenderPageBitmap(nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)] public static partial nint FPDFPageObj_NewImageObj(nint document);
    [LibraryImport(Lib)] public static partial int FPDFImageObj_SetBitmap(nint* pages, int count, nint imageObject, nint bitmap);
    [LibraryImport(Lib)]
    public static partial int FPDFImageObj_SetMatrix(nint imageObject, double a, double b, double c, double d, double e, double f);
    [LibraryImport(Lib)] public static partial void FPDFPageObj_Destroy(nint pageObject);
    [LibraryImport(Lib)] public static partial void FPDFPage_InsertObject(nint page, nint pageObject);
    [LibraryImport(Lib)] public static partial int FPDFPage_GenerateContent(nint page);
    [LibraryImport(Lib)] public static partial int FPDFPage_CountObjects(nint page);
    [LibraryImport(Lib)] public static partial nint FPDFPage_GetObject(nint page, int index);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetType(nint pageObject);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetBounds(nint pageObject, float* left, float* bottom, float* right, float* top);
    [LibraryImport(Lib)] public static partial nint FPDFPageObj_GetClipPath(nint pageObject);
    [LibraryImport(Lib)] public static partial int FPDFClipPath_CountPaths(nint clipPath);

    [LibraryImport(Lib)] public static partial nint FPDFPage_CreateAnnot(nint page, int subtype);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetAnnotCount(nint page);
    [LibraryImport(Lib)] public static partial nint FPDFPage_GetAnnot(nint page, int index);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetSubtype(nint annotation);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetRect(nint annotation, Rect* rect);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetRect(nint annotation, Rect* rect);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetFlags(nint annotation, int flags);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_AppendObject(nint annotation, nint pageObject);
    [LibraryImport(Lib)] public static partial void FPDFPage_CloseAnnot(nint annotation);

    [LibraryImport(Lib)] public static partial int FPDF_GetFormType(nint document);
    [LibraryImport(Lib)] public static partial nint FPDFDOC_InitFormFillEnvironment(nint document, void* formInfo);
    [LibraryImport(Lib)] public static partial void FPDFDOC_ExitFormFillEnvironment(nint form);
    [LibraryImport(Lib)] public static partial void FPDF_SetFormFieldHighlightAlpha(nint form, byte alpha);
    [LibraryImport(Lib)]
    public static partial void FPDF_FFLDraw(nint form, nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)] private static partial int FPDF_SaveAsCopy(nint document, FileWrite* writer, CULong flags);

    public static int LastError => (int)FPDF_GetLastError().Value;

    public static bool MayModify(nint document) => ((uint)FPDF_GetDocPermissions(document).Value & PermissionModify) != 0;

    public static byte[]? Save(nint document, uint flags)
    {
        using var output = new MemoryStream();
        var handle = GCHandle.Alloc(output);
        try
        {
            var writer = new FileWrite { Version = 1, WriteBlock = &WriteBlock, Target = GCHandle.ToIntPtr(handle) };
            return FPDF_SaveAsCopy(document, &writer, new CULong(flags)) != 0 ? output.ToArray() : null;
        }
        finally { handle.Free(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WriteBlock(FileWrite* self, void* data, CULong size)
    {
        try
        {
            var stream = (MemoryStream)GCHandle.FromIntPtr(self->Target).Target!;
            stream.Write(new ReadOnlySpan<byte>(data, checked((int)size.Value)));
            return 1;
        }
        catch { return 0; } // An exception must not cross into native code.
    }
}
