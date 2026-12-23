using System.Text.Json;

namespace Paperwright.Core;

/// <summary>
/// Notes on disk what is placed on the open PDF or filled in but not saved, so that it can be put back if the app stops unexpectedly.
/// The file is held open while its window runs, so another window can tell that it is still in use. It holds no pictures.
/// </summary>
public sealed class Recovery(string folder) : IDisposable
{
    /// <summary>An image by its number in the library, or text, or a mark.</summary>
    public sealed record Item(int Page, double X, double Y, double Width, double Height, double Angle, string? ImageId, string? Text = null, MarkKind? Mark = null, Ink Colour = default)
    {
        /// <param name="image">Finds an image of the library.</param>
        /// <returns>Null when the image is no longer there.</returns>
        public Placement? ToPlacement(Func<string, StampImage?> image)
        {
            Stamp? content = Text is not null ? new StampText(Text, Colour) : Mark is { } mark ? new StampMark(mark, Colour) : ImageId is null ? null : image(ImageId);
            return content is null ? null : new Placement(Guid.NewGuid(), Page, X, Y, Width, Height, content, Angle);
        }
    }
    public sealed record Work(string Source, long Length, DateTime Changed, Item[] Items, Dictionary<string, FieldValue>? Fields = null);

    private const string Prefix = "recovery-";
    private FileStream? _file;

    public static string DefaultFolder => Path.GetDirectoryName(ImageLibrary.DefaultFolder)!;

    public void Update(SigningSession? session)
    {
        try
        {
            if (session is not { IsDirty: true } || session.Placements.Count + session.Fields.Count == 0) { Dispose(); return; }
            var source = new FileInfo(session.SourcePath);
            var work = new Work(session.SourcePath, source.Exists ? source.Length : 0, source.LastWriteTimeUtc,
                [.. session.Placements.Select(p => new Item(p.Page, p.X, p.Y, p.Width, p.Height, p.Angle,
                    (p.Content as StampImage)?.Id, (p.Content as StampText)?.Text, (p.Content as StampMark)?.Kind, (p.Content as Outlined)?.Colour ?? default))],
                session.Fields.ToDictionary());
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
