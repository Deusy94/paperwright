using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace Paperwright.Core;

/// <summary>Something that can be put on a page: a picture, text or a mark.</summary>
public abstract record Stamp
{
    /// <summary>Width divided by height.</summary>
    public abstract double AspectRatio { get; }
    /// <summary>The narrowest it may be made, in points.</summary>
    public abstract double MinimumWidth { get; }
}

/// <summary>A picture. The bytes are a PNG, with transparency where the paper was.</summary>
public sealed record StampImage(string Id, string Name, byte[] Png, int PixelWidth, int PixelHeight) : Stamp
{
    public override double AspectRatio => (double)PixelWidth / PixelHeight;
    public override double MinimumWidth => 12;

    internal (byte[] Pixels, int Width, int Height) DecodeBgra()
    {
        using var codec = SKCodec.Create(new SKMemoryStream(Png)) ?? throw new PdfException($"“{Name}” is damaged.");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var pixels = new byte[info.BytesSize];
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { codec.GetPixels(info, pin.AddrOfPinnedObject()); }
        finally { pin.Free(); }
        return (pixels, info.Width, info.Height);
    }
}

public readonly record struct Ink(byte Red, byte Green, byte Blue)
{
    public static readonly Ink Black = new(0, 0, 0), BlueInk = new(20, 60, 170), RedInk = new(200, 25, 30);
}

/// <summary>Something made of outlines in one colour, which stays sharp at any size.</summary>
public abstract record Outlined(Ink Colour) : Stamp
{
    /// <summary>The size of the box that the outline is drawn in, in the outline's own units.</summary>
    public abstract double BoxWidth { get; }
    public abstract double BoxHeight { get; }
    public sealed override double AspectRatio => BoxWidth / BoxHeight;

    private protected abstract SKPath Outline();

    /// <summary>The outline as SVG path data. Overlapping parts add up: the fill rule is non-zero.</summary>
    public string OutlineData()
    {
        using var path = Outline();
        return path.ToSvgPathData();
    }

    /// <summary>The same as a picture, for where outlines cannot be used.</summary>
    internal StampImage ToImage(double height)
    {
        const double pixelsPerPoint = 300 / 72.0;
        const int longest = 8000;
        var scale = Math.Min(height * pixelsPerPoint / BoxHeight, longest / Math.Max(BoxWidth, BoxHeight));
        int pixelWidth = Math.Max(1, (int)Math.Ceiling(BoxWidth * scale)), pixelHeight = Math.Max(1, (int)Math.Ceiling(BoxHeight * scale));
        using var bitmap = new SKBitmap(new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var path = Outline())
        using (var paint = new SKPaint { Color = new SKColor(Colour.Red, Colour.Green, Colour.Blue), IsAntialias = true })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale((float)(pixelWidth / BoxWidth), (float)(pixelHeight / BoxHeight));
            canvas.DrawPath(path, paint);
        }
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return new StampImage(Guid.NewGuid().ToString("N"), "Text", png.ToArray(), pixelWidth, pixelHeight);
    }
}

/// <summary>One or more lines of text. Its size on the page follows from the height of its <see cref="Placement"/>.</summary>
public sealed record StampText(string Text, Ink Colour) : Outlined(Colour)
{
    public const double SmallestSize = 4;
    private const float UnitsPerEm = 100;

    public IReadOnlyList<string> Lines => Text.Split('\n');
    public override double BoxWidth => Math.Max(0.2, Lines.Max(TextFont.Measure)) * UnitsPerEm;
    public override double BoxHeight => Lines.Count * TextFont.LineHeight * UnitsPerEm;
    public override double MinimumWidth => HeightAt(SmallestSize) * AspectRatio;

    public double HeightAt(double size) => Lines.Count * TextFont.LineHeight * size;
    public double SizeAt(double height) => height / (Lines.Count * TextFont.LineHeight);

    private protected override SKPath Outline() => TextFont.Outline(Lines, UnitsPerEm);

    /// <summary>Brings line ends and spaces into the form this app uses, and leaves out what the font cannot write.</summary>
    /// <param name="missing">The characters that were left out.</param>
    public static string Clean(string text, out string missing)
    {
        var kept = new StringBuilder();
        var dropped = new StringBuilder();
        foreach (var rune in text.ReplaceLineEndings("\n").Replace("\t", "    ").Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            if (rune.Value == '\n' || TextFont.Glyph(rune.Value) != 0) kept.Append(rune);
            else if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.NonSpacingMark)
                && !dropped.ToString().Contains(rune.ToString())) dropped.Append(rune);
        }
        missing = dropped.ToString();
        return kept.ToString();
    }

    /// <summary>Breaks lines that are wider than <paramref name="width"/> points at a space, or inside a word when there is none.</summary>
    public static string Wrap(string text, double size, double width) => string.Join('\n', TextFont.Wrap(text, width / size));
}

public enum MarkKind { Tick, Cross }

/// <summary>A tick or a cross, for boxes that are printed on the page.</summary>
public sealed record StampMark(MarkKind Kind, Ink Colour) : Outlined(Colour)
{
    private static readonly (double X, double Y)[] Tick = [(.05, .55), (.18, .42), (.38, .64), (.81, .08), (.95, .19), (.41, .92)];
    private static readonly (double X, double Y)[] Cross =
        [(.1, .22), (.22, .1), (.5, .38), (.78, .1), (.9, .22), (.62, .5), (.9, .78), (.78, .9), (.5, .62), (.22, .9), (.1, .78), (.38, .5)];

    /// <summary>The corners, in a box of 1 by 1 from the top left.</summary>
    internal IReadOnlyList<(double X, double Y)> Corners => Kind == MarkKind.Tick ? Tick : Cross;

    public override double BoxWidth => 100;
    public override double BoxHeight => 100;
    public override double MinimumWidth => 4;

    private protected override SKPath Outline()
    {
        var path = new SKPath();
        path.AddPoly([.. Corners.Select(c => new SKPoint((float)(c.X * BoxWidth), (float)(c.Y * BoxHeight)))], true);
        return path;
    }
}
