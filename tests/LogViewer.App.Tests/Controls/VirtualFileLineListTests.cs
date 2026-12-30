using System.IO;
using LogViewer.App.Controls;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.Core.Indexing;
using LogViewer.Core.Search;

namespace LogViewer.App.Tests.Controls;

public sealed class VirtualFileLineListTests : IDisposable
{
    private readonly TempDirectoryFixture _tempDir = new();

    private static string Rows(int count) => string.Concat(Enumerable.Range(1, count).Select(i => $"l{i}\n"));

    private static FilteredLineIndex ExcludeDebug(FileLineIndex index)
    {
        Assert.True(new LineFilterSpec("DEBUG", Exclude: true).TryCreateFactory(out var create, out _));
        var filter = new FilteredLineIndex(index, create);
        filter.Update();
        return filter;
    }

    // Exactly one full page whose last row is the line still being written.
    [Theory]
    [InlineData(64, "x", "y\n", "xy", 64)]
    [InlineData(64, "DEB", "UG\nnew\n", "new", 65)]
    public async Task FilteredFullPage_IsReadAgain_WhenItsUnterminatedLastLineIsCompleted(
        int pageLines, string partial, string rest, string expectedText, long expectedLine)
    {
        var path = _tempDir.CreateFile("a.log", Rows(pageLines - 1) + partial);
        var index = new FileLineIndex(path);
        await index.UpdateAsync();
        var filter = ExcludeDebug(index);
        var list = new VirtualFileLineList(index, _ => null) { Filter = filter };
        Assert.Equal(partial, list[pageLines - 1].Text);

        File.AppendAllText(path, rest);
        await index.UpdateAsync();
        filter.Update();
        list.Refresh();

        Assert.Equal(expectedLine, list[pageLines - 1].LineNumber);
        Assert.Equal(expectedText, list[pageLines - 1].Text);
        Assert.Equal(pageLines - 1, list.IndexOf(list[pageLines - 1]));
    }

    [Fact]
    public async Task UnfilteredFullPage_IsReadAgain_WhenItsUnterminatedLastLineIsCompleted()
    {
        var path = _tempDir.CreateFile("b.log", Rows(255) + "x");
        var index = new FileLineIndex(path);
        await index.UpdateAsync();
        var list = new VirtualFileLineList(index, _ => null);
        list.Refresh();
        Assert.Equal("x", list[255].Text);

        File.AppendAllText(path, "y\nmore\n");
        await index.UpdateAsync();
        list.Refresh();

        Assert.Equal("xy", list[255].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadablePage_GivesPlaceholders_AndIsNotCached(bool filtered)
    {
        var path = _tempDir.CreateFile("c.log", Rows(100));
        var index = new FileLineIndex(path);
        await index.UpdateAsync();
        var list = new VirtualFileLineList(index, _ => null);
        if (filtered)
        {
            list.Filter = ExcludeDebug(index);
        }
        else
        {
            list.Refresh();
        }

        File.Move(path, path + ".away");

        Assert.Equal(string.Empty, list[10].Text);
        Assert.Equal(11, list[10].LineNumber);

        File.Move(path + ".away", path);

        Assert.Equal("l11", list[10].Text);
    }

    public void Dispose() => _tempDir.Dispose();
}
