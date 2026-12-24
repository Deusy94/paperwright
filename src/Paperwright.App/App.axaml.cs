using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Paperwright.Core;

namespace Paperwright.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception error) ErrorLog.Write(error); };
            var window = new MainWindow(new ImageLibrary(ImageLibrary.DefaultFolder), new RecentFiles(RecentFiles.DefaultPath), Recovery.DefaultFolder, new Preferences(Preferences.DefaultPath),
                new CertificateList(CertificateList.DefaultFolder));
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                ErrorLog.Write(e.Exception);
                e.Handled = true; // The document and the images on it are still there, so let the user save them.
                window.ShowUnexpectedError(e.Exception);
            };
            desktop.MainWindow = window;
            // "Open with" passes the file as an argument.
            if (desktop.Args is [var path, ..]) window.Opened += async (_, _) => await window.OpenDocumentAsync(path);
            else window.Opened += async (_, _) => await window.OfferRecoveryAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
