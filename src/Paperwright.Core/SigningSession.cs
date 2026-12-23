using System.Collections.Immutable;

namespace Paperwright.Core;

/// <summary>One open PDF, what was placed on it and filled in, and the undo history.</summary>
public sealed class SigningSession : IDisposable
{
    private sealed record State(IReadOnlyList<Placement> Placements, ImmutableDictionary<string, FieldValue> Fields)
    {
        public bool IsSameAs(State other) => ReferenceEquals(this, other)
            || Placements.SequenceEqual(other.Placements) && Fields.Count == other.Fields.Count && Fields.All(other.Fields.Contains);
    }

    private readonly Stack<State> _undo = [], _redo = [];
    private State _current = new([], ImmutableDictionary<string, FieldValue>.Empty), _saved;

    private readonly string? _password;

    public PdfFile Pdf { get; }
    public string SourcePath { get; }
    /// <summary>Where the signed copy was saved, once it has been.</summary>
    public string? OutputPath { get; private set; }
    public IReadOnlyList<Placement> Placements => _current.Placements;
    /// <summary>The form fields that were filled in or changed here, by name.</summary>
    public IReadOnlyDictionary<string, FieldValue> Fields => _current.Fields;

    public bool IsDirty => !_current.IsSameAs(_saved);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public event Action? Changed;

    public SigningSession(string path, string? password = null)
    {
        _saved = _current;
        SourcePath = Path.GetFullPath(path);
        _password = password;
        Pdf = new PdfFile(File.ReadAllBytes(path), password);
    }

    public Placement? Find(Guid id) => Placements.FirstOrDefault(p => p.Id == id);

    /// <summary>Puts back what was on the pages when the app last stopped unexpectedly.</summary>
    public void Restore(IEnumerable<Placement> placements, IReadOnlyDictionary<string, FieldValue>? fields = null) =>
        Commit(new State([.. placements.Where(p => p.Page >= 0 && p.Page < Pdf.Pages.Count)], (fields ?? new Dictionary<string, FieldValue>()).ToImmutableDictionary()));

    /// <summary>Fills in a form field. When it is as it was in the file, nothing needs to be saved for it.</summary>
    public void Fill(string name, FieldValue value)
    {
        if (Fields.TryGetValue(name, out var now) && now == value) return;
        var same = Pdf.FieldsOn(value.Page).FirstOrDefault(f => f.Name == name && f.Index == value.Index)?.Value == value;
        if (same && now is null) return;
        Commit(_current with { Fields = same ? _current.Fields.Remove(name) : _current.Fields.SetItem(name, value) });
    }

    public void Add(Placement placement) => Commit([.. Placements, placement]);

    /// <summary>Repeats something at the same place on all other pages, as one step to undo.</summary>
    /// <returns>How many copies were added. Pages that already have it there are left alone.</returns>
    public int RepeatOnEveryPage(Placement placement)
    {
        var copies = Enumerable.Range(0, Pdf.Pages.Count)
            .Where(page => page != placement.Page)
            .Select(page => placement.OnPage(page, Pdf.Pages[placement.Page], Pdf.Pages[page]))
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

    public bool IsPlain => Placements.Count + Fields.Count == 0;
    /// <summary>Opens a result of <see cref="ComposeAsync"/>, which needs the same password as the original.</summary>
    public PdfFile OpenComposed(byte[] bytes) => new(bytes, _password);

    /// <summary>The PDF as it is on the screen now, including what is not saved.</summary>
    public Task<byte[]> ComposeAsync()
    {
        var state = _current;
        return Task.Run(() => Pdf.Compose(state.Placements, state.Fields));
    }

    public string SuggestedName => Path.GetFileNameWithoutExtension(SourcePath) + (Placements.Any(p => p.Content is StampImage) ? "-signed.pdf" : "-filled.pdf");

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

    public void Dispose() => Pdf.Dispose();
}
