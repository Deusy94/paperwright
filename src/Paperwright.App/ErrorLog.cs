using Paperwright.Core;

namespace Paperwright.App;

/// <summary>Writes unexpected errors to a file in the user's profile. Nothing is ever sent anywhere.</summary>
internal static class ErrorLog
{
    private const long MaxSize = 256 * 1024;

    public static string Path { get; } = System.IO.Path.Combine(Recovery.DefaultFolder, "errors.log");

    public static void Write(Exception error)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            if (new FileInfo(Path) is { Exists: true, Length: > MaxSize }) File.Delete(Path);
            var version = typeof(ErrorLog).Assembly.GetName().Version?.ToString(3);
            File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Paperwright {version}, {Environment.OSVersion}\n{error}\n\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // There is nowhere left to report it.
    }
}
