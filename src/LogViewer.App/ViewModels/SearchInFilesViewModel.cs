using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogViewer.App.Localization;
using LogViewer.App.Services;
using LogViewer.Core.Redaction;
using LogViewer.Core.Search;
using LogViewer.Core.Tailing;

namespace LogViewer.App.ViewModels;

/// <summary>
/// Backs the non-modal "Search in files" window: one search over every open document, or over the files of a folder,
/// with the results grouped by file. Results arrive on a background task and reach the list in batches.
/// </summary>
public sealed partial class SearchInFilesViewModel : ObservableObject
{
    /// <summary>Rows added to the list per flush, so that thousands of results don't stall the window.</summary>
    public const int MaxRowsPerFlush = 500;

    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(100);

    private readonly ISearchInFilesHost _host;
    private readonly IMultiFileSearchService _searchService;
    private readonly IDialogService _dialogService;
    private readonly SearchInFilesState _state;

    // One per search, so that nothing of a superseded search can reach the list.
    private Run? _run;
    private RedactionSettings? _searchRedaction;

    public SearchInFilesViewModel(
        ISearchInFilesHost host, IMultiFileSearchService searchService, IDialogService dialogService, SearchInFilesState state)
    {
        _host = host;
        _searchService = searchService;
        _dialogService = dialogService;
        _state = state;

        var hasDocuments = host.Documents.Count > 0;
        _isFolderScope = !hasDocuments || state.IsFolderScope == true;
        _folder = state.Folder ?? (host.ActiveDocument is { } active ? Path.GetDirectoryName(FilePathOf(active).Path) ?? string.Empty : string.Empty);
        _patterns = state.Patterns ?? SearchFolder.DefaultPatterns;
        _includeSubfolders = state.IncludeSubfolders;
    }

    [ObservableProperty]
    private string _pattern = string.Empty;

    [ObservableProperty]
    private bool _isRegex;

    [ObservableProperty]
    private bool _isCaseSensitive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenDocumentsScope))]
    private bool _isFolderScope;

    [ObservableProperty]
    private string _folder;

    [ObservableProperty]
    private string _patterns;

    [ObservableProperty]
    private bool _includeSubfolders;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private SearchInFilesRow? _selectedRow;

    public bool IsOpenDocumentsScope
    {
        get => !IsFolderScope;
        set => IsFolderScope = !value;
    }

    public double LogFontSize => _host.LogFontSize;

    public ObservableCollection<SearchInFilesRow> Rows { get; } = [];

    private List<SearchFileGroup> Groups { get; } = [];

    partial void OnIsFolderScopeChanged(bool value) => _state.IsFolderScope = value;

    partial void OnFolderChanged(string value) => _state.Folder = value;

    partial void OnPatternsChanged(string value) => _state.Patterns = value;

    partial void OnIncludeSubfoldersChanged(bool value) => _state.IncludeSubfolders = value;

    [RelayCommand]
    private void BrowseFolder()
    {
        if (_dialogService.ShowOpenFolderDialog(Directory.Exists(Folder) ? Folder : null) is { } chosen)
        {
            Folder = chosen;
            IsFolderScope = true;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SearchAsync()
    {
        if (string.IsNullOrEmpty(Pattern))
        {
            StatusMessage = Loc.Get("Vm_Search_EnterPattern");
            return;
        }

        // Before anything is listed or read.
        if (!LineMatcher.TryCreate(Pattern, IsRegex, IsCaseSensitive, out _, out var error))
        {
            StatusMessage = Loc.Format("Vm_Search_Failed", error!);
            return;
        }

        if (IsFolderScope ? string.IsNullOrWhiteSpace(Folder) : _host.Documents.Count == 0)
        {
            StatusMessage = Loc.Get(IsFolderScope ? "Vm_Files_NoFolder" : "Vm_Files_NoDocuments");
            return;
        }

        _run?.Cancel.Cancel();
        var run = new Run();
        _run = run;
        Rows.Clear();
        Groups.Clear();
        IsSearching = true;

        var token = run.Cancel.Token;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = FlushInterval };
        timer.Tick += (_, _) => Flush(run);
        var query = new MultiSearchQuery(Pattern, IsRegex, IsCaseSensitive, CreateExcerptAnalyzerFactory());
        try
        {
            if (IsFolderScope)
            {
                StatusMessage = Loc.Get("Vm_Files_Listing");
                var (folder, patterns, recurse) = (Folder.Trim(), Patterns, IncludeSubfolders);
                var found = await Task.Run(() => SearchFolder.Enumerate(folder, patterns, recurse, token), token);
                run.Targets = [.. found.Targets.Select(DescribeFile)];
                run.UnreadableFolders = found.UnreadableFolders;
            }
            else
            {
                run.Targets = SnapshotDocuments();
            }

            token.ThrowIfCancellationRequested();
            StatusMessage = Loc.Get("Vm_Search_Searching");
            timer.Start();
            var targets = run.Targets.Select(t => t.Target).ToList();
            await Task.Run(
                async () =>
                {
                    await foreach (var update in _searchService.SearchAsync(targets, query, token).ConfigureAwait(false))
                    {
                        // In slices, so that a flush can stop between them.
                        foreach (var slice in update.Matches.Chunk(MaxRowsPerFlush).DefaultIfEmpty([]))
                        {
                            run.Updates.Enqueue(update with { Matches = slice });
                        }
                    }
                },
                token);

            // The timer shows what is left, a slice at a time; the summary waits for it.
            while (run == _run && !run.Updates.IsEmpty)
            {
                await Task.Delay(FlushInterval, token);
            }

            if (run == _run)
            {
                StatusMessage = Summary(run, cancelled: false);
            }
        }
        catch (OperationCanceledException)
        {
            // One more slice; what is still queued is dropped, and the summary counts what is listed.
            Flush(run);
            run.Updates.Clear();
            if (run == _run)
            {
                StatusMessage = Summary(run, cancelled: true);
            }
        }
        catch (Exception ex)
        {
            if (run == _run)
            {
                StatusMessage = Loc.Format("Vm_Search_Failed", ex.Message);
            }
        }
        finally
        {
            timer.Stop();
            if (run == _run)
            {
                IsSearching = false;
            }
        }
    }

    [RelayCommand]
    private void CancelSearch() => _run?.Cancel.Cancel();

    /// <summary>Called when the window closes.</summary>
    public void Close()
    {
        _run?.Cancel.Cancel();
        _run = null;
        IsSearching = false;
    }

    // --- Targets ------------------------------------------------------------------------------------

    /// <summary>The path that opens a document's file again: for a compressed one the archive, not the temporary copy.</summary>
    private static (string? Path, string? Entry) FilePathOf(TailDocumentViewModel document)
    {
        if (document.SearchableEventLogFile is { } evtx)
        {
            return (evtx, null);
        }

        if (document.SearchableFilePath is not { } searched)
        {
            return (null, null);
        }

        // The session key of a file is its path, or "archive!entry".
        if (document.Kind == Core.Configuration.TailSourceKind.File)
        {
            var key = document.SessionKey;
            if (File.Exists(key))
            {
                return (key, null);
            }

            for (var i = key.IndexOf('!'); i >= 0; i = key.IndexOf('!', i + 1))
            {
                if (File.Exists(key[..i]))
                {
                    return (key[..i], key[(i + 1)..]);
                }
            }
        }

        return (searched, null);
    }

    /// <summary>Called on the UI thread: everything a document contributes is copied here.</summary>
    private List<TargetInfo> SnapshotDocuments()
    {
        var targets = new List<TargetInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var document in _host.Documents)
        {
            var (path, entry) = FilePathOf(document);
            var folder = path is null ? string.Empty : Path.GetDirectoryName(path) ?? string.Empty;
            var name = document.DisplayTitle;
            if (document.SearchableFilePath is { } file)
            {
                if (seen.Add("file:" + Path.GetFullPath(file)))
                {
                    targets.Add(new(SearchTarget.File(file), name, folder, false, new(path, entry, document, file)));
                }
            }
            else if (document.SearchableEventLogFile is { } evtx)
            {
                if (seen.Add("file:" + Path.GetFullPath(evtx)))
                {
                    targets.Add(new(SearchTarget.Evtx(evtx), name, folder, false, new(path, null, document, evtx)));
                }
            }
            else if (document.SearchableEventLog is { } channel)
            {
                var filters = System.Text.Json.JsonSerializer.Serialize(channel.Filters);
                if (seen.Add($"channel:{channel.Channel}|{filters}"))
                {
                    targets.Add(new(SearchTarget.Channel(channel.Channel, [.. channel.Filters]), name, string.Empty, false, new(null, null, document)));
                }
            }
            else
            {
                var lines = document.Lines.Where(l => l.LineNumber > 0).Select(l => new NumberedLine(l.LineNumber, l.Text)).ToArray();
                targets.Add(new(SearchTarget.InMemory(name, lines), name, string.Empty, true, new(null, null, document)));
            }
        }

        return targets;
    }

    private static TargetInfo DescribeFile(SearchTarget target)
    {
        var name = Path.GetFileName(target.Path);
        var source = new SearchResultSource(target.Path, target.Entry);
        return new(
            target, target.Entry is null ? name : $"{name} \u203a {target.Entry}",
            Path.GetDirectoryName(target.Path) ?? string.Empty, false, source);
    }

    // --- Results ------------------------------------------------------------------------------------

    private void Flush(Run run)
    {
        if (run != _run || run.Updates.IsEmpty)
        {
            return;
        }

        var added = 0;
        while (added < MaxRowsPerFlush && run.Updates.TryDequeue(out var update))
        {
            Apply(run, update);
            added += update.Matches.Count;
        }

        if (IsSearching && run.Progress is { } p)
        {
            StatusMessage = Loc.Format("Vm_Files_Progress", p.FilesDone, p.FilesTotal, p.Matches, p.Skipped, p.Failed);
        }
    }

    private void Apply(Run run, MultiSearchUpdate update)
    {
        run.Progress = update.Progress;
        run.IsLimited |= update.IsLimited || update.Progress.IsLimited;

        // Groups are kept in target order.
        var position = Groups.FindIndex(g => g.TargetIndex >= update.TargetIndex);
        position = position < 0 ? Groups.Count : position;
        SearchFileGroup group;
        if (position < Groups.Count && Groups[position].TargetIndex == update.TargetIndex)
        {
            group = Groups[position];
        }
        else
        {
            // Files without matches aren't listed, failed ones are.
            if (update.Matches.Count == 0 && update.Error is null)
            {
                return;
            }

            var info = run.Targets[update.TargetIndex];
            group = new SearchFileGroup(update.TargetIndex, info.Name, info.Folder, info.IsBufferOnly, info.Source);
            var row = position == Groups.Count ? Rows.Count : Rows.IndexOf(Groups[position]);
            Groups.Insert(position, group);
            Rows.Insert(row, group);
        }

        if (update.Matches.Count > 0)
        {
            var end = position + 1 < Groups.Count ? Rows.IndexOf(Groups[position + 1]) : Rows.Count;
            foreach (var match in update.Matches)
            {
                var row = new SearchMatchRow(group, match);
                group.Matches.Add(row);
                if (group.IsExpanded)
                {
                    Rows.Insert(end++, row);
                }
            }
        }

        group.IsLimited |= update.IsLimited;
        group.Error = update.Error ?? group.Error;
        group.CountText = group.Matches.Count == 1
            ? Loc.Get("Vm_Files_MatchesOne")
            : Loc.Format("Vm_Files_MatchesMany", group.Matches.Count);
    }

    private string Summary(Run run, bool cancelled)
    {
        var p = run.Progress;
        var summary = Loc.Format(
            "Vm_Files_Summary", Groups.Sum(g => g.Matches.Count), Groups.Count(g => g.Matches.Count > 0), p?.FilesSearched ?? 0,
            p?.Skipped ?? 0, p?.Failed ?? 0);
        if (run.UnreadableFolders > 0)
        {
            summary += " " + Loc.Format("Vm_Files_UnreadableFolders", run.UnreadableFolders);
        }

        if (run.IsLimited)
        {
            summary += " " + Loc.Format("Vm_Files_Limited", MultiFileSearchService.MaxMatchesPerFile, MultiFileSearchService.MaxTotalMatches);
        }

        return cancelled ? summary + " " + Loc.Get("Vm_Files_Cancelled") : summary;
    }

    public void Toggle(SearchFileGroup group) => SetExpanded(group, !group.IsExpanded);

    public void SetExpanded(SearchFileGroup group, bool expanded)
    {
        if (group.IsExpanded == expanded)
        {
            return;
        }

        var index = Rows.IndexOf(group);
        if (index < 0)
        {
            return;
        }

        group.IsExpanded = expanded;
        if (expanded)
        {
            foreach (var match in group.Matches)
            {
                Rows.Insert(++index, match);
            }
        }
        else
        {
            if (SelectedRow is SearchMatchRow selected && selected.Group == group)
            {
                SelectedRow = group;
            }

            for (var i = 0; i < group.Matches.Count; i++)
            {
                Rows.RemoveAt(index + 1);
            }
        }
    }

    /// <summary>Opens a match in its document; on a header, collapses or expands the file.</summary>
    [RelayCommand]
    private void OpenSelected()
    {
        switch (SelectedRow)
        {
            case SearchFileGroup group:
                Toggle(group);
                break;
            case SearchMatchRow row:
                _host.OpenSearchResult(
                    row.Group.Source, [.. row.Group.Matches.Select(m => m.Match)], row.Group.Matches.IndexOf(row),
                    message => StatusMessage = message);
                break;
        }
    }

    // --- Copy ---------------------------------------------------------------------------------------

    /// <summary>Lines too long to keep are cut: only the whole line can tell what in the excerpt is sensitive, so it is
    /// analysed while searching.</summary>
    private Func<Func<string, int, int, ExcerptRedaction?>>? CreateExcerptAnalyzerFactory()
    {
        var redaction = _host.Redaction;
        _searchRedaction = redaction.IsEnabled ? redaction.Settings : null;
        if (_searchRedaction is null)
        {
            return null;
        }

        return () =>
        {
            try
            {
                var redactor = redaction.CreateRedactor();
                return (line, start, length) => redactor?.AnalyzeExcerpt(line, start, length);
            }
            catch (InvalidRedactionRuleException)
            {
                return (_, _, _) => null; // copying reports the rule
            }
        };
    }

    /// <summary>The selected matches; a selected header stands for all of its file's.</summary>
    [RelayCommand]
    private Task CopySelected(IList? selected)
    {
        var chosen = new HashSet<object>((selected ?? (SelectedRow is { } row ? new[] { row } : Array.Empty<object>())).Cast<object>());
        return CopyAsync([.. Groups.SelectMany(g => chosen.Contains(g) ? g.Matches : g.Matches.Where(chosen.Contains))]);
    }

    [RelayCommand]
    private Task CopyAll() => CopyAsync([.. Groups.SelectMany(g => g.Matches)]);

    private Task CopyAsync(IReadOnlyList<SearchMatchRow> rows)
    {
        if (rows.Count == 0)
        {
            return Task.CompletedTask;
        }

        var sameSettings = ReferenceEquals(_searchRedaction, _host.Redaction.Settings);
        var done = rows.Count == 1 ? Loc.Get("Vm_Files_CopiedOne") : Loc.Format("Vm_Files_CopiedMany", rows.Count);
        return _host.Redaction.CopyAsync(
            redactor => BuildText(rows, redactor, sameSettings),
            rows.Count, done, message => StatusMessage = message, rows.Sum(r => (long)r.Match.Text.Length));
    }

    private static string BuildText(IReadOnlyList<SearchMatchRow> rows, Redactor? redactor, bool sameSettings)
    {
        if (redactor is not null)
        {
            // Every secret first, also those of the whole of a cut line: they are hidden wherever they appear.
            foreach (var match in rows.Select(r => r.Match))
            {
                if (match.Redaction is { } excerpted)
                {
                    redactor.Collect(excerpted);
                }
                else
                {
                    redactor.Collect(match.Text);
                }
            }
        }

        var text = new StringBuilder();
        SearchFileGroup? group = null;
        foreach (var row in rows)
        {
            if (row.Group != group)
            {
                group = row.Group;
                var header = group.Folder.Length == 0 ? group.Name : Path.Combine(group.Folder, group.Name);
                text.AppendLine(redactor?.Redact(header) ?? header);
            }

            var line = redactor is null ? row.Match.Text
                : !row.Match.IsExcerpt ? redactor.Redact(row.Match.Text)
                : sameSettings && row.Match.Redaction is { } excerpted ? RedactExcerpt(redactor, row.Match.Text, excerpted)
                : Redactor.HiddenLine; // cut before redaction was turned on or changed: search again
            text.Append("  ").Append(row.LineNumber).Append(": ").AppendLine(line);
        }

        return text.ToString();
    }

    private static string RedactExcerpt(Redactor redactor, string text, ExcerptRedaction excerpted)
    {
        // The ellipses aren't part of the line.
        var (from, to) = (excerpted.ClippedStart ? 1 : 0, excerpted.ClippedEnd ? 1 : 0);
        var redacted = redactor.RedactExcerpt(text[from..^to], excerpted);
        return text[..from] + redacted + text[(text.Length - to)..];
    }

    private sealed record TargetInfo(SearchTarget Target, string Name, string Folder, bool IsBufferOnly, SearchResultSource Source);

    private sealed class Run
    {
        public CancellationTokenSource Cancel { get; } = new();

        public ConcurrentQueue<MultiSearchUpdate> Updates { get; } = new();

        public IReadOnlyList<TargetInfo> Targets { get; set; } = [];

        public MultiSearchProgress? Progress { get; set; }

        public bool IsLimited { get; set; }

        public int UnreadableFolders { get; set; }
    }
}
