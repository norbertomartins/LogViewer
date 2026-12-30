using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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
public sealed class CommandLineUITests : IDisposable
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
