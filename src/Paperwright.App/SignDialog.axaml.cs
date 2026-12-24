using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>What the user chose in <see cref="SignDialog"/>. Whoever receives it closes the identity.</summary>
/// <param name="AskForPlace">Whether the user will click where the signature is shown.</param>
public sealed record SignChoice(SigningIdentity Identity, SigningOptions Options, bool AskForPlace);

/// <summary>Asks which certificate to sign with, and how.</summary>
public partial class SignDialog : Window
{
    private static readonly FilePickerFileType CertificateType = new("Certificate files") { Patterns = ["*.p12", "*.pfx"], MimeTypes = ["application/x-pkcs12"] };

    /// <summary>An entry of the list. A file that was just chosen is not known yet, as its password is still needed.</summary>
    private sealed record Entry(KnownCertificate? Known, string? File)
    {
        public override string ToString() => Known is null ? Path.GetFileName(File)! : Known.IsSelfSigned ? $"{Known.Name} (made by yourself)" : $"{Known.Name} (issued by {Known.Issuer})";
    }

    private sealed record Spot(string Text, bool Ask, EmptySignatureField? Field)
    {
        public override string ToString() => Text;
    }

    private readonly CertificateList _certificates;
    private readonly Preferences _preferences;
    private string? _file;

    public SignDialog(CertificateList certificates, Preferences preferences, IReadOnlyList<EmptySignatureField> fields)
    {
        _certificates = certificates;
        _preferences = preferences;
        InitializeComponent();
        // A field that is there for it is most likely what the author wants.
        Where.ItemsSource = (List<Spot>)
        [
            .. fields.Select(f => new Spot($"In the field “{f.Name}” on page {f.Page + 1}", false, f)),
            new("Show my name and the time where I click", true, null),
            new("Show nothing", false, null),
        ];
        Where.SelectedIndex = 0;
        ConfirmTime.IsChecked = preferences.ConfirmsTime;
        AddressBox.Text = preferences.TimeService;
        ConfirmTime.IsCheckedChanged += (_, _) => AddressBox.IsVisible = ConfirmTime.IsChecked == true;
        AddressBox.IsVisible = preferences.ConfirmsTime;

        Choice.SelectionChanged += (_, _) => ShowChosen();
        FileButton.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose your certificate file", FileTypeFilter = [CertificateType] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) UseFile(path);
        };
        CreateButton.Click += async (_, _) => await CreateAsync();
        MoreButton.Click += (_, _) => More().ShowAt(MoreButton);
        SignButton.Click += async (_, _) => await FinishAsync();
        CancelButton.Click += (_, _) => Close(null);
        Fill();
        Opened += (_, _) => { if (Chosen is not null) PasswordBox.Focus(); };
    }

    private Entry? Chosen => Choice.SelectedItem as Entry;

    private void Fill()
    {
        List<Entry> entries = [.. _file is null ? Enumerable.Empty<Entry>() : [new Entry(null, _file)], .. _certificates.Items.Select(c => new Entry(c, null))];
        Choice.ItemsSource = entries;
        Choice.SelectedIndex = entries.Count > 0 ? 0 : -1;
        ShowChosen();
    }

    private void ShowChosen()
    {
        var chosen = Chosen;
        ChoiceRow.IsVisible = Settings.IsVisible = Finality.IsVisible = SignButton.IsEnabled = chosen is not null;
        MoreButton.IsVisible = chosen?.Known is not null;
        About.IsVisible = chosen?.File is null;
        About.Text = chosen?.Known switch
        {
            null => "A certificate signature shows who signed and whether the PDF was changed afterwards. Use the file you got from a certificate provider, or create a certificate yourself.",
            { IsSelfSigned: true } own => $"Shows whether the PDF was changed after you signed. Nobody else vouches for your name, so other programs will call the signer unknown. Valid until {own.Until.ToLocalTime():d}.",
            var issued => $"Valid until {issued.Until.ToLocalTime():d}.",
        };
        Problem.IsVisible = false;
    }

    /// <summary>Takes a certificate file of the user. It is opened once the password is there.</summary>
    public void UseFile(string path)
    {
        _file = path;
        Fill();
        PasswordBox.Text = "";
        PasswordBox.Focus();
    }

    private async Task CreateAsync()
    {
        if (await new CreateCertificateDialog(_preferences.Author).ShowDialog<NewCertificate?>(this) is not { } wanted) return;
        IsEnabled = false;
        try
        {
            await Task.Run(() => _certificates.Create(wanted.Name, wanted.Password));
            _file = null;
            Fill();
            PasswordBox.Text = wanted.Password; // It was typed twice a moment ago.
        }
        catch (Exception e) when (e is PdfException or IOException or UnauthorizedAccessException) { Show(e.Message); }
        finally { IsEnabled = true; }
    }

    private MenuFlyout More()
    {
        var known = Chosen!.Known!;
        var copy = new MenuItem { Header = "Save a copy…" };
        copy.Click += async (_, _) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save a copy of the certificate", SuggestedFileName = $"{string.Concat(known.Name.Split(Path.GetInvalidFileNameChars()))}.p12", DefaultExtension = "p12", FileTypeChoices = [CertificateType],
            });
            if (file?.TryGetLocalPath() is not { } path) return;
            try { _certificates.Export(known, path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Show(e.Message); }
        };
        var remove = new MenuItem { Header = known.Path is null ? "Delete…" : "Remove from this list" };
        remove.Click += async (_, _) =>
        {
            if (known.Path is null && await MessageDialog.ShowAsync(this, $"Delete the certificate of “{known.Name}”?",
                "You can no longer sign with it, and it cannot be recovered unless you saved a copy. What you signed already stays valid.", "Delete", "Cancel") != 0) return;
            try { _certificates.Remove(known); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Show(e.Message); return; }
            PasswordBox.Text = "";
            Fill();
        };
        return new MenuFlyout { Items = { copy, remove }, Placement = PlacementMode.BottomEdgeAlignedRight };
    }

    private void Show(string problem)
    {
        Problem.Text = problem;
        Problem.IsVisible = true;
    }

    private async Task FinishAsync()
    {
        if (Chosen is not { } chosen) return;
        Problem.IsVisible = false;
        Uri? service = null;
        if (ConfirmTime.IsChecked == true && !(Uri.TryCreate(AddressBox.Text?.Trim(), UriKind.Absolute, out service) && service.Scheme is "http" or "https"))
        {
            Show("The address of the time service is not right. It should start with http:// or https://.");
            return;
        }
        var password = PasswordBox.Text ?? "";
        IsEnabled = false;
        try
        {
            var identity = await Task.Run(() =>
            {
                if (chosen.Known is { } known)
                {
                    var opened = _certificates.Open(known, password);
                    _certificates.Used(known);
                    return opened;
                }
                var read = SigningIdentity.Read(File.ReadAllBytes(chosen.File!), password);
                _certificates.Add(chosen.File!, read);
                return read;
            });
            _preferences.ConfirmsTime = service is not null;
            if (service is not null) _preferences.TimeService = service.ToString();
            var spot = (Spot)Where.SelectedItem!;
            Close(new SignChoice(identity, new SigningOptions { Reason = ReasonBox.Text ?? "", Field = spot.Field, TimeService = service }, spot.Ask));
        }
        catch (Exception e) when (e is PdfPasswordException or PdfException or IOException or UnauthorizedAccessException)
        {
            IsEnabled = true;
            Show(e.Message);
            PasswordBox.Focus();
            PasswordBox.SelectAll();
        }
    }
}
