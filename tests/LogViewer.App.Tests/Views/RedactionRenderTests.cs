using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LogViewer.App.Services;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.App.Views.Dialogs;
using LogViewer.Core.Redaction;
using LogViewer.Core.Structured;

namespace LogViewer.App.Tests.Views;

[Collection(WpfApplicationCollection.Name)]
public sealed class RedactionRenderTests
{
    [Fact]
    public void Preview_Virtualises_AndShowsTheSummary() => OffscreenWpf.RunStaWithTemporaryApplication(() =>
    {
        OffscreenWpf.LoadAppResources();
        OffscreenWpf.ApplyDarkTheme();
        var content = string.Join('\n', Enumerable.Range(1, 20_000).Select(i => $"line {i} [SECRET-1]"));
        var vm = new RedactionPreviewViewModel(content, new RedactionSummary(1, 2, 0, 0, 0));

        var host = Render(new RedactionPreviewView(), vm, "RedactionPreview");

        Assert.InRange(OffscreenWpf.Descendants(host).OfType<ListBoxItem>().Count(), 1, 200);
        Assert.Contains(OffscreenWpf.Descendants(host).OfType<TextBlock>(), t => t.Text == vm.Summary);
    });

    [Fact]
    public void Editor_Loads_AndShowsTheRedactedSample() => OffscreenWpf.RunStaWithTemporaryApplication(() =>
    {
        OffscreenWpf.LoadAppResources();
        OffscreenWpf.ApplyDarkTheme();
        var vm = new RedactionEditorViewModel(
            new RedactionSettings { CustomRules = [new RedactionRule { Name = "id", Pattern = "42" }] }, ["mail ana@x.com id 42"]);

        var host = Render(new RedactionEditorView(), vm, "RedactionEditor");

        Assert.Contains(OffscreenWpf.Descendants(host).OfType<TextBox>(), t => t.Text == "mail [EMAIL-1] id [ID-1]");
    });

    /// <summary>The native copy of a read-only box finds its host through the binding and copies the redacted text.</summary>
    [Fact]
    public void NativeCopy_OfAReadOnlyBox_IsRedacted() => OffscreenWpf.RunStaWithTemporaryApplication(() =>
    {
        string? clipboard = null;
        var host = new Host(new RedactionService(() => new RedactionSettings { Enabled = true }, null, t => clipboard = t));
        var structured = new StructuredLogEvent(
            null, null, null, "m", null, new Dictionary<string, string> { ["Password"] = "swordfish" });
        var box = new TextBox { Text = "password=hunter2 and swordfish", IsReadOnly = true, DataContext = structured };
        RedactedCopy.SetHost(box, host);
        RedactedCopy.SetIsEnabled(box, true);
        box.Select(9, 7);
        var data = new DataObject(DataFormats.UnicodeText, "hunter2");
        var args = new DataObjectCopyingEventArgs(data, isDragDrop: false) { RoutedEvent = DataObject.CopyingEvent };

        box.RaiseEvent(args);

        Assert.True(args.CommandCancelled);
        Assert.Equal("[SECRET-1]", clipboard);
        Assert.Contains("1", host.StatusMessage);

        box.Select(21, 9); // a value only the event's properties reveal as secret
        box.RaiseEvent(new DataObjectCopyingEventArgs(data, isDragDrop: false) { RoutedEvent = DataObject.CopyingEvent });
        Assert.Equal("[SECRET-1]", clipboard);
    });

    [Fact]
    public void Cut_AndDrag_OfASampleBox_NeverCarryTheRawText() => OffscreenWpf.RunStaWithTemporaryApplication(() =>
    {
        string? clipboard = null;
        var host = new Host(new RedactionService(() => new RedactionSettings { Enabled = true }, null, t => clipboard = t));
        var box = new TextBox { Text = "password=hunter2" };
        RedactedCopy.SetHost(box, host);
        RedactedCopy.SetIsEnabled(box, true);
        box.SelectAll();

        var drag = new DataObjectCopyingEventArgs(new DataObject(DataFormats.UnicodeText, box.Text), isDragDrop: true)
        {
            RoutedEvent = DataObject.CopyingEvent,
        };
        box.RaiseEvent(drag);
        Assert.True(drag.CommandCancelled);
        Assert.Null(clipboard);

        ApplicationCommands.Cut.Execute(null, box);
        Assert.Equal("password=[SECRET-1]", clipboard);
        Assert.Equal(string.Empty, box.Text);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SampleBoxes_OfTheEditors_AreCovered(bool redactionEditor) => OffscreenWpf.RunStaWithTemporaryApplication(() =>
    {
        OffscreenWpf.LoadAppResources();
        var service = new RedactionService(() => new RedactionSettings { Enabled = true }, null, _ => { });
        object vm = redactionEditor
            ? new RedactionEditorViewModel(new RedactionSettings { Enabled = true }, ["sample"])
            : new CustomFormatsEditorViewModel([], ["sample"], service);
        Window window = redactionEditor ? new RedactionEditorView() : new CustomFormatsEditorView();

        var host = Render(window, vm, "SampleBoxes");

        var box = OffscreenWpf.Descendants(host).OfType<TextBox>().Single(t => t.Text == "sample" && !t.IsReadOnly);
        Assert.True(RedactedCopy.GetIsEnabled(box));
        Assert.Same(vm, RedactedCopy.GetHost(box));
    });

    private static Border Render(Window window, object viewModel, string name)
    {
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        content.DataContext = viewModel;
        var host = new Border { Child = content, Background = Brushes.Black };
        host.Resources.MergedDictionaries.Add(window.Resources);
        var size = new Size(window.Width - 16, window.Height - 40);
        host.Measure(size);
        host.Arrange(new Rect(size));
        host.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);
        OffscreenWpf.SaveIfRequested(bitmap, name);
        return host;
    }

    private sealed class Host(RedactionService redaction) : IRedactedCopyHost
    {
        public RedactionService Redaction => redaction;

        public string? StatusMessage { get; set; }
    }
}
