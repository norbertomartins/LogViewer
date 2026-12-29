using LogViewer.Core.Analysis;
using LogViewer.Core.BlockDiff;
using LogViewer.Core.Configuration;
using LogViewer.Core.Documents;
using LogViewer.Core.Search;
using LogViewer.Mcp.Tests.TestUtilities;
using LogViewer.Mcp.Tools;
using ModelContextProtocol;

namespace LogViewer.Mcp.Tests.Tools;

public sealed class OpenFileGuardTests
{
    private sealed class Catalog(params OpenDocumentInfo[] documents) : IOpenDocumentCatalog
    {
        public IReadOnlyList<OpenDocumentInfo> GetOpenDocuments() => documents;
    }

    private sealed class UnusedWriter : IDocumentAnnotationWriter
    {
        public string? AddBookmark(string sourcePath, long lineNumber) => throw new InvalidOperationException("Wrote.");

        public string? AddNote(string sourcePath, long lineNumber, string lineText, string note) => throw new InvalidOperationException("Wrote.");
    }

    public static TheoryData<string> PathTakingCalls => new(Calls.Keys);

    private static readonly Dictionary<string, Func<IOpenDocumentCatalog, string, string, Task>> Calls = CreateCalls();

    private static Dictionary<string, Func<IOpenDocumentCatalog, string, string, Task>> CreateCalls()
    {
        var none = CancellationToken.None;
        var scan = new FileBlockScanService();
        LogDiscoveryTools Discovery(IOpenDocumentCatalog c) => new(c, new FileLineWindowReader());
        LogSearchTools Search(IOpenDocumentCatalog c) => new(c, new FileFullTextSearchService(), new FileLineWindowReader());
        LogPatternTools Patterns(IOpenDocumentCatalog c) => new(c, new FilePatternFrequencyAnalyzer());
        LogBlockTools Blocks(IOpenDocumentCatalog c) => new(c, scan, new SimilarBlockFinder(scan));
        LogNavigationTools Navigation(IOpenDocumentCatalog c) => new(c);
        LogAnnotationWriteTools Writes(IOpenDocumentCatalog c) => new(c, new UnusedWriter());

        // (catalog, the path under test, a path that is open)
        return new()
        {
            ["describe_source"] = (c, p, _) => Discovery(c).DescribeSource(p, none),
            ["list_structured_properties"] = (c, p, _) => Discovery(c).ListStructuredProperties(p, 0, none),
            ["search"] = (c, p, _) => Search(c).Search(p, "a", false, false, null, 10, none),
            ["get_line_context"] = (c, p, _) => Search(c).GetLineContext(p, 1, 0, 0, none),
            ["pattern_occurrences"] = (c, p, _) => Search(c).PatternOccurrences(p, "a", 10, none),
            ["top_patterns"] = (c, p, _) => Patterns(c).TopPatterns(p, null, 10, none),
            ["top_error_sources"] = (c, p, _) => Patterns(c).TopErrorSources(p, null, null, 10, none),
            ["top_property_values"] = (c, p, _) => Patterns(c).TopPropertyValues(p, "a", null, 10, none),
            ["scan_blocks"] = (c, p, _) => Blocks(c).ScanBlocks(p, "proximity", null, null, null, 10, none),
            ["similar_blocks_anchor"] = (c, p, open) => Blocks(c).FindSimilarBlocks(p, 1, open, "proximity", null, null, null, 5, none),
            ["similar_blocks_target"] = (c, p, open) => Blocks(c).FindSimilarBlocks(open, 1, p, "proximity", null, null, null, 5, none),
            ["exception_groups"] = (c, p, _) => new LogExceptionTools(c).ExceptionGroups(p, 10, none),
            ["new_lines_since"] = (c, p, _) => Navigation(c).GetNewLinesSince(p, 0, 10, none),
            ["query_time_range"] = (c, p, _) => Navigation(c).QueryTimeRange(p, "10:00", null, 10, none),
            ["add_bookmark"] = (c, p, _) => Writes(c).AddBookmark(p, 1, none),
            ["add_note"] = (c, p, _) => Writes(c).AddNote(p, 1, "x", none),
        };
    }

    [Theory]
    [MemberData(nameof(PathTakingCalls))]
    public async Task PathTakingTools_RefuseAFileThatIsNotOpen(string tool)
    {
        using var open = new TempFileFixture("open.log");
        using var closed = new TempFileFixture("closed.log");
        open.WriteAllText("a\n");
        closed.WriteAllText("secret\n");

        var error = await Assert.ThrowsAsync<McpException>(() => Calls[tool](new OpenFiles(open.FilePath), closed.FilePath, open.FilePath));

        Assert.Contains("not a file open in LogViewer", error.Message);
        Assert.Contains("logs_list_open_documents", error.Message);
    }

    [Fact]
    public void Require_AcceptsAnOpenFileWithDifferentCasing_AndReturnsTheOpenSpelling()
    {
        using var fixture = new TempFileFixture();

        var path = OpenFileGuard.Require(new OpenFiles(fixture.FilePath), fixture.FilePath.ToUpperInvariant());

        Assert.Equal(fixture.FilePath, path);
    }

    [Fact]
    public void Require_AcceptsTheComponentFilesOfAMergedView()
    {
        using var first = new TempFileFixture("a.log");
        using var second = new TempFileFixture("b.log");
        var catalog = new Catalog(new OpenDocumentInfo(
            "merged:key", null, "merged", TailSourceKind.MergedFiles, true, false, MergedFilePaths: [first.FilePath, second.FilePath]));

        Assert.Equal(second.FilePath, OpenFileGuard.Require(catalog, second.FilePath));
    }

    [Fact]
    public void Require_RefusesSiblings_Relative_Unc_Invalid_AndNonFileSources()
    {
        using var fixture = new TempFileFixture();
        var sibling = Path.Combine(Path.GetDirectoryName(fixture.FilePath)!, "other.log");
        var processSource = Path.Combine(Path.GetDirectoryName(fixture.FilePath)!, "tool.exe");
        var catalog = new Catalog(
            new OpenDocumentInfo(fixture.FilePath, fixture.FilePath, "t", TailSourceKind.File, true, false),
            new OpenDocumentInfo(processSource, null, "p", TailSourceKind.Process, false, false),
            new OpenDocumentInfo(@"\\server\share\a.log", @"\\server\share\a.log", "u", TailSourceKind.File, false, false));

        foreach (var path in new[] { sibling, processSource, "test.log", "", @"\\server\share\b.log", "//other/share/a.log", @"\\server\share\x\..\a.log", "C:\\a\0.log" })
        {
            Assert.Throws<McpException>(() => OpenFileGuard.Require(catalog, path));
        }
    }

    [Theory]
    [InlineData(@"\\server\share\a.log")]
    [InlineData(@"\\SERVER\share\A.log")]
    [InlineData("//server/share/a.log")]
    public void Require_AllowsAnOpenFileOnANetworkShare(string path)
    {
        const string open = @"\\server\share\a.log";
        var catalog = new OpenFiles(open);

        Assert.Equal(open, OpenFileGuard.Require(catalog, path));
    }
}
