using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Finding and copying text, and the list of highlights and comments.</summary>
public partial class MainWindow
{
    /// <summary>One line of the list.</summary>
    private sealed record CommentRow(int Page, double Y, string Kind, string Author, string Text, Guid? Placement, ExistingRemark? Existing, bool IsSelectable, Box Place);

    private readonly Preferences _preferences;
    private TextSearch? _search;
    private CancellationTokenSource? _finding;
    private string _found = "";
    private IReadOnlyList<TextMatch> _matches = [];
    private int _match = -1;
    private object? _foundIn;
    private (object? Placements, object? Removed, object? Arrangement, int Read) _listed;
    private readonly Dictionary<(PdfFile File, int Number), List<(ExistingRemark Remark, string Text)>> _existing = [];
    private object? _reading;
    private bool _listing;

    private void AttachReview()
    {
        Document.Author = _preferences.Author;
        Document.SetHighlightColour(_preferences.Highlight);
        AuthorBox.Text = _preferences.Author;
        AuthorBox.LostFocus += (_, _) => KeepAuthor();
        AuthorBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            KeepAuthor();
            Document.Focus();
            e.Handled = true;
        };

        FindButton.Click += (_, _) => { if (FindBar.IsVisible) CloseFind(); else ShowFind(); };
        FindCloseButton.Click += (_, _) => CloseFind();
        FindPreviousButton.Click += (_, _) => GoToMatch(-1);
        FindNextButton.Click += (_, _) => GoToMatch(1);
        FindBox.TextChanged += (_, _) => { if ((FindBox.Text ?? "") != _found) Find(); };
        FindBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) GoToMatch(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            else if (e.Key == Key.Escape) CloseFind();
            else return;
            e.Handled = true;
        };

        HighlightButton.Click += (_, _) => { Document.Highlight(); Document.Focus(); };
        CommentButton.Click += (_, _) => Document.StartCommenting();
        EditCommentButton.Click += (_, _) => Document.EditSelectedComment();
        foreach (var (name, colour) in ((string, Ink)[])[("Yellow", StampHighlight.Yellow), ("Green", StampHighlight.Green), ("Blue", StampHighlight.Blue), ("Pink", StampHighlight.Pink)])
        {
            var swatch = new Button { Classes = { "swatch" }, Tag = colour, Content = new Border { Background = DocumentView.ToBrush(colour), CornerRadius = new CornerRadius(9) } };
            ToolTip.SetTip(swatch, name);
            AutomationProperties.SetName(swatch, name + " highlight");
            swatch.Click += (_, _) =>
            {
                Document.SetHighlightColour(colour);
                _preferences.Highlight = colour;
                if (Document.HasMarkedText) Document.Highlight();
                Document.Focus();
            };
            HighlightSwatches.Children.Add(swatch);
        }

        CommentsButton.Click += (_, _) => ToggleComments();
        CommentsList.ItemTemplate = new FuncDataTemplate<CommentRow>((row, _) => row is null ? null : CommentLine(row));
        CommentsList.SelectionChanged += (_, _) => { if (!_listing && CommentsList.SelectedItem is CommentRow row) GoTo(row); };
        CommentsList.DoubleTapped += (_, _) => Document.EditSelectedComment();
        CommentsList.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Delete) return;
            RemoveSelected();
            e.Handled = true;
        };
    }

    private void KeepAuthor()
    {
        _preferences.Author = AuthorBox.Text ?? "";
        Document.Author = _preferences.Author;
    }

    private void RemoveSelected()
    {
        if (Document.SelectedRemark is not null) Document.RemoveSelectedRemark();
        else Document.DeleteSelected();
    }

    private void UpdateReview()
    {
        var session = Document.Session;
        var content = Document.Selected?.Content;
        var existing = Document.SelectedRemark;
        SelectionPanel.IsVisible = content is not null || existing is not null;
        SelectionTitle.Text = content switch
        {
            StampText => "Selected text",
            StampMark => "Selected mark",
            StampHighlight => "Selected highlight",
            StampNote => "Selected comment",
            null when existing is not null => NameOf(existing),
            _ => "Selected image",
        };
        var note = existing is not null ? string.Join(": ", ((string[])[existing.Author, existing.Comment]).Where(t => t.Length > 0)) : (content as Remark)?.Comment ?? "";
        SelectionNote.Text = note;
        SelectionNote.IsVisible = note.Length > 0;
        EditCommentButton.IsVisible = content is Remark;
        EditCommentButton.Content = note.Length > 0 ? "Edit comment" : "Write a comment";
        var plain = content is not null and not Remark;
        EveryPageButton.IsVisible = plain && session?.Pages.Count > 1;
        DuplicateButton.IsVisible = plain;
        Grid.SetColumn(RemoveButton, plain ? 2 : 0);
        Grid.SetColumnSpan(RemoveButton, plain ? 1 : 3);
        RemoveButton.IsVisible = existing is null or { CanRemove: true };

        HighlightButton.IsEnabled = CommentButton.IsEnabled = Document.MayRemark;
        HighlightButton.Classes.Set("on", Document.IsHighlighting);
        HighlightPanel.IsVisible = Document.MayRemark && (Document.IsHighlighting || Document.HasMarkedText || content is StampHighlight);
        var chosen = (content as StampHighlight)?.Colour ?? Document.HighlightColour;
        foreach (var swatch in HighlightSwatches.Children) swatch.Classes.Set("chosen", swatch.Tag is Ink colour && colour == chosen);
        FindButton.IsEnabled = CommentsButton.IsEnabled = session is not null;

        if (FindBar.IsVisible && session is not null && !ReferenceEquals(_foundIn, session.Arrangement)) Find();
        ListComments();
    }

    // ---- Text

    private async Task CopyTextAsync()
    {
        if (Document.Session is not { } session || Clipboard is not { } clipboard) return;
        if (!session.Pdf.MayCopy)
        {
            ShowNotice("The author of this PDF does not allow its text to be copied.");
            return;
        }
        var text = await Document.MarkedTextAsync();
        if (string.IsNullOrWhiteSpace(text)) return;
        await clipboard.SetTextAsync(text);
        StatusText.Text = "Copied.";
    }

    private MenuFlyout TextMenu()
    {
        var copy = new MenuItem { Header = "Copy", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
        copy.Click += async (_, _) => await CopyTextAsync();
        var highlight = new MenuItem { Header = "Highlight", InputGesture = new KeyGesture(Key.H, KeyModifiers.Control), IsEnabled = Document.MayRemark };
        highlight.Click += (_, _) => Document.Highlight();
        var comment = new MenuItem { Header = "Comment", InputGesture = new KeyGesture(Key.M, KeyModifiers.Control), IsEnabled = Document.MayRemark };
        // After the menu has given the focus back.
        comment.Click += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(Document.StartCommenting);
        return new MenuFlyout { Items = { copy, highlight, comment } };
    }

    private MenuFlyout RemarkMenu()
    {
        var menu = new MenuFlyout();
        if (Document.Selected is { Content: Remark own })
        {
            var edit = new MenuItem { Header = own.Comment.Length > 0 ? "Edit comment" : "Write a comment" };
            edit.Click += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(Document.EditSelectedComment);
            menu.Items.Add(edit);
        }
        var remove = new MenuItem { Header = "Remove", InputGesture = new KeyGesture(Key.Delete), IsEnabled = Document.SelectedRemark is null or { CanRemove: true } };
        remove.Click += (_, _) => RemoveSelected();
        menu.Items.Add(remove);
        return menu;
    }

    // ---- Finding

    private void ShowFind()
    {
        if (Document.Session is null) return;
        Document.FinishEditing();
        FindBar.IsVisible = true;
        FindButton.Classes.Set("on", true);
        FindBox.Focus();
        FindBox.SelectAll();
        if (!string.IsNullOrEmpty(FindBox.Text)) Find();
    }

    private void CloseFind()
    {
        StopFinding();
        Document.Focus();
    }

    /// <summary>Also when another document is opened.</summary>
    private void StopFinding()
    {
        _finding?.Cancel();
        _finding = null;
        FindBar.IsVisible = false;
        FindButton.Classes.Set("on", false);
        _matches = [];
        _match = -1;
        _found = "";
        Document.ShowMatches("", null, null);
    }

    private async void Find()
    {
        if (Document.Session is not { } session) return;
        _finding?.Cancel();
        var finding = _finding = new CancellationTokenSource();
        var text = _found = FindBox.Text ?? "";
        var pages = session.Arrangement;
        var from = CurrentPage;
        if (_search?.Session != session) _search = new TextSearch(session);
        var search = _search;
        _foundIn = pages;
        _matches = [];
        _match = -1;
        Document.ShowMatches(text, null, null);
        FindResult.Text = "";
        FindPreviousButton.IsEnabled = FindNextButton.IsEnabled = false;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            await Task.Delay(120, finding.Token); // While the user is typing.
            FindResult.Text = "Searching…";
            var progress = new Progress<IReadOnlyList<TextMatch>>(sofar => { if (_finding == finding && !finding.IsCancellationRequested) Take(sofar, true); });
            var matches = await Task.Run(() => search.Find(pages, text, ((IProgress<IReadOnlyList<TextMatch>>)progress).Report, finding.Token), finding.Token);
            if (_finding != finding) return;
            _finding = null;
            Take(matches, false);
            if (matches.Count == 0) FindResult.Text = search.HasText ? "Not found" : "This PDF has no text to search. It may be a scan.";
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }

        void Take(IReadOnlyList<TextMatch> matches, bool more)
        {
            _matches = matches;
            if (_match < 0 && matches.Count > 0)
            {
                // From the page that is in view on, or from the start when there is nothing.
                var first = matches.TakeWhile(m => m.Page < from).Count();
                if (first < matches.Count) _match = first;
                else if (!more) _match = 0;
                if (_match >= 0) ShowMatch();
            }
            ShowMatches(more);
        }
    }

    private void ShowMatches(bool more = false)
    {
        Document.ShowMatches(_found, _matches, _match >= 0 ? _matches[_match] : null);
        FindPreviousButton.IsEnabled = FindNextButton.IsEnabled = _matches.Count > 0;
        if (_matches.Count > 0) FindResult.Text = (_match >= 0 ? $"{_match + 1} of {_matches.Count}" : $"{_matches.Count} found") + (more ? "…" : "");
    }

    private void GoToMatch(int step)
    {
        if ((FindBox.Text ?? "") != _found) { Find(); return; }
        if (_matches.Count == 0) return;
        _match = _match < 0 ? 0 : (_match + step + _matches.Count) % _matches.Count;
        ShowMatches(_finding is not null);
        ShowMatch();
    }

    private void ShowMatch()
    {
        Document.ShowMatches(_found, _matches, _matches[_match]);
        if (Document.RectOf(_matches[_match]) is { } rect) BringIntoView(rect);
        else ShowPage(_matches[_match].Page);
    }

    private void BringIntoView(Rect rect)
    {
        const double margin = 30;
        var view = new Rect(new Point(Scroller.Offset.X, Scroller.Offset.Y), Scroller.Viewport);
        var x = rect.X >= view.X && rect.Right <= view.Right ? view.X : Math.Max(0, rect.X - margin);
        var y = rect.Y >= view.Y + margin && rect.Bottom <= view.Bottom - margin ? view.Y : Math.Max(0, rect.Center.Y - view.Height / 3);
        Scroller.Offset = new Vector(x, y);
    }

    // ---- The list of highlights and comments

    public void ToggleComments()
    {
        if (Document.Session is null) return;
        CommentsPanel.IsVisible = !CommentsPanel.IsVisible;
        CommentsButton.Classes.Set("on", CommentsPanel.IsVisible);
        ListComments();
    }

    private void ListComments()
    {
        if (!CommentsPanel.IsVisible) return;
        if (Document.Session is { } session)
        {
            var pages = session.Arrangement;
            var missing = pages.Where(p => !_existing.ContainsKey((p.File, p.Number))).ToList();
            if (missing.Count > 0) ReadExisting(session, missing);
            var now = ((object?)session.Placements, (object?)session.Removed, (object?)pages, _existing.Count);
            if (_listed != now)
            {
                _listed = now;
                var rows = Rows(session);
                _listing = true;
                CommentsList.ItemsSource = rows;
                _listing = false;
                CommentsTitle.Text = rows.Count == 0 ? "Comments" : $"Comments ({rows.Count})";
                NoComments.IsVisible = rows.Count == 0;
                NoComments.Text = missing.Count > 0 ? "Looking for comments…" : "There are no highlights or comments in this PDF yet.";
            }
        }
        // Shows in the list what is selected on the page.
        _listing = true;
        CommentsList.SelectedItem = CommentsList.ItemsSource?.OfType<CommentRow>().FirstOrDefault(r =>
            r.Placement is { } id ? id == Document.Selected?.Id : r.IsSelectable && Document.SelectedRemark is { } remark && r.Existing!.Page == remark.Page && r.Existing.Index == remark.Index);
        _listing = false;
    }

    private async void ReadExisting(SigningSession session, List<PageSource> pages)
    {
        if (ReferenceEquals(_reading, session)) return;
        _reading = session;
        foreach (var other in _existing.Keys.Where(k => k.File != session.Pdf && !session.AddedFrom.ContainsKey(k.File)).ToList()) _existing.Remove(other);
        try
        {
            var read = await Task.Run(() => pages.Select(p => (p.File, p.Number, Remarks: Read(p.File, p.Number))).ToList());
            if (Document.Session != session) return;
            foreach (var (file, number, remarks) in read) _existing[(file, number)] = remarks;
        }
        catch (ObjectDisposedException) { return; } // The document was closed meanwhile.
        finally { if (ReferenceEquals(_reading, session)) _reading = null; }
        ListComments();
    }

    private List<CommentRow> Rows(SigningSession session)
    {
        var rows = new List<CommentRow>();
        foreach (var placement in session.Placements)
            if (placement.Content is Remark remark)
                rows.Add(new CommentRow(placement.Page, placement.CentreY - placement.Height / 2, remark is StampNote ? "Comment" : "Highlight", remark.Author,
                    remark.Comment.Length > 0 ? remark.Comment : (remark as StampHighlight)?.Quote ?? "", placement.Id, null, true, default));
        for (var page = 0; page < session.Arrangement.Count; page++)
        {
            var source = session.Arrangement[page];
            if (!_existing.TryGetValue((source.File, source.Number), out var remarks)) continue;
            var isOwn = source.File == session.Pdf;
            foreach (var (remark, text) in remarks)
            {
                if (isOwn && session.Removed.Contains(new RemovedRemark(remark.Page, remark.Index))) continue;
                var box = remark.Box.Turned(source.Turns, source.File.Pages[source.Number]);
                rows.Add(new CommentRow(page, box.Y, remark.IsAnswer ? "Answer" : NameOf(remark), remark.Author, text, null, remark, isOwn, box));
            }
        }
        return [.. rows.OrderBy(r => r.Page).ThenBy(r => r.Y)];
    }

    private static string NameOf(ExistingRemark remark) => remark.Kind == "Note" ? "Comment" : remark.Kind;

    /// <summary>The remarks of a page. Marked text without a comment gets what it marks, so that the list says something about it.</summary>
    private static List<(ExistingRemark Remark, string Text)> Read(PdfFile file, int number)
    {
        var remarks = file.RemarksOn(number);
        PageText? text = null;
        return [.. remarks.Select(r => (r, r.Comment.Length > 0 || r.Kind is not ("Highlight" or "Underline" or "Strikethrough") ? r.Comment : (text ??= file.TextOn(number)).Within(r.Box)))];
    }

    private Control CommentLine(CommentRow row)
    {
        var line = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = $"Page {row.Page + 1} · {row.Kind}" + (row.Author.Length > 0 ? $" · {row.Author}" : ""), FontSize = 12, Foreground = (IBrush)this.FindResource("Muted")!, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        if (row.Text.Length > 0) line.Children.Add(new TextBlock { Text = row.Text, TextWrapping = TextWrapping.Wrap, MaxLines = 5, TextTrimming = TextTrimming.CharacterEllipsis });
        return line;
    }

    private void GoTo(CommentRow row)
    {
        if (row.Placement is { } id)
        {
            Document.SelectPlacement(id);
            if (Document.SelectedRect is { } rect) BringIntoView(rect);
            return;
        }
        Document.SelectRemark(row.IsSelectable ? row.Existing : null);
        BringIntoView(Document.ToView(row.Place, row.Page));
    }
}
