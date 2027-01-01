using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using LogViewer.App.Localization;
using LogViewer.App.Services;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.Core.Configuration;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Redaction;
using LogViewer.Core.Search;
using NSubstitute;

namespace LogViewer.App.Tests.ViewModels;

public sealed class SearchInFilesViewModelTests : IDisposable
{
    private readonly TempDirectoryFixture _temp = new();
    private readonly List<MainViewModel> _shells = [];

    public void Dispose()
    {
        foreach (var shell in _shells)
        {
            foreach (var document in shell.Documents.ToList())
            {
                document.Dispose();
            }
        }

        _temp.Dispose();
    }

    [Fact]
    public void OpenDocumentsScope_IsTheDefault_SearchesEachFileOnce_AndLabelsBufferOnly() => DispatcherThread.Run(async () =>
    {
        var shell = CreateShell();
        var path = _temp.CreateFile("a.log", "hit 1\nno\nhit 2\n");
        var first = shell.OpenPath(path);
        var second = shell.OpenPath(_temp.CreateFile("b.log", "nothing\n"));
        var vm = CreateViewModel(shell);
        Assert.True(vm.IsOpenDocumentsScope);
        Assert.Equal(Path.GetDirectoryName(path), vm.Folder);

        vm.Pattern = "hit";
        await vm.SearchCommand.ExecuteAsync(null);

        var group = Assert.Single(vm.Rows.OfType<SearchFileGroup>());
        Assert.False(group.IsBufferOnly);
        Assert.Equal([1L, 3L], vm.Rows.OfType<SearchMatchRow>().Select(r => r.LineNumber));
        Assert.Equal("Matches: 2 in 1 files. Files searched: 2, skipped: 0, failed: 0.", vm.StatusMessage);
        Assert.False(vm.IsSearching);

        vm.Toggle(group);
        Assert.Single(vm.Rows);
        vm.Toggle(group);
        Assert.Equal(3, vm.Rows.Count);
        GC.KeepAlive((first, second));
    });

    [Fact]
    public void Documents_OnTheSameFile_AreSearchedOnce_AndABufferIsLabelled() => DispatcherThread.Run(async () =>
    {
        var path = _temp.CreateFile("a.log", "hit\n");
        var shell = CreateShell();
        var document = shell.OpenPath(path);
        var merged = new TailDocumentViewModel(
            new LogViewer.Core.Tailing.MergedTailSource([path, _temp.CreateFile("m.log", "other\n")], new() { PollInterval = TimeSpan.FromMilliseconds(50) }),
            "merged", [], [], new SoundAlertSettings(), Substitute.For<ISoundAlertPlayer>(), new NotificationAlertSettings(),
            Substitute.For<INotificationService>(), 100, TimeSpan.FromMilliseconds(20));
        var twin = new TailDocumentViewModel(
            new LogViewer.Core.Tailing.FileTailSource(path, new()),
            path, [], [], new SoundAlertSettings(), Substitute.For<ISoundAlertPlayer>(), new NotificationAlertSettings(),
            Substitute.For<INotificationService>(), 100, TimeSpan.FromMilliseconds(20));
        shell.Documents.Add(twin);
        shell.Documents.Add(merged);
        await DispatcherThread.Until(() => merged.Lines.Any(l => l.LineNumber > 0), "the merged lines");
        var vm = CreateViewModel(shell);

        vm.Pattern = "hit";
        await vm.SearchCommand.ExecuteAsync(null);

        var groups = vm.Rows.OfType<SearchFileGroup>().ToList();
        Assert.Equal([false, true], groups.Select(g => g.IsBufferOnly));
        GC.KeepAlive(document);
    });

    [Fact]
    public void FolderScope_ListsGroups_AndOpeningAResultGoesToTheLine() => DispatcherThread.Run(async () =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.DirectoryPath, "logs")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.log"), "x\nhit a\n");
        File.WriteAllText(Path.Combine(folder, "b.log"), "nothing\n");
        File.WriteAllText(Path.Combine(folder, "c.log"), "hit c\n");
        var shell = CreateShell();
        var vm = CreateViewModel(shell);
        Assert.True(vm.IsFolderScope);

        vm.Folder = folder;
        vm.Pattern = "hit";
        await vm.SearchCommand.ExecuteAsync(null);

        Assert.Equal(["a.log", "c.log"], vm.Rows.OfType<SearchFileGroup>().Select(g => g.Name));
        vm.SelectedRow = vm.Rows.OfType<SearchMatchRow>().First();
        vm.OpenSelectedCommand.Execute(null);

        var document = Assert.Single(shell.Documents);
        await DispatcherThread.Until(() => document.SelectedLine?.LineNumber == 2, "the line to be selected");
        Assert.False(document.IsFollowingTail);
    });

    [Fact]
    public void ALineEvictedFromTheBuffer_IsShownInTheWholeFileBrowser() => DispatcherThread.Run(async () =>
    {
        var path = _temp.CreateFile("big.log", "hit\n" + string.Concat(Enumerable.Repeat("filler\n", 100)));
        var dialogs = Substitute.For<IDialogService>();
        var shell = CreateShell(new AppSettings { RestorePreviousSessionOnStartup = false, RingBufferCapacity = 10 }, dialogs);
        var vm = CreateViewModel(shell);
        vm.Folder = Path.GetDirectoryName(path)!;
        vm.Pattern = "hit";
        await vm.SearchCommand.ExecuteAsync(null);

        vm.SelectedRow = vm.Rows.OfType<SearchMatchRow>().Single();
        vm.OpenSelectedCommand.Execute(null);

        await DispatcherThread.Until(() => vm.StatusMessage == Loc.Get("Vm_Browser_OpenedAtLine"), "the browser message: " + vm.StatusMessage);
        dialogs.Received(1).ShowFileBrowserDialog(Arg.Any<FileBrowserViewModel>());
    });

    [Fact]
    public void AClosedDocument_IsReopenedByPath() => DispatcherThread.Run(async () =>
    {
        var path = _temp.CreateFile("a.log", "x\nhit\n");
        var shell = CreateShell();
        var document = shell.OpenPath(path);
        var vm = CreateViewModel(shell);
        vm.Pattern = "hit";
        await vm.SearchCommand.ExecuteAsync(null);
        shell.CloseDocumentCommand.Execute(document);

        vm.SelectedRow = vm.Rows.OfType<SearchMatchRow>().Single();
        vm.OpenSelectedCommand.Execute(null);

        var reopened = Assert.Single(shell.Documents);
        Assert.NotSame(document, reopened);
        await DispatcherThread.Until(() => reopened.SelectedLine?.LineNumber == 2, "the line");
    });

    [Fact]
    public void PendingNavigation_IsDroppedWhenTheUserMovesOn() => DispatcherThread.Run(async () =>
    {
        var shell = CreateShell();
        var other = shell.OpenPath(_temp.CreateFile("other.log", "o\n"));
        var document = shell.OpenPath(_temp.CreateFile("a.log", "1\n2\n3\n"));
        var missing = false;
        document.GoToLineWhenLoaded(2, () => missing = true);

        shell.ActiveDocument = other;
        await DispatcherThread.Until(() => document.Lines.Count == 3, "the lines");
        await Task.Delay(100);

        Assert.Null(document.SelectedLine);
        Assert.False(missing);
    });

    [Fact]
    public void ANewSearch_SupersedesTheOldOne_AndClosingCancels() => DispatcherThread.Run(async () =>
    {
        var shell = CreateShell();
        shell.OpenPath(_temp.CreateFile("a.log", "x\n"));
        var service = new GatedSearchService();
        var vm = new SearchInFilesViewModel(shell, service, Substitute.For<IDialogService>(), new SearchInFilesState()) { Pattern = "old" };

        var first = vm.SearchCommand.ExecuteAsync(null);
        await DispatcherThread.Until(() => service.Tokens.Count == 1, "the first search");
        vm.Pattern = "new";
        var second = vm.SearchCommand.ExecuteAsync(null);
        await DispatcherThread.Until(() => service.Tokens.Count == 2, "the second search");
        Assert.True(service.Tokens[0].IsCancellationRequested);
        await first; // it still delivers a late result on its way out

        Assert.True(vm.IsSearching);
        await DispatcherThread.Until(() => vm.Rows.Count > 0, "results");
        Assert.Equal("new", Assert.Single(vm.Rows.OfType<SearchMatchRow>()).DisplayText);

        vm.Close();
        Assert.True(service.Tokens[1].IsCancellationRequested);
        await second;
        Assert.False(vm.IsSearching);
    });

    [Fact]
    public void Cancel_SaysSo_AndAnInvalidRegexIsReportedUpFront() => DispatcherThread.Run(async () =>
    {
        var shell = CreateShell();
        shell.OpenPath(_temp.CreateFile("a.log", "x\n"));
        var service = new GatedSearchService();
        var vm = new SearchInFilesViewModel(shell, service, Substitute.For<IDialogService>(), new SearchInFilesState())
        {
            Pattern = "(",
            IsRegex = true,
        };

        await vm.SearchCommand.ExecuteAsync(null);
        Assert.StartsWith("Search failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(service.Tokens);

        vm.IsRegex = false;
        var search = vm.SearchCommand.ExecuteAsync(null);
        await DispatcherThread.Until(() => vm.Rows.Count > 0, "a result");
        vm.CancelSearchCommand.Execute(null);
        await search;

        Assert.EndsWith("Cancelled.", vm.StatusMessage, StringComparison.Ordinal);
    });

    [Fact]
    public void Copies_AreRedacted_IncludingExcerptsOfLongLines() => DispatcherThread.Run(async () =>
    {
        var longLine = new string('a', 3000) + " password=" + new string('z', 40) + " NEEDLE " + new string('b', 3000);
        var path = _temp.CreateFile("a.log", "NEEDLE password=hunter2secret\n" + longLine + "\n");
        var settings = new AppSettings { RestorePreviousSessionOnStartup = false };
        settings.Redaction.Enabled = true;
        var shell = CreateShell(settings);
        shell.OpenPath(path);
        var copied = new List<string>();
        var redaction = new RedactionService(() => settings.Redaction, null, copied.Add);
        var vm = CreateViewModel(shell, new HostWithRedaction(shell, redaction));
        vm.Pattern = "NEEDLE";
        await vm.SearchCommand.ExecuteAsync(null);

        await vm.CopyAllCommand.ExecuteAsync(null);

        var text = Assert.Single(copied);
        Assert.DoesNotContain("hunter2secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("zzzz", text, StringComparison.Ordinal);
        Assert.Contains("NEEDLE", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Redactor.HiddenLine, text, StringComparison.Ordinal);
        Assert.StartsWith("2 results copied", vm.StatusMessage, StringComparison.Ordinal);

        // The excerpts were redacted with other settings: they are withheld.
        settings.Redaction = new RedactionSettings { Enabled = true };
        await vm.CopySelectedCommand.ExecuteAsync(new[] { vm.Rows[0] });
        Assert.Contains(Redactor.HiddenLine, copied[1], StringComparison.Ordinal);
    });

    [Fact]
    public void Copies_HideASecretOfACutLine_InEveryLine_WithOneNumbering() => DispatcherThread.Run(async () =>
    {
        var longLine = "NEEDLE " + new string('a', 3000) + " password=Hunter2Secret";
        var path = _temp.CreateFile(
            "a.log", "NEEDLE password=otherSecret99\n" + longLine + "\nNEEDLE login Hunter2Secret failed\n");
        var settings = new AppSettings { RestorePreviousSessionOnStartup = false };
        settings.Redaction.Enabled = true;
        var shell = CreateShell(settings);
        shell.OpenPath(path);
        var copied = new List<string>();
        var vm = CreateViewModel(shell, new HostWithRedaction(shell, new RedactionService(() => settings.Redaction, null, copied.Add)));
        vm.Pattern = "NEEDLE";
        await vm.SearchCommand.ExecuteAsync(null);

        await vm.CopyAllCommand.ExecuteAsync(null);

        var text = Assert.Single(copied);
        Assert.DoesNotContain("Hunter2Secret", text, StringComparison.Ordinal);
        Assert.Contains("password=[SECRET-1]", text, StringComparison.Ordinal);
        Assert.Contains("login [SECRET-2] failed", text, StringComparison.Ordinal);
    });

    [Fact]
    public void ALineNotYetFlushed_IsWaitedFor_AndOneThatNeverComesGivesUp() => DispatcherThread.Run(async () =>
    {
        var shell = CreateShell();
        var path = _temp.CreateFile("a.log", "one\n");
        var document = shell.OpenPath(path);
        await DispatcherThread.Until(() => document.Lines.Count == 1, "the first line");
        var missing = 0;

        File.AppendAllText(path, "two\n");
        document.GoToLineWhenLoaded(2, () => missing++);
        Assert.Equal(0, missing);
        await DispatcherThread.Until(() => document.SelectedLine?.LineNumber == 2, "the appended line");
        Assert.Equal(0, missing);

        document.NavigationTimeout = TimeSpan.FromMilliseconds(100);
        document.GoToLineWhenLoaded(50, () => missing++);
        Assert.Equal(0, missing);
        await DispatcherThread.Until(() => missing == 1, "giving up");
    });

    [Fact]
    public void ManyResults_AreListedInSlices_AndTheSummaryMatchesTheList() => DispatcherThread.Run(async () =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.DirectoryPath, "many")).FullName;
        for (var i = 0; i < 3; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"{i}.log"), string.Concat(Enumerable.Repeat("hit\n", 1000)));
        }

        var vm = CreateViewModel(CreateShell());
        vm.Folder = folder;
        vm.Pattern = "hit";
        var inThisOperation = 0;
        var most = 0;
        Dispatcher.CurrentDispatcher.Hooks.OperationCompleted += (_, _) => inThisOperation = 0;
        vm.Rows.CollectionChanged += (_, _) => most = Math.Max(most, ++inThisOperation);

        await vm.SearchCommand.ExecuteAsync(null);

        Assert.InRange(most, 1, SearchInFilesViewModel.MaxRowsPerFlush + 3);
        Assert.Equal(3003, vm.Rows.Count);
        Assert.StartsWith("Matches: 3,000 in 3 files. Files searched: 3,", vm.StatusMessage, StringComparison.Ordinal);
    });

    [Fact]
    public void ChannelResults_AreFoundByContent_NeverByNumber() => DispatcherThread.Run(async () =>
    {
        // Stands in for a channel document: what matters is that the search numbers its results differently.
        var path = _temp.CreateFile("c.log", "t1 alpha\nt2 beta\n");
        var document = new TailDocumentViewModel(
            new LogViewer.Core.Tailing.FileTailSource(path, new()),
            path, [], [], new SoundAlertSettings(), Substitute.For<ISoundAlertPlayer>(), new NotificationAlertSettings(),
            Substitute.For<INotificationService>(), 100, TimeSpan.FromMilliseconds(20), eventLogChannelName: "Fake");
        await DispatcherThread.Until(() => document.Lines.Count == 2, "the lines");
        var search = new SearchViewModel(document, Substitute.For<IFullTextSearchService>(), Substitute.For<IEventLogSearchService>());
        search.Results.Add(new SearchResult(1, 0, "t0 gone"));
        search.Results.Add(new SearchResult(901, 0, "t2 beta"));

        search.SelectedResult = search.Results[0]; // numbered 1, like a line that is not this event
        search.JumpToSelectedCommand.Execute(null);
        search.BookmarkSelectedCommand.Execute(null);
        Assert.Null(document.SelectedLine);
        Assert.False(document.Lines.FindByLineNumber(1)!.IsBookmarked);
        Assert.Equal(Loc.Get("Vm_Search_EventNotInBuffer"), search.StatusMessage);

        search.BookmarkAllCommand.Execute(null);
        Assert.False(document.Lines.FindByLineNumber(1)!.IsBookmarked);
        Assert.True(document.Lines.FindByLineNumber(2)!.IsBookmarked);

        search.SelectedResult = search.Results[1];
        search.JumpToSelectedCommand.Execute(null);
        Assert.Equal(2, document.SelectedLine?.LineNumber);

        var shell = CreateShell();
        shell.Documents.Add(document);
        var status = string.Empty;
        document.SelectedLine = null;
        ((ISearchInFilesHost)shell).OpenSearchResult(
            new SearchResultSource(null, Document: document), [new MultiSearchMatch(1, "t0 gone")], 0, s => status = s!);
        Assert.Null(document.SelectedLine);
        Assert.Equal(Loc.Get("Vm_Search_EventNotInBuffer"), status);
        ((ISearchInFilesHost)shell).OpenSearchResult(
            new SearchResultSource(null, Document: document), [new MultiSearchMatch(1, "t2 beta")], 0, s => status = s!);
        Assert.Equal(2, document.SelectedLine?.LineNumber);
    });

    private MainViewModel CreateShell(AppSettings? settings = null, IDialogService? dialogs = null)
    {
        var shell = MainViewModelFactory.Create(settings, dialogs).ViewModel;
        _shells.Add(shell);
        return shell;
    }

    private static SearchInFilesViewModel CreateViewModel(MainViewModel shell, ISearchInFilesHost? host = null) =>
        new(host ?? shell, new MultiFileSearchService(Substitute.For<IEventLogSearchService>()),
            Substitute.For<IDialogService>(), new SearchInFilesState());

    private sealed class HostWithRedaction(ISearchInFilesHost inner, RedactionService redaction) : ISearchInFilesHost
    {
        public IReadOnlyList<TailDocumentViewModel> Documents => inner.Documents;

        public TailDocumentViewModel? ActiveDocument => inner.ActiveDocument;

        public RedactionService Redaction => redaction;

        public double LogFontSize => inner.LogFontSize;

        public void OpenSearchResult(
            SearchResultSource source, IReadOnlyList<MultiSearchMatch> matches, int index, Action<string?> status) =>
            inner.OpenSearchResult(source, matches, index, status);
    }

    /// <summary>Gives one match named after the pattern, then waits to be cancelled and gives a late one.</summary>
    private sealed class GatedSearchService : IMultiFileSearchService
    {
        public List<CancellationToken> Tokens { get; } = [];

        public async IAsyncEnumerable<MultiSearchUpdate> SearchAsync(
            IReadOnlyList<SearchTarget> targets, MultiSearchQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            lock (Tokens)
            {
                Tokens.Add(cancellationToken);
            }

            yield return Update(query.Pattern);
            await Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
            yield return Update("late " + query.Pattern);
            cancellationToken.ThrowIfCancellationRequested();
        }

        private static MultiSearchUpdate Update(string text) => new(
            0, [new MultiSearchMatch(1, text)], SearchTargetState.Searching, false, null,
            new MultiSearchProgress(0, 1, 1, 0, 0, 1, false));
    }
}
