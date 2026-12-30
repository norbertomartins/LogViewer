using LogViewer.Core.ExternalTools;
using LogViewer.Core.Highlighting;
using LogViewer.Core.Redaction;
using LogViewer.Core.Structured;
using LogViewer.Core.Theming;

namespace LogViewer.Core.Configuration;

/// <summary>
/// Root persisted application settings. <see cref="SchemaVersion"/> lets <see cref="JsonSettingsStore"/>
/// run forward-compatible migrations as later phases add fields (e.g. EventLog filters).
/// </summary>
public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 20;

    public WindowModeKind DefaultWindowMode { get; set; } = WindowModeKind.Tabbed;

    /// <summary>
    /// UI language as a culture name (e.g. <c>en</c>, <c>pt-PT</c>). Applied at startup only — the app
    /// must be restarted for a change to take effect. <c>en</c> selects the neutral (built-in) resources.
    /// </summary>
    public string Language { get; set; } = "en";

    public List<TailSourceSettings> RecentSources { get; set; } = [];

    /// <summary>Named, user-switchable working-set snapshots (see <see cref="SessionProfile"/>).</summary>
    public List<SessionProfile> SessionProfiles { get; set; } = [];

    public List<HighlightPreset> HighlightPresets { get; set; } = [];

    public List<ExternalToolDefinition> ExternalTools { get; set; } = [];

    /// <summary>User-defined regex line formats (see <see cref="CustomLogFormat"/>), offered alongside the built-in
    /// structured formats and tried first during auto-detection.</summary>
    public List<CustomLogFormat> CustomLogFormats { get; set; } = [];

    /// <summary>Named filter combinations applicable to any document (see <see cref="FilterView"/>).</summary>
    public List<FilterView> FilterViews { get; set; } = [];

    /// <summary>Hiding of sensitive data in exports, copies and incident reports. Disabled by default.</summary>
    public RedactionSettings Redaction { get; set; } = new();

    public WindowLayoutSettings Layout { get; set; } = new();

    /// <summary>Id of the active theme — one of <see cref="BuiltInThemes"/> or an entry in <see cref="CustomThemes"/>.</summary>
    public string ActiveThemeId { get; set; } = BuiltInThemes.LightId;

    /// <summary>User-created themes (via duplicate-and-edit). Built-in themes are never stored here.</summary>
    public List<AppTheme> CustomThemes { get; set; } = [];

    /// <summary>Colors picked with the color picker's custom-color editor ("#RRGGBB", most recent first).</summary>
    public List<string> CustomColors { get; set; } = [];

    public int RingBufferCapacity { get; set; } = 50_000;

    public int UiRefreshIntervalMs { get; set; } = 100;

    public bool RestorePreviousSessionOnStartup { get; set; } = true;

    /// <summary>When true, the UI redraw batching interval is widened automatically under a Remote Desktop session.</summary>
    public bool AutoTuneForRemoteDesktop { get; set; } = true;

    /// <summary>
    /// When true, variable values inside structured (Serilog JSON) log messages are rendered with
    /// distinct colors — one color per property name, deterministic across sessions — mimicking the
    /// .NET console logger output style.
    /// </summary>
    public bool ColorizeStructuredValues { get; set; } = true;

    /// <summary>When true, the exact sub-string(s) a highlight rule's pattern matched are emphasized
    /// (bold + underline) within the line, on top of the rule's whole-line coloring. When false, only
    /// the whole-line color is applied (cheaper; matches the pre-6c behavior, better over Remote Desktop).</summary>
    public bool HighlightMatchSpans { get; set; } = true;

    /// <summary>Font size (in points) for the log line list, adjustable via Ctrl+MouseWheel over the log view.</summary>
    public double LogFontSize { get; set; } = 12;

    /// <summary>Embedded MCP server settings, letting an external AI agent analyze the logs this app is
    /// tailing. Disabled by default.</summary>
    public McpServerSettings Mcp { get; set; } = new();

    /// <summary>Global audible-alert settings for Error/Fatal lines. Each open document independently
    /// opts in or out via <see cref="TailSourceSettings.SoundAlertsEnabled"/>.</summary>
    public SoundAlertSettings SoundAlerts { get; set; } = new();

    /// <summary>Global master switch for highlight-rule threshold/window desktop notifications — see
    /// <see cref="Highlighting.HighlightRule.AlertEnabled"/>.</summary>
    public NotificationAlertSettings NotificationAlerts { get; set; } = new();

    /// <summary>When true, a directory-watch source auto-switching to a newer file inserts a marker line
    /// naming the newly active file, so the switch is visible in the tail output itself.</summary>
    public bool NotifyOnFileSwitch { get; set; } = true;
}
