# LogViewer — Tail Utility for Text Logs & Windows EventLog

## Status

- **Phase 1 — done.** Solution scaffolding, Core tailing engine, tabbed/floating window modes, highlighting, bookmarks, settings persistence. Verified via 36 unit tests + manual UI pass.
- **Phase 2 — done.** Windows EventLog tailing + filters, MDI window mode, directory/wildcard auto-switch tailing, service start/stop, title-bar process stats, tray icon, tab file-change indicator. Verified via 42 unit tests (6 new) + a full manual UI pass exercising every feature in the running app, including catching and fixing two real bugs found only through that manual testing (see below).
- **Phase 3 — done.** External tool definitions are now fully wired: manual invocation (toolbar "Run Tool" menu + per-tool shortcut gestures) and auto-trigger on highlight match, via `ExternalToolLauncher` (Core). Full-file search (`FileFullTextSearchService`) and full-EventLog-channel search (`EventLogSearchService`), both streaming/cancellable, surfaced through a non-modal Search window per document. Per-document tab-text/MDI-title-bar color and icon-glyph customization, persisted across restarts. Verified via 55 unit tests (13 new) + build + a non-interactive startup smoke test; see caveat below.
- **Phase 4 — done.** `TailSourceSettings` generalized to cover all three source kinds (File/DirectoryWatch/EventLog) plus per-document customization and MDI bounds, so session-restore now reopens directory watches and EventLog sources (previously silently dropped) and restores the last-active document. Main window bounds/maximize state and the AvalonDock docking layout (tab/float arrangement) now persist and restore across restarts. Directory drag-drop opens the "Open Directory (Watch)" dialog pre-filled with the dropped folder. RDP sessions auto-widen the UI redraw-batching interval (toggle in Settings) via `RemoteSessionDetector`. Verified via unit tests + build + startup smoke test; see caveat below.

- **Phase 5 — done.** An embedded MCP (Model Context Protocol) server, disabled by default, lets an
  external AI agent (Claude Desktop, Claude Code, or any MCP client) query the logs this app is tailing —
  discover open documents, search, pull context around a line, find the most frequent recurring message
  patterns, and rank which functions/call-sites are repeatedly logging errors, plus reuse the existing
  block-diff/similarity engine. Verified via 21 new `LogViewer.Mcp.Tests` unit tests (150 total across both
  test projects) + build + a live JSON-RPC handshake against a running instance; see caveat below.

- **Phase 6a — done.** Structured parsing generalized beyond Serilog/CLEF: a new `ILogLineParser`
  abstraction (`src/LogViewer.Core/Structured/`) with implementations for **logfmt** (`key=value`),
  **generic NDJSON / JSON-lines** (MEL JSON console, pino/Bunyan/Winston/zap — field-name-alias driven),
  **syslog** (RFC 5424 + legacy RFC 3164/BSD, PRI→severity→level, structured-data elements → properties),
  and **W3C Extended / IIS** (stateful `#Fields:`-driven column split, `sc-status` → level). Serilog is
  wrapped as `SerilogLogLineParser`. `LogLineParsers` is the registry + priority-ordered sample-based
  auto-detection (`Detect` / `DetectFile`), replacing the Serilog-only `SerilogFormatDetector.SniffFile`
  call sites in `MainViewModel` (file open + directory watch + session restore). `TailDocumentViewModel`
  now holds a per-document `ILogLineParser` (chosen at construction from the detected `StructuredFormatId`)
  instead of calling the static Serilog parser, and surfaces `StructuredFormatName` next to the
  "Structured View" toggle. Verified via 31 new Core unit tests (222 total across the three test projects)
  + full solution build.

- **Phase 6b — done.** `TailSourceSettings.StructuredFormatId` (schema-compatible nullable add, no
  migration) persists a manually-pinned format; `TailDocumentViewModel.StructuredFormatId` is now a
  settable property (rebuilds the parser + reprocesses) with `AvailableStructuredFormats` for a toolbar
  picker combo in `TailDocumentView`, and `IsStructuredFormatManuallyChosen` gates persistence the same
  way `IsStructuredView`'s null-means-auto does. `MainViewModel` gained `FindExistingFormatOverride` and
  threads the override through file open / directory watch / session restore. `StructuredFileReader` got
  an `ILogLineParser` overload and its legacy `ReadAsync(path, ct)` now auto-detects the format (falling
  back to Serilog), so every MCP tool built on it (`FilePatternFrequencyAnalyzer`, `FileBlockScanService`)
  handles all five formats with no further change. `.gz` archives: `CompressedLogFile` (Core) sniffs the
  gzip magic bytes and decompresses once into a stamped temp file that the normal file pipeline opens;
  `MainViewModel.OpenPath` materializes on open, keeping the original path for the recent list and the
  tab title. Verified via 12 new Core unit tests (227 total across the three test projects) + full build.
  Not yet done at that point: the "competing with mature tools" items.

- **Phase 6c (partial) — done.** **Live display filter over raw line text:** `TailDocumentViewModel`
  gained `TextFilterPattern` / `TextFilterExclude` / `TextFilterIsRegex` / `TextFilterCaseSensitive`,
  a compiled-regex cache with a 250 ms match timeout, invalid-pattern handling (never hides everything;
  surfaces `StatusMessage`), `IsTextFilterActive`, an extended `FilterStatusText`, and a
  `PassesTextFilter(string)` predicate the view's `ICollectionView.Filter` now ANDs in alongside the
  existing trace/span/level filters — works in both plain and structured view. Toolbar gained a filter
  box + `.*` / `Aa` / `Exclude` / clear buttons. **Export:** `ExportVisibleCommand` raises
  `ExportRequested`; the view writes `LineListView.Items` (post-filter) to a `SaveFileDialog` target,
  reporting count/errors via `StatusMessage`. Verified via 3 new App unit tests (230 total across the
  three test projects) + full build.

- **Phase 6c cont. — sub-string highlight spans done.** `HighlightSpan(int Start, int Length)` (Core);
  `HighlightMatch` carries `IReadOnlyList<HighlightSpan> Spans` (a 3-arg ctor overload keeps existing
  call sites source-compatible). `HighlightEngine.Evaluate` now also returns every matched range —
  `regex.Matches` for regex rules, an all-occurrences scan for keyword rules — but only for rules that
  target the raw line (property-target rules stay whole-line, `Spans` empty). App:
  `LogLineViewModel.HighlightSpans`, a `HighlightSpanInlinesConverter` rendering the matched
  sub-string(s) **bold + underline** on the plain-line template via the existing `InlinesHelper`, gated
  by `AppSettings.HighlightMatchSpans` (default true, schema-compatible) propagated as
  `TailDocumentViewModel.ShowHighlightMatchSpans` with a Settings checkbox. Structured rows keep
  whole-line coloring (span indices are against the raw line, not the rendered message). Verified via
  3 new Core unit tests (233 total across the three test projects) + full build.

- **Phase 6c cont. — volume timeline done.** `LogVolumeBinner` (Core/Analysis): pure bucketing of
  `VolumeSample(Timestamp, Severity, LineNumber)` into consecutive fixed-width `VolumeBin`s
  (Total/Warnings/Errors + first/last line number), auto-choosing a "nice" bucket width for a target
  bin count, filling empty gap buckets, and capping the bin count. App: `TailDocumentViewModel` builds
  samples from the displayed lines' `Structured.Timestamp`/`Level`, exposes `VolumeBins` /
  `ShowTimeline` / `MaxBinTotal` / `TimelineHasData`, recomputes on a 400 ms throttle after
  `Lines` changes (and immediately on toggle-on), and `SelectBinCommand` scrolls to a bucket's first
  line. `TailDocumentView` gained a collapsible timeline strip (row 1) — stacked error/warn/info bars
  per bucket, click to jump — behind a "📊 Timeline" toolbar toggle, plus `VolumeBinBarHeightConverter`.
  Only timestamped lines contribute (all five structured formats qualify). Verified via 5 new Core unit
  tests (238 total) + full build.

- **Phase 6c cont. — multi-file merge-by-timestamp done.** `MergedTailSource : ITailSource` (Core)
  composes N `FileTailSource`, extracts a leading timestamp per line via `MergedTimestampExtractor`
  (ISO-8601 / `yyyy-MM-dd HH:mm:ss,fff` / time-only), carries forward the last timestamp for
  continuation lines, and passes everything through a bounded **reorder buffer** (default 2s window,
  timer-driven flush, deterministic `FlushDueAt(now)` seam) that sorts the due lines by timestamp before
  emitting them with sequential line numbers and a `label│ ` prefix (base filename, `#n`-disambiguated).
  `TailSourceKind.MergedFiles` + `TailSourceSettings.MergedPaths` (schema-compatible) persist and restore
  the set; `MainViewModel.OpenMergedFiles` (File ▸ "Open Merged Files (by time)…", multi-select) with an
  order-independent dedup key; `TailDocumentViewModel.Kind` maps the source; merged docs are excluded
  from Recent Files and aren't auto-structured (the label prefix would break JSON parsing). Verified via
  17 new Core + 2 new App unit tests (254 total across the three test projects) + full build.

- **Phase 6d — remote HTTP + WebSocket tailing done.** `HttpTailSource : ITailSource` (Core) tails a log
  endpoint over HTTP(S): `HttpTailMode.Stream` holds one `ResponseHeadersRead` response open and reads it
  line by line (SSE `data:` frames unwrapped, control frames skipped) or chunked plain text;
  `HttpTailMode.Poll` re-requests on an interval and emits the lines new since last time, raising
  `SourceReset` when the body shrinks (rotation); `Auto` picks between them from the first response.
  `WebSocketTailSource : ITailSource` connects a `ClientWebSocket` and treats each complete text message
  as one or more whole lines (`WebSocketFrames.SplitMessage`). Both reconnect with a linear backoff and
  take verbatim handshake/request headers. App: `TailSourceKind.RemoteHttp` / `RemoteWebSocket` +
  `TailSourceSettings.HttpMode`/`HttpHeaders` (schema-compatible), an `OpenHttpTailView` dialog
  ("Open Remote Log Endpoint" — URL / mode / `Name: Value` headers), `MainViewModel.OpenRemoteEndpoint`
  (routes by URL scheme) + File ▸ "Open Remote Log Endpoint…", session restore, `Kind` mapping.
  Verified via 12 new Core + 3 new App unit tests (264 total) + full build.

- **Phase 6e — process / SSH / ETW sources done.** Three more `ITailSource` implementations (Core):
  `ProcessTailSource` spawns a command and tails its stdout/stderr line by line, relaunching a
  follow-style command on exit with linear backoff (covers `journalctl -f`, `docker logs -f`,
  `kubectl logs -f`, `adb logcat`, …). `SshTailSource` (SSH.NET dependency) runs a command over SSH and
  streams its output, with key-file or password auth, host-key fingerprint verification (or explicit
  opt-out), and reconnect — secrets are held only in memory, never persisted. `EtwTailSource`
  (`Microsoft.Diagnostics.Tracing.TraceEvent`) consumes a real-time ETW provider by name or GUID,
  raising a clear "run as Administrator" error when not elevated. App: `TailSourceKind.Process`/`Ssh`/`Etw`
  + `TailSourceSettings` fields (SSH secrets excluded), three dialogs (`OpenProcessTailView` /
  `OpenSshTailView` / `OpenEtwTailView`) with `PasswordBox`-backed secret entry, `MainViewModel.Open*`
  methods + File-menu items, session restore (SSH only for key-based auth), `Kind` mapping. Verified via
  7 new Core + 2 new App unit tests (273 total) + full build. journald has no dedicated source — it is
  covered by `ProcessTailSource` running `journalctl -f` (locally or `wsl journalctl`).

- **Phase 6f — first interactive-UI pass + fixes.** Ran the app under FlaUI and fixed what the pass
  turned up:
  - **Merged view + structured toggle did nothing** — merged lines carry a `label│ ` prefix that broke
    every parser. `MergedTailSource.StripLabel` now removes it; `TailDocumentViewModel` strips it before
    parsing when the source is a `MergedTailSource`, and `MainViewModel.OpenMergedFiles` auto-detects the
    format from the underlying files and turns structured view on.
  - **Volume timeline only worked for structured docs** — `RecomputeTimeline` now falls back to
    `MergedTimestampExtractor` + `LogLevelNormalizer.GuessSeverityFromLine` for plain-text lines, so a
    plain `yyyy-MM-dd HH:mm:ss [LEVEL]` log also charts.
  - **ETW delivered no events** — switched from `Source.Dynamic.All` (EventSource/manifest only) to
    `Source.AllEvents`, skipping only session-bookkeeping events.
  - **Compact toolbar** — the document toolbar's text buttons are now single-glyph icons, each keeping
    its `ToolTip` and an `AutomationProperties.Name`.
  - **Sample logs** — `samples/timeline/{orders-service.clef, payments-service.log}` (+ a deterministic
    `generate.py`) covering the same 15-minute window with a volume burst and an error storm, for
    exercising the timeline and merged view.
  - **UI automation** — `LogViewer.UITests` now drives the app through UIA patterns (Invoke / Toggle /
    ExpandCollapse / Value) instead of synthesized mouse input, so the suite runs in a locked session.
    New `DocumentUITests` (restores a sample log via an isolated `settings.json`, then asserts lines
    render, the icon toolbar is reachable by accessible name, the timeline toggles + draws bars, and a
    text filter hides lines) plus a File-menu-completeness check.
  Verified via new Core/App unit tests + the FlaUI suite. Still no manual pass of the SSH / ETW dialogs
  against real remote hosts / an elevated session.

- **Phase 6g — second UI-feedback pass.**
  - **ETW dialog** — added a **Debug** level (maps to ETW byte `0xFF` = verbose + any provider-defined
    level above it); the Level combo was being clipped by the fixed window height, now `SizeToContent`
    with a `MinWidth` on the combo.
  - **Merge from many folders / whole directories** — replaced the single multi-select `OpenFileDialog`
    behind File ▸ "Open Merged Files / Folders (by time)…" with a builder dialog
    (`OpenMergedSourcesView`/`ViewModel`, `IDialogService.ShowOpenMergedSourcesDialog`). It accumulates
    loose files added across repeated pickers (so from different folders) and/or folder entries
    (directory + wildcard) that expand to their matching files on OK, de-duplicated and order-preserving.
    This also covers "open one or several directories and merge them". `MainViewModel.OpenMergedFiles`
    still receives a flat resolved file list, so persistence/restore/dedup are unchanged.

- **Phase 6h — UX / platform pass.**
  - **Command palette (Ctrl+P)** — `CommandPaletteView`/`ViewModel` + `IDialogService.ShowCommandPalette`.
    Fuzzy-ranked (title-prefix › substring › subsequence) over the menu actions, one "Go to…" per open
    document, the highlight-preset toggles, and the active document's commands. `MainViewModel.
    BuildPaletteCommands()` assembles the list; the chosen `PaletteCommand.Execute` runs after close.
  - **Embedded pattern tester** — `PatternMatchHelper` (shared regex/substring match-range logic) +
    `RegexTestInlinesConverter`. A "Pattern tester" section in the highlight-rule editor and a 🧪 popup
    on the document filter box: paste sample lines, matches highlight live as the pattern/regex/case
    settings change, with an "N / M lines match" summary.
  - **Named session profiles** — `SessionProfile` (Core): a named snapshot of the open documents (each a
    `TailSourceSettings`), window mode, docking layout, active document. `AppSettings.SessionProfiles`,
    schema **v5→v6** (no-op migration; `TailSourceSettings` also gains persisted per-document text/level
    filter fields, so ordinary restore now remembers filters too). `MainViewModel` Save/Load/Delete +
    `SaveSessionProfileAs` (name via `IDialogService.ShowTextPrompt`); `RestoreSession` refactored into a
    shared `RestoreSources()` used by both startup and profile switching. New "Session" menu + palette
    entries; `MainWindow` captures the live AvalonDock XML into the profile on save.
  - **Smart auto-scroll lock** — `TailDocumentView.OnLineListScrollChanged` pauses follow when the user
    scrolls up off the tail and re-arms it at the bottom; programmatic `ScrollIntoView` is flagged
    (`IsProgrammaticScroll`) so it isn't mistaken for a user gesture. `UnseenLineCount` drives an
    "⤓ N new lines — resume follow" banner.
  - **Performance status bar** — `MainViewModel.PerformanceStatus` (polled ~1 Hz): lines/s, ring-buffer
    fill + approx MB, worst-case UI dispatch latency, process RAM. Backed by
    `RingLineBuffer.RetainedTextLength` and `UiDispatcherLineSink.AverageFlushMilliseconds` (stopwatch
    around each flush, EMA-smoothed).

- **Phase 6i — localization (restart-based).** `LogViewer.App/Localization/`: `Loc` (a `ResourceManager`
  wrapper) + `LocExtension` (`{loc:Loc Key}` XAML markup extension, resolves once at parse time) over
  `Strings.resx` (neutral, English — values byte-identical to the former hard-coded text) and
  `Strings.pt-PT.resx`. `AppSettings.Language` (culture name, default `en`) is applied once in
  `App.OnStartup` via `Loc.Initialize` *before the first window is built*; a language change needs a
  restart, so `Loc` is a plain static lookup with no change notification. When no language is selected
  `Loc` pins lookups to `InvariantCulture` so the neutral text is returned regardless of the OS UI
  language. Every XAML view and every user-facing string built in a ViewModel / code-behind
  (`StatusMessage`s, window title, performance readout, command-palette entries, composed filter status)
  now goes through the bundle. Schema **v6→v7** (no-op migration — the field initializer already gives
  pre-v7 files `"en"`). Settings dialog gains a Language dropdown (English / Português (Portugal)).
  `LocTests` guards neutral↔pt-PT round-trip and that every neutral key has a pt-PT translation.
  Adding a language: drop in `Strings.<culture>.resx` and add a `LanguageOption` to
  `SettingsViewModel.AvailableLanguages`.

- **Phase 7 — alerts, per-document stats, file-diff UI, richer export.** Four independent additions on
  top of `master` (Phase 6 was merged there in the meantime), each reusing an existing engine/pattern
  rather than adding new machinery. WinRM-based remote EventLog tailing was scoped for this phase but
  explicitly deferred — no lightweight WinRM/WS-Man client exists for .NET; the only real options are the
  full PowerShell SDK (heavy) or a hand-rolled WS-Man client, and the user chose to punt on that decision
  rather than block the rest of the phase.
  - **7a — clipboard / structured-JSON export.** `ExportRequested` now carries an `ExportTarget`
    (`File`/`Clipboard`/`ClipboardJson`) instead of firing bare; `TailDocumentView.OnExportRequested`
    honors the `ListView` selection when non-empty, else the filtered/visible set, same as before.
    `LogLineExportFormatter` (pure, testable) builds plain text or indented JSON — a structured line
    serializes its parsed fields (`timestamp`/`level`/`message`/`exception`/`properties`), a plain line
    falls back to `{ lineNumber, text }`. Toolbar export button became a 💾 menu with the three
    destinations; palette gained matching entries.
  - **7b — per-document statistics panel.** `DocumentStatsViewModel`/`View`, opened via a new 📈 toolbar
    button, modeled on the non-modal `SimilarBlockView` pattern. Live line/error/warning counts (scanned
    from the document's own buffered `Lines`) and a 1s-sampled lines/sec rate, plus an on-demand "top
    recurring patterns" scan reusing the existing `IPatternFrequencyAnalyzer` (previously MCP-only) —
    click a pattern to jump to its first occurrence.
  - **7c — "Compare Files" whole-file diff dialog.** `CompareFilesViewModel`/`View` (File ▸ "Compare
    Files…") brings the block-diff/similarity engine into the WPF UI directly: each chosen file is read
    via `StructuredFileReader`, wrapped as one whole-file `LogBlock` (no anchor/correlation step needed),
    and aligned with the same `BlockAlignment.Align` the anchored "Find Similar Block" dialog already
    uses — same `DiffEntry`/`DiffLineKind` rendering, same red/green/yellow legend. Jumping to a diff line
    opens (or focuses) that file as a live document via `MainViewModel.OpenPath`.
  - **7d — highlight-rule threshold/window alerts.** `HighlightRule` gained `AlertEnabled` /
    `AlertThresholdCount` / `AlertWindowSeconds` (schema-compatible record fields); a new pure Core class,
    `AlertWindowTracker`, tracks a rolling per-rule hit count and fires once the threshold is reached
    within the window, then clears itself so a burst notifies once, not per line.
    `TailDocumentViewModel.OnLinesFlushed` calls it alongside the existing auto-trigger-tool/sound-alert
    checks. Notifications go out via the app's existing tray icon (`WindowsNotificationService` wrapping
    `Hardcodet.NotifyIcon.Wpf`'s `ShowBalloonTip` — no new dependency), temporarily forcing the icon
    visible and restoring its prior state afterward so it never interferes with actual minimize-to-tray.
    Gated by a new global `NotificationAlertSettings.Enabled` master switch (Settings dialog) on top of
    the per-rule opt-in (highlight preset editor gained threshold/window fields next to the existing
    target-property picker). Schema **v8→v9** (no-op migration — field initializers cover pre-v9 files).
  Verified via 12 new Core tests (`AlertWindowTracker`) + 12 new App tests (export formatting, stats VM,
  compare-files VM, end-to-end alert firing through a real `TailDocumentViewModel`) — 233 Core / 105 App
  / 21 Mcp, all green — plus a full solution build. **Still needs a manual interactive pass**: opening
  each new dialog from the running app, triggering a real toast via the tray icon, and eyeballing the new
  pt-PT strings.

- **Phase 8 — SerilogTracing span support.** [SerilogTracing](https://github.com/serilog-tracing/serilog-tracing)
  bridges Serilog with `System.Diagnostics.Activity`: each completed span becomes an ordinary `LogEvent`
  carrying Serilog's *native* `Activity`-based `TraceId`/`SpanId` (CLEF's `@tr`/`@sp`, or the standard
  `JsonFormatter`'s top-level `TraceId`/`SpanId`, both siblings of `Properties` rather than inside it) plus
  `ParentSpanId`/`SpanKind`/`SpanStartTimestamp` tags — none of which the existing CLEF/`JsonFormatter`
  parsing captured (native trace fields were silently dropped; `@`-prefixed CLEF members were skipped
  outright). `SerilogEventParser` now reads both forms and promotes the resolved `TraceId`/`SpanId` into
  `Properties` too, so the pre-existing property-filter/correlation-key/export machinery (all of which only
  ever looked at `Properties`) picks them up for free. `StructuredLogEvent` gained `TraceId`/`SpanId` plus
  computed `ParentSpanId`/`SpanKind`/`SpanStartTimestamp`/`IsSpan`/`SpanDuration` (duration = `Timestamp -
  SpanStartTimestamp`, only when both `TraceId`+`SpanId`+`SpanStartTimestamp` are present — an ordinary log
  line emitted while a span is active carries the same trace/span ids via `Activity.Current` but never a
  start timestamp, which is how SerilogTracing itself recommends telling the two apart). A new pure
  `SerilogTraceTreeBuilder` (Core) groups a document's buffered span events by `TraceId` and nests them by
  `ParentSpanId` into a `TraceSpanNode` tree (orphaned parents — outside the buffered window — surface as
  their own roots rather than being dropped). On the WPF side: a "⏱ Xms" duration badge on span rows in the
  structured line template; a new non-modal "Trace Tree" panel (`TraceTreeViewModel`/`View`, 🕸 toolbar
  button + Ctrl+P palette entry + a per-line "View Trace Tree" context-menu item that preselects that
  line's trace) rendering the span hierarchy as a `TreeView`, double-click-to-navigate — modeled on the
  existing non-modal `DocumentStatsView` pattern (on-demand snapshot over the document's own buffer, not a
  live subscription). `samples/serilog-tracing/` (new, `generate.py` regenerates it deterministically) adds
  `orders-api.clef` — a fake SerilogTracing-instrumented service log (6 `GET /orders/{id}` requests with
  nested DB/HTTP child spans, 3 `GET /health` single-span traces, one Warning-level and one Error-level
  (with exception) request, and one span whose parent falls outside the file to exercise the orphan-root
  case) — for manually exercising the Trace Tree panel in the running app, per its README. No schema/settings
  changes. A second sample, `worker-batch.clef` (18 events, generated by the same script), covers a shape
  `orders-api.clef` doesn't: 3-level span nesting (`ProcessBatch` → `ProcessItem` → `SendEmail`) and two
  traces overlapping in wall-clock time, plus a partial-failure case where only the failing `ProcessItem`
  branch (and the root) escalates to `Error` while its sibling stays `Information`. Verified via 15 new
  Core tests (7 unit tests for the parser/tree-builder logic + 5 reading `orders-api.clef` + 3 reading
  `worker-batch.clef`, both end-to-end through the real `StructuredFileReader` → `SerilogTraceTreeBuilder`
  pipeline, so both sample files double as regression fixtures) + 3 new App tests (`TraceTreeViewModelTests`,
  exercised against a real `TailDocumentViewModel`/CLEF fixture, not mocks) — 248 Core / 111 App / 21 Mcp,
  all green — plus a full solution build and a non-interactive startup smoke test. **Still needs a manual
  interactive pass**: opening the Trace Tree panel from a running app against `orders-api.clef`, confirming
  the duration badge/tree render correctly and the pt-PT strings read well — an automated computer-use pass
  was attempted but couldn't attach to the dev-run `LogViewer.App.exe` (not resolvable as a launchable app
  by display name).

- **Phase 9 — navigation at scale, custom formats, correlation, exceptions.** Four features picked from
  a review of what mature log viewers do that this one didn't; the remaining ideas from that review are
  tracked in `ROADMAP.md`.
  - **9a — whole-file browser for large files.** Everything outside the 50k-line ring buffer used to be
    reachable only through search. `FileLineIndex` (new `src/LogViewer.Core/Indexing/`) is a sparse
    line-number → byte-offset index: one checkpoint every 1024 lines (~800 KB for 100M lines), built
    incrementally (`UpdateAsync` only scans new bytes; a shrunk file is re-indexed), encoding-aware
    (UTF-8/ANSI fast path via `Span.IndexOf`, aligned matching for UTF-16/32), with `ReadLines(first,
    count)` and `FindFirstLineAtOrAfter(time, extractor)` (binary search over checkpoints, then a forward
    scan). Line numbers match `FileTailSource`/full-text search exactly. On the WPF side,
    `VirtualFileLineList` is a data-virtualized `IList` (pages of 256 lines, 32-page LRU) — a plain
    `IList` with no sort/filter is never enumerated by `ListCollectionView`, so only visible pages are
    read. `FileBrowserViewModel`/`View` (📜 toolbar button, row context menu, palette) adds go-to-line,
    go-to-time, follow-end (re-indexes every 2s), highlight rules, and "show in live view". The Search
    dialog and the Exceptions panel fall back to it when a line has left the buffer.
  - **9b — time navigation.** `TimestampQuery` (Core) parses absolute, time-of-day and relative
    (`-5m`, `-1h30m`, `+30s`) input in the *log's* offset (the newest line's), not the machine's.
    `TimeDeltaFormatter` renders the Δ column. `TailDocumentViewModel` resolves timestamps lazily —
    only while Δ or a time filter is on — in display order, so an untimestamped continuation line
    (stack frame) inherits the previous line's time (`LogLineViewModel.EffectiveTimestamp`) and stays
    with its entry under a time filter. New: Δ toggle, "Set as Time Reference", 🕐 popup (go to time,
    From/To range filter), and a "Filter to This Interval" context menu on timeline bars. Go-to-time
    older than the buffer opens the whole-file browser at that time.
  - **9c — user-defined regex formats.** `CustomLogFormat` + `RegexLogLineParser` (Core/Structured):
    named groups map onto `StructuredLogEvent` (`timestamp`/`ts`/`time`, `date`+`time`, `level`,
    `message`, `exception`, `traceid`, `spanid`, `template`; the rest become properties); optional exact
    `TimestampFormat` (`|`-separated), otherwise ISO-like/`,`-millis/Unix-epoch detection; 100ms match
    timeout. `LogLineParsers` gained a swappable custom-format set (`SetCustomFormats`, custom ids first
    in `FormatIds` so they win auto-detection, `CustomFormatsChanged` event); open documents refresh
    their picker (now id + display name) and rebuild their parser when their format is edited.
    `CustomFormatsEditorViewModel`/`View` (Tools ▸ Custom Log Formats, palette) with live sample preview
    prefilled from the active document and bundled `CustomLogFormatExamples`. `AppSettings.CustomLogFormats`,
    schema **v10→v11** (no-op migration). MCP tools get custom formats for free via the shared registry.
  - **9d — correlation filter + exception grouping.** `CorrelationIdExtractor` (Core/Analysis) pulls ids
    from structured trace fields/properties and free text (`key=value`/JSON keys ending in a known id
    suffix, W3C `traceparent`, GUIDs); `LogLineViewModel.CorrelationIds` computes them lazily when the row's
    context menu opens (menu items built in code-behind — submenu popups can't reach the
    `PlacementTarget` binding route reliably), and `CorrelationFilter` is a substring match on the raw
    line, so it works on plain-text and merged documents. `ExceptionGrouper` detects structured
    exceptions, .NET/Java traces (`at …`, `Caused by:`, `... N more`) and Python tracebacks, and groups by
    type + top 3 frames with line numbers/paths/compiler digits stripped (message with numbers/GUIDs masked
    when there are no frames); a header with no following frame is ignored, so prose mentioning an
    exception name isn't counted. `ExceptionGroupsViewModel`/`View` (💥 toolbar button) over the live buffer
    or the whole file; new MCP tool `logs_exception_groups` (`LogExceptionTools`, `ResponseLimits`-clamped,
    line numbers capped at 20 per group).
  Verified via 54 new Core tests, 1 new MCP test, 10 new App tests (real `TailDocumentViewModel`s over temp
  files) and 4 new FlaUI UI tests driving the built exe (toolbar buttons present; the whole-file browser,
  Exceptions panel and Custom Log Formats editor open and render rows) — 303 Core / 22 Mcp / 197 App, all
  green. **Not exercised interactively**: the correlation submenu and the 🕐 popup (right-click and popup
  interaction aren't reachable through UIA patterns in the RDP test session), multi-GB files beyond the
  synthetic fixtures, and the pt-PT strings' layout fit.

- **Phase 10 — first ROADMAP.md batch (all P1 items).** One commit per item on the Phase 9 branch.
  - **CI (1.1):** `build.yml` now also runs `LogViewer.App.Tests` (headless on `windows-latest`); FlaUI
    tests stay local. The parser-registry App test runs in a `DisableParallelization` collection, since
    every `MainViewModel` resets the process-wide `LogLineParsers` custom formats.
  - **Browser search (2.2):** `FileLineIndex.FindNext` (forward/backward over checkpoint-aligned pages) and
    `CountMatches`; Core `LineMatcher` (compiled regex/substring predicate with match timeout). Browser
    toolbar: search box, regex/case toggles, next/previous (Enter/F3, Shift+Enter/Shift+F3) wrapping once,
    count, progress + cancel; background thread, a new search cancels the previous one.
  - **Scroll markers (3.1):** `ScrollMarkerStrip` (Controls) beside the log list — bookmarks, new patterns,
    errors, warnings, highlight colors at their relative position among the *visible* lines, bucketed per
    pixel row by priority; click to jump; throttled refresh (400ms) on collection/filter changes and a new
    `ScrollMarkersInvalidated` event. `LogLineViewModel.SeverityRank` (cached) and `HighlightMarkerBrush`.
  - **Anomalies (4.1):** Core `NewPatternDetector` (first occurrence of a Warning+ message shape =
    severity + `MessageSignature.Mask`, 200-line warm-up, 50k-shape cap, lines below the threshold skip
    masking) and `VolumeSpikeDetector` (bin total/errors > mean + 3σ of the previous 30 bins, with floors
    and minimums; `VolumeBin.IsVolumeSpike/IsErrorSpike`). UI: 🆕 badge + next/previous navigation,
    magenta marks on the strip, magenta cap + tooltip on spiking timeline bins, optional throttled desktop
    notification for live new patterns (`NotificationAlerts.NotifyOnNewErrorPatterns`, off by default,
    schema **v11→v12**, no-op migration).
  - **MCP (6.1):** `logs_query_time_range` (binary search over a cached index — `FileLineIndexCache`, 16-file
    LRU, incremental; `TimeRangeReader`; absolute/time-of-day/relative input) and `logs_get_bookmarks`
    (`OpenDocumentInfo.BookmarkedLineNumbers`; `WpfOpenDocumentCatalog` now snapshots on the dispatcher).
  - **Verification (1.2, partial):** new FlaUI tests open the 🕐 popup via its Toggle pattern and the row
    context menu via Shift+F10 (keyboard input works in the RDP session where synthetic mouse doesn't) —
    which found a real bug, fixed: `_` in a correlation id name was eaten as a MenuItem access key. New
    fixture `samples/correlation/checkout-service.log` (+ `generate.py`). pt-PT layout checked from
    screenshots. Two pre-existing layout issues seen along the way are logged as ROADMAP 3.6/3.7.
  Tests: 311 Core / 25 Mcp / 202 App / 7 Phase-9 FlaUI, all green.

- **Phase 11 — second ROADMAP.md batch.** One commit per item on `phase-11-roadmap`.
  - **Layout fixes (3.6, 3.7):** `DetailPanelRowHeightConverter` treated `DependencyProperty.UnsetValue` (what the
    `SelectedLine.Structured` binding yields with no selection) as "has detail" and reserved ~220px of empty space
    under every document; toolbar text boxes (document filter, browser boxes) now use an explicit
    `ToolbarTextBoxStyle`, since `ToolBar` forces its borderless style on children without one. Checked in light
    and dark themes; UI regression test asserts the list fills most of the window.
  - **Filter views (3.2, 3.3):** `FilterView` (Core) = named text/level/property/correlation/time-range filter set in
    `AppSettings.FilterViews`, applied to any document via a "Filter views" toolbar menu or the palette; time bounds
    keep the typed text so relative ranges stay relative. `TailSourceSettings` now persists the time-range and
    correlation filters (session restore + profiles); a restored time range applies once lines arrive. Schema
    **v12→v13** (no-op).
  - **Persisted index (2.1):** `FileLineIndex.Persistence.cs` saves checkpoints/encoding/offsets for files ≥ 64 MB to
    `%LOCALAPPDATA%\LogViewer\index-cache` (atomic write, 32-entry cap) and reuses an entry only when the file's first
    4 KB and the 4 KB before the last indexed offset still hash the same and it hasn't shrunk — then only appended
    bytes are scanned.
  - **Cross-document correlation (4.2):** "Filter All Documents by Correlation ID" on the row context menu applies the
    id to every open document and reports how many have matches.
  - **MCP (6.2):** `logs_get_new_lines_since` — cursor-based tailing over the cached index, with `fileWasReset`.
  Tests: 314 Core / 26 Mcp / 207 App / 9 Phase-9 FlaUI, all green.

- **Phase 12 — third ROADMAP.md batch.** One commit per item on `phase-12-roadmap`.
  - **Live Exceptions panel (4.3):** the live-buffer scope regroups at most every 2s as lines arrive, replacing the
    list in one go and keeping the selection by signature; "Live" checkbox.
  - **Search hits on the marker strip (3.8):** results of a document's open Search window are marked cyan (fed in
    batches of 200 while streaming; cleared on a new search or when the window closes).
  - **Multi-line entries for custom formats (3.5):** `CustomLogFormat.JoinContinuationLines` — unmatched lines after
    an entry get `LogLineViewModel.ContinuationOf`/`InheritedLevel`, so the level filter (now `SeverityRank`-based)
    keeps an ERROR line with its stack trace and the detail panel lists the entry's continuation lines.
  - **Archives (5.1):** `CompressedLogFile` detects gzip/zip/bzip2/zstd by magic bytes (bzip2 + zstd via
    SharpCompress); multi-file zips ask which entry (or all, up to 20) through the palette picker;
    `TailSourceSettings.ArchiveEntry`, schema **v13→v14** (no-op). Fixed along the way: compressed documents never
    matched their session entry (their `SourcePath` is the temp copy) — new `TailDocumentViewModel.SessionKey`.
  - **Container logs (5.2):** File ▸ Open Container Logs — Docker or Kubernetes, containers/pods/namespaces/pod
    containers listed through `IContainerCli` (`docker ps`, `kubectl get …`, 10s timeout, errors shown), producing a
    `docker/kubectl logs -f` process tail. `ContainerLogs.BuildCommand` validates names (no argument injection).
    Neither CLI is installed on the dev box: the CLI side is covered with a substitute.
  Tests: 325 Core / 26 Mcp / 216 App / 10 Phase-9+ FlaUI, all green.

- **Phase 13 — fourth ROADMAP.md batch.** One commit per item on `phase-13-roadmap`.
  - **Plain-text logs in the analyzers (found by 1.3):** `StructuredFileReader` fell back to the Serilog parser for
    undetected formats, so Statistics, Compare Files and the MCP pattern/search tools returned nothing for an ordinary
    `[ERROR] …` log. Now Serilog-then-`PlainTextLogLineParser` (level word + leading timestamp per line);
    `MessageSignature.Mask` also masks digits after `_` (`pay_632084`).
  - **FlaUI for the Phase 7 windows (1.3):** Statistics, Compare Files and Export to File, driving the native
    Open/Save dialogs (closure detected by the file-name box going stale — the cached dialog keeps saying "available").
  - **`logs_get_alerts` (6.3):** per-document `AlertHistory` (last 200 threshold hits and post-load new error
    patterns), recorded even with desktop notifications off; exposed through `OpenDocumentInfo.RecentAlerts`.
  - **Index load test (1.4):** `FileLineIndexBenchmarks` on generated 256 MB / 2 GB files. It found per-chunk list
    allocations in the scan and page materialization in count/search; fixed with a reused line-ends list and a
    streaming `ScanLines`. 2 GB: full scan 1.07 s / 527 MB → 0.92 s / 0.9 MB, match count 8.4 s → 3.0 s (no gen2);
    cache reopen ~1 ms, middle page ~0.25 ms, go-to-time ~4 ms.
  - **Line notes (7.1):** right-click ▸ Add / Edit Note; 📝 glyph + tooltip, green strip mark. Stored per file key in
    `annotations.json` (`LineAnnotationStore`, no settings schema bump) with a hash of the line text — shown only
    while the line still has that text. MCP `logs_get_notes` flags notes whose line changed.
  Tests: 333 Core / 30 Mcp / 219 App / 14 Phase-9+ FlaUI, all green.

- **Phase 14 — fifth ROADMAP.md batch.** One commit per item on `phase-14-roadmap`.
  - **MCP writes bookmarks and notes (6.4):** `logs_add_bookmark` / `logs_add_note`, registered with the MCP host only
    when the new `Mcp.AllowAnnotationWrites` is on (schema v15; a separate Settings checkbox) — without it the agent
    doesn't even see them. Core `IDocumentAnnotationWriter`, implemented by `WpfOpenDocumentCatalog` on the UI thread.
    They touch only the app's annotations, never a file: the tool reads the line from the index (range check + the
    text the note is tied to), agent notes are prefixed `[AI]` and appended after any user note, and each write shows
    in the status bar. `McpServerHostTests` checks the tool list over the real Streamable HTTP transport.
  - **Incident report (7.2):** Export ▸ Incident Report… (and the command palette). `IncidentReportBuilder` (Core)
    takes the bookmarks, the notes still matching their line and the selected line, adds two lines of context
    (overlapping windows merged; stale notes pull in nothing) and the file's ten most frequent `ExceptionGrouper`
    groups; `IncidentReportFormatter` renders Markdown (fences longer than any backtick run in the text, markup
    escaped) or one self-contained HTML page (light/dark, marked lines highlighted across horizontal scroll), by the
    chosen extension, with labels in the UI language.
  Tests: 339 Core / 38 Mcp / 225 App / 42 FlaUI, all green.

- **Phase 15 — sixth ROADMAP.md batch.** One commit per item on `phase-15-roadmap`.
  - **Multi-line entries in the view (3.4):** Core `MultiLineEntryTracker<TLine>` streams lines in ingestion order and
    groups stack traces with the entry above, reusing `ExceptionGrouper`'s line shapes (.NET/Java frames, `--->`,
    `Caused by:`, `... N more`, indented lines once a trace started, Python tracebacks up to the closing error line);
    a bare exception header line under a log message is adopted into that entry once a frame follows it. Structured
    events always start an entry, and a joining custom format's continuation lines are grouped the same way.
    `TailDocumentViewModel.CreateLine` sets `LogLineViewModel.GroupHead`/`GroupedLineCount`; the row shows a
    "▾" / "▸ +N" button and the ⊟ toolbar toggle collapses every entry. Collapsing is one more clause of the view's
    `ICollectionView` filter (installed only while something is collapsed); a continuation whose head was evicted
    stays visible. Navigation to a hidden line expands its entry; copy/export of a collapsed head includes its lines.
  - **Column view (4.4):** a non-modal `StructuredGridView` (▦ / palette) over the document's structured events —
    parsed with the document's format even when it shows raw lines, like the exceptions panel, and refreshed live.
    Core `StructuredColumns` discovers properties (most common first; the top four shown until the user ticks
    columns) and orders values (numbers numerically, missing last); `StructuredValueFilter` backs include/exclude
    filters from a cell's context menu, plus a free-text search. The view-model sorts and filters (the DataGrid's own
    sorting is cancelled) and publishes a new row list per change; columns are built in code-behind from the chosen
    properties. A row jumps to its line, or to the whole-file browser once it left the buffer.
  Tests: 348 Core / 38 Mcp / 234 App / 44 FlaUI, all green.
- **Robustness fixes (no new features) — done.** Whole-file readers now include a last line with no newline (live tailing still waits for it); full-file and EventLog search regexes have a 250 ms per-line timeout; search by property uses the file's detected format; `settings.json` is written via a temp file and a corrupt one is copied aside before defaults are used; unhandled errors are logged (log only) to `%LOCALAPPDATA%\LogViewer\logs\errors.log`; MCP tools only read files open in the app (`OpenFileGuard`). Verified via unit tests; no manual UI pass.

- **Phase 16 — shared line index (ROADMAP 2.4).** On `phase-16-roadmap`. `FileTailSource` already counted every line
  before the initial tail on open (absolute line numbers), and the whole-file browser then scanned the same bytes
  again for its `FileLineIndex`. The tail source now brings the file's shared index in `FileLineIndexCache` up to date
  (synchronous `FileLineIndex.Update`) and asks it where the tail starts (`FindTailStart`); the browser, MCP queries
  and incident reports use that same instance, so each file is scanned once and afterwards only appended bytes are.
  A reopened large file also skips the scan through the index's on-disk cache. Safety: the tail source invalidates
  the shared index on rotation/truncation, and every update compares the file's first KB so a replaced file that
  isn't shorter is re-indexed too; with an encoding override the tail source keeps its own count. Feeding the index
  from the tail's reads (instead of the index scanning appended bytes itself) was not done: appends are small and
  the index's incremental update already covers them.
  Tests: 353 Core / 38 Mcp / 235 App / 44 FlaUI, all green.

- **Filters in the whole-file browser (ROADMAP 2.3) — done.** `FilteredLineIndex` (Core/Indexing) holds one bit per
  line plus a running count per 1024-line block, so memory stays flat even when every line passes (~13 MB per 100M
  lines); list row -> line number is a binary search over the counts, line number -> row is direct. It scans only new
  lines, publishes while scanning, and never treats an unterminated last line as final. `LineFilterSpec` (Core/Search)
  combines text/regex, exclusion and minimum level with the live document's rules. `FileLineIndex.Generation` tells the
  filter that the shared index was rebuilt, whichever owner noticed. `VirtualFileLineList` maps rows through the filter
  and reads sparse pages in one pass (`ReadLines` with a list of numbers). Time-range and correlation filters are not
  included, and the filter isn't saved.

- **Open from the command line / Explorer, single instance — done.** `LogViewer.App.exe <path>...` (what Explorer's
  "Open with" runs) opens the paths through the same logic as drag-drop, after the saved dock layout is applied.
  `SingleInstanceService` hands later launches to the running window: a named mutex used only via `createdNew` plus a
  current-user pipe, named per user, session and elevation, with an ack so a launch that hits a starting or exiting
  instance retries (about 5 s, then opens an independent window). It negotiates before settings are loaded and holds
  the mutex until they are saved. `--new-instance` skips all of it. No registry file association.

### Phase 5 verification caveat
Every tool class is unit tested directly (bypassing the HTTP transport) against real fixture files, and
the whole solution builds. Beyond that, a real end-to-end pass was run non-interactively: the app was
launched with `Mcp.Enabled=true`, Kestrel logged `Now listening on: http://127.0.0.1:38173`, and raw
`initialize` / `tools/list` / `tools/call` (`logs_list_open_documents`) JSON-RPC requests over Streamable
HTTP (via `curl`) all round-tripped correctly — `tools/list` returned all 11 tools with correct schemas,
and the `logs_list_open_documents` call correctly resolved the live `MainViewModel` through the shared DI
singletons. The process was then force-killed (no interactive window to close gracefully in that
environment) and the port was confirmed free afterward. **Still needs a manual pass in an interactive
session**: closing the app window normally to confirm `OnExit`/`McpServerHost.StopAsync` releases the port
gracefully (rather than relying on OS cleanup after a forced kill), driving the handshake from a real MCP
client (Claude Desktop/Code or the MCP Inspector) instead of raw `curl`, and the Settings dialog's new
checkbox/port field.

### Phase 3/4 verification caveat
Unlike Phases 1–2, this pass did **not** include a live screenshot-driven UI walkthrough — the environment that implemented Phase 3/4 only had build/test/non-interactive-launch tooling available, not native WPF UI automation. Everything above is confirmed via `dotnet build`, the unit test suite (55/55 green), and a background `dotnet run` smoke test (process starts cleanly, no crash/error output, existing settings file left untouched). The interactive paths — external tool launch/auto-trigger, search-dialog results and jump-to-line, tab/MDI customization dialog, directory drag-drop, and window-bounds/AvalonDock-layout restore across a real restart — still need a manual pass in a running session before being considered fully verified end-to-end.

### Phase 2 bugs found and fixed during manual verification
1. `MainViewModel` constructor threw `InvalidOperationException: Collection was modified` on startup when session-restore was enabled, because `OpenPath` mutates `RecentSources` while a `.Where(...)` over that same list was still being enumerated. Fixed with `.ToList()` before the loop.
2. `DirectoryWatchTailSource` raised `SourceReset` *after* starting the new file's `FileTailSource`, so the newly delivered lines arrived before the reset that clears the display — the switch silently wiped out the new file's content. Fixed by raising `SourceReset` before attaching/starting the new file source; added a regression test asserting event order.

## Context

`C:\Dev\LogViewer` started as an empty directory — this is a greenfield WPF desktop app (.NET 10) modeled on tools like BareTail/SnakeTail, but broader: live tailing of large text log files *and* Windows Event Logs, with MDI/Tabbed/Floating window modes, regex-capable highlighting, bookmarks, external-tool integration, circular-log handling, directory/wildcard tailing, full-file search, EventLog filtering, tray support, and live process stats in the title bar.

The full feature list is large (15+ major features), so the user approved a **phased approach**: design the whole architecture up front, but implement in phases so each one stays reviewable and testable rather than landing one enormous, hard-to-review change.

Confirmed decisions (approved, not open for re-litigation):
- NuGet packages are fine to use (CommunityToolkit.Mvvm, AvalonDock, Hardcodet.NotifyIcon.Wpf).
- MDI mode (classic overlapping child windows) has no native WPF control and no actively-maintained package — hand-built as a Canvas-based container.
- Solution splits into **LogViewer.Core** (UI-free, testable engine) + **LogViewer.App** (WPF/MVVM) + **LogViewer.Core.Tests** (xUnit).

## Solution Layout

```
C:\Dev\LogViewer\
  LogViewer.slnx
  Directory.Build.props        # shared TFM/LangVersion/Nullable/analyzers
  .editorconfig
  global.json                  # pin/roll-forward to installed .NET 10 SDK

  src\LogViewer.Core\          # net10.0, no WPF/UI references
    Tailing\                   # FileTailSource, DirectoryWatchTailSource, RingLineBuffer, etc.
    Highlighting\
    Bookmarks\
    Configuration\
    ExternalTools\             # ExternalToolDefinition, ExternalToolLauncher (arg-template substitution + Process.Start)
    EventLogging\               # WindowsEventLogSource, EventLogFilterRule, EventLogSearchService, EventRecordFormatter/FilterEvaluator
    Search\                     # IFullTextSearchService, FileFullTextSearchService (streaming, cancellable)
    Analysis\                   # IPatternFrequencyAnalyzer, ILineWindowReader, ExceptionFrameExtractor (Phase 5)
    Documents\                  # IOpenDocumentCatalog, OpenDocumentInfo (Phase 5)
    Services\Diagnostics\       # ProcessStatsService, RemoteSessionDetector
    Services\ServiceControl\    # ServiceControlService, WindowsServiceInfo

  src\LogViewer.Mcp\           # net10.0, no WPF; FrameworkReference Microsoft.AspNetCore.App (Phase 5)
    Tools\                      # LogDiscoveryTools, LogSearchTools, LogPatternTools, LogBlockTools

  src\LogViewer.App\           # net10.0-windows, UseWPF
    Views\Shell\   Views\Documents\   Views\Dialogs\
    ViewModels\
    Controls\                  # DisplayLineCollection, MdiChildWindowControl
    Services\
    Converters\
    Models\

  tests\LogViewer.Core.Tests\  # net10.0, xUnit — 129 tests
  tests\LogViewer.Mcp.Tests\   # net10.0, xUnit — 21 tests (Phase 5)
```

Key packages: `CommunityToolkit.Mvvm`, `AvalonDock` (Tabbed + Floating docking panes), `Hardcodet.NotifyIcon.Wpf` (tray icon), `Microsoft.Extensions.DependencyInjection` (composition root), `System.Diagnostics.EventLog`, `System.ServiceProcess.ServiceController`, `System.Text.Encoding.CodePages`, `ModelContextProtocol`/`ModelContextProtocol.AspNetCore` (Phase 5), `xunit`.

## Core Tailing Engine

`ITailSource` (Core) exposes batched events — `LinesRead` (a whole read-cycle's worth of lines, never per-line), `SourceReset` (truncation/rename/rotation), `Error` — so downstream consumers never process one line at a time under load. `FileTailSource`, `DirectoryWatchTailSource`, and `WindowsEventLogSource` all implement it, so `TailDocumentViewModel` hosts any of them identically.

`FileTailSource`:
- Opens with `FileShare.ReadWrite | FileShare.Delete`; never blocks external writers/rotators.
- `FileSystemWatcher` on the parent directory as the primary wake signal, **plus** a fallback poll timer (default 250ms) since `FileSystemWatcher` is known to miss/coalesce events under heavy writers or UNC paths.
- Reads only `[lastOffset, currentLength)` via pooled buffers (`ArrayPool<byte>`) — never rereads from 0, never loads the whole file.
- `LineSplitter` is stateful, carrying a small pending-partial-line buffer across read boundaries.
- Initial open reads only the **tail** (reverse chunk-scan from EOF, default ~1000 lines) so opening a multi-GB file is instant and memory-bounded.

`FileChangeDetector` — truncation/rotation handling (the "circular logs" feature):
- Tracks per-file identity via `GetFileInformationByHandle` (NTFS file ID), not just the path.
- Missing file → `Reset(Deleted)`; different file ID → `Reset(Rotated)`; same ID but shorter → `Reset(Truncated)`.
- `TailDocumentViewModel` reacts to `SourceReset` by clearing its ring buffer and inserting a "── file truncated/rotated ──" marker, then resumes — no restart needed.

`DirectoryWatchTailSource` — watches a directory + wildcard pattern, auto-switches to the most recently modified match by composing an inner `FileTailSource` and forwarding its events. **Reset must be raised before the new file's content starts flowing** (see bug #2 above) — consumers clear their display on reset, so firing it after `Start()` wipes out content that was just delivered.

`RingLineBuffer` — bounded circular buffer (default capacity 50,000 lines, configurable), O(1) amortized append, evicts oldest on overflow. Deliberately **not** an `ObservableCollection` — no per-item `CollectionChanged`, since that alone would blow the >100 lines/sec budget.

**UI-side throughput bridge** (`UiDispatcherLineSink` in App): background-thread events are queued (lines AND resets, in arrival order); a single throttled dispatch (~every 50–100ms) drains the queue and raises consolidated updates. The list view (`ListView` + `VirtualizingStackPanel`, `VirtualizationMode="Recycling"`) binds to `DisplayLineCollection`, a bounded collection raising one `Reset` notification per batch rather than per line.

## EventLog Engine

`WindowsEventLogSource` uses `System.Diagnostics.Eventing.Reader.EventLogWatcher` against a named channel (`"Application"`, `"System"`, etc.) — these channels grant read to `BUILTIN\Users` by default, so live subscription works **without admin rights** (confirmed via manual testing — it picked up real Application-log entries live). The `Security` channel and custom app channels with restrictive ACLs surface a clear "requires elevated permissions" error via `Error` rather than failing silently.

`EventLogFilterRule { Guid Id, string Name, string? ProviderName, string RegexPattern, bool IsEnabled, EventLogFilterField Field }` — per-source regex filters, independently toggleable. Semantics: no enabled filter → everything passes; at least one enabled → an event must match at least one enabled filter (OR).

### Exported logs (`.evtx`)

`EvtxFileSource` reads an exported log once (`PathType.FilePath`, no `EventLogWatcher`) on a background thread and delivers it oldest first in batches. Only the newest records that fit the ring buffer are formatted, since formatting descriptions is the slow part; a line number is always the record's absolute position in the file, the same numbering `EventLogSearchService.SearchFileAsync` uses, so a search result lands on the right line. `MainViewModel.OpenPath` routes `.evtx` files (by signature or extension, `EvtxFile.IsEvtx`), so every way of opening a path works; the source persists as `TailSourceKind.EventLogFile` (schema v19). Being history, these lines raise no sounds, notifications, threshold alerts or automatic external tools. `SearchableFilePath` stays null, so the text-file features and the MCP file tools never read the binary file.

## MVVM Structure & Window-Mode Hosting

Core models are plain records/POCOs with no WPF dependency: `HighlightRule`, `Bookmark`, `ExternalToolDefinition`, `EventLogFilterRule`, `AppSettings`.

**`TailDocumentViewModel`** is the single document view-model shared across all three window modes — wraps one `ITailSource`, its `RingLineBuffer`, `HighlightEngine`, `BookmarkManager`, plus MDI-mode-only bounds (`MdiLeft/Top/Width/Height/IsMdiMaximized/MdiZIndex`, ignored by Tabbed/Floating).

**Window-mode hosting** — `DockingWindowModeHost` backs Tabbed + Floating with one AvalonDock `DockingManager` (floating is just AvalonDock's native float/dock state, not a separate host). MDI is a separate `MdiHostView` reading the *same* `Documents` collection, rendered via a custom `Canvas` + `MdiChildWindowControl` (drag/resize/close/maximize chrome, Cascade/Tile Horizontal/Tile Vertical). A global implicit `DataTemplate` in `App.xaml` maps `TailDocumentViewModel` → `TailDocumentView`, so every host — AvalonDock's `LayoutItemTemplate` and MDI's `ContentPresenter` alike — renders the identical view. Switching mode never recreates a `TailDocumentViewModel`, so scroll position, highlight state, bookmarks, and the live tail subscription survive untouched.

## Highlighting, Bookmarks, Navigation

`HighlightEngine` (Core) evaluates an ordered, priority-sorted `List<HighlightRule>` per appended line on the same background batch step as tailing. Phase 1 renders matches as **whole-line** foreground/background coloring (cheaper than per-substring spans, better for Remote Desktop).

Jump-to-highlight and bookmark navigation use `SortedSet<long>` indices of line numbers, giving O(log n) "next/previous relative to current position" lookups. Keyboard shortcuts (`F3`/`Shift+F3`, `Ctrl+F2`, `F2`/`Shift+F2`) are wired directly via WPF `InputBindings` bound to the active document's commands.

## Settings Persistence

`%LOCALAPPDATA%\LogViewer\settings.json` via `ISettingsStore`/`JsonSettingsStore` (`System.Text.Json`, injected path provider for testability). Persists global highlight rules, external tools, recent/open tail sources, window layout/mode (including bounds and the AvalonDock docking-layout XML as of Phase 4), ring buffer capacity, UI refresh interval, and a `SchemaVersion` (now 2) for forward-compatible migration.

## Hiding Sensitive Data on Export (ROADMAP 7.3)

`LogViewer.Core/Redaction` replaces secrets, emails, IP addresses and user-rule matches with numbered placeholders. Settings are `AppSettings.Redaction` (schema v20), off by default; off means the previous behavior, without a preview.

- **One `Redactor` per operation**, so equal values share a placeholder (`[IP-1]`) and lines stay correlatable. All detectors run on the original text; overlapping spans are merged before replacing.
- **Two passes**: secrets found anywhere in the operation (8+ characters) are hidden on every line of it, not only where their key appears.
- **Redact data, not rendered output**: `IncidentReportRedaction` runs before Markdown/HTML escaping, and structured events are redacted per field so the JSON stays valid. Values of sensitively named properties are also removed from the message and exception.
- **Fail closed**: an invalid rule aborts the operation; a regex timeout hides the whole line, and too many of those abort. The original text is never the fallback.
- `RedactionService` (App) is the only route for log text to the clipboard and exported files (the incident report writes its own, already redacted, file). `RedactedCopy` covers native copying from read-only text boxes and cancels dragging text out. New export or copy features must go through them.
- The file preview is exactly what gets written. For reports it shows the Markdown; HTML is rendered from the same redacted report.
- Known limits: secrets with no telling key or known shape, user names in paths, external tools and MCP responses (ROADMAP 7.5).

## External Tools, Search, and Per-Document Customization (Phase 3)

`ExternalToolLauncher` (Core) substitutes `{FilePath}`/`{LineNumber}`/`{LineText}` into a tool's argument template and runs it via `Process.Start`, never throwing — failures surface through the same `StatusMessage` pattern as tailing errors. Tools are invoked manually (`TailDocumentView`'s "Run Tool" toolbar menu, or a per-tool `KeyBinding` rebuilt in `MainWindow` whenever the tool set changes) or automatically when a line matches a highlight rule a tool is configured to auto-trigger on (throttled to one launch per tool per 2 seconds so a burst of matching lines can't spawn a process storm).

Full-text search runs independently of the live tailing ring buffer, so it can find matches that were evicted or haven't been reached yet: `FileFullTextSearchService` streams a file from offset 0 reusing `LineSplitter`/`EncodingDetector`; `EventLogSearchService` scans a whole EventLog channel on a background thread (bridged to the async caller via an unbounded `Channel<T>`, since `EventLogReader` has no async API). Both are surfaced through a non-modal `SearchView` per document, so tailing keeps running while a search is in progress.

**Search in files (ROADMAP 4.5)**: `MultiFileSearchService` searches several `SearchTarget`s (file, zip entry, `.evtx`, event log channel, in-memory lines), four at a time, reusing `FileFullTextSearchService`'s scan, which runs over any stream so archives are never extracted to temp. One failing file is reported and does not stop the rest; unreadable folders are counted. The limits (1,000 matches per file, 10,000 in total) are always reported. Long lines are kept as an excerpt together with the secrets detected in the full line, so copying can still hide them. Documents without a file are searched in their buffer and labelled as such. `TailDocumentViewModel.Navigation` goes to a line once the initial load is done, or falls back to the whole-file browser; Compare Files uses it too. Live channel results are located in the document by text (`BufferedEventLocator`), never by number: the search numbers from the channel's oldest event, the document from the oldest one it loaded.

Per-document customization (`CustomColorHex`/`CustomIconGlyph` on `TailDocumentViewModel`) shows as a glyph prefix baked into `DisplayTitle` everywhere (tabs and MDI), plus a colored MDI title bar — AvalonDock's `LayoutItem` exposes no background/foreground styling surface for tab headers, so tab-level color-coding is MDI-mode only.

## Session Restore & Window-Chrome Persistence (Phase 4)

`TailSourceSettings` now carries a `TailSourceKind` (File/DirectoryWatch/EventLog) plus per-kind fields, per-document customization, and MDI bounds, so the same list backs both the "Recent Files" menu (filtered to `Kind == File`) and full session-restore — previously only plain files were ever reopened on startup; directory watches and EventLog sources were silently dropped. `MainViewModel.SaveAndDispose` syncs each open document's live customization/MDI bounds back into its settings entry before writing, and the last-active document is restored via `WindowLayoutSettings.ActiveSourceDedupKey`.

Main window bounds/maximize state and the AvalonDock docking layout (`XmlLayoutSerializer`, matched back to restored documents via `LayoutItem.ContentId == TailDocumentViewModel.SourcePath`) are captured in `MainWindow`'s `Closing` handler and reapplied on `Loaded`, clamped to the current virtual screen bounds so a saved position on a since-disconnected monitor can't strand the window off-screen.

Dropping a directory onto the main window (in addition to the existing file-drop-to-open) opens "Open Directory (Watch)" pre-filled with the dropped path.

`RemoteSessionDetector` (P/Invoke `GetSystemMetrics(SM_REMOTESESSION)`) widens the UI redraw-batching interval to a 250ms floor under a Remote Desktop session, via a pure/testable `EffectiveRefreshInterval` helper; togglable in Settings (`AutoTuneForRemoteDesktop`, on by default).

## MCP Server (Phase 5)

A third project, `LogViewer.Mcp` (plain `net10.0`, no WPF, `<FrameworkReference Include="Microsoft.AspNetCore.App" />`), hosts an embedded Kestrel server exposing the official `ModelContextProtocol`/`ModelContextProtocol.AspNetCore` C# SDK over **Streamable HTTP**, bound to `127.0.0.1:<configurable port>` (default `38173`). Streamable HTTP was chosen over stdio because the app is already a long-running GUI process with live state (open documents) — stdio would mean spawning a second, headless copy of the app per MCP client connection. `McpServerHost` (in `LogViewer.Mcp`) owns the `WebApplication`, is constructed in `App.xaml.cs OnStartup` (only when `AppSettings.Mcp.Enabled`, default `false`) sharing the same Core singleton instances the WPF app already resolved, and is stopped in `OnExit`; a port-bind failure is caught inside `McpServerHost.StartAsync` and surfaced via `MainViewModel.StatusMessage` rather than crashing startup.

Two new Core subsystems back the MCP tools, both UI-free and unit-tested like everything else in `LogViewer.Core`:
- `Analysis/` — `IPatternFrequencyAnalyzer`/`FilePatternFrequencyAnalyzer` aggregates a whole structured file into frequency tables, either by `MessageSignature` (recurring message *shapes*) or by a structured property's value (e.g. which `SourceContext` produced the most errors), with an `ExceptionFrameExtractor` fallback to the topmost stack frame when the call-site property is absent. `ILineWindowReader`/`FileLineWindowReader` reads a bounded window of raw lines around a line number. Both stream via the shared `StructuredFileReader` (extracted out of `FileBlockScanService`, which now reuses it too).
- `Documents/IOpenDocumentCatalog` — a Core-layer abstraction over "what documents are open right now", implemented in `LogViewer.App` by `WpfOpenDocumentCatalog` (projects `MainViewModel.Documents`) so the MCP tool layer never takes a WPF dependency.

`LogViewer.Mcp/Tools/` exposes 11 `[McpServerTool]` methods across four `[McpServerToolType]` classes (`LogDiscoveryTools`, `LogSearchTools`, `LogPatternTools`, `LogBlockTools`): listing open documents, describing/sampling a source, full-text search, line-context lookup, listing structured properties, top recurring patterns, top error sources by call site (the purpose-built "which functions keep erroring" tool), top values of any property, drilling into a pattern's occurrences, correlation/proximity block scanning, and similar-block finding — the last two wrapping the existing `IBlockScanService`/`ISimilarBlockFinder` block-diff engine. Every tool clamps its result count and truncates line text through `ResponseLimits`, independent of what the caller requests, so a broad query can't blow up the response payload.

`AppSettings.Mcp` (`McpServerSettings`: `Enabled`, `BindAddress`, `Port`, `MaxResultsPerCall`, `MaxLineTextLength`, `RequireApiKeyHeader`, `ApiKey`) is new in schema v5 (`JsonSettingsStore` migrates v4→v5 with no field-level work needed, same as the v2→v3 theme migration). The Settings dialog exposes an enable checkbox and port field (restart required to apply, noted in the UI).

## Verification

1. `dotnet build LogViewer.slnx -c Debug` from `C:\Dev\LogViewer` — all five projects (as of Phase 5: `LogViewer.Core`, `LogViewer.Mcp`, `LogViewer.App`, `LogViewer.Core.Tests`, `LogViewer.Mcp.Tests`) restore/compile.
2. `dotnet test tests\LogViewer.Core.Tests\LogViewer.Core.Tests.csproj` — 129/129 green (114 from Phases 1–4 + 15 from Phase 5: `FilePatternFrequencyAnalyzer` signature/property grouping, level filtering, `topN`, exception-frame fallback; `ExceptionFrameExtractor`; `FileLineWindowReader` windowing/clamping/out-of-range; `BlockLookup`), including truncation/rename/directory-auto-switch/EventLog-channel simulations against real temp files and the real Windows Application log.
3. `dotnet test tests\LogViewer.Mcp.Tests\LogViewer.Mcp.Tests.csproj` — 21/21 green, exercising every one of the 11 MCP tool methods directly against real fixture files (clamping/truncation, correlation vs. proximity block scanning, exception-frame fallback, error-level filtering), independent of the HTTP transport.
4. `dotnet run --project src\LogViewer.App\LogViewer.App.csproj`.
5. Phases 1–2 were manually verified end-to-end via screenshot-driven UI automation: growing-file live tailing with burst appends, highlight rule creation + live application, bookmark toggle/navigation, truncation/rotation reset-and-resume, tabbed multi-document, floating mode (independent OS windows), MDI mode (drag/resize/cascade/tile), directory-watch auto-switch, live EventLog tailing (including catching the app's own crash-log entry), Windows Services listing (316 real services), tray minimize/restore, tab file-change indicator, settings/session persistence across restart.
6. Phase 3/4 verification, by contrast, only had build/test/non-interactive-launch tooling available — confirmed via build, the test suite, and a background `dotnet run` smoke test (process starts cleanly, no crash/error output). **Still needs a manual UI pass**: external tool launch (manual + auto-trigger + shortcut gestures), search-dialog results and jump-to-line for both files and EventLog channels, the tab/MDI customize dialog, directory drag-drop, and window-bounds/AvalonDock-layout restore across a real restart.
7. Phase 5 likewise only had build/test/non-interactive-launch tooling available — confirmed via build, both test suites, and a background `dotnet run` smoke test with `Mcp.Enabled=true` (process starts cleanly, the configured port accepts a TCP connection, no crash/error output, and closing the app frees the port). **Still needs a manual pass with a real MCP client** (Claude Desktop/Code or the MCP Inspector) driving the actual tool-list/tool-call handshake over Streamable HTTP end-to-end, plus the Settings dialog's new checkbox/port field.
