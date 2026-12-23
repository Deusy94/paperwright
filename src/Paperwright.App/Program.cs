using Avalonia;

namespace Paperwright.App;

internal static class Program
{
    private const string SoftwareRendering = "--software-rendering";

    [STAThread]
    public static void Main(string[] args)
    {
        var builder = BuildAvaloniaApp();
        // For computers where the graphics driver leaves the window black.
        if (args.Contains(SoftwareRendering))
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface],
            }).With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] });
        builder.StartWithClassicDesktopLifetime([.. args.Where(a => a != SoftwareRendering)]);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
