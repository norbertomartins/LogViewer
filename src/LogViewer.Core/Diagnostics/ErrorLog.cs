using System.Globalization;
using System.Text;

namespace LogViewer.Core.Diagnostics;

/// <summary>
/// Appends the app's own errors to a text file (<c>%LOCALAPPDATA%\LogViewer\logs\errors.log</c>), so a crash leaves
/// something to diagnose. Never throws, since it runs inside exception handlers. When the file would grow past the
/// size cap it becomes <c>errors.log.old</c> (replacing the previous one) and a new file is started.
/// </summary>
public sealed class ErrorLog(string path, string version, long maxBytes = ErrorLog.DefaultMaxBytes)
{
    public const long DefaultMaxBytes = 1024 * 1024;

    private readonly object _sync = new();

    public string Path { get; } = path;

    public static ErrorLog CreateDefault(string version) => new(
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LogViewer", "logs", "errors.log"),
        version);

    public void Write(string source, Exception exception) => Write(source, exception?.ToString() ?? "(no exception)");

    public void Write(string source, string details)
    {
        try
        {
            var entry = $"{DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture)} [{version}] {source}{Environment.NewLine}"
                + $"{details}{Environment.NewLine}{Environment.NewLine}";

            lock (_sync)
            {
                var directory = System.IO.Path.GetDirectoryName(Path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var file = new FileInfo(Path);
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(entry) > maxBytes)
                {
                    File.Move(Path, Path + ".old", overwrite: true);
                }

                File.AppendAllText(Path, entry);
            }
        }
        catch (Exception)
        {
            // Logging must never make a failure worse.
        }
    }
}
