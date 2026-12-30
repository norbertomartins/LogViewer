using LogViewer.Core.Configuration;
using LogViewer.Core.Diagnostics;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Highlighting;
using LogViewer.Core.Tests.TestUtilities;

namespace LogViewer.Core.Tests.Configuration;

public sealed class JsonSettingsStoreTests
{
    [Fact]
    public void Load_WhenFileMissing_ReturnsDefaults()
    {
        var path = TempSettingsPath();
        var store = new JsonSettingsStore(path);

        var settings = store.Load();

        Assert.Equal(WindowModeKind.Tabbed, settings.DefaultWindowMode);
        Assert.Empty(settings.RecentSources);
    }

    [Fact]
    public void Load_WhenFileMissing_SeedsStarterPresets()
    {
        var path = TempSettingsPath();
        var store = new JsonSettingsStore(path);

        var settings = store.Load();

        Assert.Equal(2, settings.HighlightPresets.Count);
        var preset = settings.HighlightPresets[0];
        Assert.Equal("Errors & Exceptions", preset.Name);
        Assert.True(preset.IsEnabled);
        Assert.NotEmpty(preset.Rules);

        var serilogPreset = settings.HighlightPresets[1];
        Assert.Equal("Serilog Levels", serilogPreset.Name);
        Assert.All(serilogPreset.Rules, r => Assert.Equal("@Level", r.TargetProperty));
    }

    [Fact]
    public void SaveThenLoad_RoundTripsSettings()
    {
        var path = TempSettingsPath();
        var store = new JsonSettingsStore(path);
        var original = new AppSettings
        {
            DefaultWindowMode = WindowModeKind.Floating,
            RingBufferCapacity = 12_345,
        };
        original.HighlightPresets.Add(new HighlightPreset { Rules = [HighlightRule.CreateDefault("Errors", "ERROR")] });
        original.RecentSources.Add(new TailSourceSettings { Path = @"C:\logs\app.log" });

        store.Save(original);
        var loaded = store.Load();

        Assert.Equal(WindowModeKind.Floating, loaded.DefaultWindowMode);
        Assert.Equal(12_345, loaded.RingBufferCapacity);
        Assert.Single(loaded.HighlightPresets);
        Assert.Equal("ERROR", loaded.HighlightPresets[0].Rules[0].Pattern);
        Assert.Single(loaded.RecentSources);
        Assert.Equal(@"C:\logs\app.log", loaded.RecentSources[0].Path);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Load_CorruptFile_ReturnsDefaultsInsteadOfThrowing()
    {
        var path = TempSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not valid json ");
        var store = new JsonSettingsStore(path);

        var settings = store.Load();

        Assert.NotNull(settings);
        Assert.Equal(WindowModeKind.Tabbed, settings.DefaultWindowMode);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsGeneralizedSourceSettings()
    {
        var path = TempSettingsPath();
        var store = new JsonSettingsStore(path);
        var original = new AppSettings();
        original.RecentSources.Add(new TailSourceSettings
        {
            Kind = TailSourceKind.EventLog,
            EventLogChannelName = "Application",
            EventLogFilters = { EventLogFilterRule.CreateDefault("Errors only", "error") },
            CustomColorHex = "#3366CC",
            CustomIconGlyph = "⭐",
            MdiLeft = 10,
            MdiTop = 20,
            MdiWidth = 480,
            MdiHeight = 320,
            MdiIsMaximized = true,
        });
        original.Layout.ActiveSourceDedupKey = "eventlog:Application";
        original.AutoTuneForRemoteDesktop = false;

        store.Save(original);
        var loaded = store.Load();

        Assert.Equal(20, loaded.SchemaVersion);
        Assert.False(loaded.AutoTuneForRemoteDesktop);
        Assert.Equal("eventlog:Application", loaded.Layout.ActiveSourceDedupKey);

        var entry = Assert.Single(loaded.RecentSources);
        Assert.Equal(TailSourceKind.EventLog, entry.Kind);
        Assert.Equal("Application", entry.EventLogChannelName);
        Assert.Single(entry.EventLogFilters);
        Assert.Equal("#3366CC", entry.CustomColorHex);
        Assert.Equal("⭐", entry.CustomIconGlyph);
        Assert.Equal(10, entry.MdiLeft);
        Assert.Equal(20, entry.MdiTop);
        Assert.Equal(480, entry.MdiWidth);
        Assert.Equal(320, entry.MdiHeight);
        Assert.True(entry.MdiIsMaximized);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Load_SchemaV18_Migrates_AndRoundTripsAnEventLogFileSource()
    {
        var path = TempSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "SchemaVersion": 18, "RecentSources": [ { "Kind": 2, "EventLogChannelName": "System" } ] }""");
        var store = new JsonSettingsStore(path);

        var settings = store.Load();
        Assert.Equal(20, settings.SchemaVersion);
        Assert.Equal(TailSourceKind.EventLog, Assert.Single(settings.RecentSources).Kind);

        settings.RecentSources.Add(new TailSourceSettings { Kind = TailSourceKind.EventLogFile, Path = @"C:\logs\a.evtx" });
        store.Save(settings);
        var entry = store.Load().RecentSources[1];

        Assert.Equal(TailSourceKind.EventLogFile, entry.Kind);
        Assert.Equal(@"C:\logs\a.evtx", entry.Path);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Load_SchemaV19_MigratesWithRedactionDisabled_AndRoundTripsItsRules()
    {
        var path = TempSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "SchemaVersion": 19 }""");
        var store = new JsonSettingsStore(path);

        var settings = store.Load();
        Assert.Equal(20, settings.SchemaVersion);
        Assert.False(settings.Redaction.Enabled);
        Assert.True(settings.Redaction.HideSecrets);
        Assert.True(settings.Redaction.HideEmails);
        Assert.True(settings.Redaction.HideIpAddresses);
        Assert.Empty(settings.Redaction.CustomRules);

        settings.Redaction.Enabled = true;
        settings.Redaction.CustomRules.Add(new() { Name = "Customer", Pattern = @"C-(?<value>\d+)", IsRegex = true });
        store.Save(settings);
        var loaded = store.Load().Redaction;

        Assert.True(loaded.Enabled);
        Assert.Equal(@"C-(?<value>\d+)", Assert.Single(loaded.CustomRules).Pattern);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Load_MigratesLegacySchemaV3GlobalHighlightRules_IntoSinglePreset()
    {
        var path = TempSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var legacyJson = """
        {
          "SchemaVersion": 3,
          "GlobalHighlightRules": [
            { "Id": "11111111-1111-1111-1111-111111111111", "Name": "Low", "Pattern": "low", "IsRegex": false, "IsCaseSensitive": false, "IsEnabled": true, "ForegroundHex": "#000000", "BackgroundHex": "#FFFF00", "Priority": 0 },
            { "Id": "22222222-2222-2222-2222-222222222222", "Name": "High", "Pattern": "high", "IsRegex": false, "IsCaseSensitive": false, "IsEnabled": true, "ForegroundHex": "#000000", "BackgroundHex": "#FFFF00", "Priority": 10 }
          ]
        }
        """;
        File.WriteAllText(path, legacyJson);
        var store = new JsonSettingsStore(path);

        var settings = store.Load();

        var preset = Assert.Single(settings.HighlightPresets);
        Assert.Equal("My Highlights", preset.Name);
        Assert.True(preset.IsEnabled);
        Assert.Equal(["High", "Low"], preset.Rules.Select(r => r.Name));
        Assert.Equal(20, settings.SchemaVersion);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Load_SchemaV3WithNoHighlightRules_DoesNotSeedStarterPresets()
    {
        var path = TempSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "SchemaVersion": 3, "GlobalHighlightRules": [] }""");
        var store = new JsonSettingsStore(path);

        var settings = store.Load();

        Assert.Empty(settings.HighlightPresets);
        Assert.Equal(20, settings.SchemaVersion);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Load_V16File_MigratesToV17WithDetailPanelExpandedAndHoverOff()
    {
        var path = TempSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "SchemaVersion": 16, "Layout": { "DetailPanelHeight": 300 } }""");
        var store = new JsonSettingsStore(path);

        var settings = store.Load();

        Assert.Equal(20, settings.SchemaVersion);
        Assert.Equal(300, settings.Layout.DetailPanelHeight);
        Assert.False(settings.Layout.IsDetailPanelCollapsed);
        Assert.False(settings.Layout.DetailPanelHoverOpen);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsDetailPanelCollapsedAndHoverState()
    {
        var path = TempSettingsPath();
        var store = new JsonSettingsStore(path);
        var original = new AppSettings();
        original.Layout.IsDetailPanelCollapsed = true;
        original.Layout.DetailPanelHoverOpen = true;
        original.Layout.DetailPanelHeight = 275;

        store.Save(original);
        var loaded = store.Load();

        Assert.True(loaded.Layout.IsDetailPanelCollapsed);
        Assert.True(loaded.Layout.DetailPanelHoverOpen);
        Assert.Equal(275, loaded.Layout.DetailPanelHeight);

        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    private static string TempSettingsPath() =>
        Path.Combine(Path.GetTempPath(), "LogViewerTests_" + Guid.NewGuid().ToString("N"), "settings.json");

    [Fact]
    public void Save_OverAnExistingFile_LeavesNoTempFiles()
    {
        using var fixture = new TempFileFixture("settings.json");
        var store = new JsonSettingsStore(fixture.FilePath);

        store.Save(new AppSettings());
        store.Save(new AppSettings { Language = "pt-PT" });

        Assert.Equal("pt-PT", store.Load().Language);
        Assert.Equal([fixture.FilePath], Directory.GetFiles(Path.GetDirectoryName(fixture.FilePath)!));
    }

    [Fact]
    public void Save_WhenTheFileCannotBeReplaced_Throws_KeepsIt_AndLeavesNoTempFiles()
    {
        using var fixture = new TempFileFixture("settings.json");
        fixture.WriteAllText("{}");
        var store = new JsonSettingsStore(fixture.FilePath);

        using (new FileStream(fixture.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Record.Exception(() => store.Save(new AppSettings()));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }

        Assert.Equal("{}", File.ReadAllText(fixture.FilePath));
        Assert.Equal([fixture.FilePath], Directory.GetFiles(Path.GetDirectoryName(fixture.FilePath)!));
    }

    [Fact]
    public void Load_CorruptFile_KeepsACopyEachTime_LogsIt_AndReturnsDefaults()
    {
        using var fixture = new TempFileFixture("settings.json");
        fixture.WriteAllText("{ not json");
        var directory = Path.GetDirectoryName(fixture.FilePath)!;
        var log = new ErrorLog(Path.Combine(directory, "errors.log"), "1");
        var store = new JsonSettingsStore(fixture.FilePath, log);

        var settings = store.Load();
        store.Load();

        Assert.Empty(settings.RecentSources);
        var copies = Directory.GetFiles(directory, "settings.corrupt-*.json");
        Assert.Equal(2, copies.Length);
        Assert.All(copies, c => Assert.Equal("{ not json", File.ReadAllText(c)));
        Assert.Contains("JsonException", File.ReadAllText(log.Path));
    }
}
