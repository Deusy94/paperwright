using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Asks how to print on Linux. On Windows, the print window of the system does this.</summary>
public sealed class PrintWindow : Window
{
    private static string? _lastPrinter;

    private readonly ComboBox _printer, _sides;
    private readonly NumericUpDown _from, _to, _copies;

    public PrintWindow(IReadOnlyList<CupsPrinter> printers, int pageCount)
    {
        Title = "Print";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _printer = new ComboBox { ItemsSource = printers.Select(p => p.Label).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
        _sides = new ComboBox { ItemsSource = (string[])["One side", "Both sides, turn on the long edge", "Both sides, turn on the short edge"], SelectedIndex = 0, IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        _from = Number(1, pageCount);
        _to = Number(pageCount, pageCount);
        _copies = Number(1, 999);
        _printer.SelectionChanged += async (_, _) => await ShowSidesAsync(printers[_printer.SelectedIndex]);
        _printer.SelectedIndex = Math.Max(0, printers.ToList().FindIndex(p => p.Name == _lastPrinter));

        var grid = new Grid { ColumnDefinitions = new("100,*"), RowDefinitions = new("Auto,Auto,Auto,Auto"), RowSpacing = 12 };
        var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _from, new TextBlock { Text = "to", VerticalAlignment = VerticalAlignment.Center }, _to } };
        Add("Printer", _printer, _printer);
        Add("Pages", pages, _from);
        AutomationProperties.SetName(_to, "Last page");
        Add("Copies", _copies, _copies);
        Add("Paper", _sides, _sides);

        var print = new Button { Content = "Print", IsDefault = true, Classes = { "primary" } };
        print.Click += (_, _) => Accept(printers);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "plain" } };
        cancel.Click += (_, _) => Close(null);
        Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 18,
            Children =
            {
                new TextBlock { Text = "Print", FontSize = 17, FontWeight = FontWeight.SemiBold },
                grid,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { print, cancel } },
            },
        };
        Opened += (_, _) =>
        {
            Activate(); // It may open a while after the click, and then some Linux desktops leave the main window in front.
            print.Focus();
        };

        void Add(string label, Control control, Control named)
        {
            AutomationProperties.SetName(named, label);
            var row = grid.Children.Count / 2;
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(text, row);
            Grid.SetRow(control, row);
            Grid.SetColumn(control, 1);
            grid.Children.Add(text);
            grid.Children.Add(control);
        }
    }

    private static NumericUpDown Number(int value, int max) =>
        new() { Value = value, Minimum = 1, Maximum = max, Increment = 1, FormatString = "0", ParsingNumberStyle = System.Globalization.NumberStyles.Integer, Width = 116, HorizontalAlignment = HorizontalAlignment.Left };

    private async Task ShowSidesAsync(CupsPrinter printer)
    {
        _sides.IsEnabled = false;
        bool both;
        try { both = await Task.Run(printer.CanPrintBothSides); }
        catch (PdfException) { return; } // It is reported when printing.
        _sides.IsEnabled = both;
        if (!both) _sides.SelectedIndex = 0;
    }

    private void Accept(IReadOnlyList<CupsPrinter> printers)
    {
        var printer = printers[_printer.SelectedIndex];
        _lastPrinter = printer.Name;
        int from = (int)(_from.Value ?? 1), to = (int)(_to.Value ?? _to.Maximum);
        Close(new PrintChoice(printer, Math.Min(from, to) - 1, Math.Max(from, to) - 1, (int)(_copies.Value ?? 1), _sides.IsEnabled ? (Sides)_sides.SelectedIndex : Sides.One));
    }
}
