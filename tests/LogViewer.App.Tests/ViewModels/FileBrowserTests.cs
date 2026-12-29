using LogViewer.App.Controls;
using LogViewer.App.Models;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.Core.Indexing;
using LogViewer.Core.Theming;

namespace LogViewer.App.Tests.ViewModels;

public sealed class FileBrowserTests : IDisposable
{
    private readonly TempDirectoryFixture _tempDir = new();

    [Fact]
    public async Task VirtualFileLineList_ReadsPagesOnDemand()
    {
        var path = _tempDir.CreateFile("big.log", string.Concat(Enumerable.Range(1, 3000).Select(i => $"row {i}\n")));
        var index = new FileLineIndex(path, stride: 100);
        await index.UpdateAsync();

        var list = new VirtualFileLineList(index, _ => null, pageSize: 64, maxCachedPages: 2);
        list.Refresh(contentChanged: true);

        Assert.Equal(3000, list.Count);
        Assert.Equal("row 1", list[0].Text);
        Assert.Equal("row 2500", list[2499].Text);
        Assert.Equal(2499, list.IndexOf(list[2499]));
        Assert.Equal("row 3000", list[2999].Text);
    }

    [Fact]
    public async Task FileBrowserViewModel_OpensAtTheRequestedLine_AndGoesToLineAndTime()
    {
        var start = new DateTimeOffset(2026, 9, 23, 9, 0, 0, TimeSpan.Zero);
        var path = _tempDir.CreateFile("b.log", string.Concat(Enumerable.Range(1, 5000).Select(i => $"{start.AddSeconds(i):yyyy-MM-ddTHH:mm:ssZ} INFO row {i}\n")));
        var shown = new List<long>();

        using var vm = new FileBrowserViewModel(path, "b.log", [], ThemeBaseMode.Light, 12,
            new FileBrowserTarget(1234, null), line => { shown.Add(line); return true; });
        await vm.InitializeAsync();

        Assert.Equal(5000, vm.TotalLines);
        Assert.Equal(1234, vm.SelectedLine?.LineNumber);

        vm.GoToLineText = "42";
        vm.GoToLineCommand.Execute(null);
        Assert.Equal(42, vm.SelectedLine?.LineNumber);

        vm.GoToTimeText = "2026-09-23T09:50:00Z";
        await vm.GoToTimeCommand.ExecuteAsync(null);
        Assert.Equal(3000, vm.SelectedLine?.LineNumber);

        vm.ShowInDocumentCommand.Execute(null);
        Assert.Equal([3000L], shown);
    }

    [Fact]
    public async Task Search_FindsNextAndPrevious_WrapsAround_AndCounts()
    {
        var path = _tempDir.CreateFile("s.log", string.Concat(Enumerable.Range(1, 4000).Select(i => i % 1000 == 0 ? $"ERROR boom {i}\n" : $"INFO ok {i}\n")));
        using var vm = new FileBrowserViewModel(path, "s.log", [], ThemeBaseMode.Light, 12, new FileBrowserTarget(1, null), null);
        await vm.InitializeAsync();

        vm.SearchText = "error";
        await vm.FindNextCommand.ExecuteAsync(null);
        Assert.Equal(1000, vm.SelectedLine?.LineNumber);

        await vm.FindNextCommand.ExecuteAsync(null);
        Assert.Equal(2000, vm.SelectedLine?.LineNumber);

        await vm.FindPreviousCommand.ExecuteAsync(null);
        Assert.Equal(1000, vm.SelectedLine?.LineNumber);

        await vm.FindPreviousCommand.ExecuteAsync(null); // wraps to the last match
        Assert.Equal(4000, vm.SelectedLine?.LineNumber);
        Assert.NotNull(vm.StatusMessage);

        vm.SearchIsRegex = true;
        vm.SearchText = @"boom \d000";
        await vm.CountMatchesCommand.ExecuteAsync(null);
        Assert.Contains("4", vm.MatchCountText);
        Assert.False(vm.IsSearching);
    }

    [Fact]
    public async Task Browser_ReusesTheIndexBuiltWhenTheDocumentOpenedTheFile()
    {
        var path = _tempDir.CreateFile("shared.log", string.Concat(Enumerable.Range(1, 3000).Select(i => $"row {i}\n")));
        var (main, _) = MainViewModelFactory.Create(new Core.Configuration.AppSettings { RestorePreviousSessionOnStartup = false });
        var doc = main.OpenPath(path);
        TestDispatcher.SpinUntil(() => doc.Lines.Count >= 1000);
        Assert.Equal(2001, doc.Lines[0].LineNumber);

        using var vm = new FileBrowserViewModel(path, "shared.log", [], ThemeBaseMode.Light, 12, new FileBrowserTarget(1, null), null);
        await vm.InitializeAsync();

        // Nothing left to scan: the document's tail source already indexed the whole file.
        Assert.Equal(0, vm.IndexProgress);
        Assert.Equal(3000, vm.TotalLines);
        Assert.Equal("row 1", vm.Lines[0].Text);
        main.Dispose();
    }

    public void Dispose() => _tempDir.Dispose();
}
