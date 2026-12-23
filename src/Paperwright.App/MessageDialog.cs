using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Paperwright.App;

/// <summary>Small dialogs: a message with buttons, or one line of text to fill in.</summary>
public sealed class MessageDialog : Window
{
    private readonly TextBox? _input;

    private MessageDialog(string title, string message, string[] buttons, TextBox? input)
    {
        _input = input;
        Title = "Paperwright";
        Width = 430;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        for (var i = 0; i < buttons.Length; i++)
        {
            var result = i;
            var button = new Button { Content = buttons[i], IsDefault = i == 0, IsCancel = i == buttons.Length - 1 };
            button.Classes.Add(i == 0 ? "primary" : "plain");
            button.Click += (_, _) => Close(result);
            row.Children.Add(button);
        }
        var content = new StackPanel { Margin = new Thickness(22), Spacing = 10 };
        content.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 20 });
        if (input is not null)
        {
            AutomationProperties.SetName(input, message);
            content.Children.Add(input);
            Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        }
        content.Children.Add(row);
        Content = content;
    }

    /// <returns>The index of the button, or -1 when the dialog was closed another way.</returns>
    public static async Task<int> ShowAsync(Window owner, string title, string message, params string[] buttons) =>
        await new MessageDialog(title, message, buttons.Length == 0 ? ["OK"] : buttons, null).ShowDialog<int?>(owner) ?? -1;

    public static Task<string?> AskPasswordAsync(Window owner, string file, string message) =>
        AskPasswordAsync(owner, file, message, "Open");

    public static Task<string?> AskPasswordAsync(Window owner, string title, string message, string confirm) =>
        AskAsync(owner, title, message, new TextBox { PasswordChar = '•' }, confirm);

    public static async Task<string?> AskTextAsync(Window owner, string title, string label, string value)
    {
        var text = await AskAsync(owner, title, label, new TextBox { Text = value, MaxLength = 60 }, "Save");
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static async Task<string?> AskAsync(Window owner, string title, string message, TextBox input, string confirm)
    {
        var dialog = new MessageDialog(title, message, [confirm, "Cancel"], input);
        return await dialog.ShowDialog<int?>(owner) == 0 ? dialog._input!.Text ?? "" : null;
    }
}
