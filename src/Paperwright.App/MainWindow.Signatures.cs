using Avalonia.Media;
using Avalonia.Platform.Storage;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Signing with a certificate, and what is known about the signatures of the open PDF.</summary>
public partial class MainWindow
{
    private readonly CertificateList _certificates;
    private IReadOnlyList<SignatureReport> _signatures = [];

    private void AttachSignatures()
    {
        CertificateButton.Click += async (_, _) => await SignWithCertificateAsync();
        SignaturesButton.Click += async (_, _) => await ShowSignaturesAsync();
        NoticeDetails.Click += async (_, _) => await ShowSignaturesAsync();
    }

    public async Task SignWithCertificateAsync()
    {
        Document.FinishEditing();
        Document.StopPlacing();
        if (Document.Session is not { } session || _saving) return;
        if (session.Pdf.SigningObstacle is { } obstacle)
        {
            await MessageDialog.ShowAsync(this, "This PDF cannot be signed with a certificate", obstacle);
            return;
        }
        // Once pages have moved, a field is no longer where the file says.
        IReadOnlyList<EmptySignatureField> fields = session.IsArranged ? [] : await Task.Run(session.Pdf.EmptySignatureFields);
        if (await new SignDialog(_certificates, _preferences, fields).ShowDialog<SignChoice?>(this) is not { } choice) return;
        using var identity = choice.Identity;
        var options = choice.Options;
        if (choice.AskForPlace)
        {
            const double size = 9;
            var text = PdfFile.SignatureText(identity.Name, DateTimeOffset.Now);
            if (await Document.AskForPlaceAsync(new PlacingItem(text, text.HeightAt(size) * text.AspectRatio, "your signature")) is not { } place || Document.Session != session) return;
            options = options with { Place = place };
        }
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the signed PDF",
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(Path.GetDirectoryName(session.OutputPath ?? session.SourcePath)!),
            SuggestedFileName = session.SignedName,
            DefaultExtension = "pdf",
            FileTypeChoices = [PdfType],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is { } path) await SignToAsync(path, identity, options);
    }

    /// <summary>Saves a signed copy and shows it instead, as only that is what was signed.</summary>
    /// <returns>True when it was signed.</returns>
    public async Task<bool> SignToAsync(string path, SigningIdentity identity, SigningOptions options)
    {
        if (_saving || Document.Session is not { } session) return false;
        _saving = true;
        UpdateState();
        var changed = false; // A time service may take a while to answer.
        void Note() => changed = true;
        session.Changed += Note;
        StatusText.Text = options.TimeService is null ? "Signing…" : "Signing, and asking for the time to be confirmed…";
        try { await session.SignAsync(path, identity, options); }
        catch (Exception e) when (e is PdfException or IOException or UnauthorizedAccessException)
        {
            await MessageDialog.ShowAsync(this, "The PDF was not signed", e.Message);
            return false;
        }
        finally
        {
            session.Changed -= Note;
            _saving = false;
            UpdateState();
        }
        if (Document.Session != session) return true;
        if (changed) await OpenDocumentAsync(path); // Asks what to do with those changes.
        else await ShowDocumentAsync(path);
        return true;
    }

    /// <summary>Checks the signatures of the PDF that was just opened, and says what came out.</summary>
    /// <param name="mayTell">Whether there is nothing more important to say.</param>
    private async Task CheckSignaturesAsync(SigningSession session, bool mayTell)
    {
        _signatures = [];
        SignaturesButton.IsVisible = false;
        if (!session.Pdf.HasDigitalSignature) return;
        var reports = await Task.Run(session.Pdf.CheckSignatures);
        if (Document.Session != session) return;
        _signatures = reports;
        SignaturesButton.IsVisible = true;
        if (!mayTell || session.IsDirty) return;
        var (text, isGood) = SignaturesWindow.Summary(reports, OwnThumbprints());
        ShowNotice(text);
        Notice.Background = Brush.Parse(isGood switch { true => "#E4F1E9", null => NoticeColour, false => "#FBE4E1" });
        NoticeDetails.IsVisible = true;
    }

    private HashSet<string> OwnThumbprints() => [.. _certificates.Items.Select(i => i.Thumbprint)];

    private async Task ShowSignaturesAsync()
    {
        if (_signatures.Count == 0) return;
        await new SignaturesWindow(_signatures, OwnThumbprints()).ShowDialog(this);
    }

    /// <summary>Says once what a change means for the signatures that are there.</summary>
    private static string? EffectOfChange(SigningSession session)
    {
        if (!session.Pdf.HasDigitalSignature) return session.IsArranged && session.Pdf.IsEncrypted
            ? "With its pages changed, the PDF you save will no longer be protected by a password or by its author's limits." : null;
        if (session.IsArranged) return "With its pages changed, the certificate signature in this PDF will no longer be valid.";
        return session.Pdf.ForbidsChanges ? "Whoever signed this PDF allows no changes. If you save it with yours, programs will say that the signature is not valid."
            : "This PDF is signed. If you save it with your changes, the signature stays, but programs will say that something was added after it.";
    }
}
