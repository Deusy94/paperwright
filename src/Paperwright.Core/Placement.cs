using System.Runtime.InteropServices;
using SkiaSharp;

namespace Paperwright.Core;

/// <summary>A picture that can be put on a page. The bytes are a PNG, with transparency where the paper was.</summary>
public sealed record StampImage(string Id, string Name, byte[] Png, int PixelWidth, int PixelHeight)
{
    public double AspectRatio => (double)PixelWidth / PixelHeight;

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

/// <summary>
/// An image on a page, in points from the top left corner of the page as the reader sees it.
/// The position and size are those before turning. The angle is in degrees clockwise, around the middle.
/// </summary>
public sealed record Placement(Guid Id, int Page, double X, double Y, double Width, double Height, StampImage Image, double Angle = 0)
{
    public const double MinimumWidth = 12;

    public double CentreX => X + Width / 2;
    public double CentreY => Y + Height / 2;

    /// <summary>The space it takes up on the page once turned.</summary>
    public double OuterWidth => Width * Math.Abs(Cosine) + Height * Math.Abs(Sine);
    public double OuterHeight => Width * Math.Abs(Sine) + Height * Math.Abs(Cosine);

    // Exact at quarter turns, so that an upright image stays precisely upright.
    private double Cosine => Angle % 90 == 0 ? Math.Round(Math.Cos(Angle * Math.PI / 180)) : Math.Cos(Angle * Math.PI / 180);
    private double Sine => Angle % 90 == 0 ? Math.Round(Math.Sin(Angle * Math.PI / 180)) : Math.Sin(Angle * Math.PI / 180);

    /// <summary>Where a point of the image is on the page. (0, 0) is the image's top left corner and (1, 1) its bottom right.</summary>
    public (double X, double Y) PointAt(double across, double down)
    {
        double dx = (across - 0.5) * Width, dy = (down - 0.5) * Height;
        return (CentreX + dx * Cosine - dy * Sine, CentreY + dx * Sine + dy * Cosine);
    }

    /// <summary>Puts an image centred on a point, shrunk if needed to fit, and kept inside the page.</summary>
    public static Placement Centred(StampImage image, int page, PageSize size, double x, double y, double width)
    {
        width = FitWidth(width, image.AspectRatio, size);
        var height = width / image.AspectRatio;
        return new Placement(Guid.NewGuid(), page, x - width / 2, y - height / 2, width, height, image).KeepInside(size);
    }

    /// <summary>Moves it back onto the page, and shrinks it when it cannot fit.</summary>
    public Placement KeepInside(PageSize size)
    {
        var scale = Math.Min(1, Math.Min(size.Width / OuterWidth, size.Height / OuterHeight));
        double width = Width * scale, height = Height * scale;
        double halfWidth = OuterWidth * scale / 2, halfHeight = OuterHeight * scale / 2;
        return this with
        {
            X = Math.Clamp(CentreX, halfWidth, Math.Max(halfWidth, size.Width - halfWidth)) - width / 2,
            Y = Math.Clamp(CentreY, halfHeight, Math.Max(halfHeight, size.Height - halfHeight)) - height / 2,
            Width = width,
            Height = height,
        };
    }

    public Placement Turned(double angle, PageSize size) => (this with { Angle = (angle % 360 + 360) % 360 }).KeepInside(size);

    /// <summary>A copy at the matching place on another page. On a page of another size it keeps its share of the free space.</summary>
    public Placement OnPage(int page, PageSize from, PageSize to)
    {
        var scale = Math.Min(1, Math.Min(to.Width / OuterWidth, to.Height / OuterHeight));
        double width = Width * scale, height = Height * scale;
        return this with
        {
            Id = Guid.NewGuid(),
            Page = page,
            X = Move(CentreX, OuterWidth, from.Width, to.Width) - width / 2,
            Y = Move(CentreY, OuterHeight, from.Height, to.Height) - height / 2,
            Width = width,
            Height = height,
        };

        // Works with the edge of the turned image, and returns its new middle.
        double Move(double centre, double outer, double before, double after)
        {
            double edge = centre - outer / 2, roomBefore = before - outer, roomAfter = after - outer * scale;
            return (roomBefore == roomAfter ? edge : roomBefore <= 0 ? 0 : edge / roomBefore * roomAfter) + outer * scale / 2;
        }
    }

    /// <summary>Resizes in proportion by dragging one corner to a point. The opposite corner does not move.</summary>
    public Placement DragCorner(bool left, bool top, double x, double y, PageSize size)
    {
        var (anchorX, anchorY) = PointAt(left ? 1 : 0, top ? 1 : 0);
        var aspect = Width / Height;
        // The mouse, measured from the fixed corner along the image's own sides.
        double dx = x - anchorX, dy = y - anchorY;
        double across = dx * Cosine + dy * Sine, down = dy * Cosine - dx * Sine;
        // The way from the fixed corner to each other corner, for one point of width.
        double sideX = left ? -1 : 1, sideY = (top ? -1 : 1) / aspect;
        (double X, double Y) alongTop = (sideX * Cosine, sideX * Sine), alongSide = (-sideY * Sine, sideY * Cosine);
        (double X, double Y) diagonal = (alongTop.X + alongSide.X, alongTop.Y + alongSide.Y);
        var room = new[] { alongTop, alongSide, diagonal }.Min(d => Math.Min(Reach(anchorX, d.X, size.Width), Reach(anchorY, d.Y, size.Height)));

        var width = Math.Min(Math.Max(Math.Max(left ? -across : across, (top ? -down : down) * aspect), MinimumWidth), room);
        var height = width / aspect;
        return this with
        {
            X = anchorX + diagonal.X * width / 2 - width / 2,
            Y = anchorY + diagonal.Y * width / 2 - height / 2,
            Width = width,
            Height = height,
        };

        static double Reach(double from, double step, double limit) =>
            Math.Abs(step) < 1e-9 ? double.PositiveInfinity : Math.Max(0, step > 0 ? (limit - from) / step : -from / step);
    }

    private static double FitWidth(double width, double aspect, PageSize size) =>
        Math.Min(Math.Max(width, MinimumWidth), Math.Min(size.Width, size.Height * aspect));
}
