using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogViewer.App.Localization;
using LogViewer.App.Models;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Search;
using LogViewer.Core.Structured;

namespace LogViewer.App.ViewModels;

/// <summary>
/// Backs the non-modal full-file/EventLog search window. Runs independently of the live tail — a
/// match's line number may no longer be in the document's bounded ring buffer, in which case
/// double-clicking a result just can't scroll to it (the result row itself still shows the full text).
/// </summary>
public sealed partial class SearchViewModel : ObservableObject
{
    private readonly TailDocumentViewModel _document;
    private readonly IFullTextSearchService _fileSearchService;
    private readonly IEventLogSearchService _eventLogSearchService;
    private CancellationTokenSource? _searchCts;

    [ObservableProperty]
    private string _pattern = string.Empty;

    [ObservableProperty]
    private string _propertyName = string.Empty;

    [ObservableProperty]
    private bool _isRegex;

    [ObservableProperty]
    private bool _isCaseSensitive;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private SearchResult? _selectedResult;

    public SearchViewModel(TailDocumentViewModel document, IFullTextSearchService fileSearchService, IEventLogSearchService eventLogSearchService)
    {
        _document = document;
        _fileSearchService = fileSearchService;
        _eventLogSearchService = eventLogSearchService;
    }

    public ObservableCollection<SearchResult> Results { get; } = [];

    public string TargetDescription => _document.SearchableEventLog is { } eventLog
        ? $"EventLog channel: {eventLog.Channel}"
        : _document.SearchableEventLogFile ?? _document.SearchableFilePath ?? "(nothing to search)";

    /// <summary>Whether to show the "Property" field — only meaningful for a file search over a document
    /// currently in structured (Serilog JSON) view.</summary>
    public bool CanSearchByProperty =>
        _document.SearchableEventLog is null && _document.SearchableEventLogFile is null && _document.IsStructuredView;

    public static IReadOnlyList<string> WellKnownProperties => StructuredFieldResolver.WellKnownFields;

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (string.IsNullOrEmpty(Pattern))
        {
            StatusMessage = Loc.Get("Vm_Search_EnterPattern");
            return;
        }

        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        Results.Clear();
        _document.SetSearchHits([]);
        IsSearching = true;
        StatusMessage = Loc.Get("Vm_Search_Searching");

        var matchCount = 0;
        try
        {
            var stream = BuildStream(cts.Token);
            if (stream is null)
            {
                StatusMessage = Loc.Get("Vm_Search_NothingToSearch");
                return;
            }

            var pendingHits = new List<long>();
            await foreach (var result in stream)
            {
                Results.Add(result);
                matchCount++;

                // Batch the strip updates: one invalidation per 200 results instead of one per match.
                pendingHits.Add(result.LineNumber);
                if (pendingHits.Count >= 200 && !IsChannelSearch)
                {
                    _document.AddSearchHits(pendingHits);
                    pendingHits.Clear();
                }
            }

            MarkHits(pendingHits);

            StatusMessage = matchCount == 1
                ? Loc.Get("Vm_Search_MatchesOne")
                : Loc.Format("Vm_Search_MatchesMany", matchCount);
        }
        catch (OperationCanceledException)
        {
            if (IsChannelSearch && cts == _searchCts)
            {
                MarkHits([]);
            }

            StatusMessage = matchCount == 1
                ? Loc.Get("Vm_Search_CancelledOne")
                : Loc.Format("Vm_Search_CancelledMany", matchCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.RegularExpressions.RegexParseException)
        {
            StatusMessage = Loc.Format("Vm_Search_Failed", ex.Message);
        }
        finally
        {
            IsSearching = false;
        }
    }

    /// <summary>Called when the Search window closes: stops any running search and removes its marks from the strip.</summary>
    public void Close()
    {
        _searchCts?.Cancel();
        _document.SetSearchHits([]);
    }

    private IAsyncEnumerable<SearchResult>? BuildStream(CancellationToken cancellationToken)
    {
        if (_document.SearchableEventLog is { } eventLog)
        {
            return _eventLogSearchService.SearchAsync(eventLog.Channel, eventLog.Filters, Pattern, IsRegex, IsCaseSensitive, cancellationToken);
        }

        if (_document.SearchableEventLogFile is { } evtxPath)
        {
            return _eventLogSearchService.SearchFileAsync(evtxPath, [], Pattern, IsRegex, IsCaseSensitive, cancellationToken);
        }

        var property = CanSearchByProperty && !string.IsNullOrWhiteSpace(PropertyName) ? PropertyName : null;
        return _document.SearchableFilePath is { } path
            ? _fileSearchService.SearchAsync(path, Pattern, IsRegex, IsCaseSensitive, property, cancellationToken)
            : null;
    }

    /// <summary>A live channel's document doesn't number its events as the search does.</summary>
    private bool IsChannelSearch => _document.SearchableEventLog is not null;

    private void MarkHits(IReadOnlyList<long> pendingHits) =>
        _document.AddSearchHits(IsChannelSearch ? LocateResults().OfType<long>() : pendingHits);

    /// <summary>Where each result is in the document: its line number, or for a channel the buffered line with the same
    /// event (null when it isn't buffered).</summary>
    private IReadOnlyList<long?> LocateResults() => IsChannelSearch
        ? _document.LocateEvents([.. Results.Select(r => (r.Text, false))])
        : [.. Results.Select(r => (long?)r.LineNumber)];

    [RelayCommand]
    private void CancelSearch() => _searchCts?.Cancel();

    [RelayCommand]
    private void JumpToSelected()
    {
        if (SelectedResult is null)
        {
            return;
        }

        if (IsChannelSearch)
        {
            if (LocateSelected() is not { } buffered || !_document.TryNavigateToLineNumber(buffered))
            {
                StatusMessage = Loc.Get("Vm_Search_EventNotInBuffer");
            }

            return;
        }

        if (!_document.TryNavigateToLineNumber(SelectedResult.LineNumber))
        {
            // Evicted from the ring buffer: show it in the whole-file browser instead (file-backed documents only).
            StatusMessage = _document.RequestFileBrowser(new FileBrowserTarget(SelectedResult.LineNumber, null))
                ? Loc.Get("Vm_Browser_OpenedAtLine")
                : Loc.Get("Vm_Search_LineEvicted");
        }
    }

    private long? LocateSelected() =>
        Results.IndexOf(SelectedResult!) is var index && index >= 0 ? LocateResults()[index] : null;

    /// <summary>Toggles the bookmark on the selected result's line — the glyph shows up in the log list
    /// at that line number, same as bookmarking from the document itself.</summary>
    [RelayCommand]
    private void BookmarkSelected()
    {
        if (SelectedResult is null)
        {
            return;
        }

        if ((IsChannelSearch ? LocateSelected() : SelectedResult.LineNumber) is not { } lineNumber)
        {
            StatusMessage = Loc.Get("Vm_Search_EventNotInBuffer");
            return;
        }

        var isBookmarked = _document.ToggleBookmarkAt(lineNumber);
        StatusMessage = isBookmarked
            ? Loc.Format("Vm_Search_Bookmarked", lineNumber)
            : Loc.Format("Vm_Search_Unbookmarked", lineNumber);
    }

    /// <summary>Bookmarks every current result's line — additive only, so it never removes a bookmark a
    /// prior search or manual toggle already placed.</summary>
    [RelayCommand]
    private void BookmarkAll()
    {
        if (Results.Count == 0)
        {
            return;
        }

        var lines = LocateResults().OfType<long>().ToList();
        foreach (var lineNumber in lines)
        {
            _document.EnsureBookmarked(lineNumber);
        }

        StatusMessage = lines.Count == 0
            ? Loc.Get("Vm_Search_EventNotInBuffer")
            : lines.Count == 1
                ? Loc.Get("Vm_Search_BookmarkedAllOne")
                : Loc.Format("Vm_Search_BookmarkedAllMany", lines.Count);
    }
}
