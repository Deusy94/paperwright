using System.Text.Json;

namespace Paperwright.Core;

/// <summary>
/// Notes on disk what is placed on the open PDF or filled in but not saved, so that it can be put back if the app stops unexpectedly.
/// The file is held open while its window runs, so another window can tell that it is still in use. It holds no pictures.
/// </summary>
public sealed class Recovery(string folder) : IDisposable
{
    /// <summary>An image by its number in the library, or text, or a mark.</summary>
    public sealed record Item(int Page, double X, double Y, double Width, double Height, double Angle, string? ImageId, string? Text = null, MarkKind? Mark = null, Ink Colour = default,
        RemarkNote? Remark = null)
    {
        /// <param name="image">Finds an image of the library.</param>
        /// <returns>Null when the image is no longer there.</returns>
        public Placement? ToPlacement(Func<string, StampImage?> image)
        {
            Stamp? content = Remark is { } r ? r.Lines is null ? new StampNote(r.Comment, r.Author, r.Made) : new StampHighlight(r.Lines, Colour, r.Quote, r.Comment, r.Author, r.Made)
                : Text is not null ? new StampText(Text, Colour) : Mark is { } mark ? new StampMark(mark, Colour) : ImageId is null ? null : image(ImageId);
            return content is null ? null : new Placement(Guid.NewGuid(), Page, X, Y, Width, Height, content, Angle);
        }
    }
    /// <param name="Lines">Null for a note.</param>
    public sealed record RemarkNote(string Comment, string Author, DateTimeOffset Made, string Quote = "", Box[]? Lines = null)
    {
        public static RemarkNote? Of(Stamp content) => content is not Paperwright.Core.Remark remark ? null
            : new(remark.Comment, remark.Author, remark.Made, (remark as StampHighlight)?.Quote ?? "", (remark as StampHighlight)?.Lines.ToArray());
    }
    public sealed record Work(string Source, long Length, DateTime Changed, Item[] Items, Dictionary<string, FieldValue>? Fields = null,
        PageItem[]? Pages = null, FileNote[]? Added = null, RemovedRemark[]? Removed = null)
    {
        /// <summary>What was placed, and the order of the pages if that was changed. Pages of files that are no longer the same are left out.</summary>
        public (List<Placement> Placements, List<PageSource>? Pages, int Missing) ToState(SigningSession session, Func<string, StampImage?> image)
        {
            var placements = Items.Select(i => i.ToPlacement(image)).OfType<Placement>().ToList();
            if (Pages is null) return (placements, null, Items.Length - placements.Count);
            var files = (Added ?? []).Select(f => f.IsSame() ? Open(f.Path) : null).ToList();
            var pages = Pages.Select(p => (p.File == 0 ? session.Pdf : files[p.File - 1]) is { } file && p.Number < file.Pages.Count ? new PageSource(file, p.Number, p.Turns) : null).ToList();
            foreach (var (file, note) in files.Zip(Added ?? [])) if (file is not null) session.Keep(file, note.Path);
            var kept = pages.OfType<PageSource>().ToList();
            if (kept.Count == 0) return ([], null, Items.Length);
            var followed = placements.Where(p => p.Page < pages.Count && pages[p.Page] is not null).Select(p => p with { Page = pages.Take(p.Page).Count(q => q is not null) }).ToList();
            return (followed, kept, Items.Length - followed.Count + pages.Count - kept.Count);
        }

        private static PdfFile? Open(string path)
        {
            try { return new PdfFile(File.ReadAllBytes(path)); }
            catch (Exception e) when (e is PdfException or PdfPasswordException or IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <param name="File">0 for the open PDF, and otherwise the place in the list of added files, from 1.</param>
    public sealed record PageItem(int File, int Number, int Turns);
    public sealed record FileNote(string Path, long Length, DateTime Changed)
    {
        public static FileNote Of(string path) => new FileInfo(path) is { Exists: true } file ? new(path, file.Length, file.LastWriteTimeUtc) : new(path, 0, default);
        public bool IsSame() => Length > 0 && Of(Path) == this;
    }

    private const string Prefix = "recovery-";
    private FileStream? _file;

    public static string DefaultFolder => Path.GetDirectoryName(ImageLibrary.DefaultFolder)!;

    public static Work Describe(SigningSession session)
    {
        var source = new FileInfo(session.SourcePath);
        var added = session.AddedFrom.Keys.ToList();
        return new Work(session.SourcePath, source.Exists ? source.Length : 0, source.LastWriteTimeUtc,
            [.. session.Placements.Select(p => new Item(p.Page, p.X, p.Y, p.Width, p.Height, p.Angle,
                (p.Content as StampImage)?.Id, (p.Content as StampText)?.Text, (p.Content as StampMark)?.Kind, (p.Content as Outlined)?.Colour ?? (p.Content as StampHighlight)?.Colour ?? default, RemarkNote.Of(p.Content)))],
            session.Fields.ToDictionary(),
            session.IsArranged ? [.. session.Arrangement.Select(p => new PageItem(p.File == session.Pdf ? 0 : added.IndexOf(p.File) + 1, p.Number, p.Turns))] : null,
            session.IsArranged ? [.. added.Select(f => FileNote.Of(session.AddedFrom[f]))] : null, [.. session.Removed]);
    }

    public void Update(SigningSession? session)
    {
        try
        {
            if (session is not { IsDirty: true } || session.IsPlain) { Dispose(); return; }
            var work = Describe(session);
            Directory.CreateDirectory(folder);
            _file ??= new FileStream(Path.Combine(folder, $"{Prefix}{Guid.NewGuid():N}.json"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _file.SetLength(0);
            JsonSerializer.Serialize(_file, work);
            _file.Flush();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Never in the way of the real work.
    }

    /// <summary>Takes the newest work that a window which no longer runs left behind. The note is deleted.</summary>
    public static Work? Take(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        foreach (var path in Directory.GetFiles(folder, Prefix + "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                Work? work;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try { work = JsonSerializer.Deserialize<Work>(file); }
                    catch (JsonException) { work = null; }
                }
                File.Delete(path);
                var source = work is null ? null : new FileInfo(work.Source);
                if (source is { Exists: true } && source.Length == work!.Length && source.LastWriteTimeUtc == work.Changed) return work;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // In use by another window.
        }
        return null;
    }

    public void Dispose()
    {
        if (_file is null) return;
        var path = _file.Name;
        _file.Dispose();
        _file = null;
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
