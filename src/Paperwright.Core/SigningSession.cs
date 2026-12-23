namespace Paperwright.Core;

/// <summary>One open PDF, the images placed on it, and the undo history.</summary>
public sealed class SigningSession : IDisposable
{
    private readonly Stack<IReadOnlyList<Placement>> _undo = [], _redo = [];
    private IReadOnlyList<Placement> _saved = [];

    public PdfFile Pdf { get; }
    public string SourcePath { get; }
    /// <summary>Where the signed copy was saved, once it has been.</summary>
    public string? OutputPath { get; private set; }
    public IReadOnlyList<Placement> Placements { get; private set; } = [];

    public bool IsDirty => !Placements.SequenceEqual(_saved);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public event Action? Changed;

    public SigningSession(string path, string? password = null)
    {
        SourcePath = Path.GetFullPath(path);
        Pdf = new PdfFile(File.ReadAllBytes(path), password);
    }

    public Placement? Find(Guid id) => Placements.FirstOrDefault(p => p.Id == id);

    public void Add(Placement placement) => Commit([.. Placements, placement]);
    public void Remove(Guid id) => Commit([.. Placements.Where(p => p.Id != id)]);
    public void Replace(Placement placement)
    {
        if (Find(placement.Id) is { } current && current != placement)
            Commit([.. Placements.Select(p => p.Id == placement.Id ? placement : p)]);
    }

    private void Commit(IReadOnlyList<Placement> placements)
    {
        _undo.Push(Placements);
        _redo.Clear();
        Placements = placements;
        Changed?.Invoke();
    }

    public void Undo() => Step(_undo, _redo);
    public void Redo() => Step(_redo, _undo);

    private void Step(Stack<IReadOnlyList<Placement>> from, Stack<IReadOnlyList<Placement>> to)
    {
        if (from.Count == 0) return;
        to.Push(Placements);
        Placements = from.Pop();
        Changed?.Invoke();
    }

    public string SuggestedName => Path.GetFileNameWithoutExtension(SourcePath) + "-signed.pdf";

    /// <summary>Writes the signed PDF. The images stay movable here, and a later save starts again from the original.</summary>
    public async Task SaveAsync(string path)
    {
        var placements = Placements;
        await Task.Run(() => AtomicFile.Write(path, Pdf.Compose(placements)));
        _saved = placements;
        OutputPath = path;
        Changed?.Invoke();
    }

    public void Dispose() => Pdf.Dispose();
}
