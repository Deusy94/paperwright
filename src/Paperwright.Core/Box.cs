namespace Paperwright.Core;

/// <summary>A place on a page, in points from the top left corner of the page as the reader sees it.</summary>
public readonly record struct Box(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double CentreX => X + Width / 2;
    public double CentreY => Y + Height / 2;

    public static Box Between(double x1, double y1, double x2, double y2) => new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x1 - x2), Math.Abs(y1 - y2));

    public Box Union(Box other) =>
        Between(Math.Min(X, other.X), Math.Min(Y, other.Y), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

    public bool Contains(double x, double y) => x >= X && x <= Right && y >= Y && y <= Bottom;

    /// <summary>Where it is after turning its page by quarter turns clockwise.</summary>
    /// <param name="page">The page before turning.</param>
    public Box Turned(int turns, PageSize page) => (turns % 4) switch
    {
        1 => new(page.Height - Bottom, X, Height, Width),
        2 => new(page.Width - Right, page.Height - Bottom, Width, Height),
        3 => new(Y, page.Width - Right, Height, Width),
        _ => this,
    };
}
