namespace Paperwright.Core;

/// <summary>A highlight or a note. In the PDF it stays separate from the page, so that other programs can list, answer and remove it.</summary>
/// <param name="Comment">What the reviewer has to say. It may be empty for a highlight.</param>
/// <param name="Author">Empty when the reviewer did not give a name.</param>
public abstract record Remark(string Comment, string Author, DateTimeOffset Made) : Stamp;

/// <summary>Marked text.</summary>
/// <param name="Lines">What is marked, in a box of 1 by 1.</param>
/// <param name="Quote">The marked text, to show in the list of comments.</param>
public sealed record StampHighlight(IReadOnlyList<Box> Lines, Ink Colour, string Quote, string Comment, string Author, DateTimeOffset Made) : Remark(Comment, Author, Made)
{
    public static readonly Ink Yellow = new(255, 226, 60), Green = new(150, 235, 130), Blue = new(140, 205, 255), Pink = new(255, 165, 205);

    public override double AspectRatio => 1; // It is never resized.
    public override double MinimumWidth => 0;

    /// <param name="lines">In points on the page.</param>
    public static Placement Place(int page, IReadOnlyList<Box> lines, Ink colour, string quote, string author, DateTimeOffset made)
    {
        var all = lines.Aggregate((a, b) => a.Union(b));
        var relative = lines.Select(l => new Box((l.X - all.X) / all.Width, (l.Y - all.Y) / all.Height, l.Width / all.Width, l.Height / all.Height)).ToList();
        return new Placement(Guid.NewGuid(), page, all.X, all.Y, all.Width, all.Height, new StampHighlight(relative, colour, quote, "", author, made));
    }
}

/// <summary>A comment at a point of the page, shown as a small speech bubble.</summary>
public sealed record StampNote(string Comment, string Author, DateTimeOffset Made) : Remark(Comment, Author, Made)
{
    public const double Size = 20;
    public static readonly Ink Fill = new(255, 214, 70), Edge = new(110, 80, 0);

    /// <summary>The bubble and the lines in it, in a box of 1 by 1 from the top left.</summary>
    public static readonly IReadOnlyList<(double X, double Y)> Bubble = [(.06, .1), (.94, .1), (.94, .72), (.48, .72), (.24, .94), (.24, .72), (.06, .72)];
    public static readonly IReadOnlyList<(double X1, double X2, double Y)> Writing = [(.22, .78, .31), (.22, .78, .5)];
    public const double LineWidth = 0.06;

    public override double AspectRatio => 1;
    public override double MinimumWidth => Size;
}

/// <summary>A comment, highlight or drawing of a reviewer that was in the PDF already.</summary>
/// <param name="Index">Its number among the annotations of the page.</param>
/// <param name="Kind">What it is, in words.</param>
/// <param name="Together">The numbers of what goes away with it: itself, its window and the answers to it.</param>
public sealed record ExistingRemark(int Page, int Index, string Kind, string Author, string Comment, Box Box, bool IsAnswer, bool CanRemove, IReadOnlyList<int> Together);

/// <summary>An annotation of the opened file that was removed.</summary>
public readonly record struct RemovedRemark(int Page, int Index);
