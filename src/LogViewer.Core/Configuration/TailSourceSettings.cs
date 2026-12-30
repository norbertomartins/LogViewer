using System.Text.Json;
using LogViewer.Core.EventLogging;

namespace LogViewer.Core.Configuration;

/// <summary>
/// Persisted description of a tail source the user has opened, for the recent-sources list and
/// session restore. Covers all three source kinds — <see cref="Kind"/> selects which fields apply.
/// </summary>
public sealed class TailSourceSettings
{
    public TailSourceKind Kind { get; set; } = TailSourceKind.File;

    /// <summary>File path (File, EventLogFile) or watched directory (DirectoryWatch). Unused for EventLog.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>For a <c>.zip</c> <see cref="Path"/>: the entry that was opened (so restore reopens the same one).</summary>
    public string? ArchiveEntry { get; set; }

    /// <summary>Codepage name override; null means auto-detect.</summary>
    public string? EncodingOverrideName { get; set; }

    public int? RingBufferCapacityOverride { get; set; }

    /// <summary>When true, <see cref="Path"/> is a directory and <see cref="WildcardPattern"/> selects matching files.</summary>
    public bool IsDirectoryWatch { get; set; }

    public string? WildcardPattern { get; set; }

    public bool AutoSwitchToLatestFile { get; set; }

    /// <summary>EventLog channel name (e.g. "Application"). Only meaningful when <see cref="Kind"/> is EventLog.</summary>
    public string? EventLogChannelName { get; set; }

    public List<EventLogFilterRule> EventLogFilters { get; set; } = [];

    /// <summary>Per-document tab/MDI-title-bar color override, e.g. "#3366CC". Null means default theme color.</summary>
    public string? CustomColorHex { get; set; }

    /// <summary>Per-document short glyph shown before the title. Null means no glyph.</summary>
    public string? CustomIconGlyph { get; set; }

    public double? MdiLeft { get; set; }

    public double? MdiTop { get; set; }

    public double? MdiWidth { get; set; }

    public double? MdiHeight { get; set; }

    public bool MdiIsMaximized { get; set; }

    /// <summary>Whether this document renders as structured JSON. Null means "auto-detect on open";
    /// an explicit true/false is the user's manual toggle override, persisted across restarts.</summary>
    public bool? IsStructuredView { get; set; }

    /// <summary>The structured parser format id (<c>serilog</c>, <c>ndjson</c>, <c>logfmt</c>, <c>syslog</c>,
    /// <c>w3c</c>) the user manually picked. Null means "use the format auto-detected on open".</summary>
    public string? StructuredFormatId { get; set; }

    /// <summary>The file paths of a <see cref="TailSourceKind.MergedFiles"/> source, in the order chosen.</summary>
    public List<string> MergedPaths { get; set; } = [];

    /// <summary>Consumption mode for a <see cref="TailSourceKind.RemoteHttp"/> source: <c>Auto</c>, <c>Stream</c>, or <c>Poll</c>.</summary>
    public string? HttpMode { get; set; }

    /// <summary>Extra request headers for a <see cref="TailSourceKind.RemoteHttp"/> source, as <c>Name: Value</c> lines.</summary>
    public List<string> HttpHeaders { get; set; } = [];

    // --- Process ------------------------------------------------------------------------------------
    public string? ProcessFileName { get; set; }

    public string? ProcessArguments { get; set; }

    public bool ProcessRestartOnExit { get; set; } = true;

    // --- SSH (secrets are never persisted — password/passphrase are entered per session) -----------
    public string? SshHost { get; set; }

    public int SshPort { get; set; } = 22;

    public string? SshUsername { get; set; }

    public string? SshPrivateKeyPath { get; set; }

    public string? SshHostKeyFingerprintSha256 { get; set; }

    public bool SshAcceptAnyHostKey { get; set; }

    public string? SshCommand { get; set; }

    // --- ETW ---------------------------------------------------------------------------------------
    public string? EtwProvider { get; set; }

    public int EtwLevel { get; set; } = 4;

    // --- Per-document display filters (restored with the session / a session profile) --------------

    /// <summary>Live text-filter pattern that was active on this document, or null.</summary>
    public string? TextFilterPattern { get; set; }

    public bool TextFilterIsRegex { get; set; } = true;

    public bool TextFilterCaseSensitive { get; set; }

    /// <summary>When true, the text filter hid matching lines instead of showing only them.</summary>
    public bool TextFilterExclude { get; set; }

    /// <summary>Minimum log level kept by the level filter (e.g. "Warning"), or null for "any level".</summary>
    public string? MinLevel { get; set; }

    /// <summary>Time-range filter bounds as typed (e.g. "-15m", "14:05"), re-evaluated when restored; null = unbounded.</summary>
    public string? TimeFilterFromText { get; set; }

    public string? TimeFilterToText { get; set; }

    /// <summary>Active correlation-id filter (key name + value), or null.</summary>
    public string? CorrelationFilterName { get; set; }

    public string? CorrelationFilterValue { get; set; }

    /// <summary>Whether this document plays the global sound alert on Error/Fatal lines. Null means
    /// "use the default" (enabled); an explicit true/false is the user's manual per-window toggle.</summary>
    public bool? SoundAlertsEnabled { get; set; }

    /// <summary>Deep copy via a JSON round-trip — used to snapshot open documents into a
    /// <see cref="SessionProfile"/> without later edits to the live recent-sources list leaking in.</summary>
    public TailSourceSettings Clone() =>
        JsonSerializer.Deserialize<TailSourceSettings>(JsonSerializer.Serialize(this))!;
}
