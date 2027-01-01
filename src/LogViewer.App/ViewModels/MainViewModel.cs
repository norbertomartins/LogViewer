using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogViewer.App.Localization;
using LogViewer.App.Models;
using LogViewer.App.Services;
using LogViewer.Core.Analysis;
using LogViewer.Core.Annotations;
using LogViewer.Core.BlockDiff;
using LogViewer.Core.Configuration;
using LogViewer.Core.EventLogging;
using LogViewer.Core.ExternalTools;
using LogViewer.Core.Highlighting;
using LogViewer.Core.Indexing;
using LogViewer.Core.Redaction;
using LogViewer.Core.Reporting;
using LogViewer.Core.Search;
using LogViewer.Core.Services.Diagnostics;
using LogViewer.Core.Structured;
using LogViewer.Core.Tailing;
using LogViewer.Core.Theming;

namespace LogViewer.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable, ISearchInFilesHost
{
    private readonly ISettingsStore _settingsStore;
    private readonly IDialogService _dialogService;
    private readonly RedactionService _redaction;
    private readonly ILineAnnotationStore _annotationStore;
    private readonly IFullTextSearchService _fileSearchService;
    private readonly IEventLogSearchService _eventLogSearchService;
    private readonly ISimilarBlockFinder _blockFinder;
    private readonly IPatternFrequencyAnalyzer _patternAnalyzer;
    private readonly ThemeService _themeService;
    private readonly ISoundAlertPlayer _soundAlertPlayer;
    private readonly INotificationService _notificationService;
    private readonly AppSettings _settings;
    private readonly IMultiFileSearchService _multiFileSearchService;
    private readonly SearchInFilesState _searchInFilesState = new();
    private readonly ProcessStatsService _processStats = new();
    private readonly DispatcherTimer _statsTimer;
    private ThemeBaseMode _currentThemeMode;

    [ObservableProperty]
    private TailDocumentViewModel? _activeDocument;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string _windowTitle = "LogViewer";

    [ObservableProperty]
    private bool _detailPanelHoverOpen;

    /// <summary>View menu toggle for the bottom status bar; persisted to the layout settings.</summary>
    [ObservableProperty]
    private bool _isStatusBarVisible = true;

    /// <summary>Right-aligned performance readout in the status bar: throughput, ring-buffer fill and
    /// memory, and UI dispatch latency — so a live regression is visible without opening a profiler.</summary>
    [ObservableProperty]
    private string _performanceStatus = string.Empty;

    public MainViewModel(
        ISettingsStore settingsStore,
        AppSettings settings,
        IDialogService dialogService,
        DockingWindowModeHost host,
        IFullTextSearchService fileSearchService,
        IEventLogSearchService eventLogSearchService,
        ISimilarBlockFinder blockFinder,
        IPatternFrequencyAnalyzer patternAnalyzer,
        ThemeService themeService,
        ISoundAlertPlayer soundAlertPlayer,
        INotificationService notificationService,
        ILineAnnotationStore annotationStore,
        IMultiFileSearchService multiFileSearchService)
    {
        _multiFileSearchService = multiFileSearchService;
        _annotationStore = annotationStore;
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _redaction = new RedactionService(() => settings.Redaction, dialogService);
        _fileSearchService = fileSearchService;
        _eventLogSearchService = eventLogSearchService;
        _blockFinder = blockFinder;
        _patternAnalyzer = patternAnalyzer;
        _themeService = themeService;
        _notificationService = notificationService;
        _soundAlertPlayer = soundAlertPlayer;
        Host = host;

        _settings = settings;
        _detailPanelHoverOpen = settings.Layout.DetailPanelHoverOpen;
        _isStatusBarVisible = settings.Layout.IsStatusBarVisible;
        Host.Mode = _settings.Layout.LastWindowMode;

        _currentThemeMode = _themeService.ResolveActiveTheme(_settings).BaseMode;
        _themeService.ThemeApplied += OnThemeApplied;

        // Before RestoreSession: restored documents may auto-detect (or have pinned) a custom format.
        LogLineParsers.SetCustomFormats(_settings.CustomLogFormats);

        if (_settings.RestorePreviousSessionOnStartup)
        {
            RestoreSession();
        }

        _statsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => UpdateWindowTitle();
        _statsTimer.Start();
        UpdateWindowTitle();

        RefreshHighlightPresetToggles();
    }

    private void OnThemeApplied()
    {
        _currentThemeMode = _themeService.ResolveActiveTheme(_settings).BaseMode;
        foreach (var document in Documents)
        {
            document.ApplyThemeMode(_currentThemeMode);
        }
    }

    private void UpdateWindowTitle()
    {
        var totalLines = Documents.Sum(d => d.TotalLinesAppended);
        var snapshot = _processStats.Sample(totalLines);
        WindowTitle = Loc.Format(
            "Vm_WindowTitle", snapshot.WorkingSetMb, snapshot.CpuPercent, snapshot.LinesPerSecond, ThisAssembly.AssemblyInformationalVersion);

        if (Documents.Count == 0)
        {
            PerformanceStatus = string.Empty;
            return;
        }

        var bufferedLines = Documents.Sum(d => (long)d.BufferedLineCount);
        var bufferedMb = Documents.Sum(d => d.BufferedTextBytes) / (1024.0 * 1024.0);
        var worstLatency = Documents.Max(d => d.DispatchLatencyMs);
        PerformanceStatus = Loc.Format("Vm_PerformanceStatus",
            snapshot.LinesPerSecond, bufferedLines, bufferedMb, worstLatency, snapshot.WorkingSetMb);
    }

    public DockingWindowModeHost Host { get; }

    public ObservableCollection<TailDocumentViewModel> Documents => Host.Documents;

    /// <summary>The "Recent Files" menu only shows files (text and .evtx) — <see cref="RecentSources"/> restore-tracks
    /// all three source kinds, so this filters back down to what that menu should display.</summary>
    public IReadOnlyList<TailSourceSettings> RecentFiles => _settings.RecentSources
        .Where(r => r.Kind is TailSourceKind.File or TailSourceKind.EventLogFile).ToList();

    /// <summary>Exposed read-only so <c>MainWindow</c> can apply the saved window bounds/docking layout on load.</summary>
    public WindowLayoutSettings WindowLayout => _settings.Layout;

    [RelayCommand]
    private void OpenFile()
    {
        var paths = _dialogService.ShowOpenFileDialog();
        if (paths is null)
        {
            return;
        }

        foreach (var path in paths)
        {
            OpenPathInteractive(path);
        }
    }

    /// <summary>Opens a user-chosen file. A zip with several files first asks which one (or all of them) through the
    /// command-palette picker; everything else goes straight to <see cref="OpenPath"/>.</summary>
    public void OpenPathInteractive(string path)
    {
        IReadOnlyList<ArchiveEntry> entries = [];
        try
        {
            if (CompressedLogFile.Detect(path) == CompressionKind.Zip)
            {
                entries = CompressedLogFile.ListZipEntries(path);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            StatusMessage = ex.Message;
            return;
        }

        if (entries.Count <= 1)
        {
            OpenPath(path);
            return;
        }

        const int MaxOpenAll = 20;
        var archiveName = Path.GetFileName(path);
        var category = Loc.Format("Palette_Cat_Archive", archiveName);
        var choices = new List<PaletteCommand>
        {
            new(Loc.Format("Palette_OpenAllEntriesFmt", Math.Min(entries.Count, MaxOpenAll)), category, () =>
            {
                foreach (var entry in entries.Take(MaxOpenAll))
                {
                    OpenPath(path, entry.FullName);
                }
            }),
        };
        choices.AddRange(entries.Select(e => new PaletteCommand(
            $"📦 {e.FullName}", category, () => OpenPath(path, e.FullName), $"{e.Length / 1024.0:N0} KB")));

        _dialogService.ShowCommandPalette(choices)?.Execute();
    }

    /// <summary>Opens (or activates) a file-backed document. Compressed files are decompressed once to a temp copy;
    /// for a zip, <paramref name="archiveEntry"/> picks the entry (default: the largest).</summary>
    public TailDocumentViewModel OpenPath(string path, string? archiveEntry = null)
    {
        var fullPath = Path.GetFullPath(path);
        if (archiveEntry is null && EvtxFile.IsEvtx(fullPath))
        {
            return OpenEventLogFile(fullPath);
        }

        if (archiveEntry is null && CompressedLogFile.Detect(fullPath) == CompressionKind.Zip)
        {
            try
            {
                archiveEntry = CompressedLogFile.ListZipEntries(fullPath).FirstOrDefault()?.FullName;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                archiveEntry = null;
            }
        }

        var dedupKey = ComputeDedupKey(TailSourceKind.File, fullPath, null, null, archiveEntry);
        if (!TryActivateExisting(dedupKey, out var document))
        {
            // Compressed files (.gz/.bz2/.zst/.zip) can't be tailed incrementally — decompress once and open the
            // plain copy, keeping the original path (and zip entry) for the recent-list and the tab title.
            string openPath;
            try
            {
                openPath = CompressedLogFile.Materialize(fullPath, archiveEntry);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                openPath = fullPath;
            }

            var isCompressed = !string.Equals(openPath, fullPath, StringComparison.OrdinalIgnoreCase);
            var options = new TailSourceOptions { PollInterval = TimeSpan.FromMilliseconds(250) };
            var source = new FileTailSource(openPath, options);
            var detectedFormatId = LogLineParsers.DetectFile(openPath);
            var formatOverride = FindExistingFormatOverride(TailSourceKind.File, fullPath, pattern: null, eventLogChannel: null);
            var isStructuredView = FindExistingOverride(TailSourceKind.File, fullPath, pattern: null, eventLogChannel: null)
                ?? detectedFormatId is not null;
            document = AddDocument(source, openPath,
                title: archiveEntry is not null ? $"{Path.GetFileName(fullPath)} › {archiveEntry}"
                    : isCompressed ? Path.GetFileName(fullPath) : null,
                isStructuredView: isStructuredView,
                structuredFormatId: formatOverride ?? detectedFormatId,
                structuredFormatManuallyChosen: formatOverride is not null);
            document.SessionKey = dedupKey;
        }

        RecordRecent(new TailSourceSettings { Kind = TailSourceKind.File, Path = fullPath, ArchiveEntry = archiveEntry });
        return document!;
    }

    /// <summary>Opens (or activates) an exported Windows event log file, read once rather than tailed.</summary>
    private TailDocumentViewModel OpenEventLogFile(string fullPath)
    {
        var dedupKey = ComputeDedupKey(TailSourceKind.EventLogFile, fullPath, null, null);
        if (!TryActivateExisting(dedupKey, out var document))
        {
            var source = new EvtxFileSource(fullPath, _settings.RingBufferCapacity);
            document = AddDocument(source, dedupKey,
                isStructuredView: FindExistingOverride(TailSourceKind.EventLogFile, fullPath, pattern: null, eventLogChannel: null) ?? false);
        }

        RecordRecent(new TailSourceSettings { Kind = TailSourceKind.EventLogFile, Path = fullPath });
        return document!;
    }

    /// <summary>Looks up whether a previously-saved recent-source entry for this dedup key has an explicit
    /// (non-auto) <see cref="TailSourceSettings.IsStructuredView"/> choice, before <see cref="RecordRecent"/>
    /// discards that entry in favor of a fresh one synced from the live document at save time.</summary>
    private bool? FindExistingOverride(TailSourceKind kind, string path, string? pattern, string? eventLogChannel)
    {
        var dedupKey = ComputeDedupKey(kind, path, pattern, eventLogChannel);
        return _settings.RecentSources
            .FirstOrDefault(r => string.Equals(ComputeDedupKey(r), dedupKey, StringComparison.OrdinalIgnoreCase))
            ?.IsStructuredView;
    }

    /// <summary>The persisted manual structured-format override (<c>serilog</c>/<c>ndjson</c>/…) for this
    /// source's dedup key, or null when the user has never pinned a format for it.</summary>
    private string? FindExistingFormatOverride(TailSourceKind kind, string path, string? pattern, string? eventLogChannel)
    {
        var dedupKey = ComputeDedupKey(kind, path, pattern, eventLogChannel);
        return _settings.RecentSources
            .FirstOrDefault(r => string.Equals(ComputeDedupKey(r), dedupKey, StringComparison.OrdinalIgnoreCase))
            ?.StructuredFormatId;
    }

    [RelayCommand]
    private void OpenRecentFile(string path) => OpenPath(path);

    [RelayCommand]
    private void OpenDirectoryWatch() => PromptOpenDirectoryWatch(initialDirectoryPath: null);

    /// <summary>Prompts for a directory-watch pattern, pre-filling the directory (e.g. from a drag-drop) when given.</summary>
    public void PromptOpenDirectoryWatch(string? initialDirectoryPath)
    {
        var selection = _dialogService.ShowOpenDirectoryWatchDialog(initialDirectoryPath);
        if (selection is null)
        {
            return;
        }

        OpenDirectoryWatch(selection.DirectoryPath, selection.Pattern, selection.AutoSwitchToLatestFile);
    }

    public TailDocumentViewModel OpenDirectoryWatch(string directoryPath, string pattern, bool autoSwitchToLatestFile)
    {
        var fullDirectory = Path.GetFullPath(directoryPath);
        var dedupKey = ComputeDedupKey(TailSourceKind.DirectoryWatch, fullDirectory, pattern, null);

        if (!TryActivateExisting(dedupKey, out var document))
        {
            var options = new TailSourceOptions { PollInterval = TimeSpan.FromMilliseconds(250) };
            var source = new DirectoryWatchTailSource(fullDirectory, pattern, autoSwitchToLatestFile, options);
            var title = $"{pattern} ({Path.GetFileName(fullDirectory.TrimEnd(Path.DirectorySeparatorChar))})";

            // ActiveFilePath is only known after the ctor's Start(), but StructuredFormatId is fixed at
            // construction — so detect the format from the most-recently-modified match up front.
            var candidateFile = SafeLatestMatch(fullDirectory, pattern);
            var detectedFormatId = candidateFile is not null ? LogLineParsers.DetectFile(candidateFile) : null;
            var overrideValue = FindExistingOverride(TailSourceKind.DirectoryWatch, fullDirectory, pattern, eventLogChannel: null);
            var formatOverride = FindExistingFormatOverride(TailSourceKind.DirectoryWatch, fullDirectory, pattern, eventLogChannel: null);

            document = AddDocument(source, dedupKey, title,
                structuredFormatId: formatOverride ?? detectedFormatId,
                structuredFormatManuallyChosen: formatOverride is not null);
            document.IsStructuredView = overrideValue ?? detectedFormatId is not null;
        }

        RecordRecent(new TailSourceSettings
        {
            Kind = TailSourceKind.DirectoryWatch,
            Path = fullDirectory,
            WildcardPattern = pattern,
            AutoSwitchToLatestFile = autoSwitchToLatestFile,
        });
        return document!;
    }

    [RelayCommand]
    private void OpenEventLog()
    {
        var selection = _dialogService.ShowOpenEventLogDialog();
        if (selection is null)
        {
            return;
        }

        OpenEventLog(selection.ChannelName, selection.Filters);
    }

    public TailDocumentViewModel OpenEventLog(string channelName, IReadOnlyList<EventLogFilterRule> filters)
    {
        var dedupKey = ComputeDedupKey(TailSourceKind.EventLog, string.Empty, null, channelName);

        if (!TryActivateExisting(dedupKey, out var document))
        {
            var source = new WindowsEventLogSource(channelName, filters);
            document = AddDocument(source, dedupKey, $"[EventLog] {channelName}", channelName, filters);
        }

        RecordRecent(new TailSourceSettings
        {
            Kind = TailSourceKind.EventLog,
            EventLogChannelName = channelName,
            EventLogFilters = filters.ToList(),
        });
        return document!;
    }

    [RelayCommand]
    private void OpenRemoteEndpoint()
    {
        var selection = _dialogService.ShowOpenHttpTailDialog();
        if (selection is not null)
        {
            OpenRemoteEndpoint(selection.Url, selection.Mode, selection.Headers);
        }
    }

    /// <summary>Opens a remote log endpoint. A <c>ws://</c>/<c>wss://</c> URL is tailed over a WebSocket;
    /// an <c>http(s)://</c> URL is streamed or polled per <paramref name="mode"/>.</summary>
    public TailDocumentViewModel OpenRemoteEndpoint(string url, string mode, IReadOnlyList<string> headers)
    {
        var uri = new Uri(url);
        var isWebSocket = uri.Scheme is "ws" or "wss";
        var dedupKey = $"remote:{url}";

        if (!TryActivateExisting(dedupKey, out var document))
        {
            var headerMap = ParseHeaderLines(headers);
            ITailSource source = isWebSocket
                ? new WebSocketTailSource(uri, new WebSocketTailOptions { Headers = headerMap })
                : new HttpTailSource(uri, new HttpTailOptions
                {
                    Mode = Enum.TryParse<HttpTailMode>(mode, ignoreCase: true, out var m) ? m : HttpTailMode.Auto,
                    Headers = headerMap,
                });
            document = AddDocument(source, dedupKey, $"[{(isWebSocket ? "WS" : "HTTP")}] {uri.Host}");
        }

        RecordRecent(new TailSourceSettings
        {
            Kind = isWebSocket ? TailSourceKind.RemoteWebSocket : TailSourceKind.RemoteHttp,
            Path = url,
            HttpMode = mode,
            HttpHeaders = headers.ToList(),
        });
        return document!;
    }

    private static Dictionary<string, string> ParseHeaderLines(IEnumerable<string> lines)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var idx = line.IndexOf(':');
            if (idx > 0)
            {
                result[line[..idx].Trim()] = line[(idx + 1)..].Trim();
            }
        }

        return result;
    }

    [RelayCommand]
    private void OpenMergedFiles()
    {
        var paths = _dialogService.ShowOpenMergedSourcesDialog();
        if (paths is { Count: >= 2 } && paths.FirstOrDefault(EvtxFile.IsEvtx) is { } eventLogFile)
        {
            // Merging interleaves text lines; an .evtx is binary and would only add garbage.
            StatusMessage = Loc.Format("Vm_Merge_EvtxNotSupported", Path.GetFileName(eventLogFile));
            return;
        }

        if (paths is not { Count: >= 2 })
        {
            if (paths is { Count: 1 })
            {
                OpenPath(paths[0]);
            }

            return;
        }

        OpenMergedFiles(paths.Select(Path.GetFullPath).ToList());
    }

    public TailDocumentViewModel OpenMergedFiles(IReadOnlyList<string> paths)
    {
        var ordered = paths.Select(Path.GetFullPath).ToList();
        var dedupKey = MergedDedupKey(ordered);

        if (!TryActivateExisting(dedupKey, out var document))
        {
            var options = new TailSourceOptions { PollInterval = TimeSpan.FromMilliseconds(250) };
            var source = new MergedTailSource(ordered, options);

            // Detect a structured format from the underlying files (read raw, before the merge prefix).
            var detectedFormatId = ordered
                .Select(p => File.Exists(p) ? LogLineParsers.DetectFile(p) : null)
                .FirstOrDefault(f => f is not null);

            document = AddDocument(source, dedupKey, source.DisplayName,
                isStructuredView: detectedFormatId is not null,
                structuredFormatId: detectedFormatId);
        }

        RecordRecent(new TailSourceSettings { Kind = TailSourceKind.MergedFiles, Path = dedupKey, MergedPaths = ordered });
        return document!;
    }

    /// <summary>Order-independent dedup key for a merged-files source.</summary>
    private static string MergedDedupKey(IEnumerable<string> paths) =>
        "merged:" + string.Join('|', paths.Select(p => p.ToLowerInvariant()).OrderBy(p => p, StringComparer.Ordinal));

    [RelayCommand]
    private void OpenProcessTail()
    {
        var s = _dialogService.ShowOpenProcessTailDialog();
        if (s is not null)
        {
            OpenProcessTail(s.FileName, s.Arguments, s.RestartOnExit);
        }
    }

    public TailDocumentViewModel OpenProcessTail(string fileName, string arguments, bool restartOnExit)
    {
        var dedupKey = $"proc:{fileName} {arguments}".TrimEnd();

        if (!TryActivateExisting(dedupKey, out var document))
        {
            var source = new ProcessTailSource(new ProcessTailOptions
            {
                FileName = fileName,
                Arguments = arguments,
                RestartOnExit = restartOnExit,
            });
            document = AddDocument(source, dedupKey, source.DisplayName);
        }

        RecordRecent(new TailSourceSettings
        {
            Kind = TailSourceKind.Process,
            Path = dedupKey,
            ProcessFileName = fileName,
            ProcessArguments = arguments,
            ProcessRestartOnExit = restartOnExit,
        });
        return document!;
    }

    /// <summary>Follows a Docker container's or Kubernetes pod's logs — a <c>docker/kubectl logs -f</c> process tail,
    /// so it relaunches if the stream drops and is restored with the session like any command tail.</summary>
    [RelayCommand]
    private void OpenContainerLogs()
    {
        var request = _dialogService.ShowOpenContainerLogsDialog();
        if (request is null)
        {
            return;
        }

        var (fileName, arguments) = ContainerLogs.BuildCommand(request);
        OpenProcessTail(fileName, arguments, restartOnExit: true);
    }

    [RelayCommand]
    private void OpenSshTail()
    {
        var s = _dialogService.ShowOpenSshTailDialog();
        if (s is null)
        {
            return;
        }

        var options = new SshTailOptions
        {
            Host = s.Host,
            Port = s.Port,
            Username = s.Username,
            Password = s.Password,
            PrivateKeyPath = s.PrivateKeyPath,
            PrivateKeyPassphrase = s.PrivateKeyPassphrase,
            Command = s.Command,
            ExpectedHostKeyFingerprintSha256 = s.HostKeyFingerprintSha256,
            AcceptAnyHostKey = s.AcceptAnyHostKey,
        };
        OpenSshTail(options);

        RecordRecent(new TailSourceSettings
        {
            Kind = TailSourceKind.Ssh,
            Path = SshDedupKey(options),
            SshHost = s.Host,
            SshPort = s.Port,
            SshUsername = s.Username,
            SshPrivateKeyPath = s.PrivateKeyPath,
            SshHostKeyFingerprintSha256 = s.HostKeyFingerprintSha256,
            SshAcceptAnyHostKey = s.AcceptAnyHostKey,
            SshCommand = s.Command,
        });
    }

    public TailDocumentViewModel OpenSshTail(SshTailOptions options)
    {
        var dedupKey = SshDedupKey(options);
        if (!TryActivateExisting(dedupKey, out var document))
        {
            var source = new SshTailSource(options);
            document = AddDocument(source, dedupKey, source.DisplayName);
        }

        return document!;
    }

    private static string SshDedupKey(SshTailOptions o) => $"ssh:{o.Username}@{o.Host}:{o.Port}/{o.Command}";

    [RelayCommand]
    private void OpenEtwTail()
    {
        var s = _dialogService.ShowOpenEtwTailDialog();
        if (s is not null)
        {
            OpenEtwTail(s.Provider, s.Level);
        }
    }

    public TailDocumentViewModel OpenEtwTail(string provider, int level)
    {
        var dedupKey = $"etw:{provider}";
        if (!TryActivateExisting(dedupKey, out var document))
        {
            var source = new EtwTailSource(new EtwTailOptions { Provider = provider, Level = level });
            document = AddDocument(source, dedupKey, source.DisplayName);
        }

        RecordRecent(new TailSourceSettings
        {
            Kind = TailSourceKind.Etw,
            Path = dedupKey,
            EtwProvider = provider,
            EtwLevel = level,
        });
        return document!;
    }

    [RelayCommand]
    private void OpenServices() => _dialogService.ShowServicesDialog();

    private bool TryActivateExisting(string dedupKey, out TailDocumentViewModel? existing)
    {
        existing = Documents.FirstOrDefault(d => string.Equals(d.SessionKey, dedupKey, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return false;
        }

        ActiveDocument = existing;
        return true;
    }

    /// <summary>Most-recently-modified file in <paramref name="directory"/> matching <paramref name="pattern"/>,
    /// used only to sniff the structured format when opening a directory watch. Never throws.</summary>
    private static string? SafeLatestMatch(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, pattern).MaxBy(File.GetLastWriteTimeUtc)
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private TailDocumentViewModel AddDocument(
        ITailSource source,
        string dedupKey,
        string? title = null,
        string? eventLogChannelName = null,
        IReadOnlyList<EventLogFilterRule>? eventLogFilters = null,
        bool isStructuredView = false,
        string? structuredFormatId = null,
        bool structuredFormatManuallyChosen = false)
    {
        var document = new TailDocumentViewModel(
            source,
            dedupKey,
            _settings.HighlightPresets,
            _settings.ExternalTools,
            _settings.SoundAlerts,
            _soundAlertPlayer,
            _settings.NotificationAlerts,
            _notificationService,
            _settings.RingBufferCapacity,
            EffectiveUiRefreshInterval(),
            title,
            eventLogChannelName,
            eventLogFilters,
            isStructuredView,
            structuredFormatId,
            structuredFormatManuallyChosen);
        document.SetInitialMdiBounds(Documents.Count);
        document.ApplyThemeMode(_currentThemeMode);
        document.ApplyColorizeStructuredValues(_settings.ColorizeStructuredValues);
        document.ApplyShowHighlightMatchSpans(_settings.HighlightMatchSpans);
        document.ApplyNotifyOnFileSwitch(_settings.NotifyOnFileSwitch);
        document.ApplyLogFontSize(_settings.LogFontSize);
        document.ApplyDetailPanelHeight(_settings.Layout.DetailPanelHeight);
        document.DetailPanelHeightChanged += height => OnDetailPanelHeightChanged(document, height);
        document.ApplyDetailPanelCollapsed(_settings.Layout.IsDetailPanelCollapsed);
        document.ApplyDetailPanelHoverOpen(_settings.Layout.DetailPanelHoverOpen);
        document.DetailPanelCollapsedChanged += collapsed => OnDetailPanelCollapsedChanged(document, collapsed);
        document.DetailPanelHoverOpenChanged += OnDocumentDetailPanelHoverOpenChanged;
        document.LogFontSizeChanged += fontSize => OnLogFontSizeChanged(document, fontSize);
        document.SearchRequested += () => ShowSearchDialog(document);
        document.CustomizeRequested += () => ShowCustomizeDialog(document);
        document.FindSimilarBlockRequested += line => ShowSimilarBlockDialog(document, line);
        document.StatsRequested += () => ShowDocumentStatsDialog(document);
        document.TraceTreeRequested += traceId => ShowTraceTreeDialog(document, traceId);
        document.ExceptionGroupsRequested += () => _dialogService.ShowExceptionGroupsDialog(document);
        document.StructuredGridRequested += () => _dialogService.ShowStructuredGridDialog(document);
        document.FileBrowserRequested += target => ShowFileBrowser(document, target);
        document.ApplyFilterViews(_settings.FilterViews);
        document.SaveFilterViewRequested += () => SaveFilterView(document);
        document.DeleteFilterViewRequested += DeleteFilterView;
        document.CorrelationFilterAllRequested += FilterAllDocumentsByCorrelation;
        document.EditNoteRequested += line => EditNote(document, line);
        document.IncidentReportRequested += () => _ = ExportIncidentReportAsync(document);
        document.AttachAnnotationStore(_annotationStore);
        document.AttachRedaction(_redaction);

        Documents.Add(document);
        ActiveDocument = document;
        return document;
    }

    private void EditNote(TailDocumentViewModel document, LogLineViewModel line)
    {
        var text = _dialogService.ShowTextPrompt(Loc.Get("Note_Title"), Loc.Format("Note_Prompt", line.LineNumber), line.Note);
        if (text is not null)
        {
            document.SetNote(line, text);
        }
    }

    /// <summary>Writes the document's bookmarks, notes and selected line (with context) plus the file's most frequent
    /// exceptions to a Markdown or HTML file — whichever extension the user picked.</summary>
    public async Task ExportIncidentReportAsync(TailDocumentViewModel document)
    {
        if (document.SearchableFilePath is not { } path || !File.Exists(path))
        {
            StatusMessage = Loc.Get("Vm_Report_NeedsFile");
            return;
        }

        // With redaction on the report is built and previewed first, and only then does the user pick the file.
        await _redaction.RunAsync(status => StatusMessage = status, async () =>
        {
            var redactor = _redaction.CreateRedactor();

            // Read once: it can change while the report is being built (a directory watch moving to a new file).
            var title = document.DisplayTitle;
            var suggested = $"{title}-incident-{DateTime.Now:yyyyMMdd-HHmm}.md";
            if (redactor is null)
            {
                var chosen = _dialogService.ShowSaveIncidentReportDialog(RedactionService.ToFileName(suggested));
                if (chosen is not null)
                {
                    await WriteReportAsync(chosen, await BuildReportAsync(document, path), hidden: null);
                }

                return;
            }

            var original = await BuildReportAsync(document, path);
            var index = await FileLineIndexCache.GetAsync(path, CancellationToken.None);
            var report = await Task.Run(() => redactor.RedactReport(
                original, n => index.ReadLines(n, 1) is [var raw] ? raw.Text : null));
            var hidden = RedactionService.WithHiddenCount(null, redactor);
            var preview = new RedactionPreviewViewModel(
                IncidentReportFormatter.ToMarkdown(report, ReportLabels()), redactor.Summary, Loc.Get("RedactionPreview_ReportNote"));
            suggested = redactor.Redact(title) + suggested[title.Length..];
            if (!_dialogService.ShowRedactionPreview(preview))
            {
                StatusMessage = Loc.Get("Vm_Redaction_Cancelled");
                return;
            }

            var target = _dialogService.ShowSaveIncidentReportDialog(RedactionService.ToFileName(suggested));
            if (target is not null)
            {
                await WriteReportAsync(target, report, hidden);
            }
        });
    }

    private async Task<IncidentReport> BuildReportAsync(TailDocumentViewModel document, string path)
    {
        StatusMessage = Loc.Get("Vm_Report_Building");
        long[] selected = document.SelectedLine is { LineNumber: > 0 } line ? [line.LineNumber] : [];
        return await IncidentReportBuilder.BuildAsync(path, document.DisplayTitle, document.BookmarkedLineNumbers, document.Notes, selected);
    }

    private async Task WriteReportAsync(string target, IncidentReport report, string? hidden)
    {
        var isHtml = Path.GetExtension(target) is var ext
            && (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase));
        var labels = ReportLabels();
        var content = isHtml ? IncidentReportFormatter.ToHtml(report, labels) : IncidentReportFormatter.ToMarkdown(report, labels);
        await File.WriteAllTextAsync(target, content);
        var done = Loc.Format("Vm_Report_Done", report.Excerpts.Sum(e => e.Lines.Count(l => l.IsMarked)), report.ExceptionGroups.Count, Path.GetFileName(target));
        StatusMessage = hidden is null ? done : $"{done} — {hidden}";
    }

    private static IncidentReportLabels ReportLabels() => new()
    {
        Heading = Loc.Get("Report_Heading"),
        File = Loc.Get("Report_File"),
        Generated = Loc.Get("Report_Generated"),
        LinesInFile = Loc.Get("Report_LinesInFile"),
        Bookmarks = Loc.Get("Report_Bookmarks"),
        Notes = Loc.Get("Report_Notes"),
        MarkedLines = Loc.Get("Report_MarkedLines"),
        NoMarkedLines = Loc.Get("Report_NoMarkedLines"),
        LinesRange = Loc.Get("Report_LinesRange"),
        Line = Loc.Get("Report_Line"),
        Exceptions = Loc.Get("Report_Exceptions"),
        NoExceptions = Loc.Get("Report_NoExceptions"),
        ShowingTopGroups = Loc.Get("Report_ShowingTopGroups"),
        Occurrences = Loc.Get("Report_Occurrences"),
        FirstLine = Loc.Get("Report_FirstLine"),
        LastLine = Loc.Get("Report_LastLine"),
        FirstSeen = Loc.Get("Report_FirstSeen"),
        LastSeen = Loc.Get("Report_LastSeen"),
        TopFrame = Loc.Get("Report_TopFrame"),
    };

    /// <summary>Persists a splitter-dragged detail-panel height and applies it to every other open
    /// document, so resizing one document's panel keeps every document in sync (equal-value assignments
    /// are no-ops via <c>ObservableProperty</c>'s equality check, so this can't loop).</summary>
    private void OnDetailPanelHeightChanged(TailDocumentViewModel source, double height)
    {
        _settings.Layout.DetailPanelHeight = height;
        foreach (var document in Documents)
        {
            if (document != source)
            {
                document.ApplyDetailPanelHeight(height);
            }
        }
    }

    /// <summary>Persists the detail panel's collapsed state and applies it to every other open document.</summary>
    private void OnDetailPanelCollapsedChanged(TailDocumentViewModel source, bool collapsed)
    {
        _settings.Layout.IsDetailPanelCollapsed = collapsed;
        foreach (var document in Documents)
        {
            if (document != source)
            {
                document.ApplyDetailPanelCollapsed(collapsed);
            }
        }
    }

    /// <summary>Persists the status bar visibility choice made in the View menu.</summary>
    partial void OnIsStatusBarVisibleChanged(bool value)
    {
        _settings.Layout.IsStatusBarVisible = value;
    }

    /// <summary>Persists the detail panel's hover-open mode and applies it to every other open document.</summary>
    private void OnDocumentDetailPanelHoverOpenChanged(bool hoverOpen)
    {
        DetailPanelHoverOpen = hoverOpen;
    }

    /// <summary>View menu toggle: hovering the collapsed structured-detail panel temporarily expands it.
    /// Persists to the layout settings and applies to every open document.</summary>
    partial void OnDetailPanelHoverOpenChanged(bool value)
    {
        _settings.Layout.DetailPanelHoverOpen = value;
        foreach (var document in Documents)
        {
            document.ApplyDetailPanelHoverOpen(value);
        }
    }

    /// <summary>Persists a Ctrl+MouseWheel-zoomed log font size and applies it to every other open document,
    /// so zooming one document's log view keeps every document in sync (equal-value assignments are no-ops
    /// via <c>ObservableProperty</c>'s equality check, so this can't loop).</summary>
    private void OnLogFontSizeChanged(TailDocumentViewModel source, double fontSize)
    {
        _settings.LogFontSize = fontSize;
        foreach (var document in Documents)
        {
            if (document != source)
            {
                document.ApplyLogFontSize(fontSize);
            }
        }
    }

    private TimeSpan EffectiveUiRefreshInterval()
    {
        var configured = TimeSpan.FromMilliseconds(_settings.UiRefreshIntervalMs);
        var isRemote = _settings.AutoTuneForRemoteDesktop && RemoteSessionDetector.IsRemoteSession;
        return RemoteSessionDetector.EffectiveRefreshInterval(configured, isRemote);
    }

    private void ShowSearchDialog(TailDocumentViewModel document) =>
        _dialogService.ShowSearchDialog(document, _fileSearchService, _eventLogSearchService);

    private void ShowCustomizeDialog(TailDocumentViewModel document) => _dialogService.ShowCustomizeDialog(document);

    private void ShowSimilarBlockDialog(TailDocumentViewModel document, LogLineViewModel anchorLine) =>
        _dialogService.ShowSimilarBlockDialog(document, anchorLine, Documents, _blockFinder);

    private void ShowDocumentStatsDialog(TailDocumentViewModel document) =>
        _dialogService.ShowDocumentStatsDialog(document, _patternAnalyzer);

    private void ShowTraceTreeDialog(TailDocumentViewModel document, string? initialTraceId) =>
        _dialogService.ShowTraceTreeDialog(document, initialTraceId);

    private void ShowFileBrowser(TailDocumentViewModel document, FileBrowserTarget? target)
    {
        if (document.SearchableFilePath is not { } path)
        {
            return;
        }

        var viewModel = new FileBrowserViewModel(
            path,
            document.Title,
            _settings.HighlightPresets,
            _currentThemeMode,
            _settings.LogFontSize,
            target,
            lineNumber =>
            {
                ActiveDocument = document;
                return document.TryNavigateToLineNumber(lineNumber);
            },
            document.StructuredFormatId,
            document.IsStructuredView);
        viewModel.Redaction = _redaction;
        _dialogService.ShowFileBrowserDialog(viewModel);
    }

    /// <summary>Prompts for a name and saves <paramref name="document"/>'s current filters as a view (replacing a
    /// view of the same name), then pushes the updated list to every open document.</summary>
    private void SaveFilterView(TailDocumentViewModel document)
    {
        var probe = document.CaptureFilters(string.Empty);
        if (probe.IsEmpty)
        {
            document.StatusMessage = Loc.Get("Vm_FilterView_NothingToSave");
            return;
        }

        var name = _dialogService.ShowTextPrompt(Loc.Get("Vm_FilterView_SaveTitle"), Loc.Get("Vm_FilterView_SavePrompt"))?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        var view = document.CaptureFilters(name);
        _settings.FilterViews.RemoveAll(v => string.Equals(v.Name, name, StringComparison.CurrentCultureIgnoreCase));
        _settings.FilterViews.Add(view);
        _settings.FilterViews.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        PublishFilterViews();
        document.StatusMessage = Loc.Format("Vm_FilterView_Saved", name);
    }

    /// <summary>Applies one correlation id filter to every open document and reports, per document, whether any
    /// currently buffered line matched — so the user sees at a glance which services touched the request.</summary>
    private void FilterAllDocumentsByCorrelation(Core.Analysis.CorrelationId id)
    {
        var withMatches = 0;
        foreach (var document in Documents)
        {
            document.CorrelationFilter = id;
            if (document.Lines.Any(document.PassesCorrelationFilter))
            {
                withMatches++;
            }
        }

        StatusMessage = Loc.Format("Vm_Correlation_AllDocuments", id.Value, withMatches, Documents.Count);
    }

    private void DeleteFilterView(FilterView view)
    {
        if (_settings.FilterViews.RemoveAll(v => string.Equals(v.Name, view.Name, StringComparison.CurrentCultureIgnoreCase)) > 0)
        {
            PublishFilterViews();
        }
    }

    private void PublishFilterViews()
    {
        IReadOnlyList<FilterView> snapshot = [.. _settings.FilterViews];
        foreach (var document in Documents)
        {
            document.ApplyFilterViews(snapshot);
        }

        _settingsStore.Save(_settings);
    }

    /// <summary>Opens the custom-format editor, its preview prefilled with the active document's newest lines,
    /// and applies + persists the result immediately so every open document's picker picks it up.</summary>
    [RelayCommand]
    private void EditCustomFormats()
    {
        var sample = ActiveDocument is { } active
            ? active.Lines.Where(l => l.LineNumber > 0).TakeLast(30).Select(l => MergedTailSource.StripLabel(l.Text)).ToList()
            : [];

        var edited = _dialogService.ShowCustomFormatsEditor(_settings.CustomLogFormats, sample, _redaction);
        if (edited is null)
        {
            return;
        }

        _settings.CustomLogFormats = [.. edited];
        LogLineParsers.SetCustomFormats(_settings.CustomLogFormats);
        _settingsStore.Save(_settings);
    }

    /// <summary>Opens the "Sensitive data" editor, its sample prefilled with the active document's newest lines. The
    /// result applies to the next copy or export.</summary>
    [RelayCommand]
    private void EditRedaction()
    {
        var sample = ActiveDocument is { } active
            ? active.Lines.Where(l => l.LineNumber > 0).TakeLast(30).Select(l => l.Text).ToList()
            : [];

        var edited = _dialogService.ShowRedactionEditor(_settings.Redaction, sample);
        if (edited is null)
        {
            return;
        }

        _settings.Redaction = edited;
        _settingsStore.Save(_settings);
    }

    [RelayCommand]
    private void OpenCompareFiles() =>
        _dialogService.ShowCompareFilesDialog((path, lineNumber) =>
            GoToLine(OpenPath(path), lineNumber, message => StatusMessage = message));

    [RelayCommand]
    private void SearchInFiles() =>
        _dialogService.ShowSearchInFilesDialog(
            () => new SearchInFilesViewModel(this, _multiFileSearchService, _dialogService, _searchInFilesState));

    IReadOnlyList<TailDocumentViewModel> ISearchInFilesHost.Documents => Documents;

    RedactionService ISearchInFilesHost.Redaction => _redaction;

    double ISearchInFilesHost.LogFontSize => _settings.LogFontSize;

    /// <summary>Shows a search result: in its document while that is still open on the same file, otherwise by
    /// opening the file again.</summary>
    void ISearchInFilesHost.OpenSearchResult(
        SearchResultSource source, IReadOnlyList<MultiSearchMatch> matches, int index, Action<string?> status)
    {
        var lineNumber = matches[index].LineNumber;
        if (source.Document is { SearchableEventLog: not null } channel && Documents.Contains(channel))
        {
            // By content: a live channel's document numbers its events differently.
            if (channel.LocateEvents([.. matches.Select(m => (m.Text, m.IsExcerpt))])[index] is not { } buffered)
            {
                status(Loc.Get("Vm_Search_EventNotInBuffer"));
                return;
            }

            ActiveDocument = channel;
            GoToLine(channel, buffered, status);
            return;
        }

        if (source.Document is { } open && Documents.Contains(open) && source.IsStillShownBy(open))
        {
            ActiveDocument = open;
            GoToLine(open, lineNumber, status);
            return;
        }

        if (source.Path is not { } path)
        {
            status(Loc.Get("Vm_Files_DocumentClosed"));
            return;
        }

        if (!File.Exists(path))
        {
            status(Loc.Format("Vm_Files_FileGone", path));
            return;
        }

        try
        {
            GoToLine(OpenPath(path, source.Entry), lineNumber, status);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            status(ex.Message);
        }
    }

    /// <summary>A line that isn't in the document's buffer is shown in the whole-file browser when there is a file.</summary>
    private static void GoToLine(TailDocumentViewModel document, long lineNumber, Action<string?> status) =>
        document.GoToLineWhenLoaded(lineNumber, () => status(Loc.Get(
            document.RequestFileBrowser(new FileBrowserTarget(lineNumber, null)) ? "Vm_Browser_OpenedAtLine" : "Vm_Search_LineEvicted")));

    partial void OnActiveDocumentChanged(TailDocumentViewModel? oldValue, TailDocumentViewModel? newValue)
    {
        // Moving to another document abandons a "go to line" the previous one is still loading for.
        if (newValue is not null && !ReferenceEquals(oldValue, newValue))
        {
            oldValue?.CancelPendingNavigation();
        }
    }

    [RelayCommand]
    private void CloseDocument(TailDocumentViewModel? document)
    {
        document ??= ActiveDocument;
        if (document is null)
        {
            return;
        }

        Documents.Remove(document);
        document.Dispose();

        if (ReferenceEquals(ActiveDocument, document))
        {
            ActiveDocument = Documents.FirstOrDefault();
        }
    }

    [RelayCommand]
    private void SwitchWindowMode(string modeName)
    {
        if (!Enum.TryParse<WindowModeKind>(modeName, out var mode))
        {
            return;
        }

        try
        {
            Host.SwitchMode(mode);
        }
        catch (NotSupportedException ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void EditHighlightPresets()
    {
        if (_dialogService.ShowHighlightPresetEditor(_settings.HighlightPresets))
        {
            ApplyHighlightPresetsToAllDocuments();
            RefreshHighlightPresetToggles();
        }
    }

    private void ApplyHighlightPresetsToAllDocuments()
    {
        foreach (var document in Documents)
        {
            document.ApplyHighlightPresets(_settings.HighlightPresets);
        }
    }

    /// <summary>Backs the toolbar's quick-toggle submenu — one entry per preset, kept in sync with
    /// <see cref="AppSettings.HighlightPresets"/> whenever the full preset editor is used to add/remove/rename presets.</summary>
    public ObservableCollection<HighlightPresetToggleViewModel> HighlightPresetToggles { get; } = [];

    private void RefreshHighlightPresetToggles()
    {
        foreach (var toggle in HighlightPresetToggles)
        {
            toggle.EnabledChanged -= OnHighlightPresetToggleChanged;
        }

        HighlightPresetToggles.Clear();

        foreach (var preset in _settings.HighlightPresets)
        {
            var toggle = new HighlightPresetToggleViewModel(preset.Id, preset.Name, preset.IsEnabled);
            toggle.EnabledChanged += OnHighlightPresetToggleChanged;
            HighlightPresetToggles.Add(toggle);
        }
    }

    private void OnHighlightPresetToggleChanged(HighlightPresetToggleViewModel toggle, bool isEnabled)
    {
        var preset = _settings.HighlightPresets.FirstOrDefault(p => p.Id == toggle.Id);
        if (preset is null)
        {
            return;
        }

        preset.IsEnabled = isEnabled;
        ApplyHighlightPresetsToAllDocuments();
    }

    [RelayCommand]
    private void EditExternalTools()
    {
        var allRules = _settings.HighlightPresets.SelectMany(p => p.Rules).ToList();
        if (_dialogService.ShowExternalToolEditor(_settings.ExternalTools, allRules))
        {
            foreach (var document in Documents)
            {
                document.ApplyExternalTools(_settings.ExternalTools);
            }

            ExternalToolsChanged?.Invoke();
        }
    }

    /// <summary>Raised after the external-tool set changes so <c>MainWindow</c> can rebuild shortcut-gesture bindings.</summary>
    public event Action? ExternalToolsChanged;

    [RelayCommand]
    private void OpenSettings()
    {
        if (!_dialogService.ShowSettings(_settings))
        {
            return;
        }

        // Propagate the colorize-values and log-font-size settings to all currently open documents so the
        // change takes effect immediately without needing to reopen them.
        foreach (var document in Documents)
        {
            document.ApplyColorizeStructuredValues(_settings.ColorizeStructuredValues);
            document.ApplyShowHighlightMatchSpans(_settings.HighlightMatchSpans);
            document.ApplyNotifyOnFileSwitch(_settings.NotifyOnFileSwitch);
            document.ApplyLogFontSize(_settings.LogFontSize);
        }
    }

    [RelayCommand]
    private void Exit() => System.Windows.Application.Current?.Shutdown();

    [RelayCommand]
    private void ShowCommandPalette()
    {
        var chosen = _dialogService.ShowCommandPalette(BuildPaletteCommands());
        chosen?.Execute();
    }

    /// <summary>Flattens the app's menu actions, every open document ("Go to…"), and the active
    /// document's own commands into one searchable list for the Ctrl+P palette.</summary>
    public IReadOnlyList<PaletteCommand> BuildPaletteCommands()
    {
        var file = Loc.Get("Palette_Cat_File");
        var window = Loc.Get("Palette_Cat_Window");
        var tools = Loc.Get("Palette_Cat_Tools");
        var session = Loc.Get("Palette_Cat_Session");
        var activeCat = Loc.Get("Palette_Cat_ActiveDoc");

        var list = new List<PaletteCommand>
        {
            new(Loc.Get("Palette_OpenFile"), file, () => OpenFileCommand.Execute(null)),
            new(Loc.Get("Palette_OpenDirectory"), file, () => OpenDirectoryWatchCommand.Execute(null)),
            new(Loc.Get("Palette_OpenMerged"), file, () => OpenMergedFilesCommand.Execute(null)),
            new(Loc.Get("Palette_OpenEventLog"), file, () => OpenEventLogCommand.Execute(null)),
            new(Loc.Get("Palette_OpenRemote"), file, () => OpenRemoteEndpointCommand.Execute(null)),
            new(Loc.Get("Palette_OpenCommand"), file, () => OpenProcessTailCommand.Execute(null)),
            new(Loc.Get("Palette_OpenContainerLogs"), file, () => OpenContainerLogsCommand.Execute(null)),
            new(Loc.Get("Palette_OpenSsh"), file, () => OpenSshTailCommand.Execute(null)),
            new(Loc.Get("Palette_OpenEtw"), file, () => OpenEtwTailCommand.Execute(null)),
            new(Loc.Get("Palette_WindowTabbed"), window, () => SwitchWindowModeCommand.Execute("Tabbed")),
            new(Loc.Get("Palette_WindowFloating"), window, () => SwitchWindowModeCommand.Execute("Floating")),
            new(Loc.Get("Palette_WindowMdi"), window, () => SwitchWindowModeCommand.Execute("Mdi")),
            new(Loc.Get("Palette_HighlightPresets"), tools, () => EditHighlightPresetsCommand.Execute(null)),
            new(Loc.Get("Palette_ExternalTools"), tools, () => EditExternalToolsCommand.Execute(null)),
            new(Loc.Get("Palette_CustomFormats"), tools, () => EditCustomFormatsCommand.Execute(null)),
            new(Loc.Get("Palette_SearchInFiles"), tools, () => SearchInFilesCommand.Execute(null)),
            new(Loc.Get("Palette_SensitiveData"), tools, () => EditRedactionCommand.Execute(null)),
            new(Loc.Get("Palette_Services"), tools, () => OpenServicesCommand.Execute(null)),
            new(Loc.Get("Palette_Settings"), tools, () => OpenSettingsCommand.Execute(null)),
            new(Loc.Get("Palette_SaveProfile"), session, () => SaveSessionProfileAsCommand.Execute(null)),
        };

        foreach (var profileName in SessionProfileNames)
        {
            var captured = profileName;
            list.Add(new PaletteCommand(Loc.Format("Palette_LoadProfileFmt", captured), session, () => LoadSessionProfileCommand.Execute(captured)));
        }

        foreach (var toggle in HighlightPresetToggles)
        {
            var captured = toggle;
            list.Add(new PaletteCommand(
                Loc.Format("Palette_ToggleHighlightFmt", captured.Name),
                tools,
                () => captured.IsEnabled = !captured.IsEnabled));
        }

        foreach (var document in Documents)
        {
            var captured = document;
            list.Add(new PaletteCommand(Loc.Format("Palette_GoToFmt", captured.DisplayTitle), Loc.Get("Palette_Cat_Document"), () => ActiveDocument = captured, captured.SourcePath));
        }

        if (ActiveDocument is { } active)
        {
            list.Add(new PaletteCommand(Loc.Get("Palette_ToggleFollow"), activeCat, () => active.ToggleFollowCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_ToggleStructured"), activeCat, () => active.IsStructuredView = !active.IsStructuredView));
            list.Add(new PaletteCommand(Loc.Get("Palette_ToggleTimeline"), activeCat, () => active.ToggleTimelineCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_ClearFilters"), activeCat, () => active.ClearFilterCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_ExportVisible"), activeCat, () => active.ExportVisibleCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_IncidentReport"), activeCat, () => active.ExportIncidentReportCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_CopyVisible"), activeCat, () => active.CopyVisibleCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_CopyVisibleJson"), activeCat, () => active.CopyVisibleAsJsonCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_CopyVisibleFormatted"), activeCat, () => active.CopyVisibleFormattedCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_SearchInDoc"), activeCat, () => active.SearchCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_Customize"), activeCat, () => active.CustomizeCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_Stats"), activeCat, () => active.ShowStatsCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_TraceTree"), activeCat, () => active.ShowTraceTreeCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_Exceptions"), activeCat, () => active.ShowExceptionGroupsCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_ColumnView"), activeCat, () => active.ShowStructuredGridCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_NextNewPattern"), activeCat, () => active.NextNewPatternCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_PrevNewPattern"), activeCat, () => active.PreviousNewPatternCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_BrowseFile"), activeCat, () => active.BrowseWholeFileCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_ToggleTimeDelta"), activeCat, () => active.ToggleTimeDeltaCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_NextHighlight"), activeCat, () => active.NextHighlightCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_PrevHighlight"), activeCat, () => active.PreviousHighlightCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_ToggleBookmark"), activeCat, () => active.ToggleBookmarkCommand.Execute(null)));
            list.Add(new PaletteCommand(Loc.Get("Palette_CloseDoc"), activeCat, () => CloseDocumentCommand.Execute(active)));
            list.Add(new PaletteCommand(Loc.Get("Palette_SaveFilterView"), activeCat, () => active.SaveFilterViewCommand.Execute(null)));
            foreach (var view in _settings.FilterViews)
            {
                var captured = view;
                list.Add(new PaletteCommand(Loc.Format("Palette_ApplyFilterViewFmt", captured.Name), activeCat, () => active.ApplyFilterViewCommand.Execute(captured)));
            }
        }

        return list;
    }

    /// <summary>Captures the main window's chrome (bounds/maximize/AvalonDock layout) before it closes,
    /// so the next launch can restore it. Called from <c>MainWindow</c>'s Closing handler.</summary>
    public void CaptureWindowLayout(double left, double top, double width, double height, bool isMaximized, string? dockingLayoutXml)
    {
        _settings.Layout.WindowLeft = left;
        _settings.Layout.WindowTop = top;
        _settings.Layout.WindowWidth = width;
        _settings.Layout.WindowHeight = height;
        _settings.Layout.IsMaximized = isMaximized;
        _settings.Layout.DockingLayoutXml = dockingLayoutXml;
    }

    public void SaveAndDispose()
    {
        _settings.Layout.LastWindowMode = Host.Mode;
        _settings.Layout.ActiveSourceDedupKey = ActiveDocument?.SessionKey;

        foreach (var document in Documents)
        {
            var entry = _settings.RecentSources.FirstOrDefault(r =>
                string.Equals(ComputeDedupKey(r), document.SessionKey, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                continue;
            }

            CaptureLiveState(document, entry);
        }

        _settingsStore.Save(_settings);
        Dispose();
    }

    /// <summary>Copies a live document's customization and display-filter state back onto its persisted
    /// <see cref="TailSourceSettings"/> entry — shared by session save and session-profile capture.</summary>
    private static void CaptureLiveState(TailDocumentViewModel document, TailSourceSettings entry)
    {
        entry.CustomColorHex = document.CustomColorHex;
        entry.CustomIconGlyph = document.CustomIconGlyph;
        entry.MdiLeft = document.MdiLeft;
        entry.MdiTop = document.MdiTop;
        entry.MdiWidth = document.MdiWidth;
        entry.MdiHeight = document.MdiHeight;
        entry.MdiIsMaximized = document.IsMdiMaximized;
        entry.IsStructuredView = document.IsStructuredView;
        entry.StructuredFormatId = document.IsStructuredFormatManuallyChosen ? document.StructuredFormatId : null;
        entry.TextFilterPattern = string.IsNullOrEmpty(document.TextFilterPattern) ? null : document.TextFilterPattern;
        entry.TextFilterIsRegex = document.TextFilterIsRegex;
        entry.TextFilterCaseSensitive = document.TextFilterCaseSensitive;
        entry.TextFilterExclude = document.TextFilterExclude;
        entry.MinLevel = document.IsLevelFilterActive ? document.MinLevel : null;
        var filters = document.CaptureFilters(string.Empty);
        entry.TimeFilterFromText = filters.TimeFilterFromText;
        entry.TimeFilterToText = filters.TimeFilterToText;
        entry.CorrelationFilterName = filters.CorrelationName;
        entry.CorrelationFilterValue = filters.CorrelationValue;
        entry.SoundAlertsEnabled = document.IsSoundAlertEnabled;
    }

    public void Dispose()
    {
        _themeService.ThemeApplied -= OnThemeApplied;
        _statsTimer.Stop();
        _processStats.Dispose();

        foreach (var document in Documents)
        {
            document.Dispose();
        }
    }

    // --- Session restore -------------------------------------------------------------------

    private void RestoreSession() => RestoreSources(_settings.RecentSources.ToList(), _settings.Layout.ActiveSourceDedupKey);

    /// <summary>Opens every source in <paramref name="entries"/> (skipping ones that no longer resolve),
    /// applies its saved customization/filters, and activates <paramref name="activeKey"/> if present.
    /// Backs both startup session-restore and switching to a named session profile.</summary>
    private void RestoreSources(IReadOnlyList<TailSourceSettings> entries, string? activeKey)
    {
        foreach (var entry in entries)
        {
            var document = TryRestoreSource(entry);
            if (document is not null)
            {
                ApplyRestoredState(document, entry);
            }
        }

        if (activeKey is not null)
        {
            var active = Documents.FirstOrDefault(d => string.Equals(d.SessionKey, activeKey, StringComparison.OrdinalIgnoreCase));
            if (active is not null)
            {
                ActiveDocument = active;
            }
        }
    }

    private TailDocumentViewModel? TryRestoreSource(TailSourceSettings entry)
    {
        {
            var document = entry.Kind switch
            {
                TailSourceKind.File when File.Exists(entry.Path) => OpenPath(entry.Path, entry.ArchiveEntry),
                TailSourceKind.EventLogFile when File.Exists(entry.Path) => OpenEventLogFile(Path.GetFullPath(entry.Path)),
                // Restored even when the directory is currently missing — DirectoryWatchTailSource itself
                // waits for it to (re)appear and picks up matching files automatically once it does, so a
                // folder that was deleted between sessions (or gets recreated by e.g. a deploy step after
                // restore) doesn't need to be re-added by hand.
                TailSourceKind.DirectoryWatch when !string.IsNullOrWhiteSpace(entry.Path) =>
                    OpenDirectoryWatch(entry.Path, entry.WildcardPattern ?? "*.log", entry.AutoSwitchToLatestFile),
                TailSourceKind.EventLog when entry.EventLogChannelName is not null =>
                    OpenEventLog(entry.EventLogChannelName, entry.EventLogFilters),
                TailSourceKind.MergedFiles when entry.MergedPaths.Count >= 2 && entry.MergedPaths.All(File.Exists) =>
                    OpenMergedFiles(entry.MergedPaths),
                TailSourceKind.RemoteHttp or TailSourceKind.RemoteWebSocket when !string.IsNullOrWhiteSpace(entry.Path) =>
                    OpenRemoteEndpoint(entry.Path, entry.HttpMode ?? "Auto", entry.HttpHeaders),
                TailSourceKind.Process when !string.IsNullOrWhiteSpace(entry.ProcessFileName) =>
                    OpenProcessTail(entry.ProcessFileName, entry.ProcessArguments ?? string.Empty, entry.ProcessRestartOnExit),
                TailSourceKind.Ssh when !string.IsNullOrWhiteSpace(entry.SshHost)
                    && !string.IsNullOrWhiteSpace(entry.SshUsername)
                    && !string.IsNullOrWhiteSpace(entry.SshCommand)
                    && !string.IsNullOrWhiteSpace(entry.SshPrivateKeyPath) =>
                    OpenSshTail(new SshTailOptions
                    {
                        Host = entry.SshHost,
                        Port = entry.SshPort,
                        Username = entry.SshUsername,
                        PrivateKeyPath = entry.SshPrivateKeyPath,
                        Command = entry.SshCommand,
                        ExpectedHostKeyFingerprintSha256 = entry.SshHostKeyFingerprintSha256,
                        AcceptAnyHostKey = entry.SshAcceptAnyHostKey,
                    }),
                TailSourceKind.Etw when !string.IsNullOrWhiteSpace(entry.EtwProvider) =>
                    OpenEtwTail(entry.EtwProvider, entry.EtwLevel),
                _ => null,
            };

            return document;
        }
    }

    private static void ApplyRestoredState(TailDocumentViewModel document, TailSourceSettings entry)
    {
        if (entry.CustomColorHex is not null)
        {
            document.CustomColorHex = entry.CustomColorHex;
        }

        if (entry.CustomIconGlyph is not null)
        {
            document.CustomIconGlyph = entry.CustomIconGlyph;
        }

        if (entry.MdiLeft is { } left && entry.MdiTop is { } top && entry.MdiWidth is { } width && entry.MdiHeight is { } height)
        {
            document.MdiLeft = left;
            document.MdiTop = top;
            document.MdiWidth = width;
            document.MdiHeight = height;
            document.IsMdiMaximized = entry.MdiIsMaximized;
        }

        if (!string.IsNullOrEmpty(entry.TextFilterPattern))
        {
            document.TextFilterIsRegex = entry.TextFilterIsRegex;
            document.TextFilterCaseSensitive = entry.TextFilterCaseSensitive;
            document.TextFilterExclude = entry.TextFilterExclude;
            document.TextFilterPattern = entry.TextFilterPattern;
        }

        if (!string.IsNullOrEmpty(entry.MinLevel))
        {
            document.MinLevel = entry.MinLevel;
        }

        if (!string.IsNullOrEmpty(entry.CorrelationFilterValue) || !string.IsNullOrWhiteSpace(entry.TimeFilterFromText) || !string.IsNullOrWhiteSpace(entry.TimeFilterToText))
        {
            // Reuse the filter-view path so the time range resolves once the restored document has lines.
            var filters = document.CaptureFilters(string.Empty);
            filters.CorrelationName = entry.CorrelationFilterName;
            filters.CorrelationValue = entry.CorrelationFilterValue;
            filters.TimeFilterFromText = entry.TimeFilterFromText;
            filters.TimeFilterToText = entry.TimeFilterToText;
            document.ApplyFilters(filters);
        }

        if (entry.SoundAlertsEnabled is { } soundAlertsEnabled)
        {
            document.IsSoundAlertEnabled = soundAlertsEnabled;
        }
    }

    // --- Named session profiles ------------------------------------------------------------------

    public IReadOnlyList<string> SessionProfileNames =>
        _settings.SessionProfiles.Select(p => p.Name).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Snapshots the currently open documents (with live customization/filter state) plus the
    /// window mode and docking layout as a named profile, replacing any existing profile of that name.</summary>
    public void SaveSessionProfile(string name, string? dockingLayoutXml = null)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var sources = new List<TailSourceSettings>();
        foreach (var document in Documents)
        {
            var entry = _settings.RecentSources.FirstOrDefault(r =>
                string.Equals(ComputeDedupKey(r), document.SessionKey, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                continue;
            }

            var clone = entry.Clone();
            CaptureLiveState(document, clone);
            sources.Add(clone);
        }

        _settings.SessionProfiles.RemoveAll(p => string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase));
        _settings.SessionProfiles.Add(new SessionProfile
        {
            Name = name,
            Sources = sources,
            WindowMode = Host.Mode,
            DockingLayoutXml = dockingLayoutXml ?? _settings.Layout.DockingLayoutXml,
            ActiveSourceDedupKey = ActiveDocument?.SessionKey,
        });

        _settingsStore.Save(_settings);
        OnPropertyChanged(nameof(SessionProfileNames));
        StatusMessage = Loc.Format("Vm_Profile_Saved", name);
    }

    [RelayCommand]
    private void SaveSessionProfileAs()
    {
        var name = _dialogService.ShowTextPrompt(
            Loc.Get("Prompt_SaveProfile_Title"), Loc.Get("Prompt_SaveProfile_Message"), SuggestProfileName());
        if (!string.IsNullOrWhiteSpace(name))
        {
            SaveProfileRequested?.Invoke(name.Trim());
        }
    }

    /// <summary>Raised so <c>MainWindow</c> can capture the live AvalonDock layout XML before the
    /// profile is written (the VM has no reference to the docking control).</summary>
    public event Action<string>? SaveProfileRequested;

    private string SuggestProfileName()
    {
        for (var i = 1; ; i++)
        {
            var candidate = i == 1 ? "My Session" : $"My Session {i}";
            if (!_settings.SessionProfiles.Any(p => string.Equals(p.Name, candidate, StringComparison.CurrentCultureIgnoreCase)))
            {
                return candidate;
            }
        }
    }

    [RelayCommand]
    private void LoadSessionProfile(string? name)
    {
        var profile = _settings.SessionProfiles.FirstOrDefault(p =>
            string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase));
        if (profile is null)
        {
            return;
        }

        foreach (var document in Documents.ToList())
        {
            CloseDocument(document);
        }

        if (profile.DockingLayoutXml is not null)
        {
            _settings.Layout.DockingLayoutXml = profile.DockingLayoutXml;
        }

        SwitchWindowMode(profile.WindowMode.ToString());
        RestoreSources(profile.Sources.Select(s => s.Clone()).ToList(), profile.ActiveSourceDedupKey);
        StatusMessage = Loc.Format("Vm_Profile_Loaded", profile.Name, profile.Sources.Count);
    }

    [RelayCommand]
    private void DeleteSessionProfile(string? name)
    {
        var removed = _settings.SessionProfiles.RemoveAll(p =>
            string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase));
        if (removed > 0)
        {
            _settingsStore.Save(_settings);
            OnPropertyChanged(nameof(SessionProfileNames));
            StatusMessage = Loc.Format("Vm_Profile_Deleted", name);
        }
    }

    private void RecordRecent(TailSourceSettings entry)
    {
        var dedupKey = ComputeDedupKey(entry);
        _settings.RecentSources.RemoveAll(r => string.Equals(ComputeDedupKey(r), dedupKey, StringComparison.OrdinalIgnoreCase));
        _settings.RecentSources.Insert(0, entry);
        if (_settings.RecentSources.Count > 10)
        {
            _settings.RecentSources.RemoveRange(10, _settings.RecentSources.Count - 10);
        }

        OnPropertyChanged(nameof(RecentFiles));
    }

    private static string ComputeDedupKey(TailSourceSettings entry) =>
        ComputeDedupKey(entry.Kind, entry.Path, entry.WildcardPattern, entry.EventLogChannelName, entry.ArchiveEntry);

    private static string ComputeDedupKey(TailSourceKind kind, string path, string? pattern, string? eventLogChannel, string? archiveEntry = null) => kind switch
    {
        TailSourceKind.File when archiveEntry is not null => $"{Path.GetFullPath(path)}!{archiveEntry}",
        // An exported event log shares the plain path key, so it replaces any older File entry for the same .evtx.
        TailSourceKind.File or TailSourceKind.EventLogFile => Path.GetFullPath(path),
        TailSourceKind.DirectoryWatch => $"dirwatch:{Path.GetFullPath(path)}|{pattern}",
        TailSourceKind.EventLog => $"eventlog:{eventLogChannel}",
        TailSourceKind.RemoteHttp or TailSourceKind.RemoteWebSocket => $"remote:{path}",
        // Process / Ssh / Etw store their already-composed dedup key in Path.
        _ => path,
    };
}
