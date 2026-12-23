using SkiaSharp;

namespace Paperwright.Core;

/// <summary>Reads the kinds of picture that Skia does not, such as TIFF and iPhone photos (HEIC), with what the system has for them.</summary>
internal static class SystemImages
{
    public const string Unreadable = "This is not an image Paperwright can read. Use a JPG or PNG file.";
    public const string TooLarge = "This image is too large.";
    public const long MaxPixels = 200_000_000;

    public static SKBitmap Decode(byte[] file) => OperatingSystem.IsWindows() ? WindowsImages.Decode(file)
        : IsHeic(file) ? LinuxImages.DecodeHeic(file)
        : IsTiff(file) ? LinuxImages.DecodeTiff(file)
        : throw new PdfException(Unreadable);

    public static bool IsHeic(byte[] file) => file.Length > 12 && file.AsSpan(4, 4).SequenceEqual("ftyp"u8);
    private static bool IsTiff(byte[] file) => file.AsSpan().StartsWith("II*\0"u8) || file.AsSpan().StartsWith("MM\0*"u8);
}
