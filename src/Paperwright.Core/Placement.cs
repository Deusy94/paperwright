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

/// <summary>An image on a page, in points from the top left corner of the page as the reader sees it.</summary>
public sealed record Placement(Guid Id, int Page, double X, double Y, double Width, double Height, StampImage Image)
{
    public const double MinimumWidth = 12;

    /// <summary>Puts an image centred on a point, shrunk if needed to fit, and kept inside the page.</summary>
    public static Placement Centred(StampImage image, int page, PageSize size, double x, double y, double width)
    {
        width = FitWidth(width, image.AspectRatio, size);
        var height = width / image.AspectRatio;
        return new Placement(Guid.NewGuid(), page, x - width / 2, y - height / 2, width, height, image).KeepInside(size);
    }

    public Placement KeepInside(PageSize size) => this with
    {
        X = Math.Clamp(X, 0, Math.Max(0, size.Width - Width)),
        Y = Math.Clamp(Y, 0, Math.Max(0, size.Height - Height)),
    };

    /// <summary>A copy at the matching place on another page. On a page of another size it keeps its share of the free space.</summary>
    public Placement OnPage(int page, PageSize from, PageSize to)
    {
        var width = FitWidth(Width, Width / Height, to);
        var height = width * Height / Width;
        return this with
        {
            Id = Guid.NewGuid(),
            Page = page,
            X = Move(X, from.Width - Width, to.Width - width),
            Y = Move(Y, from.Height - Height, to.Height - height),
            Width = width,
            Height = height,
        };

        static double Move(double position, double roomBefore, double roomAfter) =>
            roomBefore == roomAfter ? position : roomBefore <= 0 ? 0 : position / roomBefore * roomAfter;
    }

    /// <summary>Resizes in proportion by dragging one corner to a point. The opposite corner does not move.</summary>
    public Placement DragCorner(bool left, bool top, double x, double y, PageSize size)
    {
        var anchorX = left ? X + Width : X;
        var anchorY = top ? Y + Height : Y;
        var aspect = Width / Height;
        var wanted = Math.Max(left ? anchorX - x : x - anchorX, (top ? anchorY - y : y - anchorY) * aspect);
        var room = Math.Min(left ? anchorX : size.Width - anchorX, (top ? anchorY : size.Height - anchorY) * aspect);
        var width = Math.Min(Math.Max(wanted, MinimumWidth), room);
        var height = width / aspect;
        return this with { X = left ? anchorX - width : anchorX, Y = top ? anchorY - height : anchorY, Width = width, Height = height };
    }

    private static double FitWidth(double width, double aspect, PageSize size) =>
        Math.Min(Math.Max(width, MinimumWidth), Math.Min(size.Width, size.Height * aspect));
}
