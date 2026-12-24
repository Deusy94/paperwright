using System.Collections.Immutable;

namespace Paperwright.Core;

/// <summary>One open PDF, what was placed on it and filled in, and the undo history.</summary>
public sealed class SigningSession : IDisposable
{
    private sealed record State(IReadOnlyList<Placement> Placements, ImmutableDictionary<string, FieldValue> Fields, ImmutableList<PageSource> Arrangement,
        ImmutableHashSet<RemovedRemark> Removed)
    {
        public bool IsSameAs(State other) => ReferenceEquals(this, other)
            || Placements.SequenceEqual(other.Placements) && Fields.Count == other.Fields.Count && Fields.All(other.Fields.Contains)
                && Arrangement.SequenceEqual(other.Arrangement) && Removed.SetEquals(other.Removed);
    }

    private readonly Stack<State> _undo = [], _redo = [];
    private State _current, _saved;
    private readonly ImmutableList<PageSource> _original;
    /// <summary>PDFs that pages were added from, with the files they were read from.</summary>
    private readonly Dictionary<PdfFile, string> _added = [];
    private (ImmutableList<PageSource>? For, PageSize[] Sizes) _pages;

    private readonly string? _password;

    public PdfFile Pdf { get; }
    public string SourcePath { get; }
    /// <summary>Where the signed copy was saved, once it has been.</summary>
    public string? OutputPath { get; private set; }
    public IReadOnlyList<Placement> Placements => _current.Placements;
    /// <summary>The form fields that were filled in or changed here, by name.</summary>
    public IReadOnlyDictionary<string, FieldValue> Fields => _current.Fields;

    /// <summary>The highlights and comments of the opened file that were removed here.</summary>
    public IReadOnlySet<RemovedRemark> Removed => _current.Removed;

    /// <summary>The pages in their present order.</summary>
    public IReadOnlyList<PageSource> Arrangement => _current.Arrangement;
    /// <summary>The sizes of the pages as they are now.</summary>
    public IReadOnlyList<PageSize> Pages
    {
        get
        {
            if (_pages.For != _current.Arrangement) _pages = (_current.Arrangement, [.. _current.Arrangement.Select(p => p.Size)]);
            return _pages.Sizes;
        }
    }
    /// <summary>Whether pages were moved, turned, removed or added.</summary>
    public bool IsArranged => !ReferenceEquals(_current.Arrangement, _original) && !_current.Arrangement.SequenceEqual(_original);
    public IReadOnlyDictionary<PdfFile, string> AddedFrom => _added;

    public bool IsDirty => !_current.IsSameAs(_saved);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public event Action? Changed;

    public SigningSession(string path, string? password = null)
    {
        SourcePath = Path.GetFullPath(path);
        _password = password;
        Pdf = new PdfFile(File.ReadAllBytes(path), password);
        _original = [.. Enumerable.Range(0, Pdf.Pages.Count).Select(i => new PageSource(Pdf, i))];
        _saved = _current = new State([], ImmutableDictionary<string, FieldValue>.Empty, _original, []);
    }

    public Placement? Find(Guid id) => Placements.FirstOrDefault(p => p.Id == id);

    /// <summary>Puts back what was on the pages when the app last stopped unexpectedly.</summary>
    /// <param name="arrangement">The order of the pages, or null when it was that of the file.</param>
    public void Restore(IEnumerable<Placement> placements, IReadOnlyDictionary<string, FieldValue>? fields = null, IEnumerable<PageSource>? arrangement = null,
        IEnumerable<RemovedRemark>? removed = null)
    {
        var pages = arrangement?.ToImmutableList() ?? _original;
        Commit(new State([.. placements.Where(p => p.Page >= 0 && p.Page < pages.Count)], (fields ?? new Dictionary<string, FieldValue>()).ToImmutableDictionary(), pages, [.. removed ?? []]));
    }

    // ---- Pages

    /// <summary>Moves pages, in their present order, to before another page, or to the end.</summary>
    /// <returns>Where they are now.</returns>
    public IReadOnlyList<int> MovePages(IReadOnlySet<int> which, int before)
    {
        var moved = which.Order().Select(i => _current.Arrangement[i]).ToList();
        var others = _current.Arrangement.Where((_, i) => !which.Contains(i)).ToList();
        var at = before - which.Count(i => i < before);
        others.InsertRange(at, moved);
        if (!others.SequenceEqual(_current.Arrangement)) Arrange([.. others]);
        return [.. Enumerable.Range(at, moved.Count)];
    }

    /// <summary>Removes pages with all that was placed on them. At least one page has to stay.</summary>
    public void RemovePages(IReadOnlySet<int> which)
    {
        if (which.Count > 0 && which.Count < Pages.Count) Arrange([.. _current.Arrangement.Where((_, i) => !which.Contains(i))]);
    }

    /// <summary>Turns pages by quarter turns clockwise, together with what was placed on them.</summary>
    public void TurnPages(IReadOnlySet<int> which, int turns)
    {
        turns = (turns % 4 + 4) % 4;
        if (which.Count == 0 || turns == 0) return;
        var placements = Placements.Select(p =>
        {
            if (!which.Contains(p.Page)) return p;
            var size = Pages[p.Page];
            for (var i = 0; i < turns; i++)
            {
                p = p with { X = size.Height - p.CentreY - p.Width / 2, Y = p.CentreX - p.Height / 2, Angle = (p.Angle + 90) % 360 };
                size = new PageSize(size.Height, size.Width);
            }
            return p;
        });
        Commit(_current with
        {
            Placements = [.. placements],
            Arrangement = [.. _current.Arrangement.Select((p, i) => which.Contains(i) ? p with { Turns = (p.Turns + turns) % 4 } : p)],
        });
    }

    /// <summary>Adds all pages of another PDF. The session closes it at the end.</summary>
    public void AddPages(PdfFile other, string path, int before)
    {
        if (!other.MayCopy) throw new PdfException("The author of this PDF does not allow its pages to be copied.");
        Keep(other, path);
        Arrange(_current.Arrangement.InsertRange(before, Enumerable.Range(0, other.Pages.Count).Select(i => new PageSource(other, i))));
    }

    internal void Keep(PdfFile added, string path) => _added[added] = Path.GetFullPath(path);

    /// <summary>Changes the order, and takes what was placed on the pages along.</summary>
    private void Arrange(ImmutableList<PageSource> pages) => Commit(_current with { Arrangement = pages, Placements = Follow(_current, pages) });

    private static List<Placement> Follow(State from, IReadOnlyList<PageSource> pages)
    {
        var places = pages.Select((p, i) => (Page: p, At: i)).ToDictionary(p => p.Page, p => p.At);
        return [.. from.Placements.Where(p => places.ContainsKey(from.Arrangement[p.Page])).Select(p => p with { Page = places[from.Arrangement[p.Page]] })];
    }

    /// <summary>Fills in a form field. When it is as it was in the file, nothing needs to be saved for it.</summary>
    public void Fill(string name, FieldValue value)
    {
        if (Fields.TryGetValue(name, out var now) && now == value) return;
        var same = Pdf.FieldsOn(value.Page).FirstOrDefault(f => f.Name == name && f.Index == value.Index)?.Value == value;
        if (same && now is null) return;
        Commit(_current with { Fields = same ? _current.Fields.Remove(name) : _current.Fields.SetItem(name, value) });
    }

    public void Add(params IReadOnlyList<Placement> placements) => Commit([.. Placements, .. placements]);

    /// <summary>Removes a highlight or comment that was in the opened file, together with the answers to it.</summary>
    public void Remove(ExistingRemark remark) =>
        Commit(_current with { Removed = _current.Removed.Union(remark.Together.Select(i => new RemovedRemark(remark.Page, i))) });

    /// <summary>Repeats something at the same place on all other pages, as one step to undo.</summary>
    /// <returns>How many copies were added. Pages that already have it there are left alone.</returns>
    public int RepeatOnEveryPage(Placement placement)
    {
        var copies = Enumerable.Range(0, Pages.Count)
            .Where(page => page != placement.Page)
            .Select(page => placement.OnPage(page, Pages[placement.Page], Pages[page]))
            .Where(copy => !Placements.Any(p => p with { Id = copy.Id } == copy))
            .ToList();
        if (copies.Count > 0) Commit([.. Placements, .. copies]);
        return copies.Count;
    }

    public void Remove(Guid id) => Commit([.. Placements.Where(p => p.Id != id)]);
    public void Replace(Placement placement)
    {
        if (Find(placement.Id) is { } current && current != placement)
            Commit([.. Placements.Select(p => p.Id == placement.Id ? placement : p)]);
    }

    private void Commit(IReadOnlyList<Placement> placements) => Commit(_current with { Placements = placements });

    private void Commit(State state)
    {
        _undo.Push(_current);
        _redo.Clear();
        _current = state;
        Changed?.Invoke();
    }

    public void Undo() => Step(_undo, _redo);
    public void Redo() => Step(_redo, _undo);

    private void Step(Stack<State> from, Stack<State> to)
    {
        if (from.Count == 0) return;
        to.Push(_current);
        _current = from.Pop();
        Changed?.Invoke();
    }

    public bool IsPlain => Placements.Count + Fields.Count + Removed.Count == 0 && !IsArranged;
    /// <summary>Opens a result of <see cref="ComposeAsync"/>, which may need the same password as the original.</summary>
    public PdfFile OpenComposed(byte[] bytes) => new(bytes, _password);

    /// <summary>The PDF as it is on the screen now, including what is not saved.</summary>
    public Task<byte[]> ComposeAsync()
    {
        var state = _current;
        return Task.Run(() => Compose(state));
    }

    /// <summary>A PDF of only some pages, with what is on them.</summary>
    public Task<byte[]> ComposePagesAsync(IEnumerable<int> which)
    {
        ImmutableList<PageSource> pages = [.. which.Order().Select(i => _current.Arrangement[i])];
        var state = _current with { Arrangement = pages, Placements = Follow(_current, pages) };
        return Task.Run(() => Compose(state));
    }

    private byte[] Compose(State state)
    {
        // First what is taken away, then the form, while its pages are as in the file, and at the end what lies on the pages.
        using var cleaned = state.Removed.Count == 0 ? null : new PdfFile(Pdf.Without(state.Removed), _password);
        var fields = state.Removed.Count == 0 ? state.Fields : state.Fields.ToImmutableDictionary(f => f.Key,
            f => f.Value with { Index = f.Value.Index - state.Removed.Count(r => r.Page == f.Value.Page && r.Index < f.Value.Index) });
        var main = cleaned ?? Pdf;
        if (state.Arrangement.SequenceEqual(_original)) return main.Compose(state.Placements, fields);
        using var filled = fields.Count == 0 ? null : new PdfFile(main.Compose([], fields), _password);
        main = filled ?? main;
        var arranged = PdfFile.Arrange(main, main == Pdf ? state.Arrangement : [.. state.Arrangement.Select(p => p.File == Pdf ? p with { File = main } : p)]);
        if (state.Placements.Count == 0) return arranged;
        using var result = new PdfFile(arranged);
        return result.Compose(state.Placements);
    }

    public string SuggestedName => Path.GetFileNameWithoutExtension(SourcePath) + (Placements.Any(p => p.Content is StampImage) ? "-signed.pdf" : Fields.Count > 0 ? "-filled.pdf" : "-edited.pdf");

    /// <summary>A name for a copy with a certificate signature. A second one gets a number, so that it does not replace the first.</summary>
    public string SignedName
    {
        get
        {
            var name = Path.GetFileNameWithoutExtension(SourcePath);
            var signed = System.Text.RegularExpressions.Regex.Match(name, @"^(.*-signed)(?:-(\d{1,4}))?$");
            return !signed.Success ? name + "-signed.pdf" : $"{signed.Groups[1].Value}-{(signed.Groups[2].Success ? int.Parse(signed.Groups[2].Value) + 1 : 2)}.pdf";
        }
    }

    /// <summary>Writes the changed PDF. Everything stays movable here, and a later save starts again from the original.</summary>
    public async Task SaveAsync(string path)
    {
        var state = _current;
        var bytes = await ComposeAsync();
        await Task.Run(() => AtomicFile.Write(path, bytes));
        _saved = state;
        OutputPath = path;
        Changed?.Invoke();
    }

    /// <summary>Writes a copy with all changes and a certificate signature over the whole of it. The session itself stays unsaved.</summary>
    public async Task SignAsync(string path, SigningIdentity identity, SigningOptions options)
    {
        var bytes = await ComposeAsync();
        await Task.Run(async () =>
        {
            using var composed = OpenComposed(bytes);
            var signed = await composed.SignAsync(identity, options);
            AtomicFile.Write(path, signed);
        });
    }

    public void Dispose()
    {
        Pdf.Dispose();
        foreach (var file in _added.Keys) file.Dispose();
    }
}
