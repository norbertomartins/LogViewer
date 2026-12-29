using System.Text;
using LogViewer.Core.Analysis;
using LogViewer.Core.Indexing;
using LogViewer.Core.Search;
using LogViewer.Core.Structured;
using LogViewer.Core.Tailing;
using LogViewer.Core.Tests.TestUtilities;

namespace LogViewer.Core.Tests.Tailing;

/// <summary>The one-shot readers must see a last line that has no newline, numbered as FileLineIndex numbers it.</summary>
public sealed class UnterminatedLastLineTests
{
    [Theory]
    [InlineData("x one\nx two\nx three", "x one|x two|x three")]
    [InlineData("x one\nx two\n", "x one|x two")]
    [InlineData("x one\r\nx two\r\n", "x one|x two")]
    [InlineData("x one\r\nx two\r", "x one|x two")]
    [InlineData("x only", "x only")]
    [InlineData("x olá\nx 日本語 🎉", "x olá|x 日本語 🎉")]
    public async Task OneShotReaders_SeeTheSameLinesAsTheLineIndex(string content, string expected)
    {
        using var fixture = new TempFileFixture();
        File.WriteAllBytes(fixture.FilePath, Encoding.UTF8.GetBytes(content));
        var lines = expected.Split('|');

        var index = new FileLineIndex(fixture.FilePath);
        await index.UpdateAsync();
        Assert.Equal(lines, index.ReadLines(1, 100).Select(l => l.Text));

        var found = new List<SearchResult>();
        await foreach (var result in new FileFullTextSearchService().SearchAsync(fixture.FilePath, "x", false, false, null, CancellationToken.None))
        {
            found.Add(result);
        }

        Assert.Equal(lines, found.Select(r => r.Text));
        Assert.Equal(Enumerable.Range(1, lines.Length).Select(i => (long)i), found.Select(r => r.LineNumber));

        var window = await new FileLineWindowReader().ReadAsync(fixture.FilePath, lines.Length, 100, 100, CancellationToken.None);
        Assert.False(window.LineNumberOutOfRange);
        Assert.Equal(lines, window.Lines.Select(l => l.Text));

        var past = await new FileLineWindowReader().ReadAsync(fixture.FilePath, lines.Length + 1, 0, 0, CancellationToken.None);
        Assert.True(past.LineNumberOutOfRange);

        var events = new List<long>();
        await foreach (var (lineNumber, _) in StructuredFileReader.ReadAsync(fixture.FilePath, CancellationToken.None))
        {
            events.Add(lineNumber);
        }

        Assert.Equal(found.Select(r => r.LineNumber), events);
    }

    [Fact]
    public async Task LineWindow_ThatStopsEarly_DoesNotTakeThePartialTextOfALaterChunk()
    {
        using var fixture = new TempFileFixture();
        fixture.WriteAllText(string.Concat(Enumerable.Range(1, 20_000).Select(i => $"line {i}\n")));

        var window = await new FileLineWindowReader().ReadAsync(fixture.FilePath, 2, 1, 1, CancellationToken.None);

        Assert.Equal(["line 1", "line 2", "line 3"], window.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task ExceptionGroups_IncludeAFrameOnTheUnterminatedLastLine()
    {
        using var fixture = new TempFileFixture();
        fixture.WriteAllText("System.IO.IOException: disk\n   at Io.Write()");

        var group = Assert.Single(await ExceptionGrouper.GroupFileAsync(fixture.FilePath));

        Assert.Equal("Io.Write()", group.TopFrame);
    }

    [Fact]
    public void FormatSniffing_CountsAnUnterminatedLastLine()
    {
        using var fixture = new TempFileFixture();
        fixture.WriteAllText(string.Join('\n', Enumerable.Range(1, 3).Select(i => $"{{\"@t\":\"2026-01-01T00:00:0{i}Z\",\"@m\":\"m\"}}")));

        Assert.Equal("serilog", LogLineParsers.DetectFile(fixture.FilePath));
        Assert.True(SerilogFormatDetector.SniffFile(fixture.FilePath));
    }

    [Fact]
    public void Flush_ResetsTheSplitter()
    {
        var splitter = new LineSplitter(Encoding.UTF8);
        splitter.Append("tail"u8);

        Assert.Equal("tail", splitter.Flush());
        Assert.Null(splitter.Flush());
        Assert.Equal(["next"], splitter.Append("next\n"u8));
    }

    [Fact]
    public void FormatDetection_IgnoresAHalfWrittenLastLine()
    {
        using var fixture = new TempFileFixture();
        var line = "{\"@t\":\"2026-01-01T00:00:00Z\",\"@mt\":\"hello\"}\n";
        fixture.WriteAllText(line + line + line + "{\"@t\":\"2026-01-");

        Assert.Equal("serilog", LogLineParsers.DetectFile(fixture.FilePath));
        Assert.True(SerilogFormatDetector.SniffFile(fixture.FilePath));

        fixture.WriteAllText(line + line + "{\"@t\":\"2026-01-");
        Assert.Equal("serilog", LogLineParsers.DetectFile(fixture.FilePath));
    }
}
