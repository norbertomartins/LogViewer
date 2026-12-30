using System.IO;
using LogViewer.App.Controls;
using LogViewer.App.Models;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.Core.Theming;

namespace LogViewer.App.Tests.ViewModels;

public sealed class FileBrowserFilterTests : IDisposable
{
    private readonly TempDirectoryFixture _tempDir = new();

    // Every 100th of 3000 lines is an ERROR: 30 matches.
    private static string Line(int i) => i % 100 == 0 ? $"ERROR boom {i}" : $"INFO ok {i}";

    private string CreateLog(int lines = 3000) =>
        _tempDir.CreateFile("f.log", string.Concat(Enumerable.Range(1, lines).Select(i => Line(i) + "\n")));

    private static async Task<FileBrowserViewModel> OpenAsync(string path, long line = 1)
    {
        var vm = new FileBrowserViewModel(path, "f.log", [], ThemeBaseMode.Light, 12, new FileBrowserTarget(line, null), null);
        await vm.InitializeAsync();
        return vm;
    }

    private static long[] Shown(FileBrowserViewModel vm) =>
        Enumerable.Range(0, vm.Lines.Count).Select(i => vm.Lines[i].LineNumber).ToArray();

    private static long[] Multiples(int of, int upTo = 3000) => Enumerable.Range(1, upTo / of).Select(i => (long)i * of).ToArray();

    [Fact]
    public async Task Filter_ShowsOnlyPassingLines_InTheSameList()
    {
        using var vm = await OpenAsync(CreateLog());
        var list = vm.Lines;

        vm.FilterText = "boom";
        await vm.FilterTask;

        Assert.Same(list, vm.Lines);
        Assert.True(vm.IsFilterActive);
        Assert.False(vm.IsFiltering);
        Assert.Equal(Multiples(100), Shown(vm));
        Assert.Equal("ERROR boom 700", vm.Lines[6].Text);
        Assert.Equal(6, vm.Lines.IndexOf(vm.Lines[6]));
        Assert.Equal(-1, vm.Lines.IndexOfLine(701));
        Assert.Equal(3000, vm.TotalLines);
        Assert.Contains("30", vm.FilterCountText);

        vm.FilterExclude = true;
        await vm.FilterTask;

        Assert.Equal(2970, vm.Lines.Count);
        Assert.Equal(101, vm.Lines[99].LineNumber);
    }

    [Fact]
    public async Task TextAndLevel_Combine()
    {
        using var vm = await OpenAsync(CreateLog());

        vm.FilterText = "00$";
        vm.MinLevel = "Error";
        await vm.FilterTask;
        Assert.Equal(Multiples(100), Shown(vm));

        vm.FilterText = "1.00$";
        await vm.FilterTask;
        Assert.Equal([1000L, 1100, 1200, 1300, 1400, 1500, 1600, 1700, 1800, 1900], Shown(vm));
    }

    [Fact]
    public async Task Selection_IsKept_OrMovesToTheNextPassingLine_AndClearingRestoresTheFile()
    {
        using var vm = await OpenAsync(CreateLog(), line: 500);

        vm.FilterText = "boom";
        await vm.FilterTask;
        Assert.Equal(500, vm.SelectedLine?.LineNumber);

        vm.GoToLineText = "1234";
        vm.GoToLineCommand.Execute(null);
        Assert.Equal(1300, vm.SelectedLine?.LineNumber);
        Assert.Contains("1234", vm.StatusMessage);
        Assert.Contains("1300", vm.StatusMessage);

        vm.GoToLineText = "1400";
        vm.GoToLineCommand.Execute(null);
        Assert.Equal(1400, vm.SelectedLine?.LineNumber);
        Assert.Null(vm.StatusMessage);

        vm.ClearFilterCommand.Execute(null);
        await vm.FilterTask;

        Assert.False(vm.IsFilterActive);
        Assert.Null(vm.FilterCountText);
        Assert.Equal(3000, vm.Lines.Count);
        Assert.Equal(1400, vm.SelectedLine?.LineNumber);

        vm.GoToLineText = "2950";
        vm.GoToLineCommand.Execute(null);
        vm.FilterText = "boom [12]";
        await vm.FilterTask;
        Assert.Equal(2900, vm.SelectedLine?.LineNumber); // nothing passes after it: the last one
    }

    [Fact]
    public async Task FindAndCount_OnlySeeVisibleLines_AndWrap()
    {
        using var vm = await OpenAsync(CreateLog());
        vm.FilterText = @"00$";
        vm.MinLevel = "Error";
        await vm.FilterTask;

        vm.SearchText = "0"; // matches nearly every line of the file
        await vm.FindNextCommand.ExecuteAsync(null);
        Assert.Equal(200, vm.SelectedLine?.LineNumber);

        await vm.FindPreviousCommand.ExecuteAsync(null);
        await vm.FindPreviousCommand.ExecuteAsync(null);
        Assert.Equal(3000, vm.SelectedLine?.LineNumber);

        await vm.FindNextCommand.ExecuteAsync(null);
        Assert.Equal(100, vm.SelectedLine?.LineNumber);

        await vm.CountMatchesCommand.ExecuteAsync(null);
        Assert.Contains("30", vm.MatchCountText);
    }

    [Fact]
    public async Task NoPassingLines_GivesAnEmptyList_AndClearingReturnsToTheLine()
    {
        using var vm = await OpenAsync(CreateLog(), line: 42);

        vm.FilterText = "nowhere";
        await vm.FilterTask;

        Assert.Equal(0, vm.Lines.Count);
        Assert.True(vm.IsFilterEmpty);
        Assert.Null(vm.SelectedLine);

        vm.ClearFilterCommand.Execute(null);
        await vm.FilterTask;

        Assert.False(vm.IsFilterEmpty);
        Assert.Equal(42, vm.SelectedLine?.LineNumber);
    }

    [Fact]
    public async Task InvalidRegex_ReportsItAndKeepsTheView()
    {
        using var vm = await OpenAsync(CreateLog());
        vm.FilterText = "boom";
        await vm.FilterTask;

        vm.FilterText = "boom [";
        await vm.FilterTask;

        Assert.Contains("regex", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Multiples(100), Shown(vm));
    }

    [Fact]
    public async Task InvalidRegex_StillAppliesTheOtherOptions_ToTheLastValidText()
    {
        using var vm = await OpenAsync(CreateLog());
        vm.FilterText = "00$";
        await vm.FilterTask;
        vm.FilterText = "00$ [";
        await vm.FilterTask;

        vm.MinLevel = "Error";
        await vm.FilterTask;

        Assert.Equal(Multiples(100), Shown(vm));
        Assert.Contains("regex", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        vm.FilterExclude = true;
        await vm.FilterTask;

        Assert.Equal(0, vm.Lines.Count); // errors, excluding the lines ending in 00: none left
        Assert.Contains("regex", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(1500)]
    [InlineData(4000)]
    public async Task TruncatedFile_KeepsTheUserNearTheSelectedLine(int newLength)
    {
        var path = CreateLog();
        using var vm = await OpenAsync(path);
        vm.FilterText = "boom";
        await vm.FilterTask;
        vm.GoToLineText = "2000";
        vm.GoToLineCommand.Execute(null);

        File.WriteAllText(path, string.Concat(Enumerable.Range(1, newLength).Select(i => (i % 300 == 0 ? $"ERROR boom new {i}" : "INFO") + "\n")));
        await vm.RefreshAsync();

        Assert.Equal(newLength == 1500 ? 1500 : 2100, vm.SelectedLine?.LineNumber);
        Assert.StartsWith("ERROR boom new", vm.SelectedLine?.Text);
        Assert.Null(vm.StatusMessage);
    }

    [Fact]
    public async Task GrowingFile_AddsMatches_AndFollowEndGoesToTheLastPassingLine()
    {
        var path = CreateLog();
        using var vm = await OpenAsync(path);
        vm.FilterText = "boom";
        await vm.FilterTask;
        vm.FollowEnd = true;
        Assert.Equal(3000, vm.SelectedLine?.LineNumber);

        File.AppendAllText(path, "INFO ok\nERROR boom late\nINFO ok\nERROR boo");
        await vm.RefreshAsync();

        Assert.Equal(31, vm.Lines.Count);
        Assert.Equal(3002, vm.SelectedLine?.LineNumber);
        Assert.Equal(3004, vm.TotalLines);

        File.AppendAllText(path, "m finished\n");
        await vm.RefreshAsync();

        Assert.Equal(32, vm.Lines.Count);
        Assert.Equal("ERROR boom finished", vm.SelectedLine?.Text);
    }

    [Fact]
    public async Task RewrittenFile_ReplacesTheFilteredLines_EvenWhenTheIndexWasUpdatedElsewhere()
    {
        var path = CreateLog();
        using var vm = await OpenAsync(path);
        vm.FilterText = "boom";
        await vm.FilterTask;
        Assert.Equal(30, vm.Lines.Count);

        File.WriteAllText(path, "other\nERROR boom new\n");
        await Core.Indexing.FileLineIndexCache.GetAsync(path); // someone else sees the rebuild first
        await vm.RefreshAsync();

        Assert.Equal([2L], Shown(vm));
        Assert.Equal("ERROR boom new", vm.Lines[0].Text);
    }

    public void Dispose() => _tempDir.Dispose();
}
