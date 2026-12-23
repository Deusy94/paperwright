using System.Runtime.InteropServices;
using SkiaSharp;

namespace Paperwright.Core;

/// <summary>Reads pictures with libheif and libtiff, which desktop distributions have or offer as a package.</summary>
internal static unsafe partial class LinuxImages
{
    private const string Heif = "libheif.so.1";
    private const string NoHeic = "Your system cannot open this iPhone photo (HEIC). Install the package “libheif-plugin-libde265” (Debian, Ubuntu, Mint) or “libheif-freeworld” (Fedora, from RPM Fusion), or save the photo as JPG.";
    private const string NoTiff = "Your system cannot open TIFF pictures. Install the package “libtiff6” (or “libtiff”), or save the picture as PNG.";

    public static SKBitmap DecodeHeic(byte[] file)
    {
        const int rgb = 1, interleavedRgba = 11, interleaved = 10;
        nint context = 0, handle = 0, image = 0;
        try
        {
            context = heif_context_alloc();
            fixed (byte* data = file)
            {
                Check(heif_context_read_from_memory_without_copy(context, data, (nuint)file.Length, 0));
                Check(heif_context_get_primary_image_handle(context, &handle));
                if ((long)heif_image_handle_get_width(handle) * heif_image_handle_get_height(handle) is <= 0 or > SystemImages.MaxPixels)
                    throw new PdfException(SystemImages.TooLarge);
                Check(heif_decode_image(handle, &image, rgb, interleavedRgba, 0));
                int stride, width = heif_image_get_width(image, interleaved), height = heif_image_get_height(image, interleaved);
                var pixels = heif_image_get_plane_readonly(image, interleaved, &stride);
                if (pixels is null) throw new PdfException(NoHeic);
                return Copy(pixels, stride, width, height, SKAlphaType.Unpremul);
            }
        }
        catch (DllNotFoundException) { throw new PdfException(NoHeic); }
        finally
        {
            if (image != 0) heif_image_release(image);
            if (handle != 0) heif_image_handle_release(handle);
            if (context != 0) heif_context_free(context);
        }

        static void Check(HeifError error)
        {
            if (error.Code != 0) throw new PdfException(NoHeic);
        }
    }

    public static SKBitmap DecodeTiff(byte[] file)
    {
        const uint imageWidth = 256, imageLength = 257;
        const int topLeft = 1;
        if (!NativeLibrary.TryLoad("libtiff.so.6", out var library) && !NativeLibrary.TryLoad("libtiff.so.5", out library)) throw new PdfException(NoTiff);
        // libtiff reads files. Only this user can open the temporary one, and it goes away at once.
        var path = Path.GetTempFileName();
        nint tiff = 0;
        var pixels = (uint*)null;
        try
        {
            File.WriteAllBytes(path, file);
            fixed (byte* name = System.Text.Encoding.UTF8.GetBytes(path + '\0'), mode = "r\0"u8)
                tiff = ((delegate* unmanaged[Cdecl]<byte*, byte*, nint>)Function("TIFFOpen"))(name, mode);
            if (tiff == 0) throw new PdfException(SystemImages.Unreadable);
            uint width = 0, height = 0;
            // The real function takes any number of arguments, which on 64-bit Linux works the same for pointers.
            var get = (delegate* unmanaged[Cdecl]<nint, uint, uint*, int>)Function("TIFFGetField");
            if (get(tiff, imageWidth, &width) == 0 || get(tiff, imageLength, &height) == 0) throw new PdfException(SystemImages.Unreadable);
            if ((long)width * height is <= 0 or > SystemImages.MaxPixels) throw new PdfException(SystemImages.TooLarge);
            pixels = (uint*)NativeMemory.Alloc((nuint)width * height, 4);
            if (((delegate* unmanaged[Cdecl]<nint, uint, uint, uint*, int, int, int>)Function("TIFFReadRGBAImageOriented"))(tiff, width, height, pixels, topLeft, 0) == 0)
                throw new PdfException(SystemImages.Unreadable);
            return Copy((byte*)pixels, (int)width * 4, (int)width, (int)height, SKAlphaType.Premul);
        }
        finally
        {
            NativeMemory.Free(pixels);
            if (tiff != 0) ((delegate* unmanaged[Cdecl]<nint, void>)Function("TIFFClose"))(tiff);
            File.Delete(path);
        }

        nint Function(string name) => NativeLibrary.GetExport(library, name);
    }

    /// <summary>Takes over pixels with their red byte first.</summary>
    private static SKBitmap Copy(byte* pixels, int stride, int width, int height, SKAlphaType alpha)
    {
        using var source = new SKPixmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alpha), (nint)pixels, stride);
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (bitmap.GetPixels() != 0 && source.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes)) return bitmap;
        bitmap.Dispose();
        throw new PdfException(SystemImages.TooLarge);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HeifError
    {
        public int Code, Detail;
        public byte* Message;
    }

    [LibraryImport(Heif)] private static partial nint heif_context_alloc();
    [LibraryImport(Heif)] private static partial void heif_context_free(nint context);
    [LibraryImport(Heif)] private static partial HeifError heif_context_read_from_memory_without_copy(nint context, byte* data, nuint length, nint options);
    [LibraryImport(Heif)] private static partial HeifError heif_context_get_primary_image_handle(nint context, nint* handle);
    [LibraryImport(Heif)] private static partial void heif_image_handle_release(nint handle);
    [LibraryImport(Heif)] private static partial int heif_image_handle_get_width(nint handle);
    [LibraryImport(Heif)] private static partial int heif_image_handle_get_height(nint handle);
    [LibraryImport(Heif)] private static partial HeifError heif_decode_image(nint handle, nint* image, int colours, int layout, nint options);
    [LibraryImport(Heif)] private static partial void heif_image_release(nint image);
    [LibraryImport(Heif)] private static partial int heif_image_get_width(nint image, int channel);
    [LibraryImport(Heif)] private static partial int heif_image_get_height(nint image, int channel);
    [LibraryImport(Heif)] private static partial byte* heif_image_get_plane_readonly(nint image, int channel, int* stride);
}
