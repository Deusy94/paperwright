using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Paperwright.Core;

/// <summary>
/// Who signs: a certificate and the key that belongs to it. The key only has to be able to sign, so it can also be one that stays
/// in a USB key or with an online service.
/// </summary>
public sealed class SigningIdentity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    /// <summary>The certificates of who issued it, as far as they are known.</summary>
    public IReadOnlyList<X509Certificate2> Issuers { get; }
    internal AsymmetricAlgorithm Key { get; }

    public SigningIdentity(X509Certificate2 certificate, IReadOnlyList<X509Certificate2> issuers, AsymmetricAlgorithm key) =>
        (Certificate, Issuers, Key) = (certificate, issuers, key);

    public string Name => Certificates.NameOf(Certificate);

    /// <summary>Opens a certificate file (.p12 or .pfx).</summary>
    /// <exception cref="PdfPasswordException">The password is missing or wrong.</exception>
    public static SigningIdentity Read(byte[] file, string password)
    {
        X509Certificate2Collection all;
        try { all = X509CertificateLoader.LoadPkcs12Collection(file, password, X509KeyStorageFlags.EphemeralKeySet); }
        catch (CryptographicException e) when (e.HResult == WrongPassword) { throw new PdfPasswordException(true); }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
        {
            throw new PdfException("This certificate file could not be read. It may be damaged, or not be a .p12 or .pfx file.");
        }

        var withKey = all.Where(c => c.HasPrivateKey).ToList();
        var chosen = withKey.FirstOrDefault(Certificates.MaySign);
        var key = chosen is null ? null : (AsymmetricAlgorithm?)chosen.GetRSAPrivateKey() ?? chosen.GetECDsaPrivateKey();
        if (chosen is null || key is null)
        {
            foreach (var certificate in all) certificate.Dispose();
            throw new PdfException(withKey.Count == 0 ? "This file has no private key, so it cannot be used to sign. Export the certificate again together with its private key."
                : chosen is null ? "The certificate in this file is not meant for signing." : "The certificate in this file has a kind of key that Paperwright does not support.");
        }
        var issuers = new List<X509Certificate2>();
        for (var at = chosen; all.FirstOrDefault(c => c != at && !issuers.Contains(c) && c != chosen && c.SubjectName.RawData.AsSpan().SequenceEqual(at.IssuerName.RawData)) is { } issuer; at = issuer)
            issuers.Add(issuer);
        foreach (var other in all) if (other != chosen && !issuers.Contains(other)) other.Dispose();
        return new SigningIdentity(chosen, issuers, key);
    }

    private const int WrongPassword = unchecked((int)0x80070056);

    /// <summary>Makes a new certificate that vouches for itself.</summary>
    /// <returns>A certificate file, protected with the password.</returns>
    public static byte[] CreateSelfSigned(string name, string password)
    {
        using var key = RSA.Create(3072);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(name);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        // From a little earlier, for computers whose clock is slightly behind.
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-10), now.AddYears(10));
        return certificate.ExportPkcs12(new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 200_000), password);
    }

    public void Dispose()
    {
        Key.Dispose();
        Certificate.Dispose();
        foreach (var issuer in Issuers) issuer.Dispose();
    }
}

internal static class Certificates
{
    public static string NameOf(X509Certificate2 certificate) => certificate.GetNameInfo(X509NameType.SimpleName, false) is { Length: > 0 } name ? name : certificate.Subject;

    public static string IssuerOf(X509Certificate2 certificate) => certificate.GetNameInfo(X509NameType.SimpleName, true) is { Length: > 0 } name ? name : certificate.Issuer;

    public static bool IsSelfSigned(X509Certificate2 certificate) => certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);

    /// <summary>Whether its issuer allows it to be used for signatures.</summary>
    public static bool MaySign(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault() is not { } usage
            || (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) != 0;

    /// <summary>Whether this computer trusts who issued it. Nothing is looked up online, so a certificate that was withdrawn is not noticed.</summary>
    public static bool IsTrusted(X509Certificate2 certificate, X509Certificate2Collection others, DateTimeOffset at)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = at.UtcDateTime;
        // Whether it had expired is told apart from who issued it.
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid;
        chain.ChainPolicy.ExtraStore.AddRange(others);
        try { return chain.Build(certificate); }
        catch (CryptographicException) { return false; }
        finally { foreach (var element in chain.ChainElements) element.Certificate.Dispose(); }
    }
}
