using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using LogViewer.UITests.TestUtilities;

namespace LogViewer.UITests;

/// <summary>The "Search in files" window: a folder search lists the matching files and opening a result goes to it.</summary>
public sealed class SearchInFilesUITests : IDisposable
{
    private readonly IsolatedSettingsFixture _settings = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("LogViewerUiSearch_").FullName;
    private UIA3Automation? _automation;
    private Application? _app;

    [Fact]
    public void FolderSearch_GroupsTheMatchingFiles_AndOpensAResult()
    {
        File.WriteAllText(Path.Combine(_folder, "alpha.log"), "one\nneedle in alpha\nthree\n");
        File.WriteAllText(Path.Combine(_folder, "beta.log"), "needle in beta\n");
        File.WriteAllText(Path.Combine(_folder, "gamma.log"), "nothing here\n");

        _automation = new UIA3Automation();
        _app = Application.Launch(AppExeLocator.Find());
        var window = _app.GetMainWindow(_automation, UiHelpers.Timeout)
            ?? throw new TimeoutException("Main window did not appear.");
        UiHelpers.MaximizeWindow(window);
        UiHelpers.InvokeMenuPath(window, "File", "Search in Files...");

        var search = UiHelpers.WaitFor(
            () => _automation.GetDesktop()
                .FindAllDescendants(cf => cf.ByControlType(ControlType.Window))
                .FirstOrDefault(w => w.Name == "Search in files"),
            "the search window").AsWindow();

        // With no document open the window starts in folder scope.
        UiHelpers.WaitFor(() => search.TryByAutomationId("FilesFolder"), "folder box").AsTextBox().Text = _folder;
        UiHelpers.WaitFor(() => search.TryByAutomationId("FilesPattern"), "pattern box").AsTextBox().Text = "needle";
        UiHelpers.WaitFor(() => search.TryByAutomationId("FilesSearch"), "search button").AsButton().Invoke();

        var results = UiHelpers.WaitFor(() => search.TryByAutomationId("FilesResults"), "results list");
        AutomationElement[] Rows() => results.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem));
        Assert.True(UiHelpers.WaitUntil(() => Rows().Length == 4), "Expected two file headers with one match each.");
        var names = Rows().Select(r => r.Name).ToList();
        Assert.StartsWith("alpha.log", names[0], StringComparison.Ordinal);
        Assert.Equal("2: needle in alpha", names[1]);
        Assert.StartsWith("beta.log", names[2], StringComparison.Ordinal);
        Assert.Equal("1: needle in beta", names[3]);

        var match = Rows()[1];
        match.Patterns.SelectionItem.Pattern.Select();
        match.Focus();
        Keyboard.Press(VirtualKeyShort.RETURN);

        var lines = UiHelpers.WaitFor(() => window.TryByAutomationId("LineListView"), "the opened document");
        Assert.True(
            UiHelpers.WaitUntil(() => lines.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem))
                .Any(i => i.Patterns.SelectionItem.Pattern.IsSelected.Value)),
            "The line of the result was not selected.");
    }

    public void Dispose()
    {
        _app?.Close();
        _app?.Dispose();
        _automation?.Dispose();
        _settings.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}
