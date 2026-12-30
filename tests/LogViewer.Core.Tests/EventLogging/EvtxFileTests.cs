using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Search;
using LogViewer.Core.Structured;
using LogViewer.Core.Tailing;
using LogViewer.Core.Tests.TestUtilities;

namespace LogViewer.Core.Tests.EventLogging;

/// <summary>Exercises <c>.evtx</c> reading against files exported from the real Application channel.</summary>
[SupportedOSPlatform("windows")]
public sealed class EvtxFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("LogViewerEvtx_").FullName;

    [Fact]
    public async Task Source_DeliversEveryRecord_OldestFirst()
    {
        var path = EvtxFixture.Export(_directory);
        var expected = ReadDirectly(path);
        Assert.NotEmpty(expected);

        var (lines, errors) = await ReadAll(new EvtxFileSource(path, capacity: 10_000, batchSize: 7));

        Assert.Empty(errors);
        Assert.Equal(expected, lines.Select(l => l.Text));
        Assert.Equal(Enumerable.Range(1, expected.Count).Select(i => (long)i), lines.Select(l => l.LineNumber));
    }

    [Fact]
    public async Task Source_SmallCapacity_DeliversNewestRecords_WithAbsoluteNumbers()
    {
        var path = EvtxFixture.Export(_directory);
        var expected = ReadDirectly(path);
        Assert.True(expected.Count > 7);

        var (lines, errors) = await ReadAll(new EvtxFileSource(path, capacity: 7));

        Assert.Empty(errors);
        Assert.Equal(expected.TakeLast(7), lines.Select(l => l.Text));
        Assert.Equal(Enumerable.Range(expected.Count - 6, 7).Select(i => (long)i), lines.Select(l => l.LineNumber));
    }

    [Fact]
    public async Task Search_LineNumbersMatchTheSource()
    {
        var path = EvtxFixture.Export(_directory);
        var (lines, _) = await ReadAll(new EvtxFileSource(path, capacity: 10_000));

        var results = await Search(path, ".");
        Assert.Equal(lines.Select(l => (l.LineNumber, l.Text)), results.Select(r => (r.LineNumber, r.Text)));

        // With a filter rule that rejects most records, numbers still count every record.
        var target = lines[^1];
        var rule = EventLogFilterRule.CreateDefault("last", System.Text.RegularExpressions.Regex.Escape(target.Text));
        var filtered = await Search(path, ".", rule);
        Assert.Contains(filtered, r => r.LineNumber == target.LineNumber);
    }

    [Fact]
    public async Task Search_UnreadableFile_ThrowsIOException()
    {
        var path = Corrupt();

        var ex = await Assert.ThrowsAsync<IOException>(() => Search(path, "a"));

        Assert.Contains(path, ex.Message);
    }

    [Fact]
    public async Task Source_CorruptFile_RaisesErrorNamingIt()
    {
        var path = Corrupt();

        var (lines, errors) = await ReadAll(new EvtxFileSource(path, capacity: 100));

        Assert.Empty(lines);
        Assert.Contains(path, Assert.Single(errors).Message);
    }

    [Fact]
    public async Task Source_MissingFile_RaisesError()
    {
        var path = Path.Combine(_directory, "missing.evtx");

        var (lines, errors) = await ReadAll(new EvtxFileSource(path, capacity: 100));

        Assert.Empty(lines);
        Assert.Contains(path, Assert.IsType<IOException>(Assert.Single(errors)).Message);
    }

    [Fact]
    public async Task Source_Stop_RaisesNothingMore_AndRestartDoesNotRepeatLines()
    {
        var path = EvtxFixture.Export(_directory);
        var total = ReadDirectly(path).Count;
        Assert.True(total > 5);

        using var source = new EvtxFileSource(path, capacity: 10_000, batchSize: 5);
        var numbers = new List<long>();
        var batches = 0;
        var stopAfterFirst = true;
        source.LinesRead += (_, e) =>
        {
            batches++;
            numbers.AddRange(e.Lines.Select(l => l.LineNumber));
            if (stopAfterFirst)
            {
                source.Stop();
            }
        };

        source.Start();
        await source.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, batches);

        stopAfterFirst = false;
        source.Start();
        await source.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(Enumerable.Range(1, total).Select(i => (long)i), numbers);
    }

    [Fact]
    public async Task Source_RestartAfterCompletion_RaisesNothing()
    {
        var path = EvtxFixture.Export(_directory, records: 5);
        using var source = new EvtxFileSource(path, capacity: 100);
        var lines = 0;
        var errors = new List<Exception>();
        source.LinesRead += (_, e) => lines += e.Lines.Count;
        source.Error += (_, e) => errors.Add(e.Exception);
        source.Start();
        await source.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        var delivered = lines;
        Assert.True(delivered > 0);

        source.Stop();
        source.Start();
        await source.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(errors);
        Assert.Equal(delivered, lines);
    }

    [Fact]
    public void IsExactCount_RejectsCountsThatAreTooHighOrTooLow()
    {
        var path = EvtxFixture.Export(_directory);
        var count = ReadDirectly(path).Count;

        Assert.True(EvtxFile.IsExactCount(path, count));
        Assert.False(EvtxFile.IsExactCount(path, count - 1));
        Assert.False(EvtxFile.IsExactCount(path, count + 1));
        Assert.False(EvtxFile.IsExactCount(path, count + 100));
    }

    [Fact]
    public async Task Source_AfterDispose_DoesNotStart()
    {
        var source = new EvtxFileSource(Path.Combine(_directory, "missing.evtx"), capacity: 100);
        var raised = false;
        source.Error += (_, _) => raised = true;

        source.Dispose();
        source.Start();
        await source.Completion;

        Assert.False(raised);
    }

    [Fact]
    public void IsEvtx_RecognisesSignatureOrExtension()
    {
        var exported = EvtxFixture.Export(_directory, records: 3);
        var renamed = Path.Combine(_directory, "renamed.log");
        File.Copy(exported, renamed);
        var text = Path.Combine(_directory, "text.log");
        File.WriteAllText(text, "ElfFile but not really\n");
        var locked = Corrupt("locked.evtx");
        using var handle = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.True(EvtxFile.IsEvtx(exported));
        Assert.True(EvtxFile.IsEvtx(renamed));
        Assert.True(EvtxFile.IsEvtx(locked));
        Assert.True(EvtxFile.IsEvtx(Path.Combine(_directory, "Missing.EVTX")));
        Assert.False(EvtxFile.IsEvtx(text));
        Assert.False(EvtxFile.IsEvtx(Path.Combine(_directory, "missing.log")));
        Assert.False(EvtxFile.IsEvtx(_directory));
        Assert.False(EvtxFile.IsEvtx(string.Empty));
    }

    [Theory]
    [InlineData(1, "Critical")]
    [InlineData(2, "Error")]
    [InlineData(3, "Warning")]
    [InlineData(4, "Information")]
    [InlineData(0, "Information")]
    [InlineData(5, "Verbose")]
    public void LevelName_WithoutDisplayName_MapsToNamesTheAppRecognises(int level, string expected)
    {
        var name = EventRecordFormatter.LevelName(null, (byte)level);

        Assert.Equal(expected, name);
        Assert.NotNull(LogLevelNormalizer.GuessSeverityFromLine($"2026-01-01 00:00:00 [{name}] p: m"));
    }

    [Fact]
    public void DescribeWithoutMessage_ShowsIdAndValuesOnOneLine()
    {
        var text = EventRecordFormatter.DescribeWithoutMessage(1000, ["a\r\nb", 5, new byte[] { 1, 255 }, new byte[40], null]);

        Assert.Equal(
            "(no description available) Event ID 1000: a b, 5, 0x01FF, 0x00000000000000000000000000000000… (40 bytes), ",
            text);
        Assert.Equal("(no description available) Event ID 7", EventRecordFormatter.DescribeWithoutMessage(7, []));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup — a lingering handle shouldn't fail the test run.
        }
    }

    private string Corrupt(string name = "corrupt.evtx")
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, "this is not an event log");
        return path;
    }

    private static List<string> ReadDirectly(string path)
    {
        using var reader = new EventLogReader(new EventLogQuery(path, PathType.FilePath));
        var texts = new List<string>();
        while (reader.ReadEvent() is { } record)
        {
            using (record)
            {
                texts.Add(EventRecordFormatter.Format(record)!);
            }
        }

        return texts;
    }

    private static async Task<(List<TailLine> Lines, List<Exception> Errors)> ReadAll(EvtxFileSource source)
    {
        using (source)
        {
            var lines = new List<TailLine>();
            var errors = new List<Exception>();
            source.LinesRead += (_, e) => lines.AddRange(e.Lines);
            source.Error += (_, e) => errors.Add(e.Exception);
            source.Start();
            await source.Completion.WaitAsync(TimeSpan.FromSeconds(30));
            return (lines, errors);
        }
    }

    private static async Task<List<SearchResult>> Search(string path, string pattern, params EventLogFilterRule[] filters)
    {
        var results = new List<SearchResult>();
        await foreach (var result in new EventLogSearchService().SearchFileAsync(path, filters, pattern, true, false, CancellationToken.None))
        {
            results.Add(result);
        }

        return results;
    }
}
