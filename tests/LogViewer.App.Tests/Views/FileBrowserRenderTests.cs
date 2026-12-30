using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LogViewer.App.Localization;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.App.Views.Dialogs;
using LogViewer.Core.Theming;

namespace LogViewer.App.Tests.Views;

[Collection(WpfApplicationCollection.Name)]
public sealed class FileBrowserRenderTests : IDisposable
{
    private readonly TempDirectoryFixture _tempDir = new();

    /// <summary>A ToolBar silently moves what doesn't fit into its overflow popup, so check every row fits the
    /// window's design width while showing everything it can.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pt-PT")]
    public void Toolbars_FitTheDefaultWidth(string culture) => OffscreenWpf.RunStaWithTemporaryApplication(() =>
    {
        var defaultCulture = CultureInfo.DefaultThreadCurrentUICulture;
        Loc.Initialize(culture); // before the view is built: its strings are resolved as the XAML loads
        try
        {
            AssertNoOverflow(culture);
        }
        finally
        {
            Loc.Initialize("en");
            CultureInfo.DefaultThreadCurrentUICulture = defaultCulture;
        }
    });

    private void AssertNoOverflow(string culture)
    {
        OffscreenWpf.LoadAppResources();
        OffscreenWpf.ApplyDarkTheme();
        var path = _tempDir.CreateFile("r.log", "a\n");
        using var vm = new FileBrowserViewModel(path, "r.log", [], ThemeBaseMode.Dark, 12, null, null);
        var window = new FileBrowserView();
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        content.DataContext = vm;
        vm.FilterCountText = "99,999,999 of 100,000,000 lines";
        vm.ShowFilterProgress = true;
        vm.IsSearching = true; // shows the cancel button
        vm.MatchCountText = Loc.Format("Vm_Browser_MatchCount", 100_000_000L);

        var host = new Border { Child = content, Background = Brushes.Black };
        host.Resources.MergedDictionaries.Add(window.Resources);
        var size = new Size(window.Width - 16, window.Height - 40); // minus the window frame
        host.Measure(size);
        host.Arrange(new Rect(size));
        host.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);
        OffscreenWpf.SaveIfRequested(bitmap, "FileBrowser-" + culture);

        var toolBars = OffscreenWpf.Descendants(host).OfType<ToolBar>().ToList();
        Assert.Equal(3, toolBars.Count);
        Assert.Contains(OffscreenWpf.Descendants(host).OfType<TextBlock>(), block => block.Text == Loc.Get("Browser_Filter"));
        Assert.All(toolBars, bar => Assert.False(bar.HasOverflowItems, $"Toolbar {toolBars.IndexOf(bar) + 1} overflows ({culture})."));
    }

    public void Dispose() => _tempDir.Dispose();
}
