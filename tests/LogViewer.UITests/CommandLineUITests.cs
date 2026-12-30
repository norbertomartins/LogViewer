using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using LogViewer.UITests.TestUtilities;

namespace LogViewer.UITests;

/// <summary>
/// End-to-end tests for opening files from the command line (what Explorer's "Open with" does) and for handing a
/// second launch over to the running window.
/// </summary>
public sealed partial class CommandLineUITests : IDisposable
{
    private const string FirstFile = "payments-service.log";
    private const string SecondFile = "orders-service.clef";

    private readonly List<IDisposable> _disposables = [];
    private UIA3Automation _automation = null!;
    private Application _app = null!;

    private static string SamplePath(string file)
    {
        var path = AppExeLocator.Sample("timeline", file);
        Assert.True(File.Exists(path), $"Sample log not found: {path}");
        return path;
    }

    private static ProcessStartInfo StartInfo(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(AppExeLocator.Find());
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private Window Launch(params string[] arguments)
    {
        _disposables.Add(new IsolatedSettingsFixture());

        _automation = new UIA3Automation();
        _app = Application.Launch(StartInfo(arguments));
        return _app.GetMainWindow(_automation, UiHelpers.Timeout)
            ?? throw new TimeoutException("Main window did not appear.");
    }

    private static void LaunchAgain(params string[] arguments)
    {
        using var process = Process.Start(StartInfo(arguments))!;
        if (!process.WaitForExit(UiHelpers.Timeout))
        {
            process.Kill();
            Assert.Fail("The second launch did not exit.");
        }

        Assert.Equal(0, process.ExitCode);
    }

    private static bool HasDocument(Window window, string file) =>
        window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Any(text => text.Name.Contains(file, StringComparison.OrdinalIgnoreCase))
        || window.FindAllDescendants(cf => cf.ByControlType(ControlType.TabItem))
            .Any(tab => tab.Name.Contains(file, StringComparison.OrdinalIgnoreCase));

    private static void AssertHasDocument(Window window, string file) =>
        Assert.True(UiHelpers.WaitUntil(() => HasDocument(window, file)), $"'{file}' was not opened.");

    [Fact]
    public void FileArgument_IsOpened()
    {
        var window = Launch(SamplePath(FirstFile));

        AssertHasDocument(window, FirstFile);
        UiHelpers.WaitFor(() => window.TryByAutomationId("LineListView"), "log list view");
    }

    [Fact]
    public void SecondLaunch_HandsItsFileToTheRunningWindow_AndExits()
    {
        var window = Launch(SamplePath(FirstFile));
        AssertHasDocument(window, FirstFile);

        LaunchAgain(SamplePath(SecondFile));

        AssertHasDocument(window, SecondFile);
        AssertHasDocument(window, FirstFile);
    }

    [Fact]
    public void SecondLaunch_RestoresAMinimizedWindow_ToMaximized()
    {
        var window = Launch(SamplePath(FirstFile));
        AssertHasDocument(window, FirstFile);
        UiHelpers.MaximizeWindow(window);
        var pattern = window.Patterns.Window.Pattern;
        Assert.True(UiHelpers.WaitUntil(() => pattern.WindowVisualState.Value == WindowVisualState.Maximized));
        pattern.SetWindowVisualState(WindowVisualState.Minimized);
        Assert.True(UiHelpers.WaitUntil(() => pattern.WindowVisualState.Value == WindowVisualState.Minimized));

        LaunchAgain();

        Assert.True(
            UiHelpers.WaitUntil(() => pattern.WindowVisualState.Value == WindowVisualState.Maximized),
            "The window was not restored to maximized.");
    }

    /// <summary>Explorer starts one process per selected file, so the second request arrives while the zip's picker is
    /// still asking which entry to open.</summary>
    [Fact]
    public void ForwardedFile_WaitsForAnOpenZipPicker_InsteadOfDismissingIt()
    {
        var zip = Path.Combine(Path.GetTempPath(), $"logviewer-uitest-{Guid.NewGuid():N}.zip");
        _disposables.Add(new TempFile(zip));
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "one.log", "two.log" })
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.WriteLine($"line of {name}");
            }
        }

        var window = Launch(SamplePath(FirstFile));
        AssertHasDocument(window, FirstFile);
        AutomationElement? FindPicker() => _automation.GetDesktop().FindFirstDescendant(cf => cf.ByAutomationId("CommandPalette"));

        LaunchAgain(zip);
        var picker = UiHelpers.WaitFor(FindPicker, "zip entry picker").AsWindow();
        LaunchAgain(SamplePath(SecondFile));
        Thread.Sleep(1_000);

        Assert.NotNull(FindPicker());
        Assert.False(HasDocument(window, SecondFile), "The forwarded file didn't wait for the picker.");

        picker.Close();
        AssertHasDocument(window, SecondFile);
    }

    [Fact]
    public void EventLogFile_IsForwarded_ShowsItsEvents_AndCanBeSearched()
    {
        const int Events = 30;
        var evtx = TempPath(".evtx");
        // Exported at test time: a committed .evtx would carry some machine's data.
        ExportNewestApplicationEvents(evtx, Events);

        var window = Launch(SamplePath(FirstFile));
        AssertHasDocument(window, FirstFile);
        LaunchAgain(evtx);

        AssertHasDocument(window, Path.GetFileName(evtx));
        // Every event line starts with its timestamp and "[level]"; read as text, the binary file would show neither.
        Assert.True(
            UiHelpers.WaitUntil(() => window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Any(text => EventLine().IsMatch(text.Name))),
            "No event line was shown.");

        UiHelpers.WaitFor(() => window.TryByName("Search", ControlType.Button), "Search toolbar button").AsButton().Invoke();
        var search = UiHelpers.WaitFor(
            () => _automation.GetDesktop().FindFirstDescendant(cf => cf.ByControlType(ControlType.Window).And(cf.ByName("Search"))),
            "Search dialog");
        UiHelpers.WaitFor(() => search.TryByAutomationId("PatternBox"), "search pattern box").AsTextBox().Text = "[";
        UiHelpers.WaitFor(() => search.TryByName("Search", ControlType.Button), "run Search button").AsButton().Invoke();

        var results = UiHelpers.WaitFor(() => search.TryByAutomationId("ResultsList"), "search results list");
        Assert.True(
            UiHelpers.WaitUntil(() => results.FindAllChildren(cf => cf.ByControlType(ControlType.DataItem))
                .Any(row => row.Name.Contains("LineNumber = 1,", StringComparison.Ordinal))),
            $"The first event was not found. Status: '{search.TryByAutomationId("StatusText")?.Name}'.");
        search.AsWindow().Close();
    }

    [Fact]
    public void DamagedEventLogFile_ShowsAnError_AndTheAppStaysOpen()
    {
        var evtx = TempPath(".evtx");
        File.WriteAllText(evtx, "this is not an event log");

        var window = Launch(evtx);

        Assert.True(
            UiHelpers.WaitUntil(() => window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Any(text => text.Name.Contains("Could not read event log file", StringComparison.Ordinal))),
            "The error was not shown.");
        Assert.False(_app.HasExited);
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d \[.+?\] ")]
    private static partial Regex EventLine();

    private string TempPath(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"logviewer-uitest-{Guid.NewGuid():N}{extension}");
        _disposables.Add(new TempFile(path));
        return path;
    }

    private static void ExportNewestApplicationEvents(string path, int count)
    {
        var newest = RunWevtutil("qe", "Application", "/c:1", "/rd:true", "/f:xml");
        var last = long.Parse(Regex.Match(newest, @"<EventRecordID>(\d+)</EventRecordID>").Groups[1].Value);
        RunWevtutil("epl", "Application", path, $"/q:*[System[EventRecordID > {last - count} and EventRecordID <= {last}]]");
        Assert.True(File.Exists(path), "The event log was not exported.");
    }

    private static string RunWevtutil(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("wevtutil.exe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    private sealed class TempFile(string path) : IDisposable
    {
        public void Dispose() => File.Delete(path);
    }

    public void Dispose()
    {
        try { _app?.Close(); } catch { }
        try { if (_app is { HasExited: false }) _app.Kill(); } catch { }
        try { _app?.Dispose(); } catch { }
        _automation?.Dispose();
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }
    }
}
