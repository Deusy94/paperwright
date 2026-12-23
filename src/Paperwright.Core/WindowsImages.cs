using System.Runtime.InteropServices;
using SkiaSharp;

namespace Paperwright.Core;

/// <summary>Reads the kinds of picture that Skia does not, such as TIFF and iPhone photos (HEIC), with the decoders in Windows.</summary>
/// <remarks>Calls the Windows Imaging Component by position in its interfaces, as listed in wincodec.h.</remarks>
internal static unsafe partial class WindowsImages
{
    private const string Unreadable = "This is not an image Paperwright can read. Use a JPG or PNG file.";
    private const long MaxPixels = 200_000_000;

    [LibraryImport("ole32")]
    private static partial int CoCreateInstance(in Guid type, nint outer, uint context, in Guid contract, out nint instance);

    private static readonly Guid FactoryType = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid FactoryContract = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid PremultipliedBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    public static SKBitmap Decode(byte[] file)
    {
        if (!OperatingSystem.IsWindows()) throw new PdfException(Unreadable);
        nint factory = 0, stream = 0, decoder = 0, frame = 0, converter = 0;
        SKBitmap? bitmap = null;
        try
        {
            fixed (byte* data = file)
            {
                Check(CoCreateInstance(FactoryType, 0, 1, FactoryContract, out factory));
                Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(factory, 14))(factory, &stream)); // CreateStream
                Check(((delegate* unmanaged[Stdcall]<nint, byte*, uint, int>)Method(stream, 16))(stream, data, (uint)file.Length)); // InitializeFromMemory
                Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint*, int>)Method(factory, 4))(factory, stream, null, 0, &decoder)); // CreateDecoderFromStream
                Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Method(decoder, 13))(decoder, 0, &frame)); // GetFrame
                Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(factory, 10))(factory, &converter)); // CreateFormatConverter
                var format = PremultipliedBgra;
                Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint, double, int, int>)Method(converter, 8))(converter, frame, &format, 0, 0, 0, 0)); // Initialize
                uint width, height;
                Check(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)Method(converter, 3))(converter, &width, &height)); // GetSize
                if ((long)width * height is <= 0 or > MaxPixels) throw new PdfException("This image is too large.");
                bitmap = new SKBitmap(new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul));
                Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, nint, int>)Method(converter, 7))(
                    converter, 0, (uint)bitmap.RowBytes, (uint)bitmap.ByteCount, bitmap.GetPixels())); // CopyPixels
                return bitmap;
            }
        }
        catch
        {
            bitmap?.Dispose();
            throw;
        }
        finally
        {
            foreach (var item in (nint[])[converter, frame, decoder, stream, factory])
                if (item != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Method(item, 2))(item); // Release
        }

        void Check(int result)
        {
            if (result >= 0) return;
            throw new PdfException(IsHeic(file)
                ? "Windows cannot open this iPhone photo (HEIC). Install “HEIF Image Extensions” and “HEVC Video Extensions” from the Microsoft Store, or save the photo as JPG."
                : Unreadable);
        }
    }

    private static nint Method(nint instance, int position) => (*(nint**)instance)[position];

    private static bool IsHeic(byte[] file) => file.Length > 12 && file.AsSpan(4, 4).SequenceEqual("ftyp"u8);
}
