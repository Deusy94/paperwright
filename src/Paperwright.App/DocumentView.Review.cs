using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Selecting text, showing what was found, and highlights and comments.</summary>
public sealed partial class DocumentView
{
    private const int KeptTexts = 60;
    private static readonly IBrush SelectionTint = new SolidColorBrush(Color.FromArgb(90, 60, 140, 230));
    private static readonly IBrush MatchTint = new SolidColorBrush(Color.FromArgb(90, 255, 170, 0));
    private static readonly IBrush CurrentMatchTint = new SolidColorBrush(Color.FromArgb(150, 255, 120, 0));
    private static readonly IBrush NoteFill = ToBrush(StampNote.Fill), NoteEdge = ToBrush(StampNote.Edge);

    /// <summary>A place in the text, between two letters.</summary>
    private readonly record struct TextPlace(int Page, int Letter) : IComparable<TextPlace>
    {
        public int CompareTo(TextPlace other) => Page != other.Page ? Page.CompareTo(other.Page) : Letter.CompareTo(other.Letter);
    }

    private readonly Dictionary<PageSource, PageText> _texts = [];
    private readonly HashSet<PageSource> _reading = [];
    private readonly Dictionary<PageSource, IReadOnlyList<ExistingRemark>> _remarks = [];
    private readonly Dictionary<Ink, Bitmap> _dyes = [];
    private (TextPlace From, TextPlace To)? _marked;
    private bool _marking;
    private DispatcherTimer? _scrolling;
    private ILookup<int, TextMatch>? _matches;
    private TextMatch? _match;
    private string _searched = "";

    /// <summary>The author of new comments, and the colour of new highlights.</summary>
    public string Author { get; set; } = "";
    public Ink HighlightColour { get; private set; } = StampHighlight.Yellow;
    /// <summary>While this is on, text is highlighted as soon as it is selected.</summary>
    public bool IsHighlighting { get; private set; }

    /// <summary>A comment of the file that the user clicked.</summary>
    public ExistingRemark? SelectedRemark { get; private set; }

    public bool HasMarkedText => _marked is { } marked && marked.From.CompareTo(marked.To) != 0;

    public bool IsCommenting => _editor is { Placement.Content: Remark };

    private void ForgetReview()
    {
        _texts.Clear();
        _reading.Clear();
        _remarks.Clear();
        foreach (var dye in _dyes.Values) dye.Dispose();
        _dyes.Clear();
        _marked = null;
        _marking = false;
        _matches = null;
        _match = null;
        SelectedRemark = null;
        IsHighlighting = false;
    }

    /// <summary>After pages moved, what refers to their numbers is no longer right.</summary>
    private void ForgetPlaces()
    {
        _marked = null;
        _marking = false;
        _matches = null;
        _match = null;
        SelectedRemark = null;
    }

    // ---- The text of pages

    private PageText TextOf(int page)
    {
        var source = Session!.Arrangement[page];
        if (_texts.TryGetValue(source, out var text)) return text;
        return _texts[source] = Read(source);
    }

    private static PageText Read(PageSource source) => source.File.TextOn(source.Number).Turned(source.Turns, source.File.Pages[source.Number]);

    private static IReadOnlyList<ExistingRemark> ReadRemarks(PageSource source) =>
        [.. source.File.RemarksOn(source.Number).Select(r => r with { Box = r.Box.Turned(source.Turns, source.File.Pages[source.Number]) })];

    /// <summary>Reads text and comments of a page that is in view, so that they are there when the mouse needs them.</summary>
    private async void RequestText(int page)
    {
        var session = Session!;
        var source = session.Arrangement[page];
        if (_remarks.ContainsKey(source) && _texts.ContainsKey(source) || !_reading.Add(source)) return;
        try
        {
            var (text, remarks) = await Task.Run(() => (Read(source), ReadRemarks(source)));
            if (Session != session) return;
            if (_texts.Count > KeptTexts)
                foreach (var old in _texts.Keys.Where(k => !_places.TryGetValue(k, out var at) || Math.Abs(at - page) > KeptTexts / 4).ToList()) _texts.Remove(old);
            _texts[source] = text;
            _remarks[source] = remarks;
            InvalidateVisual();
        }
        catch (ObjectDisposedException) { } // The document was closed meanwhile.
        finally { if (Session == session) _reading.Remove(source); }
    }

    public Rect ToView(Box box, int page)
    {
        var rect = PageRect(page);
        return new Rect(rect.X + box.X * Scale, rect.Y + box.Y * Scale, box.Width * Scale, box.Height * Scale);
    }

    // ---- Drawing

    private void DrawReview(DrawingContext context, int first, int last)
    {
        for (var page = first; page <= last; page++)
        {
            RequestText(page);
            if (_matches is not null && _matches.Contains(page))
            {
                var text = TextOf(page);
                var places = text.Find(_searched);
                foreach (var match in _matches[page])
                    if (match.Number < places.Count)
                        foreach (var box in text.Lines(places[match.Number].Start, places[match.Number].End))
                            context.FillRectangle(match == _match ? CurrentMatchTint : MatchTint, ToView(box, page).Inflate(1), 2);
            }
            if (_marked is not null)
                foreach (var box in MarkedOn(page)) context.FillRectangle(SelectionTint, ToView(box, page));
            if (SelectedRemark is { } remark && Session!.Arrangement[page] is var source && source.File == Session.Pdf && source.Number == remark.Page)
                context.DrawRectangle(SelectionPen, ToView(remark.Box.Turned(source.Turns, source.File.Pages[source.Number]), page).Inflate(3));
        }
    }

    private void DrawRemark(DrawingContext context, Remark remark, Rect rect)
    {
        Point At(double x, double y) => new(rect.X + x * rect.Width, rect.Y + y * rect.Height);
        if (remark is StampHighlight highlight)
        {
            // A picture of one colour, because only pictures can darken what is below them as ink does.
            if (!_dyes.TryGetValue(highlight.Colour, out var dye)) _dyes[highlight.Colour] = dye = Dye(highlight.Colour);
            using (context.PushRenderOptions(new RenderOptions { BitmapBlendingMode = BitmapBlendingMode.Multiply }))
                foreach (var line in highlight.Lines) context.DrawImage(dye, new Rect(At(line.X, line.Y), At(line.Right, line.Bottom)));
            return;
        }
        var bubble = new StreamGeometry();
        using (var pen = bubble.Open())
        {
            pen.BeginFigure(At(StampNote.Bubble[0].X, StampNote.Bubble[0].Y), true);
            foreach (var (x, y) in StampNote.Bubble.Skip(1)) pen.LineTo(At(x, y));
            pen.EndFigure(true);
        }
        var edge = new Pen(NoteEdge, StampNote.LineWidth * rect.Width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(NoteFill, edge, bubble);
        foreach (var (from, to, y) in StampNote.Writing) context.DrawLine(edge, At(from, y), At(to, y));
    }

    private static WriteableBitmap Dye(Ink colour)
    {
        var bitmap = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var buffer = bitmap.Lock();
        System.Runtime.InteropServices.Marshal.WriteInt32(buffer.Address, unchecked((int)0xFF000000) | colour.Red << 16 | colour.Green << 8 | colour.Blue);
        return bitmap;
    }

    // ---- Selecting text

    private (TextPlace From, TextPlace To) Ordered => _marked is not { } m ? default : m.From.CompareTo(m.To) <= 0 ? m : (m.To, m.From);

    private (int Start, int End) MarkedRange(int page)
    {
        var (from, to) = Ordered;
        if (page < from.Page || page > to.Page) return (0, 0);
        return (page == from.Page ? from.Letter : 0, page == to.Page ? to.Letter : TextOf(page).Letters.Count);
    }

    private List<Box> MarkedOn(int page) => MarkedRange(page) is var (start, end) && start < end ? TextOf(page).Lines(start, end) : [];

    /// <summary>The selected text, as it goes to the clipboard.</summary>
    public Task<string> MarkedTextAsync()
    {
        if (!HasMarkedText) return Task.FromResult("");
        var (from, to) = Ordered;
        var pages = Session!.Arrangement;
        // With all of a long document selected this takes a moment.
        return Task.Run(() => string.Join(Environment.NewLine, Enumerable.Range(from.Page, to.Page - from.Page + 1).Select(p =>
        {
            var text = Read(pages[p]);
            return text.Between(p == from.Page ? from.Letter : 0, p == to.Page ? to.Letter : text.Letters.Count);
        })));
    }

    private bool IsOnText(Point point)
    {
        if (Session is null) return false;
        var page = PageAt(point.Y);
        var at = ToPage(point, page);
        return _texts.TryGetValue(Session.Arrangement[page], out var text) && text.IsAt(at.X, at.Y);
    }

    private void StartMarking(Point point, int clicks, bool extend)
    {
        var place = PlaceAt(point);
        if (extend && _marked is { } marked) _marked = (marked.From, place);
        else if (clicks >= 2)
        {
            var (start, end) = clicks == 2 ? TextOf(place.Page).WordAt(place.Letter) : TextOf(place.Page).LineAt(place.Letter);
            _marked = (new TextPlace(place.Page, start), new TextPlace(place.Page, end));
        }
        else _marked = (place, place);
        _marking = true;
    }

    private TextPlace PlaceAt(Point point)
    {
        var page = PageAt(point.Y);
        var at = ToPage(point, page);
        return new TextPlace(page, TextOf(page).PlaceAt(at.X, at.Y));
    }

    private void MarkTo(Point point)
    {
        _marked = (_marked!.Value.From, PlaceAt(point));
        InvalidateVisual();
        // Near the edge the pages move along.
        _scrolling ??= new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Input, (_, _) => ScrollWhileMarking());
        if (!_scrolling.IsEnabled) _scrolling.Start();
    }

    private void ScrollWhileMarking()
    {
        if (!_marking || _pointer is not { } point || this.FindAncestorOfType<ScrollViewer>() is not { } scroller)
        {
            _scrolling?.Stop();
            return;
        }
        var visible = VisibleArea();
        var step = point.Y < visible.Top ? point.Y - visible.Top : point.Y > visible.Bottom ? point.Y - visible.Bottom : 0;
        if (step == 0) return;
        const double fastest = 40;
        var before = scroller.Offset.Y;
        scroller.Offset = scroller.Offset.WithY(Math.Clamp(before + Math.Clamp(step / 3, -fastest, fastest), 0, Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height)));
        _pointer = point.WithY(point.Y + scroller.Offset.Y - before);
        MarkTo(_pointer.Value);
    }

    private void EndMarking(Point? released)
    {
        if (!_marking) return;
        _marking = false;
        _scrolling?.Stop();
        if (!HasMarkedText)
        {
            _marked = null;
            // A click without dragging is about what lies there.
            if (released is { } point) SelectRemarkAt(point);
        }
        else if (IsHighlighting) HighlightMarkedText();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void MarkAllText()
    {
        if (Session is null) return;
        FinishEditing();
        var last = Session.Pages.Count - 1;
        _marked = (default, new TextPlace(last, TextOf(last).Letters.Count));
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void ClearMarkedText()
    {
        if (_marked is null) return;
        _marked = null;
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    // ---- What a search found

    /// <param name="text">What was searched for.</param>
    /// <param name="matches">Null when the search is over.</param>
    public void ShowMatches(string text, IReadOnlyList<TextMatch>? matches, TextMatch? current)
    {
        _searched = PageText.Fold(text).Trim();
        _matches = matches?.ToLookup(m => m.Page);
        _match = current;
        InvalidateVisual();
    }

    /// <summary>Where a match is in this view.</summary>
    public Rect? RectOf(TextMatch match)
    {
        var text = TextOf(match.Page);
        var places = text.Find(_searched);
        if (match.Number >= places.Count || text.Lines(places[match.Number].Start, places[match.Number].End) is not [var box, ..]) return null;
        return ToView(box, match.Page);
    }

    // ---- Highlights and comments

    public bool MayRemark => Session is { Pdf.MayAnnotate: true };

    /// <summary>Highlights the selected text, or else what is selected from now on.</summary>
    public void Highlight()
    {
        if (!MayRemark) return;
        FinishEditing();
        if (HasMarkedText) HighlightMarkedText();
        else SetHighlighting(!IsHighlighting);
    }

    public void SetHighlighting(bool on)
    {
        if (on) StopPlacing();
        if (IsHighlighting == on) return;
        IsHighlighting = on;
        if (on) _selected = null;
        Cursor = on ? new Cursor(StandardCursorType.Ibeam) : Cursor.Default;
        Focus();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    private Placement? HighlightMarkedText()
    {
        if (!HasMarkedText || !MayRemark) return null;
        var (from, to) = Ordered;
        var made = DateTimeOffset.Now;
        var added = new List<Placement>();
        for (var page = from.Page; page <= to.Page; page++)
        {
            var (start, end) = MarkedRange(page);
            const int longestQuote = 300;
            if (MarkedOn(page) is { Count: > 0 } lines)
                added.Add(StampHighlight.Place(page, lines, HighlightColour, string.Join(' ', TextOf(page).Between(start, Math.Min(end, start + longestQuote)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), Author, made));
        }
        _marked = null;
        if (added.Count == 0) return null;
        if (!IsHighlighting) _selected = added[0].Id;
        Session!.Add(added);
        return added[0];
    }

    public void SetHighlightColour(Ink colour)
    {
        HighlightColour = colour;
        if (Selected is { Content: StampHighlight highlight } selected) Session!.Replace(selected with { Content = highlight with { Colour = colour } });
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    /// <summary>Comments on the selected text, or lets the user click where a note should go.</summary>
    public void StartCommenting()
    {
        if (!MayRemark) return;
        FinishEditing();
        SetHighlighting(false);
        if (HasMarkedText)
        {
            if (HighlightMarkedText() is { } highlight) EditComment(highlight);
        }
        else StartPlacing(new PlacingItem(new StampNote("", Author, DateTimeOffset.Now), StampNote.Size, "a comment"));
    }

    public void EditSelectedComment()
    {
        if (Selected is { Content: Remark } selected) EditComment(selected);
    }

    private void EditComment(Placement placement)
    {
        const double width = 260, height = 96;
        FinishEditing();
        _selected = placement.Id;
        var remark = (Remark)placement.Content;
        var box = new TextBox
        {
            Text = remark.Comment, Width = width, Height = height, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 14, Padding = new Thickness(8, 6),
            Background = new SolidColorBrush(Color.Parse("#FFF9E0")), CornerRadius = new CornerRadius(4), PlaceholderText = "Type your comment",
        };
        AutomationProperties.SetName(box, "Comment");
        var rect = ToView(placement);
        var visible = VisibleArea();
        var y = rect.Bottom + 6 + height <= visible.Bottom ? rect.Bottom + 6 : Math.Max(visible.Top + 6, rect.Top - height - 6);
        Open(new Editor(box, placement.Page, null, placement, default, 0, Ink.Black), new Point(Math.Clamp(rect.X, 4, Math.Max(4, Bounds.Width - width - 4)), y));
        box.CaretIndex = box.Text?.Length ?? 0;
    }

    private void FinishComment(Placement placement, string text)
    {
        var session = Session!;
        var remark = (Remark)placement.Content;
        text = text.ReplaceLineEndings("\n").Trim();
        if (session.Find(placement.Id) is null)
        {
            // A new note, which only counts once something is written in it.
            if (text.Length > 0) session.Add(placement with { Content = remark with { Comment = text } });
            else _selected = null;
        }
        else if (text.Length == 0 && remark is StampNote) session.Remove(placement.Id);
        else if (text != remark.Comment) session.Replace(placement with { Content = remark with { Comment = text } });
    }

    private Placement? HitHighlight(Point point) => Session?.Placements.LastOrDefault(p => p.Content is StampHighlight highlight
        && Unturned(p, point) is var at && ToView(p) is var rect
        && highlight.Lines.Any(l => l.Contains((at.X - rect.X) / rect.Width, (at.Y - rect.Y) / rect.Height)));

    /// <summary>A comment of the file at a point that was not removed here.</summary>
    private ExistingRemark? HitRemark(Point point)
    {
        if (Session is null) return null;
        var page = PageAt(point.Y);
        var source = Session.Arrangement[page];
        if (!_remarks.TryGetValue(source, out var remarks)) return null;
        var at = ToPage(point, page);
        return remarks.Where(r => r.Box.Contains(at.X, at.Y) && !(source.File == Session.Pdf && Session.Removed.Contains(new RemovedRemark(r.Page, r.Index))))
            .OrderBy(r => r.Box.Width * r.Box.Height).FirstOrDefault();
    }

    private void SelectRemarkAt(Point point)
    {
        _selected = HitHighlight(point)?.Id;
        SelectedRemark = _selected is null && HitRemark(point) is { } remark && Session!.Arrangement[PageAt(point.Y)].File == Session.Pdf ? remark : null;
    }

    public Rect? SelectedRect => Selected is { } selected ? ToView(selected) : null;

    /// <summary>Selects a highlight or note that was added here.</summary>
    public void SelectPlacement(Guid id)
    {
        FinishEditing();
        SelectedRemark = null;
        Select(id);
    }

    public void SelectRemark(ExistingRemark? remark)
    {
        FinishEditing();
        _selected = null;
        SelectedRemark = remark;
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void RemoveSelectedRemark()
    {
        if (SelectedRemark is not { CanRemove: true } remark) return;
        SelectedRemark = null;
        Session!.Remove(remark);
    }

    /// <summary>Shows a comment while the mouse is over it.</summary>
    private void ShowComment(Point? point)
    {
        string? text = null;
        if (point is { } at && _editor is null && !_marking && _drag is null)
        {
            if ((HitPlacement(at) ?? HitHighlight(at))?.Content is Remark { Comment.Length: > 0 } own) text = Describe(own.Author, own.Comment);
            else if (HitRemark(at) is { Comment.Length: > 0 } other) text = Describe(other.Author, other.Comment);
        }
        if (Equals(ToolTip.GetTip(this), text)) return;
        ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, text);

        static string Describe(string author, string comment) => author.Length > 0 ? $"{author}: {comment}" : comment;
    }
}
