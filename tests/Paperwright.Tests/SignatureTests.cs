using System.Formats.Asn1;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Paperwright.Core;
using SkiaSharp;

namespace Paperwright.Tests;

/// <summary>Certificate signatures: adding them, checking them, and the certificates themselves.</summary>
public sealed class SignatureTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("paperwright").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>Making a key takes a moment, so all tests share these.</summary>
    internal static readonly byte[] Ada = SigningIdentity.CreateSelfSigned("Ada Rossi", "secret"), Bruno = SigningIdentity.CreateSelfSigned("Bruno Niccolò", "secret");

    private static SigningIdentity Open(byte[] file) => SigningIdentity.Read(file, "secret");

    private static async Task<byte[]> Sign(byte[] pdf, SigningOptions? options = null, byte[]? identity = null)
    {
        using var file = new PdfFile(pdf);
        using var signer = Open(identity ?? Ada);
        return await file.SignAsync(signer, options ?? new SigningOptions());
    }

    private static IReadOnlyList<SignatureReport> Check(byte[] pdf)
    {
        using var file = new PdfFile(pdf);
        return file.CheckSignatures();
    }

    private static Placement Seal(int page, double x, double y)
    {
        var text = PdfFile.SignatureText("Ada Rossi", DateTimeOffset.Now);
        var height = text.HeightAt(9);
        return new Placement(Guid.NewGuid(), page, x, y, height * text.AspectRatio, height, text);
    }

    /// <summary>Set PAPERWRIGHT_SIGNED to a folder to keep the signed files, for a check with other programs.</summary>
    private static void Keep(string name, byte[] pdf)
    {
        if (Environment.GetEnvironmentVariable("PAPERWRIGHT_SIGNED") is { } folder) File.WriteAllBytes(Path.Combine(folder, name), pdf);
    }

    [Theory]
    [InlineData("contract.pdf")]
    [InlineData("compressed.pdf")]
    [InlineData("linearized.pdf")]
    [InlineData("rotated.pdf")]
    [InlineData("cropped.pdf")]
    [InlineData("form.pdf")]
    [InlineData("fields.pdf")]
    [InlineData("inherited-fonts.pdf")]
    [InlineData("open-state.pdf")]
    [InlineData("broken-xref.pdf")]
    public async Task A_signature_is_intact_and_nothing_else_changes(string name)
    {
        var original = Samples.Bytes(name);
        var hidden = await Sign(original, new SigningOptions { Reason = "I agree (perché sì)" });
        var visible = await Sign(original, new SigningOptions { Place = Seal(0, 40, 60) });
        Keep("hidden-" + name, hidden);
        Keep("visible-" + name, visible);
        if (name != "broken-xref.pdf") Assert.True(hidden.AsSpan().StartsWith(original)); // Everything comes after the original.

        var report = Assert.Single(Check(hidden));
        Assert.Equal((SignatureState.Intact, LaterChange.None, "Ada Rossi", "I agree (perché sì)"), (report.State, report.Later, report.Signer, report.Reason));
        Assert.True(report is { IsSelfSigned: true, IsTrusted: false, WasExpired: false, IsWeak: false, Proof: TimeProof.Claimed });
        Assert.InRange(report.Time!.Value, DateTimeOffset.Now.AddMinutes(-2), DateTimeOffset.Now);
        Assert.Equal(SignatureState.Intact, Assert.Single(Check(visible)).State);

        using PdfFile before = new(original), after = new(hidden), shown = new(visible);
        Assert.True(after.HasDigitalSignature);
        using SKBitmap first = Samples.Render(before, 0), second = Samples.Render(after, 0), third = Samples.Render(shown, 0);
        Assert.Equal(0, Samples.DifferencesOutside(first, second, default));
        Assert.True(Samples.DifferencesOutside(first, third, default) > 100);
        Assert.Equal(0, Samples.DifferencesOutside(first, third, new SKRectI(38, 58, 200, 95)));
    }

    [Fact]
    public async Task Any_changed_byte_is_noticed()
    {
        var signed = await Sign(Samples.Bytes("contract.pdf"));
        var text = Encoding.Latin1.GetString(signed);
        foreach (var at in (int[])[100, 1500, text.LastIndexOf("/M(D:", StringComparison.Ordinal) + 8, signed.Length - 20])
        {
            var changed = (byte[])signed.Clone();
            changed[at] ^= 1;
            PdfFile file;
            try { file = new PdfFile(changed); } catch (PdfException) { continue; }
            using (file) Assert.DoesNotContain(file.CheckSignatures(), r => r.State == SignatureState.Intact);
        }
        // In the signature itself.
        var contents = text.LastIndexOf("/Contents<", StringComparison.Ordinal) + 10;
        var damaged = (byte[])signed.Clone();
        damaged[contents + 3000] = damaged[contents + 3000] == '1' ? (byte)'2' : (byte)'1';
        Assert.DoesNotContain(Check(damaged), r => r.State == SignatureState.Intact);
    }

    [Fact]
    public async Task A_gap_larger_than_the_signature_is_noticed()
    {
        var signed = await Sign(Samples.Bytes("contract.pdf"));
        var text = Encoding.Latin1.GetString(signed);
        // The signature moves, and the room that it leaves in the gap could hold anything.
        var start = text.LastIndexOf("/Contents<", StringComparison.Ordinal) + 9;
        var end = text.IndexOf('>', start) + 1;
        var moved = text[..(end - 20)] + ">/Extra(something..)" + text[end..];
        Assert.Equal(text.Length, moved.Length);
        Assert.Equal(SignatureState.Broken, Assert.Single(Check(Encoding.Latin1.GetBytes(moved))).State);
    }

    [Theory]
    [InlineData("contract.pdf")]
    [InlineData("compressed.pdf")]
    [InlineData("form.pdf")]
    public async Task A_second_signature_leaves_the_first_intact(string name)
    {
        var once = await Sign(Samples.Bytes(name), new SigningOptions { Place = Seal(0, 40, 60) });
        var twice = await Sign(once, new SigningOptions { Place = Seal(0, 240, 60) }, Bruno);
        var thrice = await Sign(twice, null, Ada);
        Keep("thrice-" + name, thrice);
        Assert.True(thrice.AsSpan().StartsWith(once));
        Assert.Equal([("Ada Rossi", LaterChange.Signatures), ("Bruno Niccolò", LaterChange.Signatures), ("Ada Rossi", LaterChange.None)], Check(thrice).Select(r => (r.Signer, r.Later)));
        Assert.All(Check(thrice), r => Assert.Equal(SignatureState.Intact, r.State));
    }

    [Fact]
    public async Task A_later_change_is_told_apart_from_a_signature()
    {
        var signed = await Sign(Samples.Bytes("contract.pdf"));
        using var file = new PdfFile(signed);
        var changed = file.Compose([new Placement(Guid.NewGuid(), 1, 100, 100, 80, 40, Samples.Quarters())]);
        Keep("changed-contract.pdf", changed);
        var report = Assert.Single(Check(changed));
        Assert.Equal((SignatureState.Intact, LaterChange.Other), (report.State, report.Later));

        // A signature on top does not hide it.
        var again = Check(await Sign(changed, null, Bruno));
        Assert.Equal([LaterChange.Other, LaterChange.None], again.Select(r => r.Later));

        // A comment counts too.
        var noted = file.Compose([new Placement(Guid.NewGuid(), 0, 30, 40, StampNote.Size, StampNote.Size, new StampNote("Hm", "Eve", DateTimeOffset.Now))]);
        Assert.Equal(LaterChange.Other, Assert.Single(Check(noted)).Later);
    }

    [Fact]
    public async Task Something_that_was_missing_and_turns_up_later_is_a_change()
    {
        // The page refers to an object that is not there yet, which readers ignore.
        var builder = new StringBuilder("%PDF-1.7\n");
        var places = new List<int>();
        foreach (var value in (string[])["<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Count 1/Kids[3 0 R]>>", "<</Type/Page/Parent 2 0 R/MediaBox[0 0 300 300]/Contents[900 0 R]>>"])
        {
            places.Add(builder.Length);
            builder.Append($"{places.Count} 0 obj\n{value}\nendobj\n");
        }
        var start = builder.Length;
        builder.Append("xref\n0 4\n0000000000 65535 f \n" + string.Concat(places.Select(p => $"{p:D10} 00000 n \n")) + $"trailer\n<</Size 4/Root 1 0 R>>\nstartxref\n{start}\n%%EOF\n");
        var signed = await Sign(Encoding.Latin1.GetBytes(builder.ToString()));
        Assert.Equal(LaterChange.None, Assert.Single(Check(signed)).Later);

        var text = Encoding.Latin1.GetString(signed);
        var previous = text[(text.LastIndexOf("startxref", StringComparison.Ordinal) + 10)..].Split('\n')[0];
        var at = text.Length;
        text += "900 0 obj\n<</Length 24>>\nstream\n1 0 0 rg 0 0 99 99 re f \nendstream\nendobj\n";
        text += $"xref\n900 1\n{at:D10} 00000 n \ntrailer\n<</Size 901/Root 1 0 R/Prev {previous}>>\nstartxref\n{text.Length}\n%%EOF\n";
        var report = Assert.Single(Check(Encoding.Latin1.GetBytes(text)));
        Assert.Equal((SignatureState.Intact, LaterChange.Other), (report.State, report.Later));
    }

    [Fact]
    public async Task An_empty_signature_field_can_be_used()
    {
        var original = Encoding.Latin1.GetString(Samples.Bytes("contract.pdf"));
        var root = System.Text.RegularExpressions.Regex.Match(original, @"/Root (\d+) 0 R").Groups[1].Value;
        var objects = new PdfObjects(Encoding.Latin1.GetBytes(original));
        var page = objects.ReadPages()[1];
        string Write(Dictionary<string, Raw> values) => string.Concat(values.Select(v => PdfObjects.EncodeName(v.Key) + " " + Encoding.Latin1.GetString(v.Value.Span)));
        var number = objects.NextNumber;
        List<(int Number, string Value)> added =
        [
            (int.Parse(root), $"<<{Write(objects.Dictionary(objects.Trailer["Root"]))}/AcroForm<</Fields[{number} 0 R]>>>>"),
            (page.Id.Number, $"<<{Write(page.Values)}/Annots[{number} 0 R]>>"),
            (number, "<</Type/Annot/Subtype/Widget/FT/Sig/T(Sign here)/F 4/Rect[100 100 280 140]>>"),
        ];
        var text = new StringBuilder(original);
        var index = new StringBuilder("xref\n");
        foreach (var (id, value) in added)
        {
            index.Append($"{id} 1\n{text.Length:D10} 00000 n \n");
            text.Append($"{id} 0 obj\n{value}\nendobj\n");
        }
        var start = text.Length;
        text.Append($"{index}trailer\n<</Size {number + 1}/Root {root} 0 R/Prev {objects.IndexStart}>>\nstartxref\n{start}\n%%EOF\n");
        var pdf = Encoding.Latin1.GetBytes(text.ToString());

        using var file = new PdfFile(pdf);
        Assert.False(file.HasDigitalSignature); // The field alone is no signature.
        var field = Assert.Single(file.EmptySignatureFields());
        Assert.Equal(("Sign here", 1), (field.Name, field.Page));
        var signed = await Sign(pdf, new SigningOptions { Field = field });
        Keep("field.pdf", signed);
        Assert.Equal((SignatureState.Intact, 1), Check(signed) is [var only] ? (only.State, only.Page) : default);
        using var after = new PdfFile(signed);
        Assert.Empty(after.EmptySignatureFields());
        using SKBitmap a = Samples.Render(file, 1), b = Samples.Render(after, 1);
        Assert.True(Samples.DifferencesOutside(a, b, default) > 100);
        var height = (int)file.Pages[1].Height;
        Assert.Equal(0, Samples.DifferencesOutside(a, b, new SKRectI(99, height - 141, 281, height - 99)));

        // The letters keep their shape: 34 points for three lines, which are as wide as the longest.
        var right = Enumerable.Range(0, b.Width).Last(x => Enumerable.Range(height - 140, 39).Any(y => a.GetPixel(x, y) != b.GetPixel(x, y)));
        Assert.InRange(right, 220, 250);

        // Signing an empty field does not count as a change for someone who signed before.
        var first = await Sign(pdf);
        Assert.Equal([LaterChange.Signatures, LaterChange.None], Check(await Sign(first, new SigningOptions { Field = field }, Bruno)).Select(r => r.Later));
    }

    [Fact]
    public async Task Protected_files_are_refused()
    {
        using var file = new PdfFile(Samples.Bytes("restricted.pdf"));
        Assert.NotNull(file.SigningObstacle);
        using var signer = Open(Ada);
        await Assert.ThrowsAsync<PdfException>(() => file.SignAsync(signer, new SigningOptions()));
    }

    [Fact]
    public async Task A_document_with_changes_is_signed_as_it_is_on_the_screen()
    {
        using var session = new SigningSession(Samples.Path("contract.pdf"));
        session.Add(new Placement(Guid.NewGuid(), 0, 100, 100, 80, 40, Samples.Quarters()));
        session.RemovePages(new HashSet<int> { 1 });
        var path = Path.Combine(_folder, "signed.pdf");
        using var signer = Open(Ada);
        await session.SignAsync(path, signer, new SigningOptions());
        using var signed = new PdfFile(File.ReadAllBytes(path));
        Assert.Equal(2, signed.Pages.Count);
        Assert.Equal((SignatureState.Intact, LaterChange.None), signed.CheckSignatures() is [var only] ? (only.State, only.Later) : default);
        using var picture = Samples.Render(signed, 0);
        Assert.Equal(SKColors.Red, picture.GetPixel(110, 105));
    }

    // ---- Certificates

    [Fact]
    public void Certificates_are_kept_without_their_password()
    {
        var folder = Path.Combine(_folder, "certificates");
        var list = new CertificateList(folder);
        Assert.Empty(list.Items);
        var made = list.Create("Ada Rossi", "correct horse");
        Assert.True(made.IsSelfSigned);

        var file = Path.Combine(_folder, "bruno.p12");
        File.WriteAllBytes(file, Bruno);
        using (var identity = Open(Bruno))
        {
            var own = list.Add(file, identity);
            Assert.Equal(own.Name, list.Add(file, identity).Name);
        }

        list = new CertificateList(folder);
        Assert.Equal(["Bruno Niccolò", "Ada Rossi"], list.Items.Select(i => i.Name));
        list.Used(list.Items[1]);
        Assert.Equal("Ada Rossi", list.Items[0].Name);
        Assert.Throws<PdfPasswordException>(() => list.Open(list.Items[0], "wrong"));
        Assert.Throws<PdfPasswordException>(() => list.Open(list.Items[0], ""));
        using (var identity = list.Open(list.Items[0], "correct horse")) Assert.Equal("Ada Rossi", identity.Name);
        Assert.DoesNotContain(Directory.GetFiles(folder), f => File.ReadAllText(f).Contains("correct horse"));

        foreach (var item in list.Items) list.Remove(item);
        Assert.Empty(list.Items);
        Assert.True(File.Exists(file)); // It belongs to the user.
        Assert.Equal(["certificates.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public void Files_that_are_no_certificate_are_refused_clearly()
    {
        Assert.Throws<PdfException>(() => SigningIdentity.Read(Samples.Bytes("contract.pdf"), ""));
        using var signer = Open(Ada);
        var withoutKey = new X509Certificate2Collection(X509CertificateLoader.LoadCertificate(signer.Certificate.RawData)).Export(X509ContentType.Pkcs12, "secret")!;
        Assert.Contains("private key", Assert.Throws<PdfException>(() => Open(withoutKey)).Message);
    }

    /// <summary>A certificate from an issuer, with an elliptic key, as many smart cards and providers have.</summary>
    [Fact]
    public async Task An_issued_certificate_takes_its_issuer_along()
    {
        using var root = Issue("Test Root", null, true, out _);
        using var middle = Issue("Test Issuer", root, true, out _);
        using var leaf = Issue("Carla Verdi", middle, false, out _);
        var file = new X509Certificate2Collection { leaf, X509CertificateLoader.LoadCertificate(middle.RawData), X509CertificateLoader.LoadCertificate(root.RawData) }.Export(X509ContentType.Pkcs12, "secret")!;
        using (var identity = Open(file)) Assert.Equal(["Test Issuer", "Test Root"], identity.Issuers.Select(Certificates.NameOf));
        var signed = await Sign(Samples.Bytes("contract.pdf"), null, file);
        Keep("issued.pdf", signed);
        var report = Assert.Single(Check(signed));
        Assert.Equal((SignatureState.Intact, "Carla Verdi", "Test Issuer", false, false), (report.State, report.Signer, report.Issuer, report.IsSelfSigned, report.IsTrusted));
    }

    [Fact]
    public async Task An_expired_certificate_cannot_sign()
    {
        using var old = Issue("Old", null, false, out _, DateTimeOffset.UtcNow.AddDays(-1));
        var file = old.Export(X509ContentType.Pkcs12, "secret");
        Assert.Contains("expired", (await Assert.ThrowsAsync<PdfException>(() => Sign(Samples.Bytes("contract.pdf"), null, file))).Message);
    }

    private static X509Certificate2 Issue(string name, X509Certificate2? issuer, bool isIssuer, out ECDsa key, DateTimeOffset? until = null, string? use = null)
    {
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isIssuer, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(isIssuer ? X509KeyUsageFlags.KeyCertSign : X509KeyUsageFlags.DigitalSignature, true));
        if (use is not null) request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(use)], true));
        DateTimeOffset from = DateTimeOffset.UtcNow.AddYears(-3), to = until ?? DateTimeOffset.UtcNow.AddYears(3);
        if (issuer is null) return request.CreateSelfSigned(from, to);
        using var certificate = request.Create(issuer, from, until ?? issuer.NotAfter, RandomNumberGenerator.GetBytes(8));
        return certificate.CopyWithPrivateKey(key);
    }

    // ---- The time

    [Fact]
    public async Task A_time_service_confirms_the_time()
    {
        var time = new DateTimeOffset(2026, 12, 24, 9, 30, 0, TimeSpan.Zero);
        using var service = new FakeTimeService(time);
        var signed = await Sign(Samples.Bytes("contract.pdf"), new SigningOptions { TimeService = service.Address });
        Keep("stamped.pdf", signed);
        var report = Assert.Single(Check(signed));
        Assert.Equal((SignatureState.Intact, time, "Test Time", TimeProof.Stamped), (report.State, report.Time!.Value, report.TimeService, report.Proof));

        // It learns nothing about the document or the signer.
        Assert.True(service.Question.Length < 100);
        Assert.DoesNotContain("Ada", Encoding.Latin1.GetString(service.Question));
    }

    [Fact]
    public async Task Without_an_answer_nothing_is_signed()
    {
        using var service = new FakeTimeService(DateTimeOffset.UtcNow) { IsBroken = true };
        Assert.Contains("time service", (await Assert.ThrowsAsync<PdfException>(() => Sign(Samples.Bytes("contract.pdf"), new SigningOptions { TimeService = service.Address }))).Message);
    }

    /// <summary>Answers on this computer the way a time service does online.</summary>
    internal sealed class FakeTimeService : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate = Issue("Test Time", null, false, out _, use: "1.3.6.1.5.5.7.3.8");
        private readonly DateTimeOffset _time;

        public Uri Address { get; }
        public byte[] Question { get; private set; } = [];
        public bool IsBroken { get; init; }

        public FakeTimeService(DateTimeOffset time)
        {
            _time = time;
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _ = AnswerAsync();
        }

        private async Task AnswerAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var received = new List<byte>();
            var buffer = new byte[4096];
            while (true)
            {
                received.AddRange(buffer.AsSpan(0, await stream.ReadAsync(buffer)));
                var text = Encoding.Latin1.GetString([.. received]);
                var body = text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                if (body < 4) continue;
                var length = int.Parse(System.Text.RegularExpressions.Regex.Match(text, @"Content-Length: (\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value);
                if (received.Count < body + length) continue;
                Question = [.. received.Skip(body)];
                break;
            }
            var answer = IsBroken ? "Sorry"u8.ToArray() : Answer();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/timestamp-reply\r\nContent-Length: {answer.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(answer);
        }

        private byte[] Answer()
        {
            Assert.True(Rfc3161TimestampRequest.TryDecode(Question, out var request, out _));
            var info = new Rfc3161TimestampTokenInfo(new Oid("1.2.3.4"), request.HashAlgorithmId, request.GetMessageHash(), new byte[] { 7 }, _time, nonce: request.GetNonce());
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, _certificate) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.EndCertOnly };
            var own = new AsnWriter(AsnEncodingRules.DER);
            using (own.PushSequence())
            using (own.PushSequence())
            using (own.PushSequence())
                own.WriteOctetString(SHA256.HashData(_certificate.RawData));
            signer.SignedAttributes.Add(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), own.Encode()));
            var token = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), info.Encode()));
            token.ComputeSignature(signer);
            var answer = new AsnWriter(AsnEncodingRules.DER);
            using (answer.PushSequence())
            {
                using (answer.PushSequence()) answer.WriteInteger(0); // Granted.
                answer.WriteEncodedValue(token.Encode());
            }
            return answer.Encode();
        }

        public void Dispose()
        {
            _listener.Dispose();
            _certificate.Dispose();
        }
    }
}
