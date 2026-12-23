using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Paperwright.Core;

namespace Paperwright.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(new ImageLibrary(ImageLibrary.DefaultFolder), new RecentFiles(RecentFiles.DefaultPath));
            desktop.MainWindow = window;
            // "Open with" in Explorer passes the file as an argument.
            if (desktop.Args is [var path, ..]) window.Opened += async (_, _) => await window.OpenDocumentAsync(path);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
