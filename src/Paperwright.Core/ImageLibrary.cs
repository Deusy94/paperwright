using System.Text.Json;

namespace Paperwright.Core;

public sealed record LibraryItem(StampImage Image, double PlacedWidth);

/// <summary>The saved signatures and images, kept in the user's profile so they are there for every document.</summary>
public sealed class ImageLibrary
{
    /// <summary>About 5 cm, a natural width for a signature.</summary>
    public const double DefaultWidth = 142;

    private sealed record Entry(string Id, string Name, int PixelWidth, int PixelHeight, double PlacedWidth);

    private readonly string _folder;
    private readonly List<LibraryItem> _items = [];

    /// <summary>Most recently used first.</summary>
    public IReadOnlyList<LibraryItem> Items => _items;

    public static string DefaultFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "Paperwright", "Library");

    public ImageLibrary(string folder)
    {
        _folder = folder;
        Directory.CreateDirectory(folder);
        if (!File.Exists(IndexPath)) return;
        Entry[] entries;
        try { entries = JsonSerializer.Deserialize<Entry[]>(File.ReadAllBytes(IndexPath)) ?? []; }
        catch (JsonException)
        {
            // Keep the unreadable list for recovery instead of overwriting it.
            File.Move(IndexPath, IndexPath + ".damaged", true);
            return;
        }
        foreach (var entry in entries)
        {
            if (!File.Exists(ImagePath(entry.Id))) continue;
            _items.Add(new LibraryItem(
                new StampImage(entry.Id, entry.Name, File.ReadAllBytes(ImagePath(entry.Id)), entry.PixelWidth, entry.PixelHeight), entry.PlacedWidth));
        }
    }

    public LibraryItem Add(string name, PreparedImage image)
    {
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllBytes(ImagePath(id), image.Png);
        var item = new LibraryItem(new StampImage(id, name, image.Png, image.Width, image.Height), DefaultWidth);
        _items.Insert(0, item);
        Save();
        return item;
    }

    public void Rename(string id, string name) => Update(id, item => item with { Image = item.Image with { Name = name } }, false);

    /// <summary>Remembers the size an image was last used at, so the next signature matches.</summary>
    public void Used(string id, double width) => Update(id, item => item with { PlacedWidth = width }, true);

    public void Remove(string id)
    {
        if (_items.RemoveAll(i => i.Image.Id == id) == 0) return;
        Save();
        File.Delete(ImagePath(id));
    }

    private void Update(string id, Func<LibraryItem, LibraryItem> change, bool moveToFront)
    {
        var index = _items.FindIndex(i => i.Image.Id == id);
        if (index < 0) return; // It was deleted from the library but is still on a page.
        var item = change(_items[index]);
        _items.RemoveAt(index);
        _items.Insert(moveToFront ? 0 : index, item);
        Save();
    }

    private void Save()
    {
        var entries = _items.Select(i => new Entry(i.Image.Id, i.Image.Name, i.Image.PixelWidth, i.Image.PixelHeight, i.PlacedWidth));
        AtomicFile.Write(IndexPath, JsonSerializer.SerializeToUtf8Bytes(entries));
    }

    private string IndexPath => Path.Combine(_folder, "library.json");
    private string ImagePath(string id) => Path.Combine(_folder, id + ".png");
}

public static class AtomicFile
{
    /// <summary>Writes beside the target and then swaps, so a failure part-way never damages an existing file.</summary>
    public static void Write(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}
