using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;

namespace Paperwright.Core;

/// <summary>An empty field that is meant for a certificate signature.</summary>
public sealed record EmptySignatureField(string Name, int Page);

/// <summary>How to sign.</summary>
public sealed record SigningOptions
{
    /// <summary>Why it is signed. May be empty.</summary>
    public string Reason { get; init; } = "";
    /// <summary>Where to show the name and time, or null not to. The text in it is replaced by that of the moment of signing.</summary>
    public Placement? Place { get; init; }
    /// <summary>An empty field of the PDF to sign in, instead of a place.</summary>
    public EmptySignatureField? Field { get; init; }
    /// <summary>The service that confirms the time, or null to stay offline.</summary>
    public Uri? TimeService { get; init; }
}

/// <summary>Certificate signatures: adding one, and checking those that are there.</summary>
public sealed partial class PdfFile
{
    private readonly Lazy<List<StoredSignature>> _signatures;

    private List<StoredSignature> FindSignatures()
    {
        lock (Pdfium.Gate) if (_document == 0 || Pdfium.FPDF_GetFormType(_document) == 0) return [];
        try
        {
            var objects = new PdfObjects(_bytes);
            return [.. SignatureFields.Read(objects, objects.ReadPages()).Select(f => SignatureFields.ReadValue(objects, _bytes, f)).OfType<StoredSignature>()];
        }
        catch (Exception e) when (IsUnusual(e)) { return AskForSignatures(); }
    }

    private static bool IsUnusual(Exception e) => e is FormatException or OverflowException or IndexOutOfRangeException or ArgumentException
        or KeyNotFoundException or InvalidOperationException or InvalidDataException;

    /// <summary>PDFium also reads protected and damaged files, but tells less.</summary>
    private unsafe List<StoredSignature> AskForSignatures()
    {
        var found = new List<StoredSignature>();
        lock (Pdfium.Gate)
        {
            for (var i = 0; _document != 0 && i < Pdfium.FPDF_GetSignatureCount(_document); i++)
            {
                var signature = Pdfium.FPDF_GetSignatureObject(_document, i);
                if (signature == 0) continue;
                var contents = new byte[(int)Pdfium.FPDFSignatureObj_GetContents(signature, null, default).Value];
                if (contents.Length == 0) continue; // An empty field.
                fixed (byte* data = contents) Pdfium.FPDFSignatureObj_GetContents(signature, data, new CULong((uint)contents.Length));
                var range = new int[(int)Pdfium.FPDFSignatureObj_GetByteRange(signature, null, default).Value];
                fixed (int* data = range) Pdfium.FPDFSignatureObj_GetByteRange(signature, data, new CULong((uint)range.Length));
                var fills = range.Length == 4 && range[1] > 0 && range[2] > range[1] + 1 && range[2] <= _bytes.Length && _bytes[range[1]] == '<' && _bytes[range[2] - 1] == '>'
                    && PdfObjects.DecodeBytes(new Raw(_bytes, range[1], range[2])).AsSpan().SequenceEqual(contents);
                found.Add(new StoredSignature(Ascii(Pdfium.FPDFSignatureObj_GetSubFilter), contents, range, fills, "", SignatureFields.ReadTime(Ascii(Pdfium.FPDFSignatureObj_GetTime)),
                    (int)Pdfium.FPDFSignatureObj_GetDocMDPPermission(signature), -1));

                string Ascii(ReadAscii read)
                {
                    var text = new byte[(int)read(signature, null, default).Value];
                    fixed (byte* data = text) read(signature, data, new CULong((uint)text.Length));
                    return Encoding.ASCII.GetString(text).TrimEnd('\0');
                }
            }
        }
        return found;
    }

    private unsafe delegate CULong ReadAscii(nint signature, byte* buffer, CULong length);

    /// <summary>Checks all signatures, in the order of signing. This can take a moment for a large file, and uses no network.</summary>
    public IReadOnlyList<SignatureReport> CheckSignatures() =>
        [.. _signatures.Value.OrderBy(s => s.Range.Length == 4 ? (long)s.Range[2] + s.Range[3] : 0).Select(s => SignatureChecker.Check(_bytes, s))];

    /// <summary>Someone who signed this PDF allows no changes after that.</summary>
    public bool ForbidsChanges => _signatures.Value.Any(s => s.Permission == 1);

    /// <summary>Why this PDF cannot be signed with a certificate, or null when it can.</summary>
    public string? SigningObstacle =>
        IsEncrypted ? "This PDF is protected, and Paperwright cannot add a certificate signature to protected PDFs."
        : HasUnsupportedForm ? "This form uses a format (XFA) that cannot be signed here."
        : ForbidsChanges ? "Someone who signed this PDF allows no changes after that. Another signature would break theirs."
        : null;

    /// <summary>The empty signature fields. Those with special rules are left out, as Paperwright does not know them.</summary>
    public IReadOnlyList<EmptySignatureField> EmptySignatureFields()
    {
        try
        {
            var objects = new PdfObjects(_bytes);
            return [.. SignatureFields.Read(objects, objects.ReadPages()).Where(f => f.Value is null && !f.HasRules && f.Page >= 0)
                .GroupBy(f => f.Name).Where(g => g.Count() == 1).Select(g => new EmptySignatureField(g.Key, g.First().Page))];
        }
        catch (Exception e) when (IsUnusual(e)) { return []; }
    }

    /// <summary>What a visible signature says.</summary>
    public static StampText SignatureText(string name, DateTimeOffset time)
    {
        var lines = new List<string> { "Digitally signed by" };
        if (StampText.Clean(name, out _).Trim() is { Length: > 0 } known) lines.Add(known.ReplaceLineEndings(" "));
        lines.Add(time.ToString("yyyy-MM-dd HH:mm zzz", System.Globalization.CultureInfo.InvariantCulture));
        return new StampText(string.Join('\n', lines), new Ink(31, 75, 95));
    }

    /// <summary>Returns a new PDF: this one with a certificate signature added at its end.</summary>
    public async Task<byte[]> SignAsync(SigningIdentity identity, SigningOptions options)
    {
        if (SigningObstacle is { } obstacle) throw new PdfException(obstacle);
        var now = DateTimeOffset.Now;
        if (now > identity.Certificate.NotAfter) throw new PdfException($"This certificate expired on {identity.Certificate.NotAfter:d}, so it can no longer be used to sign.");
        if (now < identity.Certificate.NotBefore) throw new PdfException($"This certificate is not valid before {identity.Certificate.NotBefore:g}. Is the clock of this computer right?");

        if (PrepareSignature(identity, options, now) is not { } prepared)
        {
            // PDFium can store a damaged file in a plain way, but not without breaking older signatures.
            if (HasDigitalSignature) throw new PdfException("This PDF is built in an unusual way, and another signature could break the one that is there. Nothing was saved.");
            using var plain = new PdfFile(ToPlain());
            if (!LooksTheSame(plain, null) || plain.PrepareSignature(identity, options, now) is not { } repaired)
                throw new PdfException("This PDF is too damaged to sign.");
            prepared = repaired;
        }
        prepared.Insert(await CreateSignatureAsync(identity, prepared.Signed, options.TimeService).ConfigureAwait(false));

        using var check = Reopen(prepared.File);
        if (check is null || check.CheckSignatures() is not [.., { State: SignatureState.Intact, Later: LaterChange.None } last] || last.Thumbprint != identity.Certificate.Thumbprint
            || check._signatures.Value.Count != _signatures.Value.Count + 1 || !LooksTheSame(check, options))
            throw new PdfException("The signature could not be added without changing something else in this PDF, so nothing was saved.");
        return prepared.File;
    }

    private static PdfFile? Reopen(byte[] bytes)
    {
        try { return new PdfFile(bytes); }
        catch (Exception e) when (e is PdfException or PdfPasswordException) { return null; }
    }

    private PreparedSignature? PrepareSignature(SigningIdentity identity, SigningOptions options, DateTimeOffset now)
    {
        var text = SignatureText(identity.Name, now);
        var place = options.Field is { } field ? PlaceIn(field, text) : options.Place is { } chosen ? (chosen with { Content = text, Width = chosen.Height * text.AspectRatio }).KeepInside(Pages[chosen.Page]) : null;
        Drawing? look = place is null ? null : Prepare([place], out _)[place.Page][0];
        // Readers stretch the picture of a field to the whole field, so it has to be as large as that.
        if (look is { } drawing && options.Field is { } used && BoxOf(used) is { } whole) look = drawing with { Bounds = ToPdf(used.Page, whole) };
        var room = 4000 + identity.Certificate.RawData.Length + identity.Issuers.Sum(i => i.RawData.Length) + (options.TimeService is null ? 0 : TimeService.Room);
        return PdfAppender.PrepareSignature(_bytes, Pages.Count, new SignatureRequest(identity.Name, options.Reason.Trim(), now, options.Field?.Name, place?.Page ?? 0, look, room));
    }

    /// <summary>As large as fits in the field, from its left side.</summary>
    private Placement? PlaceIn(EmptySignatureField field, StampText text)
    {
        if (BoxOf(field) is not { Width: > 1, Height: > 1 } box) return null; // An invisible field.
        const double margin = 1, largest = 12;
        var height = Math.Min(text.HeightAt(largest), Math.Min(box.Height - margin, (box.Width - margin) / text.AspectRatio));
        return new Placement(Guid.NewGuid(), field.Page, box.X + margin / 2, box.CentreY - height / 2, height * text.AspectRatio, height, text);
    }

    private Box? BoxOf(EmptySignatureField field)
    {
        try
        {
            var objects = new PdfObjects(_bytes);
            var found = SignatureFields.Read(objects, objects.ReadPages()).Single(f => f.Name == field.Name && f.Value is null);
            if (found.Widget is not { } widget || !objects.Dictionary(Raw.From(widget.ToString())).TryGetValue("Rect", out var rect)) return null;
            var corners = objects.Array(rect).Select(r => double.Parse((objects.Resolve(r) ?? throw new FormatException("Not a number.")).Span, System.Globalization.CultureInfo.InvariantCulture)).ToList();
            lock (Pdfium.Gate)
            {
                ObjectDisposedException.ThrowIf(_document == 0, this);
                var page = Pdfium.FPDF_LoadPage(_document, field.Page);
                if (page == 0) return null;
                var (x1, y1) = FromPdf(page, Pages[field.Page], corners[0], corners[1]);
                var (x2, y2) = FromPdf(page, Pages[field.Page], corners[2], corners[3]);
                Pdfium.FPDF_ClosePage(page);
                return Box.Between(x1, y1, x2, y2);
            }
        }
        catch (Exception e) when (IsUnusual(e)) { return null; }
    }

    /// <summary>Compares the pages, up to 20 of them, apart from where the signature is shown.</summary>
    private bool LooksTheSame(PdfFile other, SigningOptions? options)
    {
        if (!other.Pages.SequenceEqual(Pages)) return false;
        const int pagesToCompare = 20;
        var step = Math.Max(1, (double)Pages.Count / pagesToCompare);
        var pages = new SortedSet<int>();
        for (double i = 0; i < Pages.Count; i += step) pages.Add((int)i);
        var shownOn = options?.Field?.Page ?? options?.Place?.Page;
        if (shownOn is { } own) pages.Add(own);
        foreach (var page in pages)
        {
            var added = new List<Pdfium.Rect>();
            if (page == shownOn)
            {
                // The last one was added last. A field that was there is found by its place.
                var box = options!.Field is { } field ? BoxOf(field) : null;
                if (box is { } place) added.Add(ToPdf(page, place));
                else if (options.Place is { } chosen) added.Add(ToPdf(page, new Box(0, chosen.Y - 1, Pages[page].Width, chosen.Height + 2)));
            }
            if (LooksDifferent(other, page, added, [])) return false;
        }
        return true;
    }

    private Pdfium.Rect ToPdf(int number, Box box)
    {
        lock (Pdfium.Gate)
        {
            var page = Pdfium.FPDF_LoadPage(_document, number);
            var (x1, y1) = ToPdf(page, Pages[number], box.X, box.Y);
            var (x2, y2) = ToPdf(page, Pages[number], box.Right, box.Bottom);
            Pdfium.FPDF_ClosePage(page);
            return new Pdfium.Rect { Left = (float)Math.Min(x1, x2), Bottom = (float)Math.Min(y1, y2), Right = (float)Math.Max(x1, x2), Top = (float)Math.Max(y1, y2) };
        }
    }

    /// <summary>The signature itself, in the form that the European standard for PDFs (PAdES) asks for.</summary>
    private static async Task<byte[]> CreateSignatureAsync(SigningIdentity identity, byte[] signed, Uri? timeService)
    {
        var message = new SignedCms(new ContentInfo(signed), true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, identity.Certificate, identity.Key)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), // SHA-256
            IncludeOption = System.Security.Cryptography.X509Certificates.X509IncludeOption.EndCertOnly,
        };
        foreach (var issuer in identity.Issuers) signer.Certificates.Add(issuer);
        // Which certificate this is, so that nobody can put another one in its place.
        var own = new AsnWriter(AsnEncodingRules.DER);
        using (own.PushSequence())
        using (own.PushSequence())
        using (own.PushSequence())
            own.WriteOctetString(SHA256.HashData(identity.Certificate.RawData));
        signer.SignedAttributes.Add(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), own.Encode()));
        try { message.ComputeSignature(signer, true); }
        catch (CryptographicException e) { throw new PdfException($"The certificate could not be used to sign: {e.Message}"); }
        if (timeService is not null) await TimeService.ConfirmAsync(message.SignerInfos[0], timeService).ConfigureAwait(false);
        return message.Encode();
    }
}
