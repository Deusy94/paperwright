namespace Paperwright.Core;

/// <summary>What a printer can do with one sheet, in its own dots. The left and top edges are what it cannot reach.</summary>
public readonly record struct Paper(int Width, int Height, int Left, int Top, int PrintableWidth, int PrintableHeight, int DotsPerInchX, int DotsPerInchY);

/// <summary>Where a page goes on the paper, in dots from the corner of the printable area.</summary>
public readonly record struct PrintLayout(int QuarterTurns, int X, int Y, int Width, int Height)
{
    /// <summary>Prints at the real size in the middle of the paper, turned if that suits the paper, and made smaller only when it would not fit.</summary>
    public static PrintLayout Fit(PageSize page, Paper paper)
    {
        double wide = (double)paper.PrintableWidth / paper.DotsPerInchX, tall = (double)paper.PrintableHeight / paper.DotsPerInchY;
        var turned = page.Width > page.Height && wide < tall || page.Width < page.Height && wide > tall;
        var (width, height) = turned ? (page.Height / 72, page.Width / 72) : (page.Width / 72, page.Height / 72);
        var scale = Math.Min(1, Math.Min(wide / width, tall / height));
        int across = Math.Max(1, (int)Math.Round(width * scale * paper.DotsPerInchX)), down = Math.Max(1, (int)Math.Round(height * scale * paper.DotsPerInchY));
        return new PrintLayout(turned ? 1 : 0,
            Math.Clamp((paper.Width - across) / 2 - paper.Left, 0, Math.Max(0, paper.PrintableWidth - across)),
            Math.Clamp((paper.Height - down) / 2 - paper.Top, 0, Math.Max(0, paper.PrintableHeight - down)), across, down);
    }
}
