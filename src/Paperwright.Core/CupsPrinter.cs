using System.Runtime.InteropServices;
using SkiaSharp;

namespace Paperwright.Core;

public enum Sides { One, TwoLongEdge, TwoShortEdge }

/// <summary>What to print: page numbers from 0.</summary>
public sealed record PrintChoice(CupsPrinter Printer, int FirstPage, int LastPage, int Copies, Sides Sides)
{
    public int PageCount => LastPage - FirstPage + 1;
}

/// <summary>
/// A printer on Linux, through CUPS, the print system that all common distributions use.
/// The pages go to the printer as pictures, so they look as on the screen.
/// </summary>
/// <param name="Name">What CUPS calls it.</param>
/// <param name="Label">What the user calls it.</param>
public sealed unsafe partial record CupsPrinter(string Name, string Label, bool IsDefault)
{
    private const string Library = "libcups.so.2";
    private const int DotsPerInch = 300, HundredthsPerInch = 2540, JobAccepted = 0x7, StatusContinue = 100;

    /// <summary>All printers, also those that were found on the network. May take a few seconds.</summary>
    public static IReadOnlyList<CupsPrinter> All()
    {
        Destination* found = null;
        int count;
        try { count = cupsGetDests2(0, &found); }
        catch (DllNotFoundException) { throw new PdfException("Printing needs CUPS, the usual print system on Linux. Install the package “cups” and add your printer in the system settings."); }
        try
        {
            var printers = new List<CupsPrinter>();
            for (var i = 0; i < count; i++)
            {
                if (found[i].Instance is not null) continue; // Another set of options for the same printer.
                var name = Text(found[i].Name);
                var info = Text(cupsGetOption("printer-info", found[i].OptionCount, found[i].Options));
                printers.Add(new CupsPrinter(name, info.Length == 0 ? name : info, found[i].IsDefault != 0));
            }
            return [.. printers.OrderByDescending(p => p.IsDefault).ThenBy(p => p.Label, StringComparer.CurrentCultureIgnoreCase)];
        }
        finally { cupsFreeDests(count, found); }
    }

    /// <summary>Whether it can print on both sides by itself. Asks the printer, so it may take a few seconds.</summary>
    public bool CanPrintBothSides()
    {
        using var connection = new Connection(this);
        return cupsCheckDestSupported(0, connection.Printer, connection.Details, "sides", "two-sided-long-edge") != 0;
    }

    /// <summary>Sends the pages. Takes a while, so call it from a background thread.</summary>
    public static void Print(PdfFile pdf, string title, PrintChoice choice, Action<int> pageDone)
    {
        using var connection = new Connection(choice.Printer);
        var printer = connection.Printer;
        var details = connection.Details;
        MediaSize media;
        if (cupsGetDestMediaDefault(0, printer, details, 0, &media) == 0 || media.Width <= 0 || media.Length <= 0)
            media = new MediaSize { Width = 21000, Length = 29700, Left = 500, Right = 500, Top = 500, Bottom = 500 }; // A4
        var paper = new Paper(Dots(media.Width), Dots(media.Length), Dots(media.Left), Dots(media.Top),
            Dots(media.Width - media.Left - media.Right), Dots(media.Length - media.Top - media.Bottom), DotsPerInch, DotsPerInch);

        Option* options = null;
        var count = 0;
        var job = 0;
        try
        {
            Add(&options, "copies", choice.Copies.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Add(&options, "multiple-document-handling", "separate-documents-collated-copies");
            Add(&options, "sides", choice.Sides switch { Sides.TwoLongEdge => "two-sided-long-edge", Sides.TwoShortEdge => "two-sided-short-edge", _ => "one-sided" });
            Add(&options, "print-scaling", "none"); // The pages already fit the paper.
            if (Text(media.Name) is { Length: > 0 } name) Add(&options, "media", name);
            if (cupsCreateDestJob(0, printer, details, &job, title, count, options) > JobAccepted) throw Refused();
            if (cupsStartDestDocument(0, printer, details, job, title, "application/pdf", 0, null, 1) != StatusContinue) throw Refused();
            using (var stream = new JobStream())
            {
                WritePages(pdf, choice, paper, stream, pageDone);
                if (stream.HasFailed) throw Refused();
            }
            if (cupsFinishDestDocument(0, printer, details) > JobAccepted) throw Refused();
            job = 0;
        }
        finally
        {
            if (job != 0) cupsCancelDestJob(0, printer, job);
            cupsFreeOptions(count, options);
        }

        void Add(Option** list, string option, string value) => count = cupsAddOption(option, value, count, list);
        static int Dots(int hundredths) => (int)Math.Round((double)hundredths * DotsPerInch / HundredthsPerInch);
        static PdfException Refused() => new($"The printer did not accept the document. {Text(cupsLastErrorString())}".TrimEnd());
    }

    /// <summary>Makes a PDF with a picture of each page, at its place on the paper.</summary>
    internal static void WritePages(PdfFile pdf, PrintChoice choice, Paper paper, Stream target, Action<int> pageDone)
    {
        using var document = SKDocument.CreatePdf(target);
        for (var number = choice.FirstPage; number <= choice.LastPage; number++)
        {
            var layout = PrintLayout.Fit(pdf.Pages[number], paper);
            using var bitmap = new SKBitmap(new SKImageInfo(layout.Width, layout.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            if (bitmap.GetPixels() == 0) throw new PdfException("Not enough memory to print this page.");
            pdf.Render(number, bitmap.GetPixels(), bitmap.Width, bitmap.Height, bitmap.RowBytes, layout.QuarterTurns, true);
            bitmap.SetImmutable();
            using var image = SKImage.FromBitmap(bitmap);
            const float point = 72f / DotsPerInch;
            using var canvas = document.BeginPage(paper.Width * point, paper.Height * point);
            canvas.DrawImage(image, SKRect.Create((paper.Left + layout.X) * point, (paper.Top + layout.Y) * point, layout.Width * point, layout.Height * point));
            document.EndPage();
            pageDone(number - choice.FirstPage + 1);
            if (target is JobStream { HasFailed: true }) break;
        }
        document.Close();
    }

    private static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? "";

    /// <summary>Holds what CUPS knows about a printer. CUPS keeps its connection by thread, so use it on the thread that made it.</summary>
    private readonly ref struct Connection
    {
        public readonly Destination* Printer;
        public readonly nint Details;

        public Connection(CupsPrinter printer)
        {
            Printer = cupsGetNamedDest(0, printer.Name, null);
            Details = Printer is null ? 0 : cupsCopyDestInfo(0, Printer);
            if (Details != 0) return;
            Dispose();
            throw new PdfException($"“{printer.Label}” did not answer. Check that it is switched on and connected.");
        }

        public void Dispose()
        {
            if (Details != 0) cupsFreeDestInfo(Details);
            if (Printer is not null) cupsFreeDests(1, Printer);
        }
    }

    /// <summary>Sends what is written to the print job. An error is only noted, because Skia calls this from native code.</summary>
    private sealed class JobStream : Stream
    {
        private long _length;
        public bool HasFailed { get; private set; }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _length += buffer.Length;
            if (HasFailed || buffer.Length == 0) return;
            fixed (byte* data = buffer) HasFailed = cupsWriteRequestData(0, data, (nuint)buffer.Length) != StatusContinue;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Option { public byte* Name, Value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Destination
    {
        public byte* Name, Instance;
        public int IsDefault, OptionCount;
        public Option* Options;
    }

    /// <summary>In hundredths of a millimetre.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MediaSize
    {
        public fixed byte Name[128];
        public int Width, Length, Bottom, Left, Right, Top;
    }

    // The first argument is the connection, where 0 stands for the usual print server.
    [LibraryImport(Library)] private static partial int cupsGetDests2(nint server, Destination** printers);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial Destination* cupsGetNamedDest(nint server, string name, string? instance);
    [LibraryImport(Library)] private static partial void cupsFreeDests(int count, Destination* printers);
    [LibraryImport(Library)] private static partial nint cupsCopyDestInfo(nint server, Destination* printer);
    [LibraryImport(Library)] private static partial void cupsFreeDestInfo(nint details);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsCheckDestSupported(nint server, Destination* printer, nint details, string option, string value);
    [LibraryImport(Library)] private static partial int cupsGetDestMediaDefault(nint server, Destination* printer, nint details, uint flags, MediaSize* size);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial byte* cupsGetOption(string name, int count, Option* options);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial int cupsAddOption(string name, string value, int count, Option** options);
    [LibraryImport(Library)] private static partial void cupsFreeOptions(int count, Option* options);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsCreateDestJob(nint server, Destination* printer, nint details, int* job, string title, int count, Option* options);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cupsStartDestDocument(nint server, Destination* printer, nint details, int job, string name, string format, int count, Option* options, int isLast);
    [LibraryImport(Library)] private static partial int cupsWriteRequestData(nint server, byte* data, nuint length);
    [LibraryImport(Library)] private static partial int cupsFinishDestDocument(nint server, Destination* printer, nint details);
    [LibraryImport(Library)] private static partial int cupsCancelDestJob(nint server, Destination* printer, int job);
    [LibraryImport(Library)] private static partial byte* cupsLastErrorString();
}
