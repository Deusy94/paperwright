using System.Text.Json;

namespace Paperwright.Core;

/// <summary>What the user chose for all documents.</summary>
public sealed class Preferences
{
    private sealed record Values(string Author = "", Ink? Highlight = null, bool ConfirmsTime = false, string TimeService = Preferences.UsualTimeService);

    private readonly string? _path;
    private Values _values = new();

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(ImageLibrary.DefaultFolder)!, "preferences.json");

    /// <param name="path">The file to keep them in, or null to forget them at the end.</param>
    public Preferences(string? path)
    {
        _path = path;
        if (path is null) return;
        try { _values = JsonSerializer.Deserialize<Values>(File.ReadAllBytes(path)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { } // Only a convenience.
    }

    /// <summary>The name that goes into the PDF with each comment. Empty until the user gives one.</summary>
    public string Author { get => _values.Author; set => Save(_values with { Author = value.Trim() }); }

    /// <summary>The colour of the next highlight.</summary>
    public Ink Highlight { get => _values.Highlight ?? StampHighlight.Yellow; set => Save(_values with { Highlight = value }); }

    /// <summary>A service that anyone may ask, whose certificate Windows and Linux know.</summary>
    private const string UsualTimeService = "http://timestamp.digicert.com";

    /// <summary>Whether to have an online service confirm the time of certificate signatures. Off until the user chooses it.</summary>
    public bool ConfirmsTime { get => _values.ConfirmsTime; set => Save(_values with { ConfirmsTime = value }); }

    public string TimeService { get => _values.TimeService; set => Save(_values with { TimeService = value }); }

    private void Save(Values values)
    {
        if (values == _values) return;
        _values = values;
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AtomicFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(values));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
