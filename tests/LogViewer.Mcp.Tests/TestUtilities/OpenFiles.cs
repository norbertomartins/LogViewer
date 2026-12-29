using LogViewer.Core.Configuration;
using LogViewer.Core.Documents;

namespace LogViewer.Mcp.Tests.TestUtilities;

/// <summary>A catalog with the given files "open in LogViewer".</summary>
public sealed class OpenFiles(params string[] paths) : IOpenDocumentCatalog
{
    public IReadOnlyList<OpenDocumentInfo> GetOpenDocuments() =>
        [.. paths.Select(p => new OpenDocumentInfo(p, p, Path.GetFileName(p), TailSourceKind.File, false, false))];
}
