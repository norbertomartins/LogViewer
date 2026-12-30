using System.IO;
using System.Text.Json;
using LogViewer.App.Models;
using LogViewer.App.Services;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.Core.Redaction;
using LogViewer.Core.Structured;
using NSubstitute;
using Xunit.Abstractions;

namespace LogViewer.App.Tests.Services;

public sealed class RedactionTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempDirectoryFixture _tempDir = new();

    private static LogLineViewModel Line(long number, string text, StructuredLogEvent? structured = null) =>
        new(number, text, structured, null, false);

    private static LogLineViewModel StructuredLine() => Line(
        1,
        """{"@m":"login with hunter2","Password":"hunter2"}""",
        new StructuredLogEvent(null, "Information", null, "login with hunter2", "failed for hunter2",
            new Dictionary<string, string> { ["Password"] = "hunter2", ["User"] = "ana@x.com" }));

    [Fact]
    public void Formatters_RedactFieldValues_AndKeepTheJsonValid()
    {
        var lines = new[] { StructuredLine(), Line(2, "token=abc123 from 10.0.0.1") };
        var redactor = new Redactor(new RedactionSettings());

        var json = LogLineExportFormatter.ToJson(lines, redactor);
        var formatted = LogLineExportFormatter.ToFormattedText(lines, redactor);
        var plain = LogLineExportFormatter.ToPlainText(lines, redactor);

        using var document = JsonDocument.Parse(json);
        Assert.Equal("[SECRET-1]", document.RootElement[0].GetProperty("properties").GetProperty("Password").GetString());
        foreach (var text in new[] { json, formatted, plain })
        {
            Assert.DoesNotContain("hunter2", text);
            Assert.DoesNotContain("abc123", text);
            Assert.DoesNotContain("10.0.0.1", text);
        }

        Assert.Contains("login with [SECRET-1]", formatted);
        Assert.Contains("hunter2", LogLineExportFormatter.ToJson(lines));
    }

    [Fact]
    public async Task Copy_PutsTheRedactedText_AndSaysHowManyValuesWereHidden()
    {
        var settings = new RedactionSettings { Enabled = true };
        string? clipboard = null;
        string? status = null;
        var service = new RedactionService(() => settings, null, text => clipboard = text);

        await service.CopyAsync(r => LogLineExportFormatter.ToPlainText([Line(1, "pwd=hunter2")], r), 1, "Copied", s => status = s);

        Assert.Equal("pwd=[SECRET-1]", clipboard);
        Assert.Equal("Copied — 1 sensitive value(s) hidden", status);

        // Settings are read live.
        settings.Enabled = false;
        await service.CopyAsync(r => LogLineExportFormatter.ToPlainText([Line(1, "pwd=hunter2")], r), 1, "Copied", s => status = s);
        Assert.Equal("pwd=hunter2", clipboard);
        Assert.Equal("Copied", status);
    }

    [Fact]
    public async Task InvalidRule_CopiesAndSavesNothing()
    {
        var settings = new RedactionSettings { Enabled = true, CustomRules = [new RedactionRule { Name = "bad", Pattern = "(", IsRegex = true }] };
        var dialogs = Substitute.For<IDialogService>();
        var copied = false;
        string? status = null;
        var service = new RedactionService(() => settings, dialogs, _ => copied = true);

        await service.CopyAsync(_ => "original", 1, "Copied", s => status = s);
        Assert.Contains("bad", status);
        await service.ExportLinesAsync("t", [Line(1, "x")], s => status = s);

        Assert.False(copied);
        Assert.Empty(dialogs.ReceivedCalls());
        Assert.Contains("bad", status);
    }

    [Fact]
    public async Task Export_PreviewsFirst_AndWritesExactlyWhatWasPreviewed()
    {
        var target = Path.Combine(_tempDir.DirectoryPath, "out.log");
        var dialogs = Substitute.For<IDialogService>();
        RedactionPreviewViewModel? preview = null;
        dialogs.ShowRedactionPreview(Arg.Do<RedactionPreviewViewModel>(p => preview = p)).Returns(true);
        dialogs.ShowSaveLogDialog(Arg.Any<string>()).Returns(target);
        var service = new RedactionService(() => new RedactionSettings { Enabled = true }, dialogs);

        await service.ExportLinesAsync("srv-10.1.2.3.log", [Line(1, "ana@x.com"), Line(2, "from 10.1.2.3")], _ => { });

        Assert.Equal(preview!.Content, File.ReadAllText(target));
        Assert.Equal(["[EMAIL-1]", "from [IP-1]"], preview.Lines);
        Assert.Contains("1 email(s), 1 IP(s)", preview.Summary);
        dialogs.Received().ShowSaveLogDialog(Arg.Is<string>(n => n.StartsWith("srv-[IP-1]") && !n.Contains("10.1.2.3")));
    }

    [Fact]
    public async Task CancellingThePreview_WritesNothing_AndWithRedactionOffThereIsNoPreview()
    {
        var settings = new RedactionSettings { Enabled = true };
        var dialogs = Substitute.For<IDialogService>();
        var target = Path.Combine(_tempDir.DirectoryPath, "out.log");
        dialogs.ShowSaveLogDialog(Arg.Any<string>()).Returns(target);
        var service = new RedactionService(() => settings, dialogs);

        await service.ExportLinesAsync("t", [Line(1, "ana@x.com")], _ => { });
        Assert.False(File.Exists(target));
        dialogs.DidNotReceive().ShowSaveLogDialog(Arg.Any<string>());

        settings.Enabled = false;
        dialogs.ClearReceivedCalls();
        await service.ExportLinesAsync("t", [Line(1, "ana@x.com")], _ => { });
        Assert.Equal("ana@x.com", File.ReadAllText(target));
        dialogs.DidNotReceive().ShowRedactionPreview(Arg.Any<RedactionPreviewViewModel>());
    }

    [Theory]
    [InlineData("report.md")]
    [InlineData("report.html")]
    public async Task IncidentReport_IsPreviewedAndRedacted(string fileName)
    {
        var target = Path.Combine(_tempDir.DirectoryPath, fileName);
        var dialogs = Substitute.For<IDialogService>();
        RedactionPreviewViewModel? preview = null;
        dialogs.ShowRedactionPreview(Arg.Do<RedactionPreviewViewModel>(p => preview = p)).Returns(true);
        dialogs.ShowSaveIncidentReportDialog(Arg.Any<string>()).Returns(target);
        var path = _tempDir.CreateFile("app.log", "INFO start\nERROR password=hunter_2 for ana@x.com\n");
        var (main, settings) = MainViewModelFactory.Create(dialogService: dialogs);
        settings.Redaction.Enabled = true;
        var doc = main.OpenPath(path);
        TestDispatcher.SpinUntil(() => doc.Lines.Count >= 2);
        doc.EnsureBookmarked(2);

        await main.ExportIncidentReportAsync(doc);

        var content = File.ReadAllText(target);
        Assert.DoesNotContain("hunter", content);
        Assert.DoesNotContain("ana@x.com", content);
        Assert.Contains("SECRET-1", content);
        Assert.DoesNotContain("hunter", preview!.Content);
        Assert.Contains("HTML", preview.Note);
        if (fileName.EndsWith(".md"))
        {
            Assert.Equal(preview.Content, content);
        }

        File.Delete(target);
        dialogs.ShowRedactionPreview(Arg.Any<RedactionPreviewViewModel>()).Returns(false);
        await main.ExportIncidentReportAsync(doc);
        Assert.False(File.Exists(target));
        main.Dispose();
    }

    [Fact]
    public void Editor_PreviewsTheSample_AndBlocksSavingAnInvalidEnabledRule()
    {
        var vm = new RedactionEditorViewModel(new RedactionSettings(), ["id=42 from 10.0.0.1"]);
        Assert.Equal("id=42 from [IP-1]", vm.SampleResult);

        vm.AddRuleCommand.Execute(null);
        Assert.False(vm.CanSave);
        vm.SelectedRule!.Name = "id";
        vm.SelectedRule.IsRegex = true;
        vm.SelectedRule.Pattern = @"id=(?<value>\d+)";
        Assert.True(vm.CanSave);
        Assert.Equal("id=[ID-1] from [IP-1]", vm.SampleResult);

        vm.SelectedRule.Pattern = "(";
        Assert.False(vm.CanSave);
        Assert.NotNull(vm.SelectedRule.Error);
        Assert.Equal(string.Empty, vm.SampleResult);
        vm.SelectedRule.IsEnabled = false;
        Assert.True(vm.CanSave);

        vm.HideIpAddresses = false;
        vm.Enabled = true;
        var saved = vm.ToSettings();
        Assert.True(saved.Enabled);
        Assert.False(saved.HideIpAddresses);
        Assert.Equal("(", Assert.Single(saved.CustomRules).Pattern);

        vm.RemoveRuleCommand.Execute(null);
        Assert.Empty(vm.Rules);
    }

    [Fact]
    public async Task FiftyThousandLines_AreRedactedInReasonableTime()
    {
        var lines = Enumerable.Range(1, 50_000).Select(i => Line(i,
            $"2026-12-30 12:34:56.789 [INF] request {i} user{i % 100}@example.com from 10.0.{i % 250}.7 token=abc{i % 500:D6} took 12 ms"))
            .ToList();
        var length = 0;
        var service = new RedactionService(() => new RedactionSettings { Enabled = true }, null, text => length = text.Length);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await service.CopyAsync(r => LogLineExportFormatter.ToPlainText(lines, r), lines.Count, null, _ => { });

        output.WriteLine($"50,000 lines redacted in {watch.ElapsedMilliseconds} ms");
        Assert.True(length > 0);
    }

    [Fact]
    public async Task FiftyThousandStructuredLines_AreRedactedInReasonableTime()
    {
        var lines = Enumerable.Range(1, 50_000).Select(i => Line(i,
            $$"""{"@t":"2026-12-30T12:34:56Z","@m":"request {{i}} by user{{i % 100}}@example.com","Token":"abc{{i % 500:D8}}","Ip":"10.0.{{i % 250}}.7"}""",
            new StructuredLogEvent(DateTimeOffset.UnixEpoch, "Information", null, $"request {i} by user{i % 100}@example.com", null,
                new Dictionary<string, string> { ["Token"] = $"abc{i % 500:D8}", ["Ip"] = $"10.0.{i % 250}.7" })))
            .ToList();
        var service = new RedactionService(() => new RedactionSettings { Enabled = true }, null, _ => { });

        foreach (var (name, format) in new (string, Func<Redactor?, string>)[]
        {
            ("plain", r => LogLineExportFormatter.ToPlainText(lines, r)),
            ("JSON", r => LogLineExportFormatter.ToJson(lines, r)),
        })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await service.CopyAsync(format, lines.Count, null, _ => { });
            output.WriteLine($"50,000 structured lines ({name}) redacted in {watch.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public void Export_HidesASecretOfOneLine_InTheOthers()
    {
        var lines = new[] { Line(1, "connecting with s3cr3tValue"), Line(2, "password=s3cr3tValue") };

        var redactor = new Redactor(new RedactionSettings());

        Assert.DoesNotContain("s3cr3tValue", LogLineExportFormatter.ToPlainText(lines, redactor));
    }

    [Fact]
    public async Task LongText_IsRedactedInTheBackground_EvenInFewLines()
    {
        var statuses = new List<string?>();
        var service = new RedactionService(() => new RedactionSettings { Enabled = true }, null, _ => { });

        await service.CopyAsync(_ => "x", 1, null, statuses.Add, textSize: RedactionService.BackgroundTextSize + 1);

        Assert.Contains("Hiding sensitive data…", statuses);
    }

    [Fact]
    public void GridRowCopy_NumbersAcrossRows_AndExceptionSelectionKnowsTheEventSecrets()
    {
        var path = _tempDir.CreateFile("e.clef",
            """{"@t":"2026-09-23T10:00:00Z","@l":"Error","@m":"boom swordfish","@x":"System.Exception: swordfish\n   at A.B()","Password":"swordfish","User":"ana@x.com"}""" + "\n" +
            """{"@t":"2026-09-23T10:00:01Z","@m":"hi","User":"bob@x.com"}""" + "\n");
        var (main, settings) = MainViewModelFactory.Create();
        settings.Redaction.Enabled = true;
        var doc = main.OpenPath(path);
        TestDispatcher.SpinUntil(() => doc.Lines.Count >= 2);
        using var grid = new StructuredGridViewModel(doc);
        TestDispatcher.SpinUntil(() => grid.Rows.Count == 2);
        var column = new System.Windows.Controls.DataGridTextColumn { SortMemberPath = "User" };

        grid.BeginRowCopy(grid.Rows);
        var copied = grid.Rows.Select(row =>
        {
            // The grid's event args have no public constructor.
            var constructor = typeof(System.Windows.Controls.DataGridRowClipboardEventArgs)
                .GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)[0];
            var args = (System.Windows.Controls.DataGridRowClipboardEventArgs)constructor.Invoke(
                [row, .. constructor.GetParameters().Skip(1).Select(p => Activator.CreateInstance(p.ParameterType))]);
            args.ClipboardRowContent.Add(new(row, column, row.Event.Properties["User"]));
            grid.RedactRowCopy(args);
            return (string)args.ClipboardRowContent[0].Content;
        }).ToList();

        Assert.Equal(["[EMAIL-1]", "[EMAIL-2]"], copied);

        using var exceptions = new ExceptionGroupsViewModel(doc);
        TestDispatcher.SpinUntil(() => exceptions.Groups.Count == 1);
        exceptions.SelectedGroup = exceptions.Groups[0];
        Assert.Equal("swordfish", exceptions.CopyContext!.Properties["Password"]);
        main.Dispose();
    }

    public void Dispose() => _tempDir.Dispose();
}
