namespace Paperwright.Core;

public enum FieldKind { Text, CheckBox, Radio, DropDown, List }

/// <summary>A place of a form field on a page, in points from the top left corner of the page as the reader sees it.</summary>
/// <param name="Index">Its number among the annotations of the page.</param>
/// <param name="Text">What is filled in or chosen. Several choices are on a line each.</param>
/// <param name="IsOn">Whether this box or button is ticked.</param>
/// <param name="FontSize">The size the form asks for, or 0 when it follows from the space.</param>
public sealed record Field(string Name, FieldKind Kind, int Page, int Index, double X, double Y, double Width, double Height,
    string Text, bool IsOn, IReadOnlyList<string> Options, double FontSize)
{
    public bool IsMultiline { get; init; }
    /// <summary>Whether another text than the listed options is allowed.</summary>
    public bool IsEditable { get; init; }
    public bool HasManyChoices { get; init; }
    /// <summary>Whether a radio button can be cleared again.</summary>
    public bool CanClear { get; init; }
    /// <summary>The most characters allowed, or 0 when there is no limit.</summary>
    public int MaxLength { get; init; }
    /// <summary>Whether the form has a script that works this value out. Paperwright does not run it.</summary>
    public bool IsCalculated { get; init; }

    public bool IsButton => Kind is FieldKind.CheckBox or FieldKind.Radio;

    public bool Contains(double x, double y) => x >= X && x <= X + Width && y >= Y && y <= Y + Height;

    /// <summary>The page of the arranged document where it is seen now. <see cref="Page"/> stays the page in the file.</summary>
    public int ShownOn { get; init; } = Page;

    /// <summary>Where it is after turning its page by quarter turns clockwise.</summary>
    /// <param name="size">The page before turning.</param>
    public Field Turned(int turns, PageSize size) => (turns % 4) switch
    {
        1 => this with { X = size.Height - Y - Height, Y = X, Width = Height, Height = Width },
        2 => this with { X = size.Width - X - Width, Y = size.Height - Y - Height },
        3 => this with { X = Y, Y = size.Width - X - Width, Width = Height, Height = Width },
        _ => this,
    };

    public FieldValue Value => IsButton ? new FieldValue(Page, Index, "", IsOn) : new FieldValue(Page, Index, Text, false);
}

/// <summary>What is filled in, and the place where that was done, as several places can show the same field.</summary>
public sealed record FieldValue(int Page, int Index, string Text, bool IsOn);
