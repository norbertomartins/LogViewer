using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogViewer.App.Services;
using LogViewer.App.Controls;
using LogViewer.App.Localization;
using LogViewer.App.Models;
using LogViewer.Core.Analysis;
using LogViewer.Core.Highlighting;
using LogViewer.Core.Indexing;
using LogViewer.Core.Search;
using LogViewer.Core.Structured;
using LogViewer.Core.Tailing;
using LogViewer.Core.Theming;

namespace LogViewer.App.ViewModels;

/// <summary>
/// Backs the non-modal "whole file" browser: every line of a (possibly multi-GB) file, beyond what the live
/// document's ring buffer retains, browsed through a <see cref="FileLineIndex"/> + <see cref="VirtualFileLineList"/>
/// so memory stays flat regardless of file size. Indexes in the background with progress, keeps indexing new
/// bytes while the file grows, and supports go-to-line and go-to-time (binary search over the index).
/// </summary>
public sealed partial class FileBrowserViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ScanRefreshInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TypingDebounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ProgressDelay = TimeSpan.FromMilliseconds(300);
    private const string AnyLevel = "Any";

    private readonly FileLineIndex _index;
    private readonly HighlightEngine _highlightEngine = new();
    private readonly Func<long, bool>? _showInDocument;
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly string? _formatId;
    private FileBrowserTarget? _pendingTarget;
    private CancellationTokenSource? _searchCts;

    private readonly DispatcherTimer _scanTimer;
    private readonly bool _structuredView;
    private (long Generation, long Lines, long Length) _indexState;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _scanCts;
    private FilterScan? _scan;
    private int _publishedVersion;
    private (string? Text, bool IsRegex) _validText; // the last filter text that compiled
    private Task _scanTask = Task.CompletedTask;
    private (long Count, long LastLine, long Length) _publishedState;
    private long? _anchorLine; // line to position on once the filter scan gets there
    private bool _anchorFocus;
    private bool _anchorReport;
    private bool _selectingInternally;

    /// <summary>The filter scan of one <see cref="FilteredLineIndex"/>: never more than one at a time.</summary>
    private sealed class FilterScan(FilteredLineIndex filter)
    {
        public FilteredLineIndex Filter { get; } = filter;

        public Task Task { get; set; } = Task.CompletedTask;

        public bool Again { get; set; }

        public bool Done { get; set; }
    }

    // Test seams: wrap the line filter to hold a scan at a chosen line; hold indexing before it completes.
    internal Func<Func<ILineFilter>, Func<ILineFilter>>? WrapFilter { get; set; }

    internal Func<Task>? BeforeIndexingCompletes { get; set; }

    /// <summary>Filter updates started on the thread pool.</summary>
    internal int FilterUpdatesStarted { get; private set; }

    public FileBrowserViewModel(
        string filePath,
        string title,
        IReadOnlyList<HighlightPreset> highlightPresets,
        ThemeBaseMode themeMode,
        double logFontSize,
        FileBrowserTarget? initialTarget,
        Func<long, bool>? showInDocument,
        string? structuredFormatId = null,
        bool isStructuredView = true)
    {
        _structuredView = isStructuredView;
        FilePath = filePath;
        Title = title;
        LogFontSize = logFontSize;
        _showInDocument = showInDocument;
        _pendingTarget = initialTarget;
        _formatId = structuredFormatId;

        _highlightEngine.SetRules(HighlightPreset.FlattenForMatching(highlightPresets).ToList());
        _highlightEngine.SetThemeMode(themeMode);

        _index = FileLineIndexCache.GetOrCreate(filePath); // shared with the document's tail source: usually already indexed
        Lines = new VirtualFileLineList(_index, text => _highlightEngine.Evaluate(text, null));

        _refreshTimer = new DispatcherTimer { Interval = RefreshInterval };
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _scanTimer = new DispatcherTimer { Interval = ScanRefreshInterval };
        _scanTimer.Tick += (_, _) => PublishFilter(completed: false);
    }

    public string FilePath { get; }

    public string Title { get; }

    public double LogFontSize { get; }

    public VirtualFileLineList Lines { get; }

    [ObservableProperty]
    private bool _isIndexing;

    [ObservableProperty]
    private double _indexProgress;

    [ObservableProperty]
    private long _totalLines;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _goToLineText;

    [ObservableProperty]
    private string? _goToTimeText;

    /// <summary>Keep the view pinned to the last line as the file grows.</summary>
    [ObservableProperty]
    private bool _followEnd;

    [ObservableProperty]
    private LogLineViewModel? _selectedLine;

    /// <summary>Raised with the 0-based list index the view should scroll to, and whether the list should take the
    /// keyboard focus (not while the user is typing a filter or following the end).</summary>
    public event Action<int, bool>? ScrollToIndexRequested;

    /// <summary>Builds the index (with progress), then positions the view at the initial target and starts
    /// following the file's growth.</summary>
    public async Task InitializeAsync()
    {
        IsIndexing = true;
        StatusMessage = Loc.Get("Vm_Browser_Indexing");
        try
        {
            await _index.UpdateAsync(new Progress<double>(p => IndexProgress = p), _cts.Token);
            if (BeforeIndexingCompletes is { } hold)
            {
                await hold();
            }

            Lines.Refresh(contentChanged: true);
            _indexState = ReadIndexState();
            TotalLines = _index.LineCount;
            StatusMessage = null;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
            return;
        }
        finally
        {
            IsIndexing = false;
        }

        // A filter set before or during indexing has only seen part of the file.
        if (Lines.Filter is not null)
        {
            await ScanFilterAsync();
        }

        var target = _pendingTarget;
        _pendingTarget = null;
        if (target?.Time is { } time)
        {
            await GoToTimestampAsync(time);
        }
        else if (target?.LineNumber is { } line)
        {
            NavigateToLine(line);
        }
        else
        {
            NavigateToLine(TotalLines);
        }

        _refreshTimer.Start();
    }

    /// <summary>Picks up what was appended to (or replaced in) the file; runs every couple of seconds.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            // A page that couldn't be read says so here, and is asked for again once the file can be.
            var readError = Lines.TakeReadError();
            if (readError is not null)
            {
                StatusMessage = Loc.Format("Vm_Browser_Failed", readError);
            }

            await _index.UpdateAsync(cancellationToken: _cts.Token);

            // Not the update's result: the index is shared, so the document may have been the one to see a change.
            var state = ReadIndexState();
            if (state == _indexState)
            {
                if (readError is not null)
                {
                    Lines.Refresh();
                }

                return;
            }

            var rebuilt = state.Generation != _indexState.Generation;
            _indexState = state;
            TotalLines = state.Lines;
            if (Lines.Filter is not null)
            {
                await ScanFilterAsync();
                return;
            }

            Lines.Refresh(contentChanged: rebuilt);
            if (FollowEnd)
            {
                NavigateToLine(TotalLines, focus: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
        }
    }

    private (long Generation, long Lines, long Length) ReadIndexState() => (_index.Generation, _index.LineCount, _index.FileLength);

    /// <summary>Selects and scrolls to a line. With a filter on, to the nearest passing line at or after it (else the
    /// last one), waiting for the scan to get there if need be.</summary>
    public void NavigateToLine(long lineNumber, bool focus = true)
    {
        if (Lines.Filter is not null)
        {
            SetAnchor(lineNumber, focus, report: false);
            PublishFilter(completed: !IsFiltering);
            return;
        }

        if (Lines.Count > 0)
        {
            ScrollTo((int)Math.Clamp(lineNumber - 1, 0, Lines.Count - 1), focus);
        }
    }

    private void ScrollTo(int index, bool focus)
    {
        Select(Lines[index]);
        ScrollToIndexRequested?.Invoke(index, focus);
    }

    private void Select(LogLineViewModel? line)
    {
        _selectingInternally = true;
        try
        {
            SelectedLine = line;
        }
        finally
        {
            _selectingInternally = false;
        }
    }

    partial void OnSelectedLineChanged(LogLineViewModel? value)
    {
        // Null is the list dropping its selection on a reset, not the user going elsewhere.
        if (!_selectingInternally && value is not null)
        {
            _anchorLine = null;
        }
    }

    /// <summary>The user scrolled or clicked: don't move the view from under them later.</summary>
    public void NotifyUserMoved()
    {
        if (Lines.Count > 0)
        {
            _anchorLine = null;
        }
    }

    [RelayCommand]
    private void GoToLine()
    {
        if (!long.TryParse(GoToLineText?.Trim(), out var line) || line < 1)
        {
            StatusMessage = Loc.Format("Vm_Browser_InvalidLine", GoToLineText ?? string.Empty);
            return;
        }

        FollowEnd = false;
        StatusMessage = line > TotalLines ? Loc.Format("Vm_Browser_LineClamped", TotalLines) : null;
        GoTo(TotalLines > 0 ? Math.Min(line, TotalLines) : line);
    }

    [RelayCommand]
    private async Task GoToTimeAsync()
    {
        DateTimeOffset? reference;
        try
        {
            reference = LastTimestamp();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
            return;
        }

        if (!TimestampQuery.TryParse(GoToTimeText, reference, out var target))
        {
            StatusMessage = Loc.Format("Vm_Doc_TimeInvalid", GoToTimeText ?? string.Empty);
            return;
        }

        FollowEnd = false;
        await GoToTimestampAsync(target);
    }

    private async Task GoToTimestampAsync(DateTimeOffset target)
    {
        StatusMessage = Loc.Get("Vm_Browser_Searching");
        var extract = CreateTimestampExtractor();
        try
        {
            var line = await Task.Run(() => _index.FindFirstLineAtOrAfter(target, extract, _cts.Token), _cts.Token);
            if (line is null)
            {
                StatusMessage = Loc.Format("Vm_Doc_TimeNotFound", target.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture));
                return;
            }

            StatusMessage = null;
            GoTo(line.Value);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
        }
    }

    /// <summary><see cref="NavigateToLine"/> for a line the user asked for: says when the filter hides it.</summary>
    private void GoTo(long lineNumber)
    {
        if (Lines.Filter is null)
        {
            NavigateToLine(lineNumber);
            return;
        }

        SetAnchor(lineNumber, focus: true, report: true);
        if (IsFiltering)
        {
            StatusMessage = Loc.Get("Vm_Browser_Searching");
        }

        PublishFilter(completed: !IsFiltering);
    }

    /// <summary>Timestamp of the last timestamped line near the end of the file — the reference for relative and
    /// time-of-day input, matching how the live document interprets the same text.</summary>
    private DateTimeOffset? LastTimestamp()
    {
        var extract = CreateTimestampExtractor();
        var from = Math.Max(1, TotalLines - 200);
        return _index.ReadLines(from, 201).Select(l => extract(l.Text)).LastOrDefault(ts => ts is not null);
    }

    /// <summary>Parsed timestamp for the document's structured format when there is one (it may know a date layout
    /// the generic extractor doesn't), else a timestamp pulled from the raw text. A fresh parser per call: the
    /// search runs on a background thread and parsers aren't required to be thread-safe.</summary>
    private Func<string, DateTimeOffset?> CreateTimestampExtractor() => TimeRangeReader.CreateExtractor(_formatId);

    // --- Search within the whole file -------------------------------------------------------------

    [ObservableProperty]
    private string? _searchText;

    [ObservableProperty]
    private bool _searchIsRegex;

    [ObservableProperty]
    private bool _searchCaseSensitive;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private double _searchProgress;

    /// <summary>"N matches" after a full count, cleared whenever the search text/options change.</summary>
    [ObservableProperty]
    private string? _matchCountText;

    partial void OnSearchTextChanged(string? value) => MatchCountText = null;

    partial void OnSearchIsRegexChanged(bool value) => MatchCountText = null;

    partial void OnSearchCaseSensitiveChanged(bool value) => MatchCountText = null;

    [RelayCommand]
    private Task FindNextAsync() => FindAsync(forward: true);

    [RelayCommand]
    private Task FindPreviousAsync() => FindAsync(forward: false);

    /// <summary>Scans from the selected line (or the start/end) to the next/previous match, wrapping around the
    /// file once. Runs on a background thread over index pages so a miss in a multi-GB file stays responsive and
    /// cancellable; starting another search cancels the running one.</summary>
    private async Task FindAsync(bool forward)
    {
        if (!TryCreateMatcher(out var isMatch))
        {
            return;
        }

        var cts = RestartSearch();
        Func<long, bool>? visible = Lines.Filter is { } filter ? filter.Contains : null;
        var from = SelectedLine?.LineNumber ?? (forward ? 0 : TotalLines + 1);
        var progress = new Progress<double>(p => SearchProgress = p);
        IsSearching = true;
        StatusMessage = Loc.Get("Vm_Browser_Searching");
        try
        {
            var hit = await Task.Run(() => _index.FindNext(from, forward, isMatch, progress, cts.Token, visible), cts.Token);
            var wrapped = false;
            if (hit is null)
            {
                wrapped = true;
                var restart = forward ? 0 : TotalLines + 1;
                hit = await Task.Run(() => _index.FindNext(restart, forward, isMatch, progress, cts.Token, visible), cts.Token);
            }

            if (hit is not { } found)
            {
                StatusMessage = Loc.Format("Vm_Browser_NoMatch", SearchText ?? string.Empty);
                return;
            }

            FollowEnd = false;
            NavigateToLine(found.LineNumber);
            StatusMessage = wrapped ? Loc.Get(forward ? "Vm_Browser_WrappedToStart" : "Vm_Browser_WrappedToEnd") : null;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                IsSearching = false;
            }
        }
    }

    [RelayCommand]
    private async Task CountMatchesAsync()
    {
        if (!TryCreateMatcher(out var isMatch))
        {
            return;
        }

        var cts = RestartSearch();
        var progress = new Progress<double>(p => SearchProgress = p);
        Func<long, bool>? visible = Lines.Filter is { } filter ? filter.Contains : null;
        IsSearching = true;
        try
        {
            var partial = IsFiltering;
            var count = await Task.Run(() => _index.CountMatches(isMatch, progress, cts.Token, visible), cts.Token);
            MatchCountText = Loc.Format("Vm_Browser_MatchCount", count);
            if (partial)
            {
                StatusMessage = Loc.Get("Vm_Browser_FilterStillRunning");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                IsSearching = false;
            }
        }
    }

    [RelayCommand]
    private void CancelSearch() => _searchCts?.Cancel();

    private bool TryCreateMatcher(out Func<string, bool> isMatch)
    {
        if (LineMatcher.TryCreate(SearchText, SearchIsRegex, SearchCaseSensitive, out isMatch, out var error))
        {
            return true;
        }

        StatusMessage = string.IsNullOrEmpty(SearchText) ? null : Loc.Format("Vm_Doc_InvalidFilterRegex", error ?? string.Empty);
        return false;
    }

    private CancellationTokenSource RestartSearch()
    {
        _searchCts?.Cancel();
        _searchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        SearchProgress = 0;
        return _searchCts;
    }

    /// <summary>Jumps the live document to the selected line when it's still inside the document's ring buffer.</summary>
    [RelayCommand]
    private void ShowInDocument()
    {
        if (SelectedLine is null || _showInDocument is null)
        {
            return;
        }

        StatusMessage = _showInDocument(SelectedLine.LineNumber) ? null : Loc.Get("Vm_Browser_NotInBuffer");
    }

    /// <summary>How the copied line is redacted; set by the shell.</summary>
    public RedactionService Redaction { get; set; } = RedactionService.Off;

    [RelayCommand]
    private Task CopySelected()
    {
        if (SelectedLine is not { Text: var text })
        {
            return Task.CompletedTask;
        }

        return Redaction.CopyAsync(r => r is null ? text : r.RedactLine(text), itemCount: 1, doneMessage: null, status => StatusMessage = status, textSize: text.Length);
    }

    // --- Filter: show only some of the file's lines -----------------------------------------------

    /// <summary>Same options as the live document's "Min Level" box.</summary>
    public IReadOnlyList<string> LevelOptions { get; } = [AnyLevel, .. LogLevelSeverity.Levels];

    [ObservableProperty]
    private string? _filterText;

    [ObservableProperty]
    private bool _filterIsRegex = true;

    [ObservableProperty]
    private bool _filterCaseSensitive;

    [ObservableProperty]
    private bool _filterExclude;

    [ObservableProperty]
    private string _minLevel = AnyLevel;

    /// <summary>A filter is applied to the list.</summary>
    [ObservableProperty]
    private bool _isFilterActive;

    [ObservableProperty]
    private bool _isFiltering;

    [ObservableProperty]
    private double _filterProgress;

    /// <summary>A scan has lasted long enough to be worth a progress bar (not so the small ones on file growth).</summary>
    [ObservableProperty]
    private bool _showFilterProgress;

    /// <summary>"{passing} of {total} lines" while a filter is applied.</summary>
    [ObservableProperty]
    private string? _filterCountText;

    /// <summary>The filter finished and no line passes it.</summary>
    [ObservableProperty]
    private bool _isFilterEmpty;

    /// <summary>The latest filter change being applied: debounce, then scan.</summary>
    public Task FilterTask { get; private set; } = Task.CompletedTask;

    partial void OnFilterTextChanged(string? value) => ScheduleFilter(TypingDebounce);

    partial void OnFilterIsRegexChanged(bool value) => ScheduleFilter(TimeSpan.Zero);

    partial void OnFilterCaseSensitiveChanged(bool value) => ScheduleFilter(TimeSpan.Zero);

    partial void OnFilterExcludeChanged(bool value) => ScheduleFilter(TimeSpan.Zero);

    partial void OnMinLevelChanged(string value) => ScheduleFilter(TimeSpan.Zero);

    [RelayCommand]
    private void ClearFilter()
    {
        FilterText = null;
        FilterExclude = false;
        MinLevel = AnyLevel;
        ScheduleFilter(TimeSpan.Zero); // don't wait out the typing debounce
    }

    private LineFilterSpec? _appliedSpec;

    private void ScheduleFilter(TimeSpan delay)
    {
        _debounceCts?.Cancel();
        var spec = new LineFilterSpec(
            FilterText,
            FilterIsRegex,
            FilterCaseSensitive,
            FilterExclude,
            LogLevelSeverity.Rank(MinLevel),
            _structuredView ? _formatId : null);
        if (spec.TryCreateFactory(out var createFilter, out var error))
        {
            _validText = (spec.Text, spec.IsRegex);
            StatusMessage = null;
        }
        else
        {
            // The pattern is probably half typed: keep the last one that compiled, and apply the other options to it.
            StatusMessage = Loc.Format("Vm_Doc_InvalidFilterRegex", error ?? string.Empty);
            spec = spec with { Text = _validText.Text, IsRegex = _validText.IsRegex };
            if (!spec.TryCreateFactory(out createFilter, out _))
            {
                return;
            }
        }

        _debounceCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        FilterTask = ApplyFilterAsync(spec, createFilter, delay, _debounceCts.Token);
    }

    private async Task ApplyFilterAsync(LineFilterSpec spec, Func<ILineFilter> createFilter, TimeSpan delay, CancellationToken debounce)
    {
        try
        {
            await Task.Delay(delay, debounce);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Options that change nothing (regex/case/exclude with no text) leave the view alone.
        var effective = !spec.IsActive ? null
            : string.IsNullOrEmpty(spec.Text) ? spec with { Text = null, IsRegex = false, CaseSensitive = false, Exclude = false }
            : spec;
        if (effective == _appliedSpec)
        {
            await _scanTask;
            return;
        }

        _appliedSpec = effective;
        var anchor = _anchorLine ?? SelectedLine?.LineNumber;
        _scanCts?.Cancel();
        _searchCts?.Cancel();
        MatchCountText = null;
        _scanTimer.Stop();
        IsFiltering = false;
        ShowFilterProgress = false;
        _publishedState = default;
        _publishedVersion = 0;
        IsFilterEmpty = false;
        FilterProgress = 0;

        try
        {
            if (effective is null)
            {
                _anchorLine = null;
                IsFilterActive = false;
                FilterCountText = null;
                Select(null);
                Lines.Filter = null;
                if (FollowEnd)
                {
                    NavigateToLine(TotalLines, focus: false);
                }
                else if (anchor is { } line)
                {
                    NavigateToLine(line, focus: false);
                }

                return;
            }

            _scanCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _anchorLine = anchor;
            _anchorFocus = false;
            _anchorReport = false;
            IsFilterActive = true;
            Select(null);
            Lines.Filter = new FilteredLineIndex(_index, WrapFilter?.Invoke(createFilter) ?? createFilter);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
        }

        _scanTask = ScanFilterAsync();
        await _scanTask;
    }

    /// <summary>Brings the applied filter up to date with the index, publishing matches as they are found. While
    /// the file is still being indexed it keeps following the indexer. A call while a scan is running doesn't start a
    /// second one: the running one goes round again.</summary>
    private Task ScanFilterAsync()
    {
        if (Lines.Filter is not { } filter || _scanCts is not { } cts || _cts.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        if (_scan is { Done: false } running && ReferenceEquals(running.Filter, filter))
        {
            running.Again = true;
            return running.Task;
        }

        var scan = _scan = new FilterScan(filter);
        scan.Task = RunScanAsync(scan, cts.Token);
        return scan.Task;
    }

    private async Task RunScanAsync(FilterScan scan, CancellationToken token)
    {
        var filter = scan.Filter;
        var progress = new Progress<double>(p =>
        {
            if (ReferenceEquals(Lines.Filter, filter))
            {
                FilterProgress = p;
            }
        });
        IsFiltering = true;
        _scanTimer.Start();
        _ = ShowProgressLaterAsync(scan, token);
        var completed = false;
        try
        {
            while (true)
            {
                scan.Again = false;
                var indexing = IsIndexing;
                FilterUpdatesStarted++;
                var whole = await Task.Run(() => filter.Update(progress, token), token);
                token.ThrowIfCancellationRequested();
                if (whole && !indexing && !scan.Again)
                {
                    break;
                }

                PublishFilter(completed: false);
                if (indexing || !whole)
                {
                    await Task.Delay(ScanRefreshInterval, token);
                }
            }

            completed = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
        }
        finally
        {
            scan.Done = true;
            if (ReferenceEquals(Lines.Filter, filter))
            {
                _scanTimer.Stop();
                IsFiltering = false;
                ShowFilterProgress = false;
            }
        }

        if (completed && ReferenceEquals(Lines.Filter, filter))
        {
            PublishFilter(completed: true);
        }
    }

    private async Task ShowProgressLaterAsync(FilterScan scan, CancellationToken token)
    {
        try
        {
            await Task.Delay(ProgressDelay, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!scan.Done && ReferenceEquals(Lines.Filter, scan.Filter))
        {
            ShowFilterProgress = true;
        }
    }

    private void SetAnchor(long lineNumber, bool focus, bool report)
    {
        _anchorLine = lineNumber;
        _anchorFocus = focus;
        _anchorReport = report;
    }

    /// <summary>Shows what the filter has found so far, keeping the selection, and positions on a pending line.</summary>
    private void PublishFilter(bool completed)
    {
        if (Lines.Filter is not { } filter || _cts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var selected = SelectedLine?.LineNumber;

            // The file was truncated or rewritten: stay around the line number the user was on.
            var version = filter.Version;
            if (_publishedVersion != 0 && version != _publishedVersion && selected is { } previous)
            {
                if (_anchorLine is null)
                {
                    SetAnchor(previous, focus: false, report: false);
                }

                Select(null);
                selected = null;
            }

            _publishedVersion = version;
            var count = filter.Count;
            var state = (Count: count, LastLine: count > 0 && filter.LinesFrom(count - 1, 1) is [var last] ? last : 0, Length: _index.FileLength);
            var grew = (state.Count, state.LastLine) != (_publishedState.Count, _publishedState.LastLine);
            if (state != _publishedState || Lines.IsFilterStale)
            {
                _publishedState = state;
                Lines.Refresh();
                if (selected is { } line && Lines.IndexOfLine(line) is var index && index >= 0)
                {
                    Select(Lines[index]);
                }
            }

            FilterCountText = Loc.Format("Vm_Browser_FilterCount", Lines.Count, _index.LineCount);
            IsFilterEmpty = completed && Lines.Count == 0;

            if (_anchorLine is { } anchor && !FollowEnd)
            {
                // Kept while nothing passes, so clearing the filter still returns there.
                var position = filter.PositionAtOrAfter(anchor);
                if (Lines.Count > 0 && (position < Lines.Count || completed))
                {
                    _anchorLine = null;
                    ScrollTo((int)Math.Min(position, Lines.Count - 1), _anchorFocus);
                    if (_anchorReport)
                    {
                        StatusMessage = SelectedLine!.LineNumber == anchor
                            ? null
                            : Loc.Format("Vm_Browser_LineFiltered", anchor, SelectedLine.LineNumber);
                    }
                }
            }
            else if (FollowEnd && Lines.Count > 0 && (grew || SelectedLine is null))
            {
                _anchorLine = null;
                ScrollTo(Lines.Count - 1, focus: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = Loc.Format("Vm_Browser_Failed", ex.Message);
        }
    }

    partial void OnFollowEndChanged(bool value)
    {
        if (value && Lines.Filter is not null && Lines.Count > 0)
        {
            _anchorLine = null;
            ScrollTo(Lines.Count - 1, focus: false);
        }
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        _scanTimer.Stop();
        _searchCts?.Cancel();
        _cts.Cancel();
    }
}
