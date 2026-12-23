using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Shows how an image will look on the page and lets the user clean it up before it joins the library.</summary>
public partial class ImportDialog : Window
{
    private ImagePreparer _preparer;
    private PreparedImage? _prepared;
    private bool _working, _stale;
    private int _turns;

    public string ImageName => string.IsNullOrWhiteSpace(NameBox.Text) ? "Signature" : NameBox.Text.Trim();

    public ImportDialog(ImagePreparer preparer, string name)
    {
        _preparer = preparer;
        InitializeComponent();
        NameBox.Text = name;
        ClearPaper.IsChecked = preparer.LooksLikeInkOnPaper;
        ClearPaper.IsCheckedChanged += (_, _) => Refresh();
        Strength.ValueChanged += (_, _) => Refresh();
        TurnButton.Click += (_, _) => { _turns++; Refresh(); };
        AddButton.Click += (_, _) => Close(_prepared);
        CancelButton.Click += (_, _) => Close(null);
        Refresh();
    }

    private async void Refresh()
    {
        StrengthRow.IsVisible = ClearPaper.IsChecked == true;
        AddButton.IsEnabled = false;
        _stale = true;
        if (_working) return; // The running pass goes round again with the latest settings.
        _working = true;
        while (_stale)
        {
            _stale = false;
            var (clear, strength) = (ClearPaper.IsChecked == true, Strength.Value);
            string? problem = null;
            var turns = _turns;
            _turns = 0;
            try
            {
                _prepared = await Task.Run(() =>
                {
                    for (; turns > 0; turns--) _preparer = _preparer.Turned();
                    return _preparer.Prepare(clear, strength);
                });
            }
            catch (PdfException e) { _prepared = null; problem = e.Message; }
            Problem.Text = problem;
            Problem.IsVisible = problem is not null;
            Preview.Source = _prepared is null ? null : new Bitmap(new MemoryStream(_prepared.Png));
        }
        _working = false;
        AddButton.IsEnabled = _prepared is not null;
    }
}
