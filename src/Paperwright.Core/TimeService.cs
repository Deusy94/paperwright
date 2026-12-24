using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;

namespace Paperwright.Core;

/// <summary>
/// Asks an online service to confirm when something was signed (RFC 3161). This is the only thing in Paperwright that uses the
/// network, and only when the user asks for it. The service gets a fingerprint of the signature, not the PDF or a name.
/// </summary>
internal static class TimeService
{
    /// <summary>More than such confirmations usually take, with the certificates of the service.</summary>
    public const int Room = 16_000;
    private const int LargestAnswer = 1 << 20;

    public static async Task ConfirmAsync(SignerInfo signer, Uri address)
    {
        var request = Rfc3161TimestampRequest.CreateFromSignerInfo(signer, HashAlgorithmName.SHA256, nonce: RandomNumberGenerator.GetBytes(8), requestSignerCertificates: true);
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = LargestAnswer };
            using var question = new ByteArrayContent(request.Encode());
            question.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");
            using var answer = await client.PostAsync(address, question).ConfigureAwait(false);
            if (!answer.IsSuccessStatusCode) throw Failure($"It answered with error {(int)answer.StatusCode}.");
            var token = request.ProcessResponse(await answer.Content.ReadAsByteArrayAsync().ConfigureAwait(false), out _);
            signer.AddUnsignedAttribute(new AsnEncodedData(new Oid(SignatureChecker.TimeStampAttribute), token.AsSignedCms().Encode()));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw Failure("It could not be reached."); }
        catch (CryptographicException) { throw Failure("Its answer could not be used."); }
    }

    private static PdfException Failure(string reason) =>
        new($"The time service did not confirm the time, so nothing was saved. {reason} Try again later, or sign without it.");
}
