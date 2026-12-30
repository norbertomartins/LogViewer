using System.IO;

namespace LogViewer.App.Services;

/// <summary>The parsed command line: <c>LogViewer.App.exe [--new-instance] [--] [path...]</c>.</summary>
public sealed record StartupArguments(bool NewInstance, IReadOnlyList<string> Paths)
{
    public const string NewInstanceOption = "--new-instance";

    /// <summary>Paths are made absolute against <paramref name="baseDirectory"/> (default: this process's working
    /// directory), because they may be opened by another process. Never throws on a bad path: it is kept as typed,
    /// so opening it reports it as not found.</summary>
    public static StartupArguments Parse(IEnumerable<string> args, string? baseDirectory = null)
    {
        var newInstance = false;
        var optionsEnded = false;
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            if (!optionsEnded && arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (arg == "--")
                {
                    optionsEnded = true;
                }
                else if (string.Equals(arg, NewInstanceOption, StringComparison.OrdinalIgnoreCase))
                {
                    newInstance = true;
                }

                continue;
            }

            var path = MakeAbsolute(arg, baseDirectory ?? Environment.CurrentDirectory);
            if (seen.Add(path))
            {
                paths.Add(path);
            }
        }

        return new StartupArguments(newInstance, paths);
    }

    private static string MakeAbsolute(string path, string baseDirectory)
    {
        try
        {
            return Path.GetFullPath(path, baseDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return path;
        }
    }
}
