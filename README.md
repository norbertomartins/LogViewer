# LogViewer

A WPF (.NET 10) tail utility for text logs and Windows Event Log, in the spirit of tools like
BareTail/SnakeTail, but broader in scope. See [`PLAN.md`](PLAN.md) for the phase-by-phase history and
architecture decisions.

![LogViewer main window](docs/images/main-window.png)

**[Feature tour with screenshots →](docs/index.md)** (also publishable as the project's GitHub Pages site from `/docs`)

## Screenshots

| | |
|---|---|
| ![Merged view](docs/images/merged-view.png)<br>**Merged logs by timestamp** | ![Structured logs](docs/images/structured-view.png)<br>**Structured logs** |
| ![Column view](docs/images/column-view.png)<br>**Column view** | ![Trace tree](docs/images/trace-tree.png)<br>**Distributed tracing** |
| ![Volume timeline](docs/images/timeline.png)<br>**Volume timeline** | ![Exceptions](docs/images/exceptions.png)<br>**Exception groups** |
| ![Full-file search](docs/images/search.png)<br>**Full-file search** | ![Statistics](docs/images/statistics.png)<br>**Statistics** |
| ![Command palette](docs/images/command-palette.png)<br>**Command palette** | ![Highlight presets](docs/images/highlight-presets.png)<br>**Highlighting and bookmarks** |

More in the [feature tour](docs/index.md).

## Features

**Live tailing**
- Tailing of large text files with incremental reads (never rereads from scratch), encoding detection,
  and truncation/rotation/deletion handling ("circular logs") with no need to reopen.
- Directory + wildcard watching (`DirectoryWatch`), auto-switching to whichever matching file was most
  recently modified.
- Merged tailing of several files at once (`MergedTailSource`), interleaved by each line's timestamp via
  a bounded reorder buffer, each line prefixed with a short per-file label. The "Open Merged Files /
  Folders" builder accepts loose files picked from any number of different folders and/or whole
  directories (expanded by wildcard), so logs scattered across machines/services can be viewed as one.
- Remote log tailing over HTTP(S) (`HttpTailSource` — streaming SSE/chunked, or polled) and over
  WebSockets (`WebSocketTailSource`), with optional request headers and linear-backoff reconnect.
  One "Open Remote Log Endpoint" dialog routes by URL scheme.
- Command-output tailing (`ProcessTailSource`) — `journalctl -f`, `docker logs -f`, `kubectl logs -f`,
  `adb logcat`, etc. — with auto-relaunch of follow-style commands.
- Container logs (File ▸ Open Container Logs): pick a running Docker container or Kubernetes pod (context,
  namespace, container) from lists fetched through the CLI, and follow it.
- SSH tailing (`SshTailSource`) — run a command on a remote host and tail its output, with key or
  password auth and host-key fingerprint verification; credentials are never persisted.
- Real-time ETW provider tailing (`EtwTailSource`) by provider name or GUID (requires elevation).
- Windows Event Log tailing (`Application`, `System`, custom channels) with independent, combinable regex
  filters (OR semantics across the enabled ones).
- Exported event logs (`.evtx`) open like any other file — dialog, drag and drop, command line, recent files —
  and are read once rather than tailed. Events whose provider isn't installed on this machine show their event id
  and raw values instead of a description.
- Three window modes — Tabbed, Floating (AvalonDock), and classic MDI (child windows with
  drag/resize/cascade/tile) — sharing the same document view-model, so switching modes never loses scroll
  position, highlights, or bookmarks.

**Structured logs (Serilog/CLEF, logfmt, NDJSON, syslog, W3C/IIS)**
- Pluggable `ILogLineParser` framework with automatic format detection on open. Built-in parsers:
  Serilog/CLEF JSON, logfmt (`key=value`), generic JSON-lines/NDJSON (MEL JSON console, pino, Bunyan,
  Winston, zap), syslog (RFC 5424 + legacy BSD/RFC 3164), and W3C Extended / IIS logs — each yielding a
  common timestamp / level / message / exception / properties shape. The detected format is shown in a
  toolbar picker and can be overridden per document (persisted across restarts).
- Compressed logs open transparently — gzip (`.gz`), bzip2 (`.bz2`), Zstandard (`.zst`) and zip (`.zip`, with a
  picker when the archive holds several files) are decompressed once to a temp copy and then viewed, searched, and
  parsed like any other file.
- Structured view (and format auto-detection) also works on a merged multi-file document — the per-file
  label prefix is stripped before parsing.
- Colorization by structured property (applied only to the message, not the whole line).
- Column view (▦): the structured events as a table — pick which properties become columns, sort by any column
  (numbers numerically), filter by a cell's value (include/exclude) or by text, and jump from a row to its line.
- Quick filter by `TraceId`/`SpanId` from a given line (click to filter on that value), a minimum log
  level filter, and a button to clear all active filters.
- User-defined formats (Tools ▸ Custom Log Formats): a regex with named groups (`timestamp` or `date` +
  `time`, `level`, `message`, `exception`, `traceid`, …; any other group becomes a filterable property),
  an optional exact timestamp format, a live preview over sample lines prefilled from the active document,
  and ready-made examples (log4j/logback, Python logging, nginx/Apache access logs). Custom formats join
  the per-document format picker and are tried first during auto-detection (and by the MCP tools).
- "Filter by correlation ID" on any line's context menu: trace/request/correlation/operation/session ids,
  W3C `traceparent` headers and GUIDs are extracted from the line (structured or plain text) and one click
  shows every line containing that id — works on plain-text and merged documents too.

**Command palette and session profiles**
- Command palette (Ctrl+P): fuzzy-searchable list of every menu action, a "Go to…" entry per open
  document, the highlight-preset toggles, and the active document's commands.
- Named session profiles: save the current set of open documents + window mode + docking layout +
  per-document filters as a named profile, and switch between profiles (Session menu or the palette),
  independent of the single auto-restored last session.

**Highlighting, bookmarks, and navigation**
- Highlight rules (regex, priority, color) evaluated live over incoming lines, with optional
  bold+underline emphasis of the exact matched sub-string within the line (toggle in Settings).
- Embedded pattern tester in the highlight-rule editor and (as a popup) on the document filter box —
  paste sample lines and see matches marked live as you tune the pattern.
- Built-in highlight presets (e.g. "Errors & Exceptions", "Serilog Levels") plus an editor to
  create/export custom presets.
- Bookmarks and next/previous navigation (highlight or bookmark) via keyboard shortcuts
  (`F3`/`Shift+F3`, `F2`/`Shift+F2`, `Ctrl+F2`).
- Notes on lines (right-click ▸ Add / Edit Note…), kept per file across sessions and shown only while the line
  still has the text the note was written on.

**Live display filter**
- Show-only / hide (exclude) filter over the raw line text, regex or plain substring, case-insensitive by
  default, applied live over the tail in both plain and structured view and combinable with the
  trace/span/level filters.
- Export the currently visible (filtered) lines to a file.
- Hide sensitive data (Tools ▸ Sensitive data…, off by default): secrets, emails, IP addresses and your own rules are
  replaced with numbered placeholders (`[IP-1]`) in exports, copies and incident reports, with a preview before saving a
  file. Detection is best effort, so check the preview. External tools and the MCP server still receive the original text.
- Incident report (Export ▸ Incident Report…): the bookmarked, annotated and selected lines with context plus the
  file's most frequent exceptions, as Markdown or a self-contained HTML page.
- Volume timeline: a collapsible histogram of line volume over time (error/warning/info stacked per time
  bucket), click a bar to jump to the first line in that bucket. Works on structured logs and on
  plain-text logs with a leading timestamp.
- Smart auto-scroll lock: scrolling up off the tail pauses follow so new lines don't yank the viewport
  down; a "N new lines — resume follow" banner counts what arrived while paused, and scrolling back to
  the bottom re-arms follow automatically.

**Time navigation**
- Δ column: time elapsed since the previous timestamped line, or since a chosen reference line ("Set as
  Time Reference").
- Go to time (`2026-09-23 14:05`, `14:05:30`, or relative to the newest line: `-5m`, `-1h30m`) and a
  time-range filter (From/To); stack-trace continuation lines inherit their entry's timestamp so they stay
  with it. Right-click a timeline bar to filter to that interval.

**Large files**
- Whole-file browser: a sparse line index (one checkpoint every 1024 lines) plus a data-virtualized list
  lets you scroll, go to line and go to time anywhere in a multi-GB file with flat memory use — including
  lines long gone from the live ring buffer. Keeps indexing as the file grows; search results and
  go-to-time requests older than the buffer open it automatically. The index is shared with the open
  document (which builds it while opening the file) and cached on disk for large files, so the browser
  usually opens instantly.
- Filter the whole file in that browser by text/regex (or exclude it) and minimum level: matching lines are
  found in the background and appear as they are found. Find, count, go to line/time and follow end then work
  on the lines shown.

**Exceptions**
- Exceptions panel: every exception/stack trace (structured `@x`/`Exception` fields, plain-text .NET/Java
  traces, Python tracebacks) grouped by type + top frames, with counts, first/last occurrence, a sample
  trace, and jump/bookmark-all — over the live buffer or the whole file.
- Stack traces are grouped with the log line above them: a "▸ +N" button on that line collapses/expands its
  trace, and the ⊟ toolbar toggle collapses them all.

**Search**
- Full-text search over a file, independent of the in-memory ring buffer (finds matches already evicted
  from the tail), streaming and cancellable.
- Search across a whole Event Log channel or `.evtx` file, on a background thread.
- Search in files (File menu, Ctrl+Shift+G): every open document, or a folder with patterns such as `*.log*;*.txt` and
  optional subfolders. Results are grouped by file; opening one goes to its line. Compressed files are read without
  extracting them to disk. Stops at 1,000 matches per file and 10,000 in total, and says so.
- Non-modal search window per document — tailing keeps running while a search is in progress.

**Block analysis and similarity**
- Log block extraction and similarity comparison between blocks (block-diff), useful for comparing
  runs/occurrences of the same flow.
- Finding blocks similar to a selected block.

**External tools**
- External tool definitions with argument templating (`{FilePath}`, `{LineNumber}`, `{LineText}`),
  triggered manually ("Run Tool" menu, per-tool shortcut) or automatically when a line matches a highlight
  rule configured for auto-trigger (throttled to avoid process-launch storms).

**Customization and theming**
- Built-in Light/Dark themes, with a theme editor to adjust colors.
- Configurable font size for the log area.
- Per-document custom color and icon (title prefix on tabs/MDI, colored MDI title bar).

**Windows Services**
- Windows Services listing with start/stop.

**Session and persistence**
- Settings, recent sources, open documents (file, directory watch, or Event Log), window layout
  (Tabbed/Floating via AvalonDock, or MDI), main window position/maximized state, and the last active
  document are persisted to `%LOCALAPPDATA%\LogViewer\settings.json`, with schema migration.
- Drag-and-drop of a file or folder opens the document (or the "Open Directory (Watch)" dialog
  pre-filled).
- RDP session detection, widening the UI refresh interval to reduce traffic over Remote Desktop
  (configurable).
- Localization: all UI text comes from resource bundles (English and Português (Portugal) ship in the
  box). Pick the language in Settings; a restart applies it.
- Live performance readout in the status bar: throughput (lines/s), ring-buffer fill and approximate
  memory, UI dispatch latency, and process RAM.
- System tray icon, with a per-tab file-change indicator.

**MCP server (optional)**
- An embedded Model Context Protocol server (Streamable HTTP, disabled by default — enable it and set the
  port in Settings) that lets an AI agent (Claude Desktop, Claude Code, or any MCP client) query the logs
  the app is tailing: list open documents, search text, fetch context around a line, list structured
  properties, find the most recurring message patterns, identify which functions/call-sites are logging
  the most errors, group distinct exceptions/stack traces (`logs_exception_groups`), and reuse the
  block-diff/similarity engine. It can also read the user's bookmarks and line notes (`logs_get_bookmarks`,
  `logs_get_notes`), the alerts each document raised (`logs_get_alerts`), a time range (`logs_query_time_range`) and
  follow a file with a cursor (`logs_get_new_lines_since`). A separate Settings opt-in lets it bookmark lines and add
  `[AI]` notes to them (`logs_add_bookmark`, `logs_add_note`); it never modifies log files.
  Agents can only read files that are open in the app (including the files of a merged view).
- Unhandled application errors and MCP start failures are logged to
  `%LOCALAPPDATA%\LogViewer\logs\errors.log`.

## Solution layout

```
C:\Dev\LogViewer\
  LogViewer.slnx                 # solution (.slnx format)
  Directory.Build.props          # shared TFM/LangVersion/Nullable/analyzers
  global.json                    # pin/roll-forward to the installed .NET 10 SDK
  PLAN.md                        # detailed architecture and phase history
  README.md

  src\LogViewer.Core\            # net10.0, no WPF/UI reference — engine testable in isolation
    Tailing\                     # ITailSource, FileTailSource, DirectoryWatchTailSource,
                                  #   FileChangeDetector, RingLineBuffer, LineSplitter, EncodingDetector
    EventLogging\                # WindowsEventLogSource, EventLogFilterRule/Evaluator,
                                  #   EventLogSearchService, EventRecordFormatter
    Search\                      # IFullTextSearchService, FileFullTextSearchService (streaming/cancellable)
    Structured\                  # SerilogFormatDetector/EventParser, StructuredLogEvent,
                                  #   StructuredFileReader, StructuredFieldResolver, LogLevelSeverity
    BlockDiff\                   # LogBlockExtractor, BlockSimilarityScorer, FileBlockScanService,
                                  #   SimilarBlockFinder, BlockLookup, CorrelationKeySelector
    Highlighting\                # HighlightEngine, HighlightRule, HighlightPreset(+Seeds/ExportFile)
    Bookmarks\                   # BookmarkManager, Bookmark
    ExternalTools\                # ExternalToolDefinition, ExternalToolLauncher, ExternalToolContext
    Theming\                     # AppTheme, BuiltInThemes, ThemeColorKeys, ThemeBaseMode
    Configuration\                # AppSettings, ISettingsStore/JsonSettingsStore, TailSourceSettings,
                                  #   TailSourceKind, WindowLayoutSettings, McpServerSettings
    Analysis\                    # IPatternFrequencyAnalyzer/FilePatternFrequencyAnalyzer,
                                  #   ILineWindowReader/FileLineWindowReader, ExceptionFrameExtractor
    Documents\                    # IOpenDocumentCatalog, OpenDocumentInfo
    Services\Diagnostics\         # ProcessStatsService, RemoteSessionDetector
    Services\ServiceControl\      # ServiceControlService, WindowsServiceInfo

  src\LogViewer.Mcp\             # net10.0, no WPF; FrameworkReference Microsoft.AspNetCore.App
    McpServerHost.cs             # hosts the embedded Kestrel server (Streamable HTTP)
    ApiKeyMiddleware.cs          # optional API-key authentication
    ResponseLimits.cs            # per-call response size limits
    Tools\                       # LogDiscoveryTools, LogSearchTools, LogPatternTools, LogBlockTools

  src\LogViewer.App\             # net10.0-windows, UseWPF — presentation layer
    Views\Shell\                 # MainWindow, MdiHostView
    Views\Documents\             # TailDocumentView
    Views\Dialogs\                # Settings, Search, ExternalToolEditor, OpenDirectoryWatch,
                                  #   OpenEventLog, DocumentCustomize, HighlightPresetEditor,
                                  #   ThemeManager, Services
    ViewModels\                   # MainViewModel, TailDocumentViewModel, SettingsViewModel,
                                  #   SearchViewModel, ServicesViewModel, ThemeManagerViewModel, ...
    Controls\                     # DisplayLineCollection, MdiChildWindowControl, LogLineTemplateSelector
    Services\                     # DockingWindowModeHost, UiDispatcherLineSink, DialogService,
                                  #   ThemeService, WpfOpenDocumentCatalog, DarkTitleBar
    Converters\                   # binding converters (color, theme, log level, etc.)
    Models\                       # LogLineViewModel

  tests\LogViewer.Core.Tests\    # xUnit — Core engine (tailing, highlighting, analysis, block-diff, ...)
  tests\LogViewer.Mcp.Tests\     # xUnit — every MCP tool tested directly (bypassing HTTP)
  tests\LogViewer.App.Tests\     # xUnit — WPF-layer view-models and converters
  tests\LogViewer.UITests\       # end-to-end UI tests (FlaUI) driving the main window

  benchmarks\LogViewer.Benchmarks\  # BenchmarkDotNet — DisplayLineCollection, EventLogFilterEvaluator,
                                     #   full-text regex search, structured-line caching

  samples\block-diff\            # sample files for manually exercising block-diff
  samples\timeline\             # sample logs (CLEF + plain text) for the volume timeline / merged view

  .github\workflows\build.yml    # CI: build + tests on GitHub Actions
```

### Key packages

`CommunityToolkit.Mvvm`, `AvalonDock` (Tabbed/Floating docking), `Hardcodet.NotifyIcon.Wpf` (tray icon),
`Microsoft.Extensions.DependencyInjection` (composition root), `System.Diagnostics.EventLog`,
`System.ServiceProcess.ServiceController`, `System.Text.Encoding.CodePages`,
`ModelContextProtocol`/`ModelContextProtocol.AspNetCore` (MCP server), `SSH.NET` (SSH tailing),
`Microsoft.Diagnostics.Tracing.TraceEvent` (ETW tailing), `xunit`, `FlaUI` (UI tests),
`BenchmarkDotNet` (benchmarks).

## Opening files from the command line or Explorer

```
LogViewer.App.exe [--new-instance] [--] [path...]
```

Each file path is opened; a folder prompts for a directory watch. Only one LogViewer window listens per user: if it
is already running, the paths are sent to it, it comes to the front and the new process exits (with no paths it just
comes to the front). `--new-instance` opens an independent window instead, and `--` ends the options. An instance run
as administrator (needed for ETW) is separate from a normal one.

To open logs from Explorer, right-click a file, choose **Open with → Choose another app**, and pick
`LogViewer.App.exe`. LogViewer itself does not register any file association.

## Running

```bash
dotnet build LogViewer.slnx -c Debug
dotnet test tests\LogViewer.Core.Tests\LogViewer.Core.Tests.csproj
dotnet test tests\LogViewer.Mcp.Tests\LogViewer.Mcp.Tests.csproj
dotnet run --project src\LogViewer.App\LogViewer.App.csproj
```

The MCP server is disabled by default — enable it and set the port in Settings (restart required to
apply).

See [`PLAN.md`](PLAN.md) for architecture details, design decisions, and the per-phase verification
history.
