using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Tells what is known about each certificate signature in a PDF, and what is not.</summary>
public sealed class SignaturesWindow : Window
{
    /// <param name="own">The thumbprints of the user's own certificates.</param>
    public SignaturesWindow(IReadOnlyList<SignatureReport> reports, IReadOnlySet<string> own)
    {
        Title = "Signatures in this PDF";
        Width = 520;
        MaxHeight = 640;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var list = new StackPanel { Spacing = 18, Margin = new Thickness(22, 22, 22, 4) };
        foreach (var report in reports) list.Children.Add(Card(report, own.Contains(report.Thumbprint)));
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        var bottom = new StackPanel
        {
            Margin = new Thickness(22, 14, 22, 22),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "Paperwright checks this on your computer, without the internet. So it cannot tell whether a certificate was withdrawn by its issuer.", FontSize = 13, LineHeight = 20, TextWrapping = TextWrapping.Wrap, Foreground = Find("Muted") },
                close,
            },
        };
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Children = { bottom, new ScrollViewer { Content = list } } };
    }

    private static T Find<T>(string name) => (T)Application.Current!.FindResource(name)!;
    private static IBrush Find(string name) => Find<IBrush>(name);

    private static Grid Card(SignatureReport report, bool isOwn)
    {
        var isGood = report is { State: SignatureState.Intact, Later: not LaterChange.Other };
        var (icon, colour) = report.State == SignatureState.Broken ? ("IconCross", "#A3271F") : isGood ? ("IconTick", "#2C6E49") : ("IconWarning", "#8A5A00");
        var text = new StackPanel { Spacing = 5 };
        text.Children.Add(new TextBlock { Text = Heading(report), FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        foreach (var line in Lines(report, isOwn)) text.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, LineHeight = 20 });
        Grid.SetColumn(text, 1);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("36,*"),
            Children = { new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Data = Find<Geometry>(icon), Stroke = Brush.Parse(colour), StrokeThickness = 2.4, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left }, text },
        };
    }

    private static string Heading(SignatureReport report) => report.IsTimeStamp ? report.TimeService.Length > 0 ? $"Time stamp by {report.TimeService}" : "Time stamp"
        : report.Signer.Length > 0 ? $"Signed by {report.Signer}" : "Signature";

    private static IEnumerable<string> Lines(SignatureReport report, bool isOwn)
    {
        yield return report.State switch
        {
            SignatureState.Broken => "Not valid. The PDF was changed after signing, or the signature is damaged.",
            SignatureState.Unknown => "Paperwright does not know this kind of signature, so it could not be checked.",
            _ => report.Later switch
            {
                LaterChange.None => "The PDF has not changed since.",
                LaterChange.Signatures => "Only other signatures were added since.",
                _ when report.ForbidsChanges => "Something was added or changed after this signature, although the signer did not allow it.",
                _ => "Something was added or changed after this signature, such as text, a comment or a filled-in field.",
            },
        };
        if (report.Signer.Length > 0)
            yield return isOwn && report.State == SignatureState.Intact ? "This is your own certificate."
                : report.IsSelfSigned && !report.IsTrusted ? "The signer made this certificate, so nobody vouches for the name. Anyone could have used it."
                : report.IsTrusted ? $"The name was checked by {report.Issuer}, which this computer trusts."
                : $"The certificate was issued by {report.Issuer}, which this computer does not know. So the name is not confirmed.";
        if (report.WasExpired) yield return "The certificate was not valid at that time, or has expired since and nothing proves when it was used.";
        if (report.IsWeak) yield return "It uses an outdated method (SHA-1 or MD5) that no longer protects well against forgery.";
        if (report.Time is { } time)
        {
            var when = $"{time.ToLocalTime():f}";
            yield return report.Proof switch
            {
                TimeProof.Confirmed => $"{when}, confirmed by {report.TimeService}.",
                TimeProof.Stamped => $"{when}, according to {report.TimeService}, a time service that this computer does not know.",
                _ => $"{when}, according to the clock of the signer’s computer.",
            };
        }
        if (report.Reason.Length > 0) yield return $"Reason: {report.Reason}";
    }

    /// <summary>One or two sentences about all signatures together.</summary>
    /// <returns>The text, and whether it is good news (true), a warning (null) or bad news (false).</returns>
    public static (string Text, bool? IsGood) Summary(IReadOnlyList<SignatureReport> reports, IReadOnlySet<string> own)
    {
        var names = reports.Where(r => !r.IsTimeStamp && r.Signer.Length > 0).Select(r => r.Signer).Distinct().ToList();
        var signed = names.Count switch
        {
            0 => "This PDF is signed",
            1 => $"Signed by {names[0]}",
            _ => $"Signed by {string.Join(", ", names[..^1])} and {names[^1]}",
        };
        if (reports.Any(r => r.State == SignatureState.Broken)) return ("A signature in this PDF is not valid. The PDF was changed after signing, or the signature is damaged.", false);
        if (reports.Any(r => r.State == SignatureState.Unknown)) return ($"{signed}, but Paperwright could not check every signature.", null);
        if (reports.Any(r => r.Later == LaterChange.Other)) return ($"{signed}, but something was added or changed after a signature.", null);
        var confirmed = reports.Where(r => !r.IsTimeStamp).All(r => own.Contains(r.Thumbprint) || r is { IsTrusted: true, WasExpired: false, IsWeak: false });
        return ($"{signed}. The PDF has not changed since." + (confirmed ? "" : names.Count == 1 ? " The name is not confirmed." : " Not every name is confirmed."), true);
    }
}
