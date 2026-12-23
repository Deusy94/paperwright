using System.Security.Cryptography;
using System.Text.Json;
using SkiaSharp;

namespace Paperwright.Core;

public sealed record LibraryItem(StampImage Image, double PlacedWidth);

/// <summary>
/// The saved signatures and images, kept in the user's profile so they are there for every document.
/// Several windows can use it at the same time. With a password the images are encrypted; their names are not.
/// </summary>
public sealed class ImageLibrary
{
    /// <summary>About 5 cm, a natural width for a signature.</summary>
    public const double DefaultWidth = 142;

    private sealed record Entry(string Id, string Name, int PixelWidth, int PixelHeight, double PlacedWidth);
    private sealed record Protection(byte[] Salt, int Rounds, byte[] LockedKey);

    private readonly string _folder;
    private List<LibraryItem> _items = [];
    private byte[]? _key;       // Known once the password has been given.
    private byte[]? _keyFile;   // The protection the key belongs to.

    /// <summary>Most recently used first. Empty while the library is locked.</summary>
    public IReadOnlyList<LibraryItem> Items => _items;
    public bool IsProtected { get; private set; }
    public bool IsLocked => IsProtected && _key is null;

    public static string DefaultFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "Paperwright", "Library");

    public ImageLibrary(string folder)
    {
        _folder = folder;
        CreatePrivate(Path.GetDirectoryName(Path.GetFullPath(folder))!);
        CreatePrivate(folder);
        Reload();
    }

    /// <summary>Makes a folder that nobody else on the computer can look into.</summary>
    private static void CreatePrivate(string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder); // The profile is private already.
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Takes in what other windows have changed.</summary>
    /// <returns>True if anything is different.</returns>
    public bool Reload()
    {
        using var turn = WaitForTurn();
        return Load();
    }

    public LibraryItem Add(string name, PreparedImage image)
    {
        var item = new LibraryItem(new StampImage(Guid.NewGuid().ToString("N"), name, image.Png, image.Width, image.Height), DefaultWidth);
        Change(() =>
        {
            if (IsLocked) throw new PdfException("The library is locked.");
            WriteImage(item.Image);
            _items.Insert(0, item);
        });
        return item;
    }

    public void Rename(string id, string name) => Update(id, item => item with { Image = item.Image with { Name = name } }, false);

    /// <summary>Remembers the size an image was last used at, so the next signature matches.</summary>
    public void Used(string id, double width) => Update(id, item => item with { PlacedWidth = width }, true);

    public void Remove(string id) => Change(() =>
    {
        if (_items.RemoveAll(i => i.Image.Id == id) == 0) return;
        SaveIndex();
        File.Delete(PlainPath(id));
        File.Delete(EncryptedPath(id));
    });

    private void Update(string id, Func<LibraryItem, LibraryItem> change, bool moveToFront) => Change(() =>
    {
        var index = _items.FindIndex(i => i.Image.Id == id);
        if (index < 0) return; // It was deleted from the library but is still on a page.
        var item = change(_items[index]);
        _items.RemoveAt(index);
        _items.Insert(moveToFront ? 0 : index, item);
    });

    /// <summary>Starts from what is on disk now, so that a change made in another window is never undone by this one.</summary>
    private void Change(Action change)
    {
        using var turn = WaitForTurn();
        Load();
        change();
        if (!IsLocked) SaveIndex();
    }

    // ---- Password

    /// <summary>Encrypts the images. Without the password nobody can get them back.</summary>
    public void Protect(string password)
    {
        using var turn = WaitForTurn();
        Load();
        if (IsProtected) throw new PdfException("The library already has a password.");
        var salt = RandomNumberGenerator.GetBytes(16);
        const int rounds = 600_000;
        var key = RandomNumberGenerator.GetBytes(32);
        foreach (var item in _items) AtomicFile.Write(EncryptedPath(item.Image.Id), Encrypt(key, item.Image.Png));
        var keyFile = JsonSerializer.SerializeToUtf8Bytes(new Protection(salt, rounds, Encrypt(FromPassword(password, salt, rounds), key)));
        AtomicFile.Write(KeyPath, keyFile); // From here on, the encrypted images are the ones that count.
        (_key, _keyFile, IsProtected) = (key, keyFile, true);
        DeletePlainImages();
    }

    /// <returns>False when the password is wrong.</returns>
    public bool Unlock(string password)
    {
        using var turn = WaitForTurn();
        if (!File.Exists(KeyPath)) { Load(); return true; }
        var keyFile = File.ReadAllBytes(KeyPath);
        var protection = JsonSerializer.Deserialize<Protection>(keyFile)!;
        try { _key = Decrypt(FromPassword(password, protection.Salt, protection.Rounds), protection.LockedKey); }
        catch (CryptographicException) { return false; }
        _keyFile = keyFile;
        DeletePlainImages();
        Load();
        return true;
    }

    /// <summary>Removes the password and stores the images as ordinary files again.</summary>
    public void Unprotect()
    {
        using var turn = WaitForTurn();
        Load();
        if (IsLocked) throw new PdfException("The library is locked.");
        if (!IsProtected) return;
        foreach (var item in _items) AtomicFile.Write(PlainPath(item.Image.Id), item.Image.Png);
        File.Delete(KeyPath);
        (_key, _keyFile, IsProtected) = (null, null, false);
        foreach (var item in _items) File.Delete(EncryptedPath(item.Image.Id));
    }

    // Left over when protecting was interrupted.
    private void DeletePlainImages()
    {
        foreach (var file in Directory.GetFiles(_folder, "*.png")) File.Delete(file);
    }

    private static byte[] FromPassword(string password, byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA256, 32);

    private const int NonceSize = 12, TagSize = 16;

    private static byte[] Encrypt(byte[] key, byte[] data)
    {
        var result = new byte[NonceSize + TagSize + data.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(result.AsSpan(0, NonceSize), data, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize));
        return result;
    }

    private static byte[] Decrypt(byte[] key, byte[] data)
    {
        if (data.Length < NonceSize + TagSize) throw new CryptographicException();
        var result = new byte[data.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), result);
        return result;
    }

    // ---- Files

    private bool Load()
    {
        var keyFile = File.Exists(KeyPath) ? File.ReadAllBytes(KeyPath) : null;
        var wasLocked = IsLocked;
        if (keyFile is null || _keyFile is null || !keyFile.AsSpan().SequenceEqual(_keyFile)) (_key, _keyFile) = (null, null);
        IsProtected = keyFile is not null;

        var before = _items;
        _items = [];
        if (IsLocked) return !wasLocked || before.Count > 0;
        foreach (var entry in ReadIndex())
        {
            var image = before.Find(i => i.Image.Id == entry.Id)?.Image ?? ReadImage(entry);
            if (image is not null) _items.Add(new LibraryItem(image with { Name = entry.Name }, entry.PlacedWidth));
        }
        if (!IsProtected) AddUnlisted();
        return wasLocked || !before.SequenceEqual(_items);
    }

    private Entry[] ReadIndex()
    {
        if (!File.Exists(IndexPath)) return [];
        try { return JsonSerializer.Deserialize<Entry[]>(File.ReadAllBytes(IndexPath)) ?? []; }
        catch (JsonException)
        {
            // Keep the unreadable list for recovery instead of overwriting it.
            File.Move(IndexPath, IndexPath + ".damaged", true);
            return [];
        }
    }

    private StampImage? ReadImage(Entry entry)
    {
        var path = IsProtected ? EncryptedPath(entry.Id) : PlainPath(entry.Id);
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        try { return new StampImage(entry.Id, entry.Name, IsProtected ? Decrypt(_key!, bytes) : bytes, entry.PixelWidth, entry.PixelHeight); }
        catch (CryptographicException) { return null; }
    }

    /// <summary>Brings back images that lost their place in the list, which version 0.2 could cause with two windows open.</summary>
    private void AddUnlisted()
    {
        foreach (var file in Directory.GetFiles(_folder, "*.png"))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!Guid.TryParseExact(id, "N", out _) || _items.Any(i => i.Image.Id == id)) continue;
            var png = File.ReadAllBytes(file);
            using var codec = SKCodec.Create(new SKMemoryStream(png));
            if (codec is not null) _items.Add(new LibraryItem(new StampImage(id, "Recovered image", png, codec.Info.Width, codec.Info.Height), DefaultWidth));
        }
    }

    private void WriteImage(StampImage image)
    {
        if (IsProtected) AtomicFile.Write(EncryptedPath(image.Id), Encrypt(_key!, image.Png));
        else AtomicFile.Write(PlainPath(image.Id), image.Png);
    }

    private void SaveIndex()
    {
        var entries = _items.Select(i => new Entry(i.Image.Id, i.Image.Name, i.Image.PixelWidth, i.Image.PixelHeight, i.PlacedWidth));
        AtomicFile.Write(IndexPath, JsonSerializer.SerializeToUtf8Bytes(entries));
    }

    /// <summary>One window at a time reads or changes the library.</summary>
    private FileStream WaitForTurn()
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(Path.Combine(_folder, "library.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(30); }
        }
    }

    private string IndexPath => Path.Combine(_folder, "library.json");
    private string KeyPath => Path.Combine(_folder, "library.key");
    private string PlainPath(string id) => Path.Combine(_folder, id + ".png");
    private string EncryptedPath(string id) => Path.Combine(_folder, id + ".bin");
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
