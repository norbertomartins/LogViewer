using LogViewer.Core.Indexing;
using LogViewer.Core.Search;
using LogViewer.Core.Structured;
using LogViewer.Core.Tests.TestUtilities;

namespace LogViewer.Core.Tests.Indexing;

[Collection("ParserRegistry")]
public sealed class FilteredLineIndexTests : IDisposable
{
    private readonly TempFileFixture _file = new();

    private void Write(IEnumerable<string> lines) => File.WriteAllText(_file.FilePath, string.Concat(lines.Select(l => l + "\n")));

    private void Append(string text) => File.AppendAllText(_file.FilePath, text);

    private static FilteredLineIndex Create(FileLineIndex index, string text, bool exclude = false) =>
        new(index, Factory(new LineFilterSpec(text, Exclude: exclude)));

    private static Func<ILineFilter> Factory(LineFilterSpec spec)
    {
        Assert.True(spec.TryCreateFactory(out var create, out var error), error);
        return create;
    }

    private static long[] All(FilteredLineIndex filter) => filter.LinesFrom(0, (int)filter.Count);

    private static void AssertMatches(FilteredLineIndex filter, IReadOnlyList<long> expected)
    {
        Assert.Equal(expected.Count, filter.Count);
        Assert.Equal(expected, All(filter));
        for (var i = 0; i < expected.Count; i += 97)
        {
            Assert.Equal(expected[i], filter.LineAt(i));
            Assert.Equal(i, filter.PositionAtOrAfter(expected[i]));
            Assert.Equal(i + 1, filter.PositionAtOrAfter(expected[i] + 1));
            Assert.True(filter.Contains(expected[i]));
        }
    }

    [Theory]
    [InlineData(7)]     // spread through every block
    [InlineData(1024)]  // exactly on block borders
    [InlineData(5000)]  // whole blocks without a match
    public async Task RanksAndSelects_AcrossBlocksAndChunks(int every)
    {
        const int Lines = 300_000; // more than one chunk of 256 blocks
        Write(Enumerable.Range(1, Lines).Select(i => i % every == 0 || i == 1 ? "hit" : "-"));
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var filter = Create(index, "hit");

        Assert.True(filter.Update());

        var expected = Enumerable.Range(1, Lines).Where(i => i % every == 0 || i == 1).Select(i => (long)i).ToList();
        AssertMatches(filter, expected);
        Assert.Equal(filter.Count - 1, filter.PositionAtOrAfter(expected[^1]));
        Assert.Equal(filter.Count, filter.PositionAtOrAfter(Lines + 1));
        Assert.False(filter.Contains(2));
    }

    [Fact]
    public async Task AllPass_AndNonePass()
    {
        Write(Enumerable.Range(1, 3000).Select(i => $"row {i}"));
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();

        var all = Create(index, "row");
        all.Update();
        var none = Create(index, "row", exclude: true);
        none.Update();

        AssertMatches(all, Enumerable.Range(1, 3000).Select(i => (long)i).ToList());
        Assert.Equal(0, none.Count);
        Assert.Equal(0, none.PositionAtOrAfter(1500));
        Assert.Empty(none.LinesFrom(0, 10));
    }

    [Fact]
    public async Task ScansOnlyAppendedLines()
    {
        Write(["hit 1", "-", "hit 3"]);
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var judged = new List<string>();
        var filter = new FilteredLineIndex(index, () => new Recording(judged));
        filter.Update();

        Append("-\nhit 5\n");
        await index.UpdateAsync();
        judged.Clear();
        filter.Update();

        Assert.Equal(["-", "hit 5"], judged);
        Assert.Equal([1, 3, 5], All(filter));
    }

    private sealed class Recording(List<string> judged) : ILineFilter
    {
        public bool Passes(string line, bool commit)
        {
            judged.Add(line);
            return line.StartsWith("hit", StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("ER", "ROR\n", false, true)]   // grows into a match
    [InlineData("ERR", "OR\n", true, false)]   // grows out of an exclusion
    public async Task UnterminatedLastLine_IsJudgedAgain(string partial, string rest, bool exclude, bool passesAfter)
    {
        File.WriteAllText(_file.FilePath, "ok\n" + partial);
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var filter = Create(index, "ERROR", exclude);
        filter.Update();
        Assert.Equal(!passesAfter, filter.Contains(2));

        Append(rest);
        await index.UpdateAsync();
        filter.Update();

        Assert.Equal(passesAfter, filter.Contains(2));
        Assert.Equal(exclude ? [1L] : [2L], All(filter));
        Assert.Equal(2, filter.ScannedLineCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RewrittenFile_StartsOver_EvenWhenAnotherOwnerSawTheRebuild(bool longer)
    {
        Write(Enumerable.Range(1, 2000).Select(i => i <= 10 ? "hit" : "-"));
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var filter = Create(index, "hit");
        filter.Update();
        var version = filter.Version;

        Write(Enumerable.Range(1, longer ? 3000 : 5).Select(i => i == 4 ? "hit" : "other"));
        Assert.Equal(LineIndexUpdate.Rebuilt, await index.UpdateAsync()); // e.g. the document's tail source
        Assert.Equal(LineIndexUpdate.Unchanged, await index.UpdateAsync()); // all the browser's own update sees
        filter.Update();

        Assert.Equal([4], All(filter));
        Assert.NotEqual(version, filter.Version);
    }

    [Fact]
    public async Task RebuildDuringAScan_LeavesNothingOfTheOldFile()
    {
        Write(Enumerable.Range(1, 20_000).Select(_ => "hit old"));
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var judged = 0;
        var filter = new FilteredLineIndex(index, () => new Callback(line =>
        {
            if (++judged == 6000)
            {
                Write(["hit new", "-"]);
                index.Update();
            }

            return line.StartsWith("hit", StringComparison.Ordinal);
        }));

        Assert.False(filter.Update());
        Assert.Equal(0, filter.Count);

        Assert.True(filter.Update());
        Assert.Equal([1], All(filter));
    }

    private sealed class Callback(Func<string, bool> passes) : ILineFilter
    {
        public bool Passes(string line, bool commit) => passes(line);
    }

    [Fact]
    public async Task CancelThenResume_GivesTheSameAsAFreshScan()
    {
        Write(Enumerable.Range(1, 30_000).Select(i => i % 3 == 0 ? $"hit {i}" : "-"));
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        using var cts = new CancellationTokenSource();
        var judged = 0;
        var filter = new FilteredLineIndex(index, () => new Callback(line =>
        {
            if (++judged == 10_000)
            {
                cts.Cancel();
            }

            return line.StartsWith("hit", StringComparison.Ordinal);
        }));

        Assert.ThrowsAny<OperationCanceledException>(() => filter.Update(cancellationToken: cts.Token));
        Assert.InRange(filter.ScannedLineCount, 10_000, 29_999);
        filter.Update();

        var fresh = Create(index, "hit");
        fresh.Update();
        Assert.Equal(10_000, filter.Count);
        Assert.Equal(All(fresh), All(filter));
        Assert.Equal(30_000, judged);
    }

    [Fact]
    public async Task ReadsDuringAScan_SeeAConsistentPrefix()
    {
        Write(Enumerable.Range(1, 200_000).Select(i => i % 2 == 0 ? "hit" : "-"));
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var filter = Create(index, "hit");

        var scan = Task.Run(() => filter.Update());
        long previous = 0;
        do
        {
            var count = filter.Count;
            Assert.True(count >= previous);
            previous = count;
            if (count > 0)
            {
                Assert.Equal(count * 2, filter.LineAt(count - 1));
                Assert.Equal(count - 1, filter.PositionAtOrAfter(count * 2));
            }
        }
        while (!scan.IsCompleted);

        Assert.True(await scan);
        Assert.Equal(100_000, filter.Count);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    public async Task SparseBatchRead_EqualsReadingLineByLine(string encoding)
    {
        var lines = Enumerable.Range(1, 5000).Select(i => i % 500 == 0 ? new string('x', 90_000) + i : $"row {i} é");
        File.WriteAllText(_file.FilePath, string.Join("\r\n", lines), System.Text.Encoding.GetEncoding(encoding));
        var index = new FileLineIndex(_file.FilePath, stride: 16);
        await index.UpdateAsync();
        long[] wanted = [1, 2, 3, 15, 16, 17, 18, 31, 499, 500, 501, 1000, 1024, 3333, 4999, 5000, 5001, 9999];

        var batch = index.ReadLines(wanted);

        var expected = wanted.Where(n => n <= 5000).Select(n => index.ReadLines(n, 1)[0]).ToList();
        Assert.Equal(expected, batch);
        Assert.EndsWith("500", batch.Single(l => l.LineNumber == 500).Text);
    }

    [Fact]
    public async Task LevelFilter_PlainText_UsesLevelWords_AndDropsUnmarkedStackFrames()
    {
        Write(["INFO start", "ERROR boom", "   at Foo.Bar()", "WARN careful", "Fatal: gone", "plain"]);
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var filter = new FilteredLineIndex(index, Factory(new LineFilterSpec(MinLevelRank: LogLevelSeverity.Rank("Error"))));

        filter.Update();

        Assert.Equal([2, 5], All(filter));
    }

    [Fact]
    public async Task LevelFilter_StructuredFormat_UsesTheParsedLevel()
    {
        Write(["""{"@t":"2026-01-01T00:00:00Z","@m":"an error in the text"}""", """{"@t":"2026-01-01T00:00:01Z","@l":"Error","@m":"x"}"""]);
        var index = new FileLineIndex(_file.FilePath);
        await index.UpdateAsync();
        var rank = LogLevelSeverity.Rank("Error");

        var structured = new FilteredLineIndex(index, Factory(new LineFilterSpec(MinLevelRank: rank, FormatId: "serilog")));
        structured.Update();
        var plain = new FilteredLineIndex(index, Factory(new LineFilterSpec(MinLevelRank: rank)));
        plain.Update();

        Assert.Equal([2], All(structured)); // CLEF without @l is Information, whatever the message says
        Assert.Equal([1, 2], All(plain));
    }

    [Fact]
    public void LevelFilter_JoinedContinuationLines_InheritTheEntryLevel()
    {
        var format = new CustomLogFormat
        {
            Id = CustomLogFormat.IdPrefix + "filter-test",
            Name = "Filter test",
            Pattern = @"^LVF (?<level>INFO|ERROR) (?<message>.*)$",
            JoinContinuationLines = true,
        };
        var previous = LogLineParsers.CustomFormats;
        LogLineParsers.SetCustomFormats([.. previous, format]);
        try
        {
            var filter = Factory(new LineFilterSpec(MinLevelRank: LogLevelSeverity.Rank("Error"), FormatId: format.Id))();

            Assert.True(filter.Passes("LVF ERROR boom", commit: true));
            Assert.True(filter.Passes("   at Foo.Bar()", commit: true));
            Assert.False(filter.Passes("LVF INFO partial", commit: false)); // may still grow: not yet the context
            Assert.True(filter.Passes("   at Foo.Baz()", commit: true));
            Assert.False(filter.Passes("LVF INFO fine", commit: true));
            Assert.False(filter.Passes("   at Foo.Qux()", commit: true));
        }
        finally
        {
            LogLineParsers.SetCustomFormats(previous);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RegexTimeout_KeepsTheLine_AsTheLiveViewDoes_WhileSearchStillCountsItAsNoMatch(bool exclude)
    {
        const string Pattern = "^(a+)+$";
        var pathological = new string('a', 40) + "!";
        var filter = Factory(new LineFilterSpec(Pattern, IsRegex: true, Exclude: exclude))();

        Assert.True(filter.Passes(pathological, commit: true));
        Assert.True(LineMatcher.TryCreate(Pattern, isRegex: true, caseSensitive: false, out var search, out _));
        Assert.False(search(pathological));
    }

    public void Dispose() => _file.Dispose();
}
