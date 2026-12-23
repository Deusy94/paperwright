using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Paperwright.Core;

/// <summary>Prints through the Windows print dialog. The pages go to the printer as pictures, so they look as on the screen.</summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class PrintJob : IDisposable
{
    private const int MaxDotsPerInch = 300, BandHeight = 512;

    // The printer and settings chosen last, for the next time.
    private static nint _settings, _names;

    private nint _printer;
    private bool _started;

    public int FirstPage { get; private init; }
    public int LastPage { get; private init; }
    public int PageCount => LastPage - FirstPage + 1;

    private PrintJob() { }

    /// <summary>Shows the print dialog and starts the job. Call it from the thread of the window.</summary>
    /// <returns>Null when the user cancelled.</returns>
    public static PrintJob? Ask(nint window, string title, int pageCount)
    {
        const int pageNumbers = 0x2, noSelection = 0x4, returnPrinter = 0x100, driverMakesCopies = 0x40000;
        const int errorCancelled = 1223, noPrinter = 0x1008;
        var limit = (ushort)Math.Min(pageCount, ushort.MaxValue);
        var dialog = new PrintDialog
        {
            Size = (uint)sizeof(PrintDialog), Owner = window, Settings = _settings, Names = _names,
            Flags = noSelection | returnPrinter | driverMakesCopies, From = 1, To = limit, Min = 1, Max = limit, Copies = 1,
        };
        var accepted = PrintDlgW(&dialog) != 0;
        (_settings, _names) = (dialog.Settings, dialog.Names);
        if (!accepted)
            return CommDlgExtendedError() switch
            {
                0 => null,
                noPrinter => throw new PdfException("No printer is set up in Windows."),
                var error => throw new PdfException($"The print window could not be opened (error {error:X})."),
            };
        if (dialog.Printer == 0) throw new PdfException("The printer did not answer.");

        var some = (dialog.Flags & pageNumbers) != 0;
        var job = new PrintJob
        {
            _printer = dialog.Printer,
            FirstPage = some ? Math.Min(dialog.From, dialog.To) - 1 : 0,
            LastPage = some ? Math.Max(dialog.From, dialog.To) - 1 : pageCount - 1,
        };
        fixed (char* name = title)
        {
            var document = new Document { Size = sizeof(Document), Name = name };
            // Some printers, such as the one that makes a PDF, ask for a file name here.
            job._started = StartDocW(job._printer, &document) > 0;
        }
        if (job._started) return job;
        var reason = Marshal.GetLastPInvokeError();
        job.Dispose();
        return reason == errorCancelled ? null : throw new PdfException($"The printer did not accept the document (error {reason}).");
    }

    /// <summary>Sends the pages. Takes a while, so call it from a background thread.</summary>
    public void Print(PdfFile pdf, Action<int> pageDone)
    {
        const int averageColours = 4;
        for (var number = FirstPage; number <= LastPage; number++)
        {
            Check(StartPage(_printer));
            var paper = new Paper(Get(110), Get(111), Get(112), Get(113), Get(8), Get(10), Get(88), Get(90));
            var layout = PrintLayout.Fit(pdf.Pages[number], paper);
            int width = Shrink(layout.Width, paper.DotsPerInchX), height = Shrink(layout.Height, paper.DotsPerInchY);
            var stride = width * 4;
            var pixels = NativeMemory.Alloc((nuint)stride, (nuint)height);
            try
            {
                pdf.Render(number, (nint)pixels, width, height, stride, layout.QuarterTurns, true);
                SetStretchBltMode(_printer, averageColours);
                // In strips, because not every driver takes a large picture at once.
                for (var row = 0; row < height; row += BandHeight)
                {
                    var rows = Math.Min(BandHeight, height - row);
                    int top = (int)((long)row * layout.Height / height), bottom = (int)((long)(row + rows) * layout.Height / height);
                    var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = width, Height = -rows, Planes = 1, BitCount = 32 };
                    Check(StretchDIBits(_printer, layout.X, layout.Y + top, layout.Width, bottom - top, 0, 0, width, rows, (byte*)pixels + (long)row * stride, &header, 0, 0x00CC0020));
                }
            }
            finally { NativeMemory.Free(pixels); }
            Check(EndPage(_printer));
            pageDone(number - FirstPage + 1);
        }
        Check(EndDoc(_printer));
        _started = false;

        int Get(int what) => GetDeviceCaps(_printer, what);
        static int Shrink(int dots, int perInch) => Math.Max(1, perInch <= MaxDotsPerInch ? dots : (int)((long)dots * MaxDotsPerInch / perInch));
        static void Check(int result)
        {
            if (result <= 0) throw new PdfException("The printer stopped accepting pages.");
        }
    }

    public void Dispose()
    {
        if (_printer == 0) return;
        if (_started) AbortDoc(_printer);
        DeleteDC(_printer);
        _printer = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrintDialog
    {
        public uint Size;
        public nint Owner, Settings, Names, Printer;
        public uint Flags;
        public ushort From, To, Min, Max, Copies;
        public nint Instance, Data, PrintHook, SetupHook, PrintTemplateName, SetupTemplateName, PrintTemplate, SetupTemplate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Document
    {
        public int Size;
        public char* Name, Output, DataType;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int PerMetreX, PerMetreY;
        public uint ColoursUsed, ColoursImportant;
    }

    [LibraryImport("comdlg32")] private static partial int PrintDlgW(PrintDialog* dialog);
    [LibraryImport("comdlg32")] private static partial uint CommDlgExtendedError();
    [LibraryImport("gdi32", SetLastError = true)] private static partial int StartDocW(nint printer, Document* document);
    [LibraryImport("gdi32")] private static partial int StartPage(nint printer);
    [LibraryImport("gdi32")] private static partial int EndPage(nint printer);
    [LibraryImport("gdi32")] private static partial int EndDoc(nint printer);
    [LibraryImport("gdi32")] private static partial int AbortDoc(nint printer);
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint printer);
    [LibraryImport("gdi32")] private static partial int GetDeviceCaps(nint printer, int index);
    [LibraryImport("gdi32")] private static partial int SetStretchBltMode(nint printer, int mode);
    [LibraryImport("gdi32")]
    private static partial int StretchDIBits(nint printer, int x, int y, int width, int height, int sourceX, int sourceY, int sourceWidth, int sourceHeight,
        void* pixels, BitmapHeader* header, uint usage, uint operation);
}
