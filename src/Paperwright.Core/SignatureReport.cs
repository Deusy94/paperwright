using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace Paperwright.Core;

public enum SignatureState
{
    /// <summary>What was signed is still exactly the same.</summary>
    Intact,
    /// <summary>What was signed has been changed, or the signature itself is damaged.</summary>
    Broken,
    /// <summary>It is of a kind that Paperwright cannot check.</summary>
    Unknown,
}

public enum TimeProof
{
    /// <summary>Only the clock of the signer's computer says so.</summary>
    Claimed,
    /// <summary>A time service says so, but this computer does not know that service.</summary>
    Stamped,
    /// <summary>A time service that this computer trusts says so.</summary>
    Confirmed,
}

/// <summary>What is known about a signature in a PDF after checking it.</summary>
public sealed record SignatureReport(SignatureState State)
{
    /// <summary>The name in the certificate. That alone does not mean that it is true.</summary>
    public string Signer { get; init; } = "";
    public string Issuer { get; init; } = "";
    /// <summary>The signer made the certificate, so nobody else vouches for the name.</summary>
    public bool IsSelfSigned { get; init; }
    /// <summary>This computer trusts who issued the certificate.</summary>
    public bool IsTrusted { get; init; }
    /// <summary>The certificate was not valid at the time of signing, as far as that is known.</summary>
    public bool WasExpired { get; init; }
    /// <summary>It relies on SHA-1 or MD5, which can be forged with enough effort.</summary>
    public bool IsWeak { get; init; }
    public string Thumbprint { get; init; } = "";
    public DateTimeOffset? Time { get; init; }
    public TimeProof Proof { get; init; }
    public string TimeService { get; init; } = "";
    /// <summary>It is not the signature of a person but a stamp by a time service.</summary>
    public bool IsTimeStamp { get; init; }
    public LaterChange Later { get; init; }
    /// <summary>The signer allows no changes at all.</summary>
    public bool ForbidsChanges { get; init; }
    public string Reason { get; init; } = "";
    /// <summary>The page that shows it, or -1.</summary>
    public int Page { get; init; } = -1;
}

internal static class SignatureChecker
{
    public const string TimeStampAttribute = "1.2.840.113549.1.9.16.2.14";
    private const string Sha1 = "1.3.14.3.2.26", Md5 = "1.2.840.113549.2.5";

    public static SignatureReport Check(byte[] file, StoredSignature signature)
    {
        var report = new SignatureReport(SignatureState.Unknown) { Time = signature.Time, Reason = signature.Reason, Page = signature.Page, ForbidsChanges = signature.Permission == 1 };
        // A part of the file that is left out, but is not the signature, could hold anything.
        var range = signature.Range;
        if (range.Length != 4 || !signature.FillsGap || range[0] != 0 || range[1] <= 0 || range[2] <= range[1] || range[3] < 0 || range[2] > file.Length - range[3])
            return report with { State = SignatureState.Broken };
        byte[] signed = [.. file.AsSpan(0, range[1]), .. file.AsSpan(range[2], range[3])];
        var end = range[2] + range[3];

        try
        {
            // Unused room is filled with zeros.
            AsnDecoder.ReadEncodedValue(signature.Contents, AsnEncodingRules.BER, out _, out _, out var length);
            var contents = signature.Contents.AsSpan(0, length).ToArray();
            report = signature.Kind switch
            {
                "ETSI.RFC3161" => CheckTimeStamp(report, contents, signed),
                "adbe.pkcs7.detached" or "ETSI.CAdES.detached" => CheckSignature(report, contents, signed, false),
                "adbe.pkcs7.sha1" => CheckSignature(report, contents, signed, true),
                _ => report,
            };
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException or PlatformNotSupportedException) { }
        return report.State == SignatureState.Intact ? report with { Later = LaterChanges.Find(file, end) } : report;
    }

    private static SignatureReport CheckSignature(SignatureReport report, byte[] contents, byte[] signed, bool isDigest)
    {
        var message = isDigest ? new SignedCms() : new SignedCms(new ContentInfo(signed), true);
        message.Decode(contents);
        if (message.SignerInfos.Count != 1) return report;
        var signer = message.SignerInfos[0];
        if (signer.Certificate is not { } certificate) return report;

        report = report with
        {
            Signer = Certificates.NameOf(certificate),
            Issuer = Certificates.IssuerOf(certificate),
            IsSelfSigned = Certificates.IsSelfSigned(certificate),
            Thumbprint = certificate.Thumbprint,
            IsWeak = isDigest || signer.DigestAlgorithm.Value is Sha1 or Md5,
            Time = report.Time ?? signer.SignedAttributes.Cast<CryptographicAttributeObject>().SelectMany(a => a.Values.Cast<AsnEncodedData>())
                .OfType<Pkcs9SigningTime>().Select(t => (DateTimeOffset?)new DateTimeOffset(t.SigningTime.ToUniversalTime())).FirstOrDefault(),
        };
        if (isDigest && !message.ContentInfo.Content.AsSpan().SequenceEqual(SHA1.HashData(signed)) || HasOtherDigest(signer, isDigest ? message.ContentInfo.Content : signed))
            return report with { State = SignatureState.Broken };
        try { signer.CheckSignature(true); }
        catch (CryptographicException) { return report with { State = IsKnownKey(certificate) ? SignatureState.Broken : SignatureState.Unknown }; }
        report = report with { State = SignatureState.Intact };

        foreach (var stamp in signer.UnsignedAttributes.Cast<CryptographicAttributeObject>().Where(a => a.Oid.Value == TimeStampAttribute).SelectMany(a => a.Values.Cast<AsnEncodedData>()))
            if (Rfc3161TimestampToken.TryDecode(stamp.RawData, out var token, out _) && token.VerifySignatureForSignerInfo(signer, out var service))
            {
                report = WithTime(report, token, service);
                break;
            }
        // Without proof of the time, someone could have used an old certificate today and put back the clock.
        var time = report.Proof == TimeProof.Confirmed && report.Time is { } proven ? proven : DateTimeOffset.UtcNow;
        var claimed = report.Time ?? time;
        return report with
        {
            IsTrusted = Certificates.IsTrusted(certificate, message.Certificates, time),
            WasExpired = !IsValidAt(certificate, time) || !IsValidAt(certificate, claimed),
        };
    }

    private static bool IsValidAt(X509Certificate2 certificate, DateTimeOffset time) => time >= certificate.NotBefore.ToUniversalTime() && time <= certificate.NotAfter.ToUniversalTime();

    private static bool IsKnownKey(X509Certificate2 certificate)
    {
        using var rsa = certificate.GetRSAPublicKey();
        using var curve = certificate.GetECDsaPublicKey();
        return rsa is not null || curve is not null;
    }

    /// <summary>Whether the content is not what the signer saw.</summary>
    private static bool HasOtherDigest(SignerInfo signer, byte[] content)
    {
        var stored = signer.SignedAttributes.Cast<CryptographicAttributeObject>().SelectMany(a => a.Values.Cast<AsnEncodedData>()).OfType<Pkcs9MessageDigest>().FirstOrDefault();
        if (stored is null) return false; // Then the signature is directly about the content.
        var name = signer.DigestAlgorithm.Value switch
        {
            Sha1 => HashAlgorithmName.SHA1,
            Md5 => HashAlgorithmName.MD5,
            "2.16.840.1.101.3.4.2.1" => HashAlgorithmName.SHA256,
            "2.16.840.1.101.3.4.2.2" => HashAlgorithmName.SHA384,
            "2.16.840.1.101.3.4.2.3" => HashAlgorithmName.SHA512,
            _ => throw new CryptographicException("Unknown digest."),
        };
        return !CryptographicOperations.HashData(name, content).AsSpan().SequenceEqual(stored.MessageDigest);
    }

    private static SignatureReport CheckTimeStamp(SignatureReport report, byte[] contents, byte[] signed)
    {
        report = report with { IsTimeStamp = true };
        if (!Rfc3161TimestampToken.TryDecode(contents, out var token, out _)) return report;
        return token.VerifySignatureForData(signed, out var service) ? WithTime(report with { State = SignatureState.Intact }, token, service) : report with { State = SignatureState.Broken };
    }

    private static SignatureReport WithTime(SignatureReport report, Rfc3161TimestampToken token, X509Certificate2 service)
    {
        var time = token.TokenInfo.Timestamp;
        return report with
        {
            Time = time,
            TimeService = Certificates.NameOf(service),
            Proof = Certificates.IsTrusted(service, token.AsSignedCms().Certificates, time) ? TimeProof.Confirmed : TimeProof.Stamped,
        };
    }
}
