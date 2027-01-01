using LogViewer.App.Services;
using LogViewer.Core.Search;

namespace LogViewer.App.ViewModels;

/// <summary>What the "Search in files" window needs from the shell.</summary>
public interface ISearchInFilesHost
{
    IReadOnlyList<TailDocumentViewModel> Documents { get; }

    TailDocumentViewModel? ActiveDocument { get; }

    RedactionService Redaction { get; }

    double LogFontSize { get; }

    /// <summary>Shows <c>matches[index]</c>, one of the matches of <paramref name="source"/>.</summary>
    void OpenSearchResult(SearchResultSource source, IReadOnlyList<MultiSearchMatch> matches, int index, Action<string?> status);
}

/// <summary>Where a group of results came from. <paramref name="Path"/> (and zip <paramref name="Entry"/>) opens it
/// again, and is null for a buffer or an event log channel.</summary>
public sealed record SearchResultSource(
    string? Path, string? Entry = null, TailDocumentViewModel? Document = null, string? SearchedPath = null)
{
    /// <summary>False once the document has moved to another file (a directory watch), where the line numbers of the
    /// results mean nothing.</summary>
    public bool IsStillShownBy(TailDocumentViewModel document) =>
        SearchedPath is null
        || string.Equals(SearchedPath, document.SearchableFilePath ?? document.SearchableEventLogFile, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the window was last set to, kept while the application runs.</summary>
public sealed class SearchInFilesState
{
    public bool? IsFolderScope { get; set; }

    public string? Folder { get; set; }

    public string? Patterns { get; set; }

    public bool IncludeSubfolders { get; set; }
}
