using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Small pictures of all pages, to select, move, turn and remove them. Sits inside a ScrollViewer.</summary>
public sealed class PageStrip : Control
{
    private const double PictureWidth = 112, PictureHeight = 148, Row = PictureHeight + 34, DragStart = 5, ScrollZone = 40;
    private const int Nearby = 20;

    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#1F7A9C"));
    private static readonly IBrush Chosen = new SolidColorBrush(Color.FromArgb(46, 31, 122, 156));
    private static readonly Pen Edge = new(new SolidColorBrush(Color.Parse("#C4CDD2")));
    private static readonly Pen CurrentEdge = new(Accent, 2);
    private static readonly Pen DropLine = new(Accent, 3);

    private readonly Dictionary<PageSource, (Bitmap Picture, int Version)> _pictures = [];
    private readonly HashSet<PageSource> _drawing = [];
    private readonly DispatcherTimer _scrolling;
    private DocumentView? _document;
    private SortedSet<int> _selected = [];
    private object? _arrangement;
    private int _anchor, _current;
    private (Point From, int Page, bool Moved)? _press;
    private int? _drop;
    private Point _pointer;

    public PageStrip()
    {
        Focusable = true;
        ClipToBounds = true;
        EffectiveViewportChanged += (_, _) => InvalidateVisual();
        _scrolling = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Input, (_, _) => ScrollWhileDragging());
        _scrolling.Stop();
    }

    /// <summary>Pages that were chosen here, by their place.</summary>
    public IReadOnlySet<int> Selected => _selected;

    /// <summary>Raised when a page is clicked, to show it.</summary>
    public event Action<int>? PageChosen;
    public event Action? SelectionChanged;

    public void Attach(DocumentView document)
    {
        _document = document;
        document.StateChanged += OnStateChanged;
    }

    private SigningSession? Session => _document?.Session;

    private void OnStateChanged()
    {
        if (ReferenceEquals(_arrangement, Session?.Arrangement))
        {
            InvalidateVisual();
            return;
        }
        _arrangement = Session?.Arrangement;
        var places = Session?.Arrangement.ToHashSet() ?? [];
        foreach (var gone in _pictures.Keys.Where(p => !places.Contains(p)).ToList()) Forget(gone);
        Height = Row * places.Count + 8;
        _press = null;
        _drop = null;
        Select([.. _selected.Where(i => i < places.Count)]);
    }

    private void Forget(PageSource page)
    {
        // The compositor may still be showing it, so let the current frame finish first.
        if (_pictures.Remove(page, out var old)) Dispatcher.UIThread.Post(old.Picture.Dispose, DispatcherPriority.Background);
    }

    public void Select(IEnumerable<int> pages)
    {
        _selected = [.. pages];
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public void SelectAll() => Select(Enumerable.Range(0, Session?.Pages.Count ?? 0));

    /// <summary>The page that the document view shows now.</summary>
    public void ShowCurrent(int page)
    {
        if (page == _current) return;
        _current = page;
        if (_press is null && !IsPointerOver) this.BringIntoView(RowRect(page));
        InvalidateVisual();
    }

    private Rect RowRect(int page) => new(0, 4 + page * Row, Bounds.Width, Row);

    private Rect PictureRect(int page)
    {
        var size = Session!.Pages[page];
        var scale = Math.Min(PictureWidth / size.Width, PictureHeight / size.Height);
        double width = Math.Max(4, size.Width * scale), height = Math.Max(4, size.Height * scale);
        var row = RowRect(page);
        return new Rect(Math.Round((row.Width - width) / 2), Math.Round(row.Y + 6 + (PictureHeight - height) / 2), Math.Round(width), Math.Round(height));
    }

    private int PageAt(double y) => Math.Clamp((int)((y - 4) / Row), 0, Math.Max(0, (Session?.Pages.Count ?? 1) - 1));

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Session is not { } session || _document is null || !IsEffectivelyVisible) return;
        var scroller = this.FindAncestorOfType<ScrollViewer>();
        var top = scroller?.Offset.Y ?? 0;
        int first = PageAt(top), last = PageAt(top + (scroller?.Viewport.Height ?? Bounds.Height));
        var near = Enumerable.Range(first, last - first + 1).Select(i => session.Arrangement[i]).ToHashSet();
        if (_pictures.Count > near.Count + 2 * Nearby)
            foreach (var far in _pictures.Keys.Where(p => !near.Contains(p)).ToList()) Forget(far);

        for (var page = first; page <= last; page++)
        {
            var source = session.Arrangement[page];
            var rect = PictureRect(page);
            if (_selected.Contains(page)) context.FillRectangle(Chosen, RowRect(page).Deflate(new Thickness(8, 0)), 6);
            using (context.PushOpacity(_drop is not null && _selected.Contains(page) ? 0.5 : 1))
            {
                context.FillRectangle(Brushes.White, rect);
                if (_pictures.TryGetValue(source, out var known))
                    using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality })) context.DrawImage(known.Picture, rect);
                using (context.PushClip(rect)) _document.DrawPlacements(context, page, rect);
                context.DrawRectangle(page == _current ? CurrentEdge : Edge, rect.Inflate(page == _current ? 1 : 0.5));
            }
            var label = new FormattedText($"{page + 1}", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 12, Brushes.DimGray);
            context.DrawText(label, new Point((Bounds.Width - label.Width) / 2, RowRect(page).Y + PictureHeight + 11));
            Request(source);
        }
        if (_drop is { } drop) context.DrawLine(DropLine, new Point(14, 4 + drop * Row), new Point(Bounds.Width - 14, 4 + drop * Row));
    }

    private async void Request(PageSource page)
    {
        var version = _document!.VersionOf(page);
        if (_pictures.TryGetValue(page, out var known) && known.Version == version || !_drawing.Add(page)) return;
        var (session, pdf) = (Session, _document.Shown(page));
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var scale = Math.Min(PictureWidth / page.Size.Width, PictureHeight / page.Size.Height) * scaling * 1.5;
        int width = Math.Max(1, (int)(page.Size.Width * scale)), height = Math.Max(1, (int)(page.Size.Height * scale));
        WriteableBitmap? picture = null;
        try
        {
            picture = await Task.Run(() =>
            {
                var target = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                using var buffer = target.Lock();
                pdf.Render(page.Number, buffer.Address, width, height, buffer.RowBytes, page.Turns);
                return target;
            });
        }
        catch (Exception e) when (e is ObjectDisposedException or PdfException) { } // Closed or changed meanwhile, or too large.
        _drawing.Remove(page);
        if (Session != session)
        {
            picture?.Dispose();
            return;
        }
        if (picture is null)
        {
            if (version != _document.VersionOf(page)) InvalidateVisual();
            return;
        }
        Forget(page);
        _pictures[page] = (picture, version);
        InvalidateVisual();
    }

    // ---- Mouse and keyboard

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (Session is null) return;
        var at = e.GetPosition(this);
        var page = PageAt(at.Y);
        var button = e.GetCurrentPoint(this).Properties;
        if (button.IsRightButtonPressed)
        {
            if (!_selected.Contains(page)) Choose(page, KeyModifiers.None);
            return;
        }
        if (!button.IsLeftButtonPressed) return;
        // A click on one of several selected pages may be the start of dragging them all, so that waits for the release.
        if (!_selected.Contains(page) || e.KeyModifiers != KeyModifiers.None) Choose(page, e.KeyModifiers);
        _press = (at, page, e.KeyModifiers != KeyModifiers.None);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void Choose(int page, KeyModifiers modifiers)
    {
        if (modifiers.HasFlag(KeyModifiers.Shift)) Select(Enumerable.Range(Math.Min(_anchor, page), Math.Abs(_anchor - page) + 1));
        else
        {
            _anchor = page;
            Select(!modifiers.HasFlag(KeyModifiers.Control) ? [page] : _selected.Contains(page) ? _selected.Where(p => p != page) : _selected.Append(page));
        }
        PageChosen?.Invoke(page);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_press is not { } press || Session is not { Pdf.MayArrange: true }) return;
        _pointer = e.GetPosition(this);
        if (_drop is null && Math.Abs(_pointer.Y - press.From.Y) < DragStart) return;
        if (_drop is null)
        {
            _press = press with { Moved = true };
            _scrolling.Start();
        }
        UpdateDrop();
    }

    private void UpdateDrop()
    {
        _drop = DropPlace(_pointer);
        InvalidateVisual();
    }

    /// <summary>The page that something dropped here would come before.</summary>
    public int DropPlace(Point at) => Math.Clamp((int)Math.Round((at.Y - 4) / Row), 0, Session?.Pages.Count ?? 0);

    private void ScrollWhileDragging()
    {
        if (_drop is null || this.FindAncestorOfType<ScrollViewer>() is not { } scroller) { _scrolling.Stop(); return; }
        var y = _pointer.Y - scroller.Offset.Y;
        var step = y < ScrollZone ? -16 : y > scroller.Viewport.Height - ScrollZone ? 16 : 0;
        if (step == 0) return;
        var before = scroller.Offset.Y;
        scroller.Offset = scroller.Offset.WithY(Math.Clamp(before + step, 0, Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height)));
        _pointer = _pointer.WithY(_pointer.Y + scroller.Offset.Y - before);
        UpdateDrop();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var (press, drop) = (_press, _drop);
        EndDrag();
        e.Pointer.Capture(null);
        if (drop is { } place && Session is not null)
        {
            Select(Session.MovePages(_selected, place));
            _anchor = _selected.Min;
            PageChosen?.Invoke(_anchor);
        }
        else if (press is { Moved: false } click) Choose(click.Page, KeyModifiers.None);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    private void EndDrag()
    {
        _scrolling.Stop();
        _press = null;
        _drop = null;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Session is not { } session) return;
        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (e.Key == Key.Escape && _drop is not null) EndDrag();
        else if (e.Key == Key.A && control) SelectAll();
        else if (e.Key == Key.Delete) Remove();
        else if (e.Key is Key.Up or Key.Down)
        {
            var step = e.Key == Key.Up ? -1 : 1;
            if (control)
            {
                if (_selected.Count == 0 || !session.Pdf.MayArrange) return;
                var place = step < 0 ? _selected.Min - 1 : _selected.Max + 2;
                if (place < 0 || place > session.Pages.Count) return;
                Select(session.MovePages(_selected, place));
                _anchor = _selected.Min;
                this.BringIntoView(RowRect(step < 0 ? _selected.Min : _selected.Max));
            }
            else
            {
                var from = _selected.Count == 0 ? _current
                    : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? _anchor == _selected.Min ? _selected.Max : _selected.Min // The end that moves.
                    : step < 0 ? _selected.Min : _selected.Max;
                var page = Math.Clamp(from + step, 0, session.Pages.Count - 1);
                Choose(page, e.KeyModifiers);
                this.BringIntoView(RowRect(page));
            }
        }
        else return;
        e.Handled = true;
    }

    // ---- Changes

    public void Turn(int turns)
    {
        _document?.FinishEditing();
        if (Session is { Pdf.MayArrange: true } session) session.TurnPages(_selected, turns);
    }

    public void Remove()
    {
        _document?.FinishEditing();
        if (Session is not { Pdf.MayArrange: true } session || _selected.Count == 0 || _selected.Count == session.Pages.Count) return;
        var next = _selected.Min;
        session.RemovePages(_selected);
        Select([Math.Min(next, session.Pages.Count - 1)]);
        _anchor = _selected.Min;
    }
}
