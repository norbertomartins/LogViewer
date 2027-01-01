using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Search;
using LogViewer.Core.Tests.TestUtilities;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.ZStandard;

namespace LogViewer.Core.Tests.Search;

public sealed class MultiFileSearchServiceTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("LogViewerMultiSearch_").FullName;
    private readonly MultiFileSearchService _service = new(new EventLogSearchServiceStub());

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task SeveralFiles_GiveMatchesPerTargetInLineOrder_AndCountThem()
    {
        var a = Write("a.log", "hit 1\nno\nHIT 2\n");
        var b = Write("b.log", "no\n");
        var c = Write("c.log", "x\nhit 3"); // no final newline

        var result = await SearchAsync([SearchTarget.File(a), SearchTarget.File(b), SearchTarget.File(c)], "hit");

        Assert.Equal(["1:hit 1", "3:HIT 2"], result.Lines(0));
        Assert.Empty(result.Lines(1));
        Assert.Equal(["2:hit 3"], result.Lines(2));
        Assert.Equal(new MultiSearchProgress(3, 3, 2, 0, 0, 3, false, FilesSearched: 3), result.Last.Progress);
    }

    [Fact]
    public async Task CaseSensitiveAndRegex_AreApplied()
    {
        var path = Write("a.log", "Order 12\norder 7\nOrder x\n");

        var result = await SearchAsync([SearchTarget.File(path)], @"Order \d+", isRegex: true, caseSensitive: true);

        Assert.Equal(["1:Order 12"], result.Lines(0));
    }

    [Fact]
    public async Task PerFileLimit_IsFlagged_OnlyWhenThereIsMore()
    {
        var exact = Write("exact.log", Repeat("hit", MultiFileSearchService.MaxMatchesPerFile));
        var over = Write("over.log", Repeat("hit", MultiFileSearchService.MaxMatchesPerFile + 5));

        var result = await SearchAsync([SearchTarget.File(exact), SearchTarget.File(over)], "hit");

        Assert.Equal(MultiFileSearchService.MaxMatchesPerFile, result.Lines(0).Count);
        Assert.Equal(MultiFileSearchService.MaxMatchesPerFile, result.Lines(1).Count);
        Assert.False(result.IsLimited(0));
        Assert.True(result.IsLimited(1));
    }

    [Fact]
    public async Task TotalLimit_StopsEverything_AndIsFlagged()
    {
        var content = Repeat("hit", MultiFileSearchService.MaxMatchesPerFile);
        var targets = Enumerable.Range(0, 30).Select(i => SearchTarget.File(Write($"{i:00}.log", content))).ToList();

        var result = await SearchAsync(targets, "hit");

        Assert.Equal(MultiFileSearchService.MaxTotalMatches, result.Updates.Sum(u => u.Matches.Count));
        Assert.True(result.Last.Progress.IsLimited);
        Assert.True(result.Last.Progress.FilesDone < targets.Count);
    }

    [Fact]
    public async Task Cancellation_Midway_Throws()
    {
        var targets = Enumerable.Range(0, 50).Select(i => SearchTarget.File(Write($"{i:00}.log", Repeat("hit", 500)))).ToList();
        using var cts = new CancellationTokenSource();
        var updates = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in _service.SearchAsync(targets, new("hit", false, false), cts.Token))
            {
                updates++;
                await cts.CancelAsync();
            }
        });
        Assert.Equal(1, updates);
    }

    [Fact]
    public async Task AFailingFile_DoesNotStopTheOthers()
    {
        var locked = Write("locked.log", "hit\n");
        var corrupt = Path.Combine(_directory, "corrupt.zip");
        File.WriteAllBytes(corrupt, [0x50, 0x4B, 0x03, 0x04, 1, 2, 3]);
        var good = Write("good.log", "hit\n");
        await using var exclusive = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await SearchAsync(
            [SearchTarget.File(locked), SearchTarget.File(corrupt), SearchTarget.File(Path.Combine(_directory, "gone.log")), SearchTarget.File(good)],
            "hit");

        Assert.All([0, 1, 2], i => Assert.NotNull(result.Error(i)));
        Assert.Equal(["1:hit"], result.Lines(3));
        Assert.Equal(3, result.Last.Progress.Failed);
        Assert.Equal(4, result.Last.Progress.FilesDone);
    }

    [Fact]
    public async Task InvalidRegex_IsReportedBeforeAnyFileIsRead()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => SearchAsync([SearchTarget.File(Path.Combine(_directory, "gone.log"))], "(", isRegex: true));
    }

    [Fact]
    public async Task CompressedFilesAndZipEntries_AreSearchedWithoutTempFiles()
    {
        var content = Encoding.UTF8.GetBytes("no\nneedle-compressed\n");
        var gz = Compress("a.log.gz", content, s => new GZipStream(s, CompressionMode.Compress));
        var bz2 = Compress("b.log.bz2", content, s => BZip2Stream.Create(s, SharpCompress.Compressors.CompressionMode.Compress, false));
        var zst = Compress("c.log.zst", content, s => new CompressionStream(s));
        var zip = Path.Combine(_directory, "d.log.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "two.log", "one.log" })
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(content);
            }
        }

        var temp = Path.Combine(Path.GetTempPath(), "LogViewer", "decompressed");
        var before = Directory.Exists(temp) ? Directory.GetFiles(temp).Length : 0;

        var targets = SearchFolder.Enumerate(_directory, SearchFolder.DefaultPatterns, false, default).Targets;
        var result = await SearchAsync(targets, "needle-compressed");

        Assert.Equal([null, null, null, "one.log", "two.log"], targets.Select(t => t.Entry));
        Assert.All(Enumerable.Range(0, 5), i => Assert.Equal(["2:needle-compressed"], result.Lines(i)));
        Assert.Equal(before, Directory.Exists(temp) ? Directory.GetFiles(temp).Length : 0);
        _ = (gz, bz2, zst);
    }

    [Fact]
    public async Task Utf16_IsSearched_AndBinaryIsSkippedOnlyWhenAsked()
    {
        var utf16 = Path.Combine(_directory, "u.log");
        File.WriteAllText(utf16, "a\nhit é\n", Encoding.Unicode);
        var binary = Path.Combine(_directory, "b.log");
        File.WriteAllBytes(binary, [.. "hit\n"u8, 0, 0, 1]);

        var result = await SearchAsync(
            [SearchTarget.File(utf16, skipBinary: true), SearchTarget.File(binary, skipBinary: true), SearchTarget.File(binary)], "hit");

        Assert.Equal(["2:hit é"], result.Lines(0));
        Assert.Empty(result.Lines(1));
        Assert.Equal(["1:hit"], result.Lines(2));
        Assert.Equal(1, result.Last.Progress.Skipped);
    }

    [Fact]
    public void Folder_Patterns_Subfolders_EachFileOnce_SortedByPath()
    {
        Write("b.txt", "x");
        Write("a.log", "x");
        Write("a.log.1", "x");
        Write("c.csv", "x");
        Write(Path.Combine("sub", "d.log"), "x");

        var top = SearchFolder.Enumerate(_directory, "*.log*; *.txt;*.log", false, default).Targets;
        var all = SearchFolder.Enumerate(_directory, "*.log", true, default).Targets;

        Assert.Equal(["a.log", "a.log.1", "b.txt"], top.Select(t => Path.GetRelativePath(_directory, t.Path)));
        Assert.Equal(["a.log", Path.Combine("sub", "d.log")], all.Select(t => Path.GetRelativePath(_directory, t.Path)));
        Assert.Throws<DirectoryNotFoundException>(() => SearchFolder.Enumerate(Path.Combine(_directory, "no"), "*", false, default));
        Assert.Throws<OperationCanceledException>(() => SearchFolder.Enumerate(_directory, "*", false, new CancellationToken(true)));
    }

    [Fact]
    public async Task LongLines_AreKeptAsAnExcerptAroundTheMatch()
    {
        var line = new string('a', 5000) + "NEEDLE" + new string('b', 5000);
        var query = new MultiSearchQuery("NEEDLE", false, true);

        var result = await SearchAsync([SearchTarget.InMemory("m", [new(9, line), new(10, "NEEDLE" + new string('c', 2000))])], query);

        var matches = result.Updates.SelectMany(u => u.Matches).ToList();
        Assert.True(matches[0].IsExcerpt);
        Assert.Contains("NEEDLE", matches[0].Text, StringComparison.Ordinal);
        Assert.Equal(MultiFileSearchService.MaxLineLength + 2, matches[0].Text.Length);
        Assert.StartsWith("\u2026", matches[0].Text, StringComparison.Ordinal);
        Assert.EndsWith("\u2026", matches[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("NEEDLE", matches[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InMemoryLines_KeepTheirNumbers()
    {
        var lines = Enumerable.Range(100, 500).Select(i => new NumberedLine(i, i % 2 == 0 ? "hit" : "no")).ToList();

        var result = await SearchAsync([SearchTarget.InMemory("m", lines)], "hit");

        Assert.Equal(250, result.Lines(0).Count);
        Assert.Equal("100:hit", result.Lines(0)[0]);
        Assert.Equal("598:hit", result.Lines(0)[^1]);
    }

    [Fact]
    public async Task AZipHeldOpenForWriting_IsSearchedEntryByEntry()
    {
        var zip = Path.Combine(_directory, "held.log.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "one.log", "two.log" })
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write("hit\n"u8);
            }
        }

        await using var writer = new FileStream(zip, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        var targets = SearchFolder.Enumerate(_directory, "*.zip", false, default).Targets;
        var result = await SearchAsync(targets, "hit");

        Assert.Equal(["one.log", "two.log"], targets.Select(t => t.Entry));
        Assert.All([0, 1], i => Assert.Equal(["1:hit"], result.Lines(i)));
    }

    [Fact]
    public async Task AZipGivenAsAFile_IsReportedAsFailed_NotSearchedInPart()
    {
        var zip = Path.Combine(_directory, "a.log.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using var entry = archive.CreateEntry("one.log").Open();
            entry.Write("hit\n"u8);
        }

        var result = await SearchAsync([SearchTarget.File(zip)], "hit");

        Assert.Empty(result.Lines(0));
        Assert.NotNull(result.Error(0));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void UnreadableFolders_AreCounted_AndTheRestIsListed()
    {
        Write(Path.Combine("denied", "x.log"), "x");
        Write(Path.Combine("open", "y.log"), "x");
        var denied = new DirectoryInfo(Path.Combine(_directory, "denied"));
        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = denied.GetAccessControl();
        security.AddAccessRule(rule);
        denied.SetAccessControl(security);
        try
        {
            var listing = SearchFolder.Enumerate(_directory, "*.log", true, default);

            Assert.Equal(1, listing.UnreadableFolders);
            Assert.Equal("y.log", Path.GetFileName(Assert.Single(listing.Targets).Path));
        }
        finally
        {
            security.RemoveAccessRule(rule);
            denied.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task AtTheTotalLimit_FilesSearched_CoversEveryFileWithMatches()
    {
        var content = Repeat("hit", 900);
        var targets = Enumerable.Range(0, 20).Select(i => SearchTarget.File(Write($"{i:00}.log", content))).ToList();

        var result = await SearchAsync(targets, "hit");

        Assert.All(result.Updates, u => Assert.True(u.Progress.FilesSearched >= u.Progress.FilesWithMatches));
        Assert.True(result.Last.Progress.IsLimited);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task EvtxFiles_AndChannels_AreSearched()
    {
        var evtx = EvtxFixture.Export(_directory, records: 20);
        var service = new MultiFileSearchService(new EventLogSearchService());
        var updates = new List<MultiSearchUpdate>();

        // Every formatted event has its level in brackets, whatever this machine logged.
        await foreach (var update in service.SearchAsync(
            [SearchTarget.Evtx(evtx), SearchTarget.Channel("Application", [])], new("] ", false, false), default))
        {
            updates.Add(update);
        }

        var result = new Result(updates);
        Assert.Null(result.Error(0));
        Assert.Null(result.Error(1));
        var fromFile = updates.Where(u => u.TargetIndex == 0).SelectMany(u => u.Matches).Select(m => m.LineNumber).ToList();
        Assert.NotEmpty(fromFile);
        Assert.Equal(fromFile.Order(), fromFile);
        Assert.InRange(fromFile[^1], 1, 20);
        Assert.NotEmpty(result.Lines(1));
        Assert.True(result.Lines(1).Count <= MultiFileSearchService.MaxMatchesPerFile);
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string Compress(string name, byte[] content, Func<Stream, Stream> compressor)
    {
        var path = Path.Combine(_directory, name);
        using var file = File.Create(path);
        using var compressed = compressor(file);
        compressed.Write(content);
        return path;
    }

    private static string Repeat(string line, int count) => string.Concat(Enumerable.Repeat(line + "\n", count));

    private Task<Result> SearchAsync(IReadOnlyList<SearchTarget> targets, string pattern, bool isRegex = false, bool caseSensitive = false) =>
        SearchAsync(targets, new MultiSearchQuery(pattern, isRegex, caseSensitive));

    private async Task<Result> SearchAsync(IReadOnlyList<SearchTarget> targets, MultiSearchQuery query)
    {
        var updates = new List<MultiSearchUpdate>();
        await foreach (var update in _service.SearchAsync(targets, query, default))
        {
            updates.Add(update);
        }

        return new Result(updates);
    }

    private sealed record Result(IReadOnlyList<MultiSearchUpdate> Updates)
    {
        public MultiSearchUpdate Last => Updates[^1];

        public IReadOnlyList<string> Lines(int target) =>
            [.. Updates.Where(u => u.TargetIndex == target).SelectMany(u => u.Matches).Select(m => $"{m.LineNumber}:{m.Text}")];

        public bool IsLimited(int target) => Updates.Any(u => u.TargetIndex == target && u.IsLimited);

        public string? Error(int target) => Updates.LastOrDefault(u => u.TargetIndex == target)?.Error;
    }

    private sealed class EventLogSearchServiceStub : IEventLogSearchService
    {
        public IAsyncEnumerable<SearchResult> SearchAsync(
            string channelName, IReadOnlyList<EventLogFilterRule> filters, string pattern, bool isRegex, bool isCaseSensitive,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<SearchResult> SearchFileAsync(
            string filePath, IReadOnlyList<EventLogFilterRule> filters, string pattern, bool isRegex, bool isCaseSensitive,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
