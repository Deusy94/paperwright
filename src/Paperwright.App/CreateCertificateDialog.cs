using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Paperwright.App;

public sealed record NewCertificate(string Name, string Password);

/// <summary>Asks for the name and password of a certificate that the user makes.</summary>
public sealed class CreateCertificateDialog : Window
{
    public CreateCertificateDialog(string name)
    {
        Title = "Create a certificate";
        Width = 430;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var nameBox = new TextBox { Name = "NameBox", Text = name, MaxLength = 64 }; // A certificate has no room for more.
        var password = new TextBox { Name = "NewPasswordBox", PasswordChar = '•' };
        var repeated = new TextBox { Name = "RepeatBox", PasswordChar = '•' };
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#A3271F"), IsVisible = false };
        var create = new Button { Name = "CreateButton", Content = "Create", IsDefault = true, Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "plain" } };
        cancel.Click += (_, _) => Close(null);
        create.Click += (_, _) =>
        {
            var wanted = nameBox.Text?.Trim() ?? "";
            problem.Text = wanted.Length == 0 ? "Enter the name to sign with."
                : string.IsNullOrEmpty(password.Text) ? "Choose a password. It keeps others from signing in your name."
                : password.Text != repeated.Text ? "The two passwords are different." : null;
            problem.IsVisible = problem.Text is not null;
            if (problem.Text is null) Close(new NewCertificate(wanted, password.Text!));
        };

        Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "It is made on this computer and stays valid for 10 years. It shows whether a PDF was changed after you signed it. It does not prove who you are, as nobody checked your name.",
                    TextWrapping = TextWrapping.Wrap, LineHeight = 20,
                },
                Labelled("Your name, as others will see it", nameBox),
                Labelled("Password", password),
                Labelled("The same password again", repeated),
                new TextBlock { Text = "You will need the password each time you sign. It cannot be recovered.", TextWrapping = TextWrapping.Wrap, LineHeight = 20, FontSize = 13, Foreground = (IBrush)Application.Current!.FindResource("Muted")! },
                problem,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, create } },
            },
        };
        Opened += (_, _) => (string.IsNullOrEmpty(nameBox.Text) ? nameBox : password).Focus();
    }

    private static StackPanel Labelled(string label, TextBox box)
    {
        AutomationProperties.SetName(box, label);
        return new StackPanel { Spacing = 6, Children = { new TextBlock { Text = label }, box } };
    }
}
