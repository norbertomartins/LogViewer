using System.IO;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.Core.Structured;
using LogViewer.Core.Theming;

namespace LogViewer.App.Tests.ViewModels;

/// <summary>The whole-file level filter keeps the same lines as the live document's.</summary>
[Collection(ParserRegistryCollection.Name)]
public sealed class FileBrowserLevelParityTests : IDisposable
{
    private readonly TempDirectoryFixture _tempDir = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LevelFilter_ShowsTheSameLinesAsTheLiveView(bool structured)
    {
        string[] lines =
        [
            """{"@t":"2026-01-01T00:00:00Z","@m":"an error in the text"}""",
            """{"@t":"2026-01-01T00:00:01Z","@l":"Warning","@m":"careful"}""",
            "   at Foo.Bar() in Foo.cs:line 1",
            """{"@t":"2026-01-01T00:00:02Z","@l":"Error","@m":"boom"}""",
            "System.InvalidOperationException: nope",
            "[ERR] plain text error",
            """{"@t":"2026-01-01T00:00:03Z","@l":"Debug","@m":"noise"}""",
        ];
        var path = _tempDir.CreateFile("p.log", string.Concat(lines.Select(l => l + "\n")));
        var (main, _) = MainViewModelFactory.Create(new Core.Configuration.AppSettings { RestorePreviousSessionOnStartup = false });
        var doc = main.OpenPath(path);
        TestDispatcher.SpinUntil(() => doc.Lines.Count == lines.Length);
        doc.IsStructuredView = structured;
        TestDispatcher.SpinUntil(() => doc.Lines.Count == lines.Length && (doc.Lines[1].Structured is not null) == structured);

        foreach (var level in new[] { "Information", "Warning", "Error" })
        {
            using var vm = new FileBrowserViewModel(path, "p.log", [], ThemeBaseMode.Light, 12, null, null, doc.StructuredFormatId, doc.IsStructuredView);
            await vm.InitializeAsync();
            vm.MinLevel = level;
            await vm.FilterTask;

            doc.MinLevel = level;
            var live = doc.Lines.Where(l => l.SeverityRank >= doc.MinLevelRank).Select(l => l.LineNumber).ToArray();

            Assert.NotEmpty(live);
            Assert.Equal(live, Enumerable.Range(0, vm.Lines.Count).Select(i => vm.Lines[i].LineNumber).ToArray());
        }

        main.Dispose();
    }

    [Fact]
    public async Task LevelFilter_WithJoinedContinuationLines_ShowsTheSameLinesAsTheLiveView()
    {
        var format = new CustomLogFormat
        {
            Id = CustomLogFormat.IdPrefix + "parity",
            Name = "Parity",
            Pattern = @"^PAR (?<level>INFO|WARN|ERROR) (?<message>.*)$",
            JoinContinuationLines = true,
        };
        string[] lines =
        [
            "PAR INFO start",
            "   an indented note mentioning an error",
            "PAR ERROR boom",
            "System.InvalidOperationException: nope",
            "   at Foo.Bar() in Foo.cs:line 1",
            "",
            "   at Foo.Baz() in Foo.cs:line 2",
            "PAR WARN careful",
            "caused by something fatal",
            "PAR INFO done",
            "trailing text",
        ];
        var path = _tempDir.CreateFile("c.log", string.Concat(lines.Select(l => l + "\n")));
        var settings = new Core.Configuration.AppSettings { RestorePreviousSessionOnStartup = false, CustomLogFormats = [format] };
        var (main, _) = MainViewModelFactory.Create(settings);
        try
        {
            var doc = main.OpenPath(path);
            TestDispatcher.SpinUntil(() => doc.Lines.Count == lines.Length);
            doc.StructuredFormatId = format.Id;
            doc.IsStructuredView = true;
            TestDispatcher.SpinUntil(() => doc.Lines.Count == lines.Length && doc.Lines[4].ContinuationOf == 3);
            Assert.Equal(3, doc.Lines[4].ContinuationOf);

            foreach (var level in new[] { "Information", "Warning", "Error" })
            {
                using var vm = new FileBrowserViewModel(path, "c.log", [], ThemeBaseMode.Light, 12, null, null, doc.StructuredFormatId, doc.IsStructuredView);
                await vm.InitializeAsync();
                vm.MinLevel = level;
                await vm.FilterTask;

                doc.MinLevel = level;
                var live = doc.Lines.Where(l => l.SeverityRank >= doc.MinLevelRank).Select(l => l.LineNumber).ToArray();

                Assert.Contains(5L, live); // a stack frame, there only through its entry's level
                Assert.Equal(live, Enumerable.Range(0, vm.Lines.Count).Select(i => vm.Lines[i].LineNumber).ToArray());
            }
        }
        finally
        {
            main.Dispose();
            LogLineParsers.SetCustomFormats([]);
        }
    }

    public void Dispose() => _tempDir.Dispose();
}
