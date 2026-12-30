using LogViewer.Core.Configuration;
using LogViewer.Core.Documents;
using LogViewer.Core.EventLogging;
using ModelContextProtocol;

namespace LogViewer.Mcp;

/// <summary>Limits the MCP tools to files the user has open in LogViewer. Every tool that takes a path goes through
/// <see cref="Require"/> before touching the file system.</summary>
public static class OpenFileGuard
{
    /// <summary>Returns the open document's own spelling of <paramref name="path"/>. Only compares strings, so a
    /// refused path (including a UNC one) is never accessed.</summary>
    /// <exception cref="McpException">The path isn't an open file; the message is sent to the agent.</exception>
    public static string Require(IOpenDocumentCatalog catalog, string? path)
    {
        if (Normalize(path) is { } requested)
        {
            foreach (var document in catalog.GetOpenDocuments())
            {
                var candidates = new[]
                {
                    document.SearchableFilePath,
                    document.Kind == TailSourceKind.File ? document.SourcePath : null,
                };

                foreach (var candidate in candidates.Concat(document.MergedFilePaths ?? []))
                {
                    if (Normalize(candidate) is { } open && string.Equals(open, requested, StringComparison.OrdinalIgnoreCase))
                    {
                        if (EvtxFile.IsEvtx(open))
                        {
                            throw new McpException($"'{path}' is a Windows event log file, which the text file tools can't read.");
                        }

                        return open;
                    }
                }
            }
        }

        throw new McpException(
            $"'{path}' is not a file open in LogViewer, so it can't be read. Ask the user to open it in LogViewer, " +
            "or call logs_list_open_documents to see the files that are open (use the full path exactly as listed).");
    }

    /// <summary>The full form of a fully qualified path; null for anything else. UNC and device paths are only
    /// compared as written: GetFullPath may expand short names ("~"), which would contact a server the agent chose.</summary>
    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
        {
            return null;
        }

        var windowsPath = path.Replace('/', '\\');
        if (windowsPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return windowsPath;
        }

        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
