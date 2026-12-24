using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Typing on the page and filling in form fields.</summary>
public sealed partial class DocumentView
{
    private static readonly FontFamily WritingFont = new("avares://Paperwright/Assets/Fonts#Liberation Sans");
    private static readonly IBrush FieldTint = new SolidColorBrush(Color.FromArgb(34, 40, 120, 220));

    /// <summary>The text box that is open on a page, for a form field or for free text.</summary>
    /// <param name="Placement">The text that is being changed, if it was there before.</param>
    private sealed record Editor(TextBox Box, int Page, Field? Field, Placement? Placement, Point At, double Size, Ink Colour);

    private readonly Canvas _overlay = new();
    private Editor? _editor;
    private (int Page, int Index)? _focused;

    // The form is drawn from a copy of the PDF with the values filled in.
    private PdfFile? _filled;
    private (object? Fields, object? Removed) _filledWith;
    private int _formVersion;
    private bool _refreshing;

    /// <summary>For the next text, date or mark.</summary>
    public double TextSize { get; private set; } = 11;
    public double MarkSize { get; private set; } = 12;
    public Ink Colour { get; private set; } = Ink.Black;

    public bool IsTyping => _editor is not null;

    /// <summary>Raised with characters that were typed but that the font cannot write.</summary>
    public event Action<string>? CharactersMissing;
    public event Action<string>? FieldFailed;
    /// <summary>Raised when a field is about to be filled in.</summary>
    public event Action<Field>? FieldEntered;

    // ---- Free text and marks

    public void StartPlacingText() => StartPlacing(new PlacingItem(null, 0, "text"));

    public void StartPlacingDate()
    {
        var text = new StampText(DateTime.Today.ToString("d"), Colour);
        StartPlacing(new PlacingItem(text, text.HeightAt(TextSize) * text.AspectRatio, "the date"));
    }

    public void StartPlacingMark(MarkKind kind) => StartPlacing(new PlacingItem(new StampMark(kind, Colour), MarkSize, kind == MarkKind.Tick ? "a tick" : "a cross"));

    private void StartTyping(int page, Point at)
    {
        StopPlacing();
        // The line is centred on the mouse.
        OpenTextEditor(new Point(at.X, Math.Max(0, at.Y - TextSize * 0.575)), page, "", TextSize, Colour, null);
    }

    private void EditText(Placement placement)
    {
        var text = (StampText)placement.Content;
        var (x, y) = placement.PointAt(0, 0);
        OpenTextEditor(new Point(x, y), placement.Page, text.Text, placement.FontSize!.Value, text.Colour, placement);
    }

    private void OpenTextEditor(Point at, int page, string text, double size, Ink colour, Placement? placement)
    {
        const double extra = 6; // The caret and the edge of the box.
        var rect = PageRect(page);
        var box = NewTextBox(text, size);
        box.AcceptsReturn = true;
        box.TextWrapping = TextWrapping.Wrap;
        box.Foreground = ToBrush(colour);
        box.Background = new SolidColorBrush(Colors.White, 0.85);
        box.MinWidth = 60;
        box.MaxWidth = Math.Max(60, rect.Width - at.X * Scale + extra);
        AutomationProperties.SetName(box, "Text on the page");
        Open(new Editor(box, page, null, placement, at, size, colour), new Point(rect.X + at.X * Scale - 3, rect.Y + at.Y * Scale - 1));
    }

    /// <summary>The size and colour that the panel shows: of the selected text or mark, or for the next one.</summary>
    public (double? Size, Ink Colour)? Style =>
        _editor is { Field: null, Placement: not { Content: Remark } } editor ? (editor.Size, editor.Colour)
        : Selected is { Content: Outlined outlined } selected ? (selected.FontSize, outlined.Colour)
        : Placing is { Asked: null, Content: not (StampImage or Remark) } placing ? (placing.Content is StampMark ? null : TextSize, Colour)
        : null;

    public void SetTextSize(double size)
    {
        FinishEditing();
        TextSize = Math.Clamp(size, StampText.SmallestSize, 144);
        if (Selected is { Content: StampText text } selected) Session!.Replace(selected.WithText(text, TextSize, Session.Pages[selected.Page]));
        else if (Placing is { Content: StampText date } placing) Placing = placing with { Width = date.HeightAt(TextSize) * date.AspectRatio };
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void SetColour(Ink colour)
    {
        FinishEditing();
        Colour = colour;
        if (Selected is { Content: Outlined outlined } selected) Session!.Replace(selected with { Content = outlined with { Colour = colour } });
        else if (Placing is { Content: Outlined next } placing) Placing = placing with { Content = next with { Colour = colour } };
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    // ---- The text box

    private TextBox NewTextBox(string text, double size) => new()
    {
        Text = text,
        FontFamily = WritingFont,
        FontSize = Math.Max(1, size * Scale),
        LineHeight = size * Scale * 1.15,
        Padding = new Thickness(2, 0),
        MinHeight = 0,
        MinWidth = 0,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(0),
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
    };

    private void Open(Editor editor, Point at)
    {
        CloseEditor();
        _editor = editor;
        Canvas.SetLeft(editor.Box, at.X);
        Canvas.SetTop(editor.Box, at.Y);
        _overlay.Children.Add(editor.Box);
        editor.Box.AddHandler(KeyDownEvent, OnEditorKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        editor.Box.LostFocus += (_, _) => { if (_editor == editor && !editor.Box.IsKeyboardFocusWithin) FinishEditing(); };
        UpdateLayout();
        editor.Box.Focus();
        editor.Box.SelectAll();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    private void OnEditorKey(object? sender, KeyEventArgs e)
    {
        if (_editor is not { } editor) return;
        if (e.Key == Key.Escape)
        {
            CloseEditor();
            Focus();
        }
        else if (e.Key == Key.Enter && (!editor.Box.AcceptsReturn || e.KeyModifiers.HasFlag(KeyModifiers.Control)))
        {
            FinishEditing();
            Focus();
        }
        else if (e.Key == Key.Tab)
        {
            FinishEditing();
            Focus();
            if (editor.Field is not null) MoveToField(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        }
        else return;
        e.Handled = true;
    }

    private void CloseEditor()
    {
        if (_editor is null) return;
        _editor = null; // First, because taking the box away takes its focus.
        _overlay.Children.Clear();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    /// <summary>Keeps what was typed and closes the text box.</summary>
    public void FinishEditing()
    {
        if (_editor is not { } editor || Session is not { } session) return;
        if (editor.Placement is { Content: Remark } remarked)
        {
            CloseEditor();
            FinishComment(remarked, editor.Box.Text ?? "");
            InvalidateVisual();
            StateChanged?.Invoke();
            return;
        }
        var text = StampText.Clean(editor.Box.Text ?? "", out var missing);
        CloseEditor();
        if (editor.Field is { } field) session.Fill(field.Name, new FieldValue(field.Page, field.Index, field.IsMultiline ? text : text.Replace('\n', ' '), false));
        else
        {
            var size = session.Pages[editor.Page];
            text = text.TrimEnd();
            if (text.Length > 0)
            {
                if (editor.Placement is not { Angle: not 0 }) text = StampText.Wrap(text, editor.Size, Math.Max(editor.Size, size.Width - editor.At.X));
                var start = editor.Placement ?? new Placement(Guid.NewGuid(), editor.Page, editor.At.X, editor.At.Y, 1, 1, new StampText("", editor.Colour));
                var placement = start.WithText(new StampText(text, editor.Colour), editor.Size, size);
                _selected = placement.Id;
                if (editor.Placement is null) session.Add(placement);
                else session.Replace(placement);
            }
            else if (editor.Placement is { } emptied) session.Remove(emptied.Id);
        }
        InvalidateVisual();
        StateChanged?.Invoke();
        if (missing.Length > 0) CharactersMissing?.Invoke(missing);
    }

    // ---- Form fields

    private Rect ToView(Field field)
    {
        var page = PageRect(field.ShownOn);
        return new Rect(page.X + field.X * Scale, page.Y + field.Y * Scale, field.Width * Scale, field.Height * Scale);
    }

    private void DrawFields(DrawingContext context, IReadOnlyList<Field> fields, int page)
    {
        foreach (var field in fields)
        {
            var rect = ToView(field with { ShownOn = page });
            context.FillRectangle(FieldTint, rect);
            if (_focused == (field.Page, field.Index)) context.DrawRectangle(SelectionPen, rect.Inflate(2));
        }
    }

    /// <summary>The PDF to draw a page from. Only the form of the opened one can be filled in.</summary>
    public PdfFile Shown(PageSource page) => page.File == Session!.Pdf ? _filled ?? page.File : page.File;
    public int VersionOf(PageSource page) => page.File == Session!.Pdf ? _formVersion : 0;

    private static IReadOnlyList<Field> FieldsOn(SigningSession session, PdfFile shown, PageSource page) => page.File != session.Pdf ? []
        : page.Turns == 0 ? shown.FieldsOn(page.Number) : [.. shown.FieldsOn(page.Number).Select(f => f.Turned(page.Turns, page.File.Pages[page.Number]))];

    private List<Field> FieldsOn(int page)
    {
        var source = Session!.Arrangement[page];
        var fields = _rendered.TryGetValue(source, out var rendered) && rendered.Version == VersionOf(source) ? rendered.Fields : FieldsOn(Session, Shown(source), source);
        return [.. fields.Select(f => f with { ShownOn = page })];
    }

    private Field? HitField(Point point)
    {
        if (Session is null) return null;
        var page = PageAt(point.Y);
        if (!_rendered.TryGetValue(Session.Arrangement[page], out var rendered)) return null;
        var at = ToPage(point, page);
        return rendered.Fields.LastOrDefault(f => f.Contains(at.X, at.Y)) is { } field ? field with { ShownOn = page } : null;
    }

    private void UseField(Field field)
    {
        // The page may have been drawn before the latest change.
        if (Session!.Fields.TryGetValue(field.Name, out var latest) && !field.IsButton) field = field with { Text = latest.Text };
        _focused = (field.Page, field.Index);
        FieldEntered?.Invoke(field);
        if (field.IsButton)
        {
            if (!field.IsOn || field.CanClear) Session.Fill(field.Name, new FieldValue(field.Page, field.Index, "", !field.IsOn));
        }
        else if (field.Kind == FieldKind.Text) OpenFieldEditor(field);
        else OptionsMenu(field).ShowAt(this, true);
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    private void OpenFieldEditor(Field field)
    {
        var rect = ToView(field);
        var height = field.Height;
        if (Session!.Arrangement[field.ShownOn].Turns % 2 == 1)
        {
            // On a page that lies on its side the box is still upright, so that one can read what one types.
            height = field.Width;
            rect = new Rect(Math.Max(0, Math.Min(rect.X, Bounds.Width - rect.Height)), rect.Center.Y - rect.Width / 2, rect.Height, rect.Width);
        }
        var size = field.FontSize > 0 ? field.FontSize : field.IsMultiline ? 12 : Math.Clamp(height * 0.7, 4, 24);
        var box = NewTextBox(field.Text, size);
        box.AcceptsReturn = field.IsMultiline;
        box.TextWrapping = field.IsMultiline ? TextWrapping.Wrap : TextWrapping.NoWrap;
        box.MaxLength = field.MaxLength;
        box.Width = Math.Max(rect.Width, 40);
        box.Height = Math.Max(rect.Height, size * Scale * 1.2 + 2);
        if (field.IsMultiline) box.VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top;
        AutomationProperties.SetName(box, field.Name);
        Open(new Editor(box, field.ShownOn, field, null, default, size, Ink.Black), new Point(rect.X, rect.Center.Y - box.Height / 2));
    }

    private MenuFlyout OptionsMenu(Field field)
    {
        var chosen = field.Text.Split('\n').ToHashSet();
        var menu = new MenuFlyout();
        foreach (var option in field.Options)
        {
            var item = new MenuItem { Header = new TextBlock { Text = option }, ToggleType = field.HasManyChoices ? MenuItemToggleType.CheckBox : MenuItemToggleType.Radio, IsChecked = chosen.Contains(option) };
            item.Click += (_, _) => Fill(field.HasManyChoices
                ? string.Join('\n', field.Options.Where(o => o == option ? !chosen.Contains(o) : chosen.Contains(o))) : option);
            menu.Items.Add(item);
        }
        if (field.IsEditable)
        {
            var other = new MenuItem { Header = "Something else…" };
            other.Click += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => OpenFieldEditor(field)); // After the menu has given the focus back.
            menu.Items.Add(other);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No choices in this list", IsEnabled = false });
        menu.Closed += (_, _) => { if (_editor is null) Focus(); }; // So that Tab goes on from here.
        return menu;

        void Fill(string text) => Session?.Fill(field.Name, new FieldValue(field.Page, field.Index, text, false));
    }

    private bool OnFieldKey(Key key, KeyModifiers modifiers)
    {
        if (_focused is not { } focused || Session is null || Placing is not null || Selected is not null) return false;
        if (key == Key.Tab) MoveToField(modifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        else if (key is Key.Space or Key.Enter && FocusedField(focused.Page, focused.Index) is { } field) UseField(field);
        else if (key == Key.Escape)
        {
            _focused = null;
            InvalidateVisual();
        }
        else return false;
        return true;
    }

    /// <summary>Where a page of the opened file is now.</summary>
    private int? PlaceOf(int number)
    {
        foreach (var (page, at) in _places) if (page.File == Session!.Pdf && page.Number == number) return at;
        return null;
    }

    private Field? FocusedField(int number, int index) => PlaceOf(number) is { } page ? FieldsOn(page).FirstOrDefault(f => f.Index == index) : null;

    /// <summary>Goes to the next or previous field, on another page if needed.</summary>
    private void MoveToField(int step)
    {
        if (_focused is not { } from || Session is null) return;
        if (PlaceOf(from.Page) is not { } page) return;
        var fields = FieldsOn(page);
        var at = fields.FindIndex(f => f.Index == from.Index) + step;
        while (true)
        {
            if (at >= 0 && at < fields.Count)
            {
                var next = fields[at];
                _focused = (next.Page, next.Index);
                this.BringIntoView(ToView(next).Inflate(40));
                if (next.Kind == FieldKind.Text) UseField(next);
                else FieldEntered?.Invoke(next);
                InvalidateVisual();
                return;
            }
            page += step;
            if (page < 0 || page >= Session.Pages.Count) return;
            fields = FieldsOn(page);
            at = step > 0 ? 0 : fields.Count - 1;
        }
    }

    private void ForgetForm()
    {
        var old = _filled;
        if (old is not null) Task.Run(old.Dispose);
        _filled = null;
        _filledWith = (Session?.Fields, Session?.Removed);
        _focused = null;
        _formVersion++;
    }

    /// <summary>Makes a new copy of the PDF with the values as they are now, and has the pages drawn from it.</summary>
    private async void RefreshForm()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            while (Session is { } session && (!ReferenceEquals(session.Fields, _filledWith.Fields) || !ReferenceEquals(session.Removed, _filledWith.Removed)))
            {
                var (fields, removed) = (session.Fields, session.Removed);
                bool Same() => ReferenceEquals(session.Fields, fields) && ReferenceEquals(session.Removed, removed);
                PdfFile? filled = null;
                try { filled = fields.Count + removed.Count == 0 ? null : await Task.Run(() => session.Pdf.With(fields, removed)); }
                catch (PdfException e)
                {
                    if (Session != session || !Same()) continue;
                    session.Undo();
                    FieldFailed?.Invoke(e.Message);
                    if (Same()) return;
                    continue;
                }
                if (Session != session)
                {
                    filled?.Dispose();
                    continue;
                }
                var old = _filled;
                _filled = filled;
                _filledWith = (fields, removed);
                _formVersion++;
                if (old is not null) _ = Task.Run(old.Dispose); // May have to wait for a page that is being drawn.
                InvalidateVisual();
            }
        }
        finally { _refreshing = false; }
    }
}
