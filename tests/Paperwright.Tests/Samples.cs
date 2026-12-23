using System.Runtime.InteropServices;
using Paperwright.Core;
using SkiaSharp;

namespace Paperwright.Tests;

internal static class Samples
{
    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    public static byte[] Bytes(string name) => File.ReadAllBytes(Path(name));

    /// <summary>Four coloured quarters (red, green / blue, black), so a flipped or turned image is noticed.</summary>
    public static StampImage Quarters()
    {
        using var bitmap = new SKBitmap(80, 40);
        for (var y = 0; y < 40; y++)
        for (var x = 0; x < 80; x++)
            bitmap.SetPixel(x, y, (x < 40, y < 20) switch
            {
                (true, true) => SKColors.Red, (false, true) => SKColors.Lime, (true, false) => SKColors.Blue, _ => SKColors.Black,
            });
        return new StampImage("quarters", "Quarters", Encode(bitmap, SKEncodedImageFormat.Png), 80, 40);
    }

    /// <summary>A made-up signature in blue ink on unevenly lit paper, like a phone photo.</summary>
    public static byte[] PhotoOfSignature(int width = 1200, int height = 800)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var light = new SKPaint();
            light.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height),
                [new SKColor(238, 234, 224), new SKColor(150, 146, 138)], SKShaderTileMode.Clamp);
            canvas.DrawPaint(light);
            using var pen = new SKPaint { Color = new SKColor(25, 45, 130), StrokeWidth = 9, IsStroke = true, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
            canvas.Scale(width / 1200f, height / 800f);
            using var path = SKPath.ParseSvgPathData("M300 460 C360 220 450 230 420 400 C400 520 470 470 510 390 C540 330 580 380 550 440 C540 490 620 460 660 400 C700 350 720 420 700 450 C760 470 830 420 930 370 M320 520 C520 490 720 500 900 480");
            canvas.DrawPath(path, pen);
        }
        return Encode(bitmap, SKEncodedImageFormat.Jpeg);
    }

    public static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format)
    {
        using var data = bitmap.Encode(format, 92);
        return data.ToArray();
    }

    /// <summary>Renders a page at one pixel per <c>1/scale</c> points.</summary>
    public static SKBitmap Render(PdfFile pdf, int page, double scale = 1)
    {
        var size = pdf.Pages[page];
        var bitmap = new SKBitmap((int)Math.Round(size.Width * scale), (int)Math.Round(size.Height * scale), SKColorType.Bgra8888, SKAlphaType.Opaque);
        pdf.Render(page, bitmap.GetPixels(), bitmap.Width, bitmap.Height, bitmap.RowBytes);
        return bitmap;
    }

    /// <summary>How many pixels differ outside an area.</summary>
    public static int DifferencesOutside(SKBitmap a, SKBitmap b, SKRectI area)
    {
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        var first = MemoryMarshal.Cast<byte, uint>(a.GetPixelSpan());
        var second = MemoryMarshal.Cast<byte, uint>(b.GetPixelSpan());
        var count = 0;
        for (var i = 0; i < first.Length; i++)
            if ((first[i] & 0xFFFFFF) != (second[i] & 0xFFFFFF) && !area.Contains(i % a.Width, i / a.Width)) count++;
        return count;
    }
}
