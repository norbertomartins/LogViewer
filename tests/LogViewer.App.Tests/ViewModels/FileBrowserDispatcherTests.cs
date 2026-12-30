using System.IO;
using LogViewer.App.Models;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.Core.Indexing;
using LogViewer.Core.Search;
using LogViewer.Core.Theming;
using static LogViewer.App.Tests.TestUtilities.DispatcherThread;

namespace LogViewer.App.Tests.ViewModels;

/// <summary>What happens while a filter scan is running, with the scan held at a chosen line.</summary>
public sealed class FileBrowserDispatcherTests : IDisposable
{
    // Every 100th of the 20,000 lines is an ERROR. Holding at line 10,000 leaves the first 8,192 published.
    private const int Total = 20_000;
    private const int HeldAt = 10_000;
    private const int PublishedWhenHeld = 81;

    private readonly TempDirectoryFixture _tempDir = new();

    private static string Rows(int first, int count) =>
        string.Concat(Enumerable.Range(first, count).Select(i => (i % 100 == 0 ? $"ERROR boom {i}" : $"INFO ok {i}") + "\n"));

    /// <summary>Blocks the scanning thread once, at the given line judged overall.</summary>
    private sealed class Gate(int line) : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private int _judged;

        public bool Reached => Volatile.Read(ref _judged) >= line;

        public void Release() => _release.Set();

        public Func<ILineFilter> Wrap(Func<ILineFilter> create) => () => new Held(this, create());

        public void Dispose() => _release.Set();

        private sealed class Held(Gate gate, ILineFilter inner) : ILineFilter
        {
            public bool Passes(string text, bool commit)
            {
                if (Interlocked.Increment(ref gate._judged) == gate.HeldLine)
                {
                    gate._release.Wait(TimeSpan.FromSeconds(30));
                }

                return inner.Passes(text, commit);
            }
        }

        private int HeldLine => line;
    }

    private async Task<(FileBrowserViewModel Vm, string Path)> OpenAsync(long line = 1)
    {
        var path = _tempDir.CreateFile("d.log", Rows(1, Total));
        var vm = new FileBrowserViewModel(path, "d.log", [], ThemeBaseMode.Light, 12, new FileBrowserTarget(line, null), null);
        await vm.InitializeAsync();
        return (vm, path);
    }

    [Fact]
    public void MatchesArePublished_WhileTheScanRuns() => Run(async () =>
    {
        using var gate = new Gate(HeldAt);
        var (vm, _) = await OpenAsync();
        using var disposeVm = vm;
        vm.WrapFilter = gate.Wrap;

        vm.FilterText = "boom";
        await Until(() => gate.Reached && vm.Lines.Count > 0, "the first matches");

        Assert.Equal(PublishedWhenHeld, vm.Lines.Count);
        Assert.True(vm.IsFiltering);
        Assert.False(vm.FilterTask.IsCompleted);
        await Until(() => vm.ShowFilterProgress, "the progress bar of a long scan");

        gate.Release();
        await vm.FilterTask;

        Assert.Equal(200, vm.Lines.Count);
        Assert.False(vm.IsFiltering);
        Assert.False(vm.ShowFilterProgress);
    });

    [Fact]
    public void SelectedLineAlreadyScanned_IsPositionedOnMidScan_AndALaterOneWhenReached() => Run(async () =>
    {
        using var gate = new Gate(HeldAt);
        var (vm, _) = await OpenAsync(line: 5_050);
        using var disposeVm = vm;
        vm.WrapFilter = gate.Wrap;

        vm.FilterText = "boom";
        await Until(() => gate.Reached && vm.SelectedLine is not null, "positioning mid-scan");
        Assert.Equal(5_100, vm.SelectedLine?.LineNumber);
        Assert.True(vm.IsFiltering);

        vm.GoToLineText = "15050"; // not scanned yet
        vm.GoToLineCommand.Execute(null);
        Assert.Equal(5_100, vm.SelectedLine?.LineNumber);

        gate.Release();
        await vm.FilterTask;

        Assert.Equal(15_100, vm.SelectedLine?.LineNumber);
        Assert.Contains("15050", vm.StatusMessage);
    });

    [Fact]
    public void NewerFilter_ReplacesARunningOne_WhichNeverOverwritesIt() => Run(async () =>
    {
        using var gate = new Gate(HeldAt);
        var (vm, _) = await OpenAsync();
        using var disposeVm = vm;
        vm.WrapFilter = gate.Wrap;

        vm.FilterText = "boom";
        await Until(() => gate.Reached, "the first scan");
        var stale = vm.FilterTask;

        vm.FilterText = "boom 10000";
        await vm.FilterTask;
        Assert.Equal(1, vm.Lines.Count);

        gate.Release();
        await stale;

        Assert.Equal(1, vm.Lines.Count);
        Assert.Equal(10_000, vm.Lines[0].LineNumber);
        Assert.False(vm.IsFiltering);
    });

    [Fact]
    public void Dispose_DuringAScan_StopsIt() => Run(async () =>
    {
        using var gate = new Gate(HeldAt);
        var (vm, _) = await OpenAsync();
        vm.WrapFilter = gate.Wrap;
        vm.FilterText = "boom";
        await Until(() => gate.Reached, "the scan");
        var count = vm.Lines.Count;
        var scrolls = 0;
        vm.ScrollToIndexRequested += (_, _) => scrolls++;

        vm.Dispose();
        gate.Release();
        await vm.FilterTask;

        Assert.Equal(count, vm.Lines.Count);
        Assert.Equal(0, scrolls);
        Assert.False(vm.ShowFilterProgress);
    });

    [Fact]
    public void RefreshesDuringAScan_DoNotStackScans_AndItGoesRoundOnceMore() => Run(async () =>
    {
        using var gate = new Gate(HeldAt);
        var (vm, path) = await OpenAsync();
        using var disposeVm = vm;
        vm.WrapFilter = gate.Wrap;
        vm.FilterText = "boom";
        await Until(() => gate.Reached, "the scan");

        var refreshes = new List<Task>();
        for (var i = 0; i < 3; i++)
        {
            File.AppendAllText(path, $"ERROR boom late {i}\n");
            refreshes.Add(vm.RefreshAsync());
            await Until(() => vm.TotalLines == Total + i + 1, "the refresh");
        }

        Assert.Equal(1, vm.FilterUpdatesStarted);

        gate.Release();
        await Task.WhenAll(refreshes);

        Assert.Equal(2, vm.FilterUpdatesStarted);
        Assert.Equal(203, vm.Lines.Count);

        var shownProgress = false;
        vm.PropertyChanged += (_, e) => shownProgress |= e.PropertyName == nameof(vm.ShowFilterProgress) && vm.ShowFilterProgress;
        File.AppendAllText(path, "ERROR boom last\n");
        await vm.RefreshAsync();

        Assert.Equal(204, vm.Lines.Count);
        Assert.False(shownProgress);
    });

    [Fact]
    public void FilterSetWhileIndexing_FollowsTheIndexer() => Run(async () =>
    {
        var path = _tempDir.CreateFile("i.log", Rows(1, 1_000));
        using var vm = new FileBrowserViewModel(path, "i.log", [], ThemeBaseMode.Light, 12, new FileBrowserTarget(1, null), null);
        var indexed = new TaskCompletionSource();
        vm.BeforeIndexingCompletes = () => indexed.Task;
        var initializing = vm.InitializeAsync();

        vm.MinLevel = "Error";
        await Until(() => vm.Lines.Count == 10, "the lines indexed so far");

        // The indexer gets further while still indexing: only a scan that keeps following it can show these.
        File.AppendAllText(path, Rows(1_001, 1_000));
        await FileLineIndexCache.GetAsync(path);
        await Until(() => vm.Lines.Count == 20, "the lines indexed later");
        Assert.True(vm.IsIndexing);
        Assert.False(vm.FilterTask.IsCompleted);

        indexed.SetResult();
        await initializing;
        await vm.FilterTask;

        Assert.Equal(20, vm.Lines.Count);
        Assert.False(vm.IsFiltering);
    });

    public void Dispose() => _tempDir.Dispose();
}
