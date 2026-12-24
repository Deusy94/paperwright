using System.Text.Json;

namespace Paperwright.Core;

/// <summary>A certificate the user can sign with. Its key stays in the file, which is protected with a password.</summary>
/// <param name="Path">Where the user keeps the file, or null when Paperwright made it and keeps it.</param>
/// <param name="Issuer">Who issued it. Empty when it vouches for itself.</param>
public sealed record KnownCertificate(string Id, string Name, string Issuer, DateTimeOffset Until, string Thumbprint, string? Path)
{
    public bool IsSelfSigned => Issuer.Length == 0;
}

/// <summary>The certificates that were used or made here. Only what is needed to list them is kept, never a password.</summary>
public sealed class CertificateList
{
    private readonly string _folder;

    public static string DefaultFolder => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ImageLibrary.DefaultFolder)!, "Certificates");

    public CertificateList(string folder) => _folder = folder;

    /// <summary>The one used last comes first.</summary>
    public IReadOnlyList<KnownCertificate> Items
    {
        get
        {
            try { return JsonSerializer.Deserialize<KnownCertificate[]>(File.ReadAllBytes(ListPath)) ?? []; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
        }
    }

    private string ListPath => System.IO.Path.Combine(_folder, "certificates.json");
    private string PathOf(KnownCertificate item) => item.Path ?? System.IO.Path.Combine(_folder, item.Id + ".p12");

    /// <summary>Makes a self-signed certificate and keeps it.</summary>
    public KnownCertificate Create(string name, string password)
    {
        var file = SigningIdentity.CreateSelfSigned(name, password);
        using var identity = SigningIdentity.Read(file, password); // Also makes sure that it can be opened again.
        var item = Describe(identity, null);
        CreateFolder();
        AtomicFile.Write(PathOf(item), file);
        Save([item, .. Items]);
        return item;
    }

    /// <summary>Adds a file of the user, which stays where it is.</summary>
    public KnownCertificate Add(string path, SigningIdentity identity)
    {
        var item = Describe(identity, System.IO.Path.GetFullPath(path));
        CreateFolder();
        Save([item, .. Items.Where(i => i.Path is null || i.Thumbprint != item.Thumbprint)]);
        return item;
    }

    /// <exception cref="PdfPasswordException">The password is wrong.</exception>
    public SigningIdentity Open(KnownCertificate item, string password)
    {
        var path = PathOf(item);
        if (!File.Exists(path)) throw new PdfException($"The certificate file is no longer there: {path}");
        return SigningIdentity.Read(File.ReadAllBytes(path), password);
    }

    /// <summary>Puts it first, for the next time.</summary>
    public void Used(KnownCertificate item)
    {
        var items = Items;
        if (items.FirstOrDefault(i => i.Id == item.Id) is { } known && items[0] != known) Save([known, .. items.Where(i => i != known)]);
    }

    /// <summary>Copies the file, for a backup or another computer. It keeps its password.</summary>
    public void Export(KnownCertificate item, string path) => AtomicFile.Write(path, File.ReadAllBytes(PathOf(item)));

    /// <summary>Removes it from the list. A file of the user is left alone, and one that was made here is deleted.</summary>
    public void Remove(KnownCertificate item)
    {
        Save([.. Items.Where(i => i.Id != item.Id)]);
        if (item.Path is null) File.Delete(PathOf(item));
    }

    private static KnownCertificate Describe(SigningIdentity identity, string? path)
    {
        var certificate = identity.Certificate;
        return new KnownCertificate(Guid.NewGuid().ToString("N"), identity.Name, Certificates.IsSelfSigned(certificate) ? "" : Certificates.IssuerOf(certificate),
            new DateTimeOffset(certificate.NotAfter), certificate.Thumbprint, path);
    }

    /// <summary>Nobody else on the computer can look into it.</summary>
    private void CreateFolder()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_folder); // The profile is private already.
        else Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private void Save(KnownCertificate[] items) => AtomicFile.Write(ListPath, JsonSerializer.SerializeToUtf8Bytes(items));
}
