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
    public const int RenderAnnotations = 0x01, RenderForPrinting = 0x800;
    public const int ObjectText = 1, ObjectPath = 2, ObjectImage = 3;
    public const int AnnotationNote = 1, AnnotationLink = 2, AnnotationHighlight = 9, AnnotationStamp = 13, AnnotationPopup = 16, AnnotationWidget = 20;
    public const int AnnotationHidden = 1 << 1, AnnotationNoView = 1 << 5;
    public const int AnnotationPrint = 1 << 2, AnnotationReadOnly = 1 << 6, AnnotationLocked = 1 << 7;
    /// <summary>More than the size of PDFium's FPDF_FORMFILLINFO, which is all zero here apart from its version: no callbacks.</summary>
    public const int FormInfoSize = 512;
    public const uint SaveIncremental = 1, SaveFull = 2, SaveWithoutPassword = 3;
    public const uint PermissionPrint = 1 << 2, PermissionModify = 1 << 3, PermissionCopy = 1 << 4, PermissionAnnotate = 1 << 5, PermissionFillForms = 1 << 8, PermissionArrangePages = 1 << 10;
    public const int FormXfa = 2;
    public const int FieldCheckBox = 2, FieldRadio = 3, FieldDropDown = 4, FieldList = 5, FieldText = 6;
    public const int FlagReadOnly = 1, FlagMultiline = 1 << 12, FlagPassword = 1 << 13, FlagNoToggle = 1 << 14, FlagEditable = 1 << 18, FlagFile = 1 << 20, FlagManyChoices = 1 << 21;
    public const int ScriptCalculate = 15;

    [StructLayout(LayoutKind.Sequential)]
    public struct Size { public float Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public float Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Matrix { public float A, B, C, D, E, F; }

    /// <summary>The top left, top right, bottom left and bottom right corners of marked text.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Quad { public float X1, Y1, X2, Y2, X3, Y3, X4, Y4; }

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
    [LibraryImport(Lib)] public static partial nint FPDF_GetSignatureObject(nint document, int index);
    [LibraryImport(Lib)] public static partial CULong FPDFSignatureObj_GetContents(nint signature, void* buffer, CULong length);
    [LibraryImport(Lib)] public static partial CULong FPDFSignatureObj_GetByteRange(nint signature, int* buffer, CULong length);
    [LibraryImport(Lib)] public static partial CULong FPDFSignatureObj_GetSubFilter(nint signature, byte* buffer, CULong length);
    [LibraryImport(Lib)] public static partial CULong FPDFSignatureObj_GetTime(nint signature, byte* buffer, CULong length);
    [LibraryImport(Lib)] public static partial uint FPDFSignatureObj_GetDocMDPPermission(nint signature);
    [LibraryImport(Lib)] private static partial CULong FPDF_GetDocPermissions(nint document);

    [LibraryImport(Lib)] public static partial int FPDF_GetSecurityHandlerRevision(nint document);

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

    [LibraryImport(Lib)] public static partial int FPDFPage_RemoveAnnot(nint page, int index);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetAnnotIndex(nint page, nint annotation);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint FPDFAnnot_GetLinkedAnnot(nint annotation, string key);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_AppendAttachmentPoints(nint annotation, Quad* corners);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetColor(nint annotation, int kind, uint red, uint green, uint blue, uint alpha);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_SetAP(nint annotation, int mode, ushort* look);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int FPDFAnnot_SetStringValue(nint annotation, string key, ushort* value);

    public static void SetLook(nint annotation, string look) { fixed (char* text = look) FPDFAnnot_SetAP(annotation, 0, (ushort*)text); }
    public static void SetValue(nint annotation, string key, string value) { fixed (char* text = value) FPDFAnnot_SetStringValue(annotation, key, (ushort*)text); }

    [LibraryImport(Lib)] public static partial nint FPDFText_LoadPage(nint page);
    [LibraryImport(Lib)] public static partial void FPDFText_ClosePage(nint text);
    [LibraryImport(Lib)] public static partial int FPDFText_CountChars(nint text);
    [LibraryImport(Lib)] public static partial uint FPDFText_GetUnicode(nint text, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_IsGenerated(nint text, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_GetMatrix(nint text, int index, Matrix* matrix);
    [LibraryImport(Lib)] public static partial int FPDFText_GetLooseCharBox(nint text, int index, Rect* box);
    [LibraryImport(Lib)] public static partial int FPDFText_GetCharBox(nint text, int index, double* left, double* right, double* bottom, double* top);

    [LibraryImport(Lib)] public static partial int FPDF_GetFormType(nint document);
    [LibraryImport(Lib)] public static partial nint FPDFDOC_InitFormFillEnvironment(nint document, void* formInfo);
    [LibraryImport(Lib)] public static partial void FPDFDOC_ExitFormFillEnvironment(nint form);
    [LibraryImport(Lib)] public static partial void FPDF_SetFormFieldHighlightAlpha(nint form, byte alpha);
    [LibraryImport(Lib)]
    public static partial void FPDF_FFLDraw(nint form, nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFlags(nint annotation);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormFieldType(nint form, nint annotation);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormFieldFlags(nint form, nint annotation);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetOptionCount(nint form, nint annotation);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_IsOptionSelected(nint form, nint annotation, int index);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFontSize(nint form, nint annotation, float* size);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int FPDFAnnot_GetNumberValue(nint annotation, string key, float* value);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial CULong FPDFAnnot_GetStringValue(nint annotation, string key, char* buffer, CULong size);
    [LibraryImport(Lib)] private static partial CULong FPDFAnnot_GetFormFieldName(nint form, nint annotation, char* buffer, CULong size);
    [LibraryImport(Lib)] private static partial CULong FPDFAnnot_GetFormFieldValue(nint form, nint annotation, char* buffer, CULong size);
    [LibraryImport(Lib)] private static partial CULong FPDFAnnot_GetOptionLabel(nint form, nint annotation, int index, char* buffer, CULong size);
    [LibraryImport(Lib)]
    private static partial CULong FPDFAnnot_GetFormAdditionalActionJavaScript(nint form, nint annotation, int kind, char* buffer, CULong size);

    [LibraryImport(Lib)] public static partial void FORM_OnAfterLoadPage(nint page, nint form);
    [LibraryImport(Lib)] public static partial void FORM_OnBeforeClosePage(nint page, nint form);
    [LibraryImport(Lib)] public static partial int FORM_SetFocusedAnnot(nint form, nint annotation);
    [LibraryImport(Lib)] public static partial int FORM_ForceToKillFocus(nint form);
    [LibraryImport(Lib)] public static partial int FORM_SelectAllText(nint form, nint page);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)]
    public static partial void FORM_ReplaceSelection(nint form, nint page, string text);
    [LibraryImport(Lib)] public static partial int FORM_SetIndexSelected(nint form, nint page, int index, int selected);
    [LibraryImport(Lib)] public static partial int FORM_OnChar(nint form, nint page, int character, int modifier);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonDown(nint form, nint page, int modifier, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonUp(nint form, nint page, int modifier, double x, double y);

    public static string ReadName(nint form, nint annotation) => Text((buffer, size) => FPDFAnnot_GetFormFieldName(form, annotation, (char*)buffer, size));
    public static string ReadText(nint form, nint annotation) => Text((buffer, size) => FPDFAnnot_GetFormFieldValue(form, annotation, (char*)buffer, size));
    public static string OptionLabel(nint form, nint annotation, int index) => Text((buffer, size) => FPDFAnnot_GetOptionLabel(form, annotation, index, (char*)buffer, size));
    public static string ReadValue(nint annotation, string key) => Text((buffer, size) => FPDFAnnot_GetStringValue(annotation, key, (char*)buffer, size));
    public static bool HasScript(nint form, nint annotation, int kind) =>
        Text((buffer, size) => FPDFAnnot_GetFormAdditionalActionJavaScript(form, annotation, kind, (char*)buffer, size)).Length > 0;

    /// <summary>Asks for the length in bytes, including two zeros at the end, and then for the text itself.</summary>
    private static string Text(Func<nint, CULong, CULong> read)
    {
        var length = (int)read(0, new CULong(0)).Value;
        if (length <= 2) return "";
        var text = new char[length / 2];
        fixed (char* buffer = text) read((nint)buffer, new CULong((uint)length));
        return new string(text, 0, text.Length - 1);
    }

    [LibraryImport(Lib)] private static partial int FPDF_SaveAsCopy(nint document, FileWrite* writer, CULong flags);

    public static int LastError => (int)FPDF_GetLastError().Value;

    public static bool Allows(nint document, uint permissions) => ((uint)FPDF_GetDocPermissions(document).Value & permissions) != 0;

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
