using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LogViewer.App.Localization;
using LogViewer.App.Services;
using LogViewer.App.Tests.TestUtilities;
using LogViewer.App.ViewModels;
using LogViewer.App.Views.Dialogs;
using LogViewer.Core.Search;
using NSubstitute;

namespace LogViewer.App.Tests.Views;

[Collection(WpfApplicationCollection.Name)]
public sealed class SearchInFilesRenderTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("pt-PT")]
    public void TenThousandRows_AreVirtualized_UnderTheDarkTheme(string culture) => OffscreenWpf.RunStaWithTemporaryApplication(() =>
    {
        var defaultCulture = CultureInfo.DefaultThreadCurrentUICulture;
        Loc.Initialize(culture);
        try
        {
            Render(culture);
        }
        finally
        {
            Loc.Initialize("en");
            CultureInfo.DefaultThreadCurrentUICulture = defaultCulture;
        }
    });

    private static void Render(string culture)
    {
        OffscreenWpf.LoadAppResources();
        OffscreenWpf.ApplyDarkTheme();
        var shell = Substitute.For<ISearchInFilesHost>();
        shell.Documents.Returns([]);
        shell.LogFontSize.Returns(12);
        var vm = new SearchInFilesViewModel(
            shell, Substitute.For<IMultiFileSearchService>(), Substitute.For<IDialogService>(), new SearchInFilesState());
        var group = new SearchFileGroup(0, "payments-service.log", @"C:\logs\payments", true, new SearchResultSource(null))
        {
            CountText = Loc.Format("Vm_Files_MatchesMany", 10_000),
            IsLimited = true,
        };
        vm.Rows.Add(group);
        for (var i = 1; i <= 10_000; i++)
        {
            vm.Rows.Add(new SearchMatchRow(group, new MultiSearchMatch(i, $"2026-12-30 12:00:00 ERROR request {i} failed")));
        }

        var window = new SearchInFilesView();
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        content.DataContext = vm;
        var host = new Border { Child = content, Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)) };
        host.Resources.MergedDictionaries.Add(window.Resources);
        var size = new Size(window.Width - 16, window.Height - 40);
        host.Measure(size);
        host.Arrange(new Rect(size));
        host.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);
        OffscreenWpf.SaveIfRequested(bitmap, "SearchInFiles-" + culture);

        var items = OffscreenWpf.Descendants(host).OfType<ListBoxItem>().Count();
        Assert.InRange(items, 5, 100);
        var texts = OffscreenWpf.Descendants(host).OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("payments-service.log", texts);
        Assert.Contains("2026-12-30 12:00:00 ERROR request 1 failed", texts);
        Assert.Contains(Loc.Get("Files_BufferOnly"), texts);
    }
}
