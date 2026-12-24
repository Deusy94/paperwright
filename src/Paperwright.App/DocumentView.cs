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

/// <summary>What follows the pointer until it is put on a page.</summary>
/// <param name="Content">Null for text that is still to be typed.</param>
public sealed record PlacingItem(Stamp? Content, double Width, string Name)
{
    /// <summary>Gets the place instead of the page, or null when the user gives up.</summary>
    public TaskCompletionSource<Placement?>? Asked { get; init; }
}

/// <summary>Draws the pages of a document one above the other, and lets the user put things on them and fill in forms.</summary>
/// <remarks>The form fields and typing are in DocumentView.Editing.cs. Sits inside a ScrollViewer. Only pages near the visible area are drawn.</remarks>
public sealed partial class DocumentView : Decorator
{
    private const double Gap = 20, Margins = 28, HandleSize = 10, HandleReach = 11, TurnHandleDistance = 26;
    private const double PointsToPixels = 96.0 / 72.0;
    private const double MaxPagePixels = 16_000_000;
    public const double MinZoom = 0.1, MaxZoom = 5;

    private static readonly IBrush PageShadow = new SolidColorBrush(Color.FromArgb(28, 20, 40, 50));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#1F7A9C"));
    private static readonly Pen SelectionPen = new(Accent, 1.5);
    private static readonly Pen HoverPen = new(Accent, 1, new DashStyle([4, 3], 0));

    /// <param name="Version">Goes up when form values change.</param>
    private sealed record RenderedPage(Bitmap Bitmap, int PixelWidth, int Version, IReadOnlyList<Field> Fields);
    private enum DragKind { Move, Resize, Turn }
    private sealed record Drag(DragKind Kind, Placement Start, Point From, bool Left = false, bool Top = false);

    private readonly Dictionary<PageSource, RenderedPage> _rendered = [];
    private readonly HashSet<PageSource> _rendering = [];
    private readonly Dictionary<PageSource, int> _places = [];
    private object? _arrangement;
    private readonly Dictionary<string, Bitmap> _images = [];
    private readonly Dictionary<Outlined, Geometry> _outlines = [];
    private double[] _tops = [];
    private double _widest;
    private Drag? _drag;
    private Placement? _dragged;
    private Guid? _selected, _hovered;
    private Point? _pointer;

    public DocumentView()
    {
        Focusable = true;
        ClipToBounds = true;
        Child = _overlay;
        EffectiveViewportChanged += (_, _) => InvalidateVisual();
    }

    public SigningSession? Session { get; private set; }
    public double Zoom { get; private set; } = 1;

    public PlacingItem? Placing { get; private set; }

    public Placement? Selected => _selected is { } id ? Session?.Find(id) : null;

    public event Action? StateChanged;
    /// <summary>Raised with the image and the width it was placed or resized to.</summary>
    public event Action<StampImage, double>? ImageUsed;

    public void Load(SigningSession? session)
    {
        CloseEditor();
        if (Session is not null) Session.Changed -= OnSessionChanged;
        Session = session;
        if (session is not null) session.Changed += OnSessionChanged;
        foreach (var page in _rendered.Values) page.Bitmap.Dispose();
        foreach (var image in _images.Values) image.Dispose();
        _rendered.Clear();
        _rendering.Clear();
        _images.Clear();
        _outlines.Clear();
        ForgetForm();
        ForgetReview();
        _selected = _hovered = null;
        _drag = null;
        _dragged = null;
        GiveUpAsking();
        Placing = null;
        Layout();
        StateChanged?.Invoke();
    }

    private void OnSessionChanged()
    {
        if (Selected is null) _selected = null;
        if (!ReferenceEquals(_arrangement, Session!.Arrangement))
        {
            _hovered = null;
            _focused = null;
            ForgetPlaces();
            Layout();
        }
        RefreshForm();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    private void Layout()
    {
        var pages = Session?.Pages ?? [];
        _arrangement = Session?.Arrangement;
        _places.Clear();
        for (var i = 0; i < pages.Count; i++) _places[Session!.Arrangement[i]] = i;
        _tops = new double[pages.Count];
        _widest = 0;
        var y = Margins;
        for (var i = 0; i < pages.Count; i++)
        {
            _tops[i] = y;
            y += pages[i].Height * Scale + Gap;
            _widest = Math.Max(_widest, pages[i].Width * Scale);
        }
        Width = _widest + 2 * Margins;
        Height = pages.Count == 0 ? 0 : y - Gap + Margins;
        InvalidateVisual();
    }

    private double Scale => Zoom * PointsToPixels;

    public void SetZoom(double zoom)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (zoom == Zoom && Width > 0) return;
        FinishEditing(); // The text box does not grow with the page.
        Zoom = zoom;
        Layout();
        StateChanged?.Invoke();
    }

    public double ZoomToFitWidth(double available) =>
        Session is null ? 1 : (available - 2 * Margins) / (Session.Pages.Max(p => p.Width) * PointsToPixels);

    public double PageTop(int page) => _tops[page];

    /// <summary>The page at a height in this view, or the nearest one above.</summary>
    public int PageAt(double y)
    {
        var index = Array.BinarySearch(_tops, y);
        return Math.Max(0, index >= 0 ? index : ~index - 1);
    }

    public Rect PageRect(int page)
    {
        var size = Session!.Pages[page];
        var width = size.Width * Scale;
        return new Rect(Math.Round((Width - width) / 2), Math.Round(_tops[page]), width, size.Height * Scale);
    }

    /// <summary>Where the image is before turning.</summary>
    public Rect ToView(Placement p)
    {
        var page = PageRect(p.Page);
        return new Rect(page.X + p.X * Scale, page.Y + p.Y * Scale, p.Width * Scale, p.Height * Scale);
    }

    private Point ToPage(Point point, int page)
    {
        var rect = PageRect(page);
        return new Point((point.X - rect.X) / Scale, (point.Y - rect.Y) / Scale);
    }

    // ---- Drawing

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // Makes the whole area clickable.
        if (Session is null) return;
        var visible = VisibleArea();
        int first = PageAt(visible.Top), last = PageAt(visible.Bottom);

        foreach (var page in _rendered.Keys.Where(p => !_places.TryGetValue(p, out var at) || at < first - 2 || at > last + 2).ToList())
        {
            _rendered.Remove(page, out var old);
            // The compositor may still be showing it, so let the current frame finish first.
            Dispatcher.UIThread.Post(old!.Bitmap.Dispose, DispatcherPriority.Background);
        }

        for (var page = first; page <= last; page++)
        {
            var rect = PageRect(page);
            context.FillRectangle(PageShadow, rect.Translate(new Vector(0, 2)).Inflate(2), 3);
            context.FillRectangle(Brushes.White, rect);
            if (_rendered.TryGetValue(Session.Arrangement[page], out var rendered))
            {
                context.DrawImage(rendered.Bitmap, rect);
                DrawFields(context, rendered.Fields, page);
            }
            RequestRender(page);
        }
        if (last + 1 < _tops.Length) RequestRender(last + 1);

        // Highlights first, so that signatures lie on top of them.
        foreach (var placement in Session.Placements.OrderBy(p => p.Content is not StampHighlight))
        {
            var shown = _dragged?.Id == placement.Id ? _dragged : placement;
            if (shown.Page < first || shown.Page > last || shown.Id == _editor?.Placement?.Id) continue;
            var rect = ToView(shown);
            using var turned = context.PushTransform(Turn(rect.Center, shown.Angle));
            DrawStamp(context, shown.Content, rect);
            if (placement.Id == _selected && shown.Content is Remark) context.DrawRectangle(SelectionPen, rect.Inflate(3));
            else if (placement.Id == _selected) DrawSelection(context, rect, TurnHandle(shown));
            else if (placement.Id == _hovered) context.DrawRectangle(HoverPen, rect.Inflate(3));
        }

        DrawReview(context, first, last);

        if (PlacingPreview() is { } preview)
        {
            var rect = ToView(preview);
            using (context.PushOpacity(0.65)) DrawStamp(context, preview.Content, rect);
            context.DrawRectangle(HoverPen, rect);
        }
    }

    /// <summary>Draws what was placed on a page, where <paramref name="page"/> is the page's place in the drawing.</summary>
    public void DrawPlacements(DrawingContext context, int number, Rect page)
    {
        var scale = page.Width / Session!.Pages[number].Width;
        foreach (var placement in Session.Placements.Where(p => p.Page == number))
        {
            var rect = new Rect(page.X + placement.X * scale, page.Y + placement.Y * scale, placement.Width * scale, placement.Height * scale);
            using (context.PushTransform(Turn(rect.Center, placement.Angle))) DrawStamp(context, placement.Content, rect);
        }
    }

    private void DrawStamp(DrawingContext context, Stamp content, Rect rect)
    {
        if (content is Remark remark)
        {
            DrawRemark(context, remark, rect);
            return;
        }
        if (content is Outlined outlined)
        {
            if (!_outlines.TryGetValue(outlined, out var outline))
                _outlines[outlined] = outline = Geometry.Parse("F1 " + outlined.OutlineData()); // F1 is the non-zero fill rule.
            using (context.PushTransform(Matrix.CreateScale(rect.Width / outlined.BoxWidth, rect.Height / outlined.BoxHeight) * Matrix.CreateTranslation(rect.X, rect.Y)))
                context.DrawGeometry(ToBrush(outlined.Colour), null, outline);
            return;
        }
        var image = (StampImage)content;
        if (!_images.TryGetValue(image.Id, out var bitmap))
            _images[image.Id] = bitmap = new Bitmap(new MemoryStream(image.Png));
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            context.DrawImage(bitmap, rect);
    }

    public static IBrush ToBrush(Ink colour) => new SolidColorBrush(Color.FromRgb(colour.Red, colour.Green, colour.Blue));

    private static void DrawSelection(DrawingContext context, Rect rect, Point turnHandle)
    {
        context.DrawLine(SelectionPen, rect.Center.WithY(turnHandle.Y < rect.Y ? rect.Top : rect.Bottom), turnHandle);
        context.DrawEllipse(Brushes.White, SelectionPen, turnHandle, HandleSize / 2, HandleSize / 2);
        context.DrawRectangle(SelectionPen, rect);
        foreach (var corner in Corners(rect))
            context.DrawRectangle(Brushes.White, SelectionPen, new Rect(corner.X - HandleSize / 2, corner.Y - HandleSize / 2, HandleSize, HandleSize), 2, 2);
    }

    /// <summary>The round handle, placed as if the image were not turned. It moves below the image near the top of the document.</summary>
    private Point TurnHandle(Placement p)
    {
        var rect = ToView(p);
        var above = new Point(rect.Center.X, rect.Top - TurnHandleDistance);
        return above.Transform(Turn(rect.Center, p.Angle)).Y >= HandleSize ? above : above.WithY(rect.Bottom + TurnHandleDistance);
    }

    private static Matrix Turn(Point centre, double angle) =>
        Matrix.CreateTranslation(-centre.X, -centre.Y) * Matrix.CreateRotation(angle * Math.PI / 180) * Matrix.CreateTranslation(centre.X, centre.Y);

    /// <summary>Moves a point to where it would be if the image, and everything around it, were not turned.</summary>
    private Point Unturned(Placement p, Point point) => point.Transform(Turn(ToView(p).Center, -p.Angle));

    private static Point[] Corners(Rect r) => [r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight];

    private Rect VisibleArea()
    {
        if (this.FindAncestorOfType<ScrollViewer>() is not { } scroller) return new Rect(Bounds.Size);
        var origin = scroller.TranslatePoint(default, this) ?? default;
        return new Rect(origin, scroller.Bounds.Size);
    }

    private async void RequestRender(int page)
    {
        var session = Session!;
        var source = session.Arrangement[page];
        var size = source.Size;
        var scale = Scale * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        scale = Math.Min(scale, Math.Sqrt(MaxPagePixels / (size.Width * size.Height)));
        int width = Math.Max(1, (int)Math.Round(size.Width * scale)), height = Math.Max(1, (int)Math.Round(size.Height * scale));
        if (_rendered.TryGetValue(source, out var current) && current.PixelWidth == width && current.Version == VersionOf(source)) return;
        if (!_rendering.Add(source)) return; // When it finishes, the redraw asks again if the zoom has changed since.

        var (pdf, version) = (Shown(source), VersionOf(source));
        WriteableBitmap? bitmap = null;
        IReadOnlyList<Field> fields = [];
        try
        {
            bitmap = await Task.Run(() =>
            {
                var target = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                using var buffer = target.Lock();
                pdf.Render(source.Number, buffer.Address, width, height, buffer.RowBytes, source.Turns);
                fields = FieldsOn(session, pdf, source);
                return target;
            });
        }
        catch (ObjectDisposedException) { bitmap = null; } // The document was closed or a form value changed meanwhile.
        catch (PdfException) { } // Not enough memory for this page. It stays blank.

        if (Session != session)
        {
            bitmap?.Dispose();
            return;
        }
        _rendering.Remove(source);
        if (bitmap is null)
        {
            if (version != VersionOf(source)) InvalidateVisual(); // Asks again.
            return;
        }
        if (_rendered.Remove(source, out var old)) Dispatcher.UIThread.Post(old.Bitmap.Dispose, DispatcherPriority.Background);
        _rendered[source] = new RenderedPage(bitmap, width, version, fields);
        InvalidateVisual();
    }

    // ---- Placing and editing

    public void StartPlacing(LibraryItem item) => StartPlacing(new PlacingItem(item.Image, item.PlacedWidth, item.Image.Name));

    public void StartPlacing(PlacingItem item)
    {
        FinishEditing();
        if (item.Content is Remark ? !MayRemark : Session is not { Pdf.MayModify: true }) return;
        SetHighlighting(false);
        _marked = null;
        SelectedRemark = null;
        GiveUpAsking();
        Placing = item;
        _selected = null;
        Cursor = new Cursor(item.Content is null ? StandardCursorType.Ibeam : StandardCursorType.Cross);
        Focus();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void StopPlacing()
    {
        if (Placing is null) return;
        GiveUpAsking();
        Placing = null;
        Cursor = Cursor.Default;
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    /// <summary>Lets the user click where something goes, without putting it there.</summary>
    /// <returns>Null when the user gives up, or does something else instead.</returns>
    public Task<Placement?> AskForPlaceAsync(PlacingItem item)
    {
        var asked = new TaskCompletionSource<Placement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        StartPlacing(item with { Asked = asked });
        if (Placing?.Asked != asked) asked.TrySetResult(null);
        return asked.Task;
    }

    private void GiveUpAsking() => Placing?.Asked?.TrySetResult(null);

    private Placement? PlacingPreview()
    {
        if (Placing is not { } item || _pointer is not { } point || Session is null) return null;
        var page = PageAt(point.Y);
        if (!PageRect(page).Contains(point)) return null;
        var at = ToPage(point, page);
        return item.Content is null ? null : Placement.Centred(item.Content, page, Session.Pages[page], at.X, at.Y, item.Width);
    }

    private Placement? HitPlacement(Point point) => Session?.Placements.LastOrDefault(p => p.Content is not StampHighlight && ToView(p).Inflate(3).Contains(Unturned(p, point)));

    private (bool Left, bool Top)? HitHandle(Point point)
    {
        if (Selected is not { Content: not Remark } selected) return null;
        point = Unturned(selected, point);
        var corners = Corners(ToView(selected));
        for (var i = 3; i >= 0; i--)
            if (Math.Abs(corners[i].X - point.X) <= HandleReach && Math.Abs(corners[i].Y - point.Y) <= HandleReach)
                return (i % 2 == 0, i < 2);
        return null;
    }

    private bool HitTurnHandle(Point point) =>
        Selected is { Content: not Remark } selected && Unturned(selected, point) - TurnHandle(selected) is var away && Math.Sqrt(away.X * away.X + away.Y * away.Y) <= HandleReach;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled) return; // In the text box.
        Focus(); // Also ends typing, as the text box loses the focus.
        FinishEditing();
        if (Session is null) return;
        var point = e.GetPosition(this);
        var button = e.GetCurrentPoint(this).Properties;
        if (button.IsRightButtonPressed && Placing is null && _drag is null)
        {
            if (HasMarkedText && IsOnText(point)) return; // The menu is about the selected text.
            _marked = null;
            SelectRemarkAt(point);
            if (HitPlacement(point) is { } under) (_selected, SelectedRemark) = (under.Id, null); // So that the menu is about the image under the mouse.
            InvalidateVisual();
            StateChanged?.Invoke();
            return;
        }
        if (!button.IsLeftButtonPressed) return;
        _pointer = point;
        e.Handled = true;

        if (Placing is not null)
        {
            if (Placing.Content is null)
            {
                if (PageRect(PageAt(point.Y)).Contains(point)) StartTyping(PageAt(point.Y), ToPage(point, PageAt(point.Y)));
                return;
            }
            if (PlacingPreview() is not { } placement) return;
            if (Placing.Asked is { } asked)
            {
                asked.TrySetResult(placement);
                StopPlacing();
                return;
            }
            if (placement.Content is StampNote)
            {
                StopPlacing();
                EditComment(placement);
                return;
            }
            // Boxes usually come in numbers, so a mark stays in hand until Esc.
            if (placement.Content is not StampMark)
            {
                _selected = placement.Id;
                StopPlacing();
            }
            Session.Add(placement);
            if (placement.Content is StampImage image) ImageUsed?.Invoke(image, placement.Width);
            return;
        }

        SelectedRemark = null;
        if (IsHighlighting) StartMarking(point, e.ClickCount, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        else if (HitHandle(point) is { } handle) _drag = new Drag(DragKind.Resize, Selected!, point, handle.Left, handle.Top);
        else if (HitTurnHandle(point)) _drag = new Drag(DragKind.Turn, Selected!, point);
        else
        {
            var hit = HitPlacement(point);
            _selected = hit?.Id;
            if (hit is null && HitField(point) is { } field)
            {
                UseField(field);
                return;
            }
            _focused = null;
            if (e.ClickCount == 2) hit ??= HitHighlight(point);
            // Also from beside the text, where a selection often begins.
            if (hit is null && (e.ClickCount == 1 || IsOnText(point)))
                StartMarking(point, e.ClickCount, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            else _marked = null;
            if (hit is null && !_marking) SelectRemarkAt(point);
            if (hit is { Content: Remark } && e.ClickCount == 2)
            {
                EditComment(hit);
                return;
            }
            if (hit is { Content: StampText } && e.ClickCount == 2)
            {
                EditText(hit);
                return;
            }
            if (hit is not null) _drag = new Drag(DragKind.Move, hit, point);
        }
        if (_drag is not null || _marking) e.Pointer.Capture(this);
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        _pointer = point;
        if (Session is null || _editor is not null) return;
        if (Placing is not null) { InvalidateVisual(); return; }

        if (_drag is { } drag)
        {
            _dragged = drag.Kind switch
            {
                DragKind.Resize => Resized(drag, point),
                DragKind.Turn => Turned(drag, point, e.KeyModifiers.HasFlag(KeyModifiers.Shift)),
                _ => Moved(drag, point),
            };
            InvalidateVisual();
            return;
        }

        if (_marking) { MarkTo(point); return; }
        ShowComment(point);
        if (IsHighlighting) return;

        var hovered = HitPlacement(point)?.Id;
        Cursor = HitHandle(point) is { } handle
            ? new Cursor((handle.Left == handle.Top) == (Selected!.Angle % 180 is < 45 or > 135) ? StandardCursorType.TopLeftCorner : StandardCursorType.TopRightCorner)
            : HitTurnHandle(point) ? new Cursor(StandardCursorType.Hand)
            : hovered is not null ? new Cursor(StandardCursorType.SizeAll)
            : HitField(point) is { } field ? new Cursor(field.Kind == FieldKind.Text ? StandardCursorType.Ibeam : StandardCursorType.Hand)
            : IsOnText(point) ? new Cursor(StandardCursorType.Ibeam) : Cursor.Default;
        if (hovered == _hovered) return;
        _hovered = hovered;
        InvalidateVisual();
    }

    private Placement Resized(Drag drag, Point point)
    {
        var start = ToView(drag.Start);
        var corner = Corners(start)[(drag.Left ? 0 : 1) + (drag.Top ? 0 : 2)].Transform(Turn(start.Center, drag.Start.Angle));
        var at = ToPage(corner + (point - drag.From), drag.Start.Page);
        return drag.Start.DragCorner(drag.Left, drag.Top, at.X, at.Y, Session!.Pages[drag.Start.Page]);
    }

    private Placement Turned(Drag drag, Point point, bool inSteps)
    {
        var centre = ToView(drag.Start).Center;
        double Direction(Point p) => Math.Atan2(p.Y - centre.Y, p.X - centre.X) * 180 / Math.PI;
        var angle = drag.Start.Angle + Direction(point) - Direction(drag.From);
        const double step = 15, pull = 2;
        var straight = Math.Round(angle / 90) * 90;
        angle = inSteps ? Math.Round(angle / step) * step : Math.Abs(angle - straight) < pull ? straight : angle;
        return drag.Start.Turned(angle, Session!.Pages[drag.Start.Page]);
    }

    private Placement Moved(Drag drag, Point point)
    {
        // The page under the middle of the image becomes its page, so an image can be dragged from one page to the next.
        var target = ToView(drag.Start).Translate(point - drag.From);
        var page = PageAt(target.Center.Y);
        var at = ToPage(target.Position, page);
        var size = Session!.Pages[page];
        return (drag.Start with { Page = page, X = at.X, Y = at.Y }).KeepInside(size);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_marking)
        {
            EndMarking(e.GetPosition(this));
            e.Pointer.Capture(null);
        }
        if (_drag is null) return;
        EndDrag(true); // First, because letting go of the mouse capture cancels a drag that is still open.
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndMarking(null);
        EndDrag(false);
    }

    private void EndDrag(bool keep)
    {
        var (drag, dragged) = (_drag, _dragged);
        _drag = null;
        _dragged = null;
        if (keep && drag is not null && dragged is not null)
        {
            Session!.Replace(dragged);
            if (drag.Kind == DragKind.Resize) Remember(dragged);
        }
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        _hovered = null;
        ShowComment(null);
        InvalidateVisual();
    }

    private void Select(Guid? id)
    {
        _selected = id;
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    /// <summary>Uses this size next time too.</summary>
    private void Remember(Placement placement)
    {
        if (placement.Content is StampImage image) ImageUsed?.Invoke(image, placement.Width);
        else if (placement.FontSize is { } size) TextSize = Math.Round(size, 1);
        else if (placement.Content is StampMark) MarkSize = placement.Width;
    }

    public void DuplicateSelected()
    {
        if (Selected is not { Content: not Remark } selected || _drag is not null) return;
        const double offset = 14;
        var copy = (selected with { Id = Guid.NewGuid(), X = selected.X + offset, Y = selected.Y + offset }).KeepInside(Session!.Pages[selected.Page]);
        _selected = copy.Id;
        Session.Add(copy);
    }

    public void TurnSelected(double angle)
    {
        if (Selected is { Content: not Remark } selected && _drag is null) Session!.Replace(selected.Turned(angle, Session.Pages[selected.Page]));
    }

    public int RepeatSelectedOnEveryPage() => Selected is { Content: not Remark } selected && _drag is null ? Session!.RepeatOnEveryPage(selected) : 0;

    public void DeleteSelected()
    {
        if (Selected is { } selected && _drag is null) Session!.Remove(selected.Id);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _editor is not null) return;
        if (OnFieldKey(e.Key, e.KeyModifiers)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && (Placing is not null || _drag is not null || _selected is not null || SelectedRemark is not null || _marked is not null || IsHighlighting))
        {
            if (_drag is not null) EndDrag(false);
            else if (Placing is not null) StopPlacing();
            else if (_marked is not null) ClearMarkedText();
            else if (IsHighlighting) SetHighlighting(false);
            else SelectRemark(null);
            e.Handled = true;
        }
        else if (SelectedRemark is not null && e.Key is Key.Delete or Key.Back)
        {
            RemoveSelectedRemark();
            e.Handled = true;
        }
        else if (Selected is { } selected && _drag is null)
        {
            if (e.Key is Key.Delete or Key.Back) { DeleteSelected(); e.Handled = true; return; }
            if (e.Key is Key.Enter or Key.F2 && selected.Content is StampText) { EditText(selected); e.Handled = true; return; }
            if (e.Key is Key.Enter or Key.F2 && selected.Content is Remark) { EditComment(selected); e.Handled = true; return; }
            if (selected.Content is StampHighlight) return; // It belongs to its text.
            var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
            var (dx, dy) = e.Key switch
            {
                Key.Left => (-step, 0),
                Key.Right => (step, 0),
                Key.Up => (0, -step),
                Key.Down => (0, step),
                _ => (0, 0),
            };
            if (dx == 0 && dy == 0) return;
            Session!.Replace((selected with { X = selected.X + dx, Y = selected.Y + dy }).KeepInside(Session.Pages[selected.Page]));
            e.Handled = true;
        }
    }
}
