using System.Text.Json;

namespace Paperwright.Core;

/// <summary>The PDFs opened lately, newest first.</summary>
public sealed class RecentFiles
{
    private const int Limit = 8;
    private readonly string _path;
    private List<string> _files = [];

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(ImageLibrary.DefaultFolder)!, "recent.json");

    public RecentFiles(string path)
    {
        _path = path;
        try { _files = JsonSerializer.Deserialize<List<string>>(File.ReadAllBytes(path)) ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { } // Only a convenience: start empty.
    }

    public IReadOnlyList<string> Files => _files;

    public void Add(string file) => Save([file, .. _files.Where(f => !Same(f, file)).Take(Limit - 1)]);
    public void Remove(string file) => Save([.. _files.Where(f => !Same(f, file))]);
    public void Clear() => Save([]);

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private void Save(List<string> files)
    {
        _files = files;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AtomicFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(files));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
