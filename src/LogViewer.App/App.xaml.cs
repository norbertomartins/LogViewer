using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using LogViewer.App.Services;
using LogViewer.App.ViewModels;
using LogViewer.App.Views.Shell;
using LogViewer.Core.Analysis;
using LogViewer.Core.BlockDiff;
using LogViewer.Core.Configuration;
using LogViewer.Core.Diagnostics;
using LogViewer.Core.Documents;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Search;
using LogViewer.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace LogViewer.App;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private McpServerHost? _mcpServerHost;
    private SingleInstanceService? _singleInstance;
    private readonly Queue<IReadOnlyList<string>> _forwardedPaths = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // First, so failures anywhere in startup are recorded. Logging only: whether the app survives is unchanged.
        var errorLog = ErrorLog.CreateDefault(ThisAssembly.AssemblyInformationalVersion);
        DispatcherUnhandledException += (_, args) => errorLog.Write("Dispatcher", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            errorLog.Write("AppDomain", args.ExceptionObject?.ToString() ?? "(no exception)");
        TaskScheduler.UnobservedTaskException += (_, args) => errorLog.Write("UnobservedTask", args.Exception);

        base.OnStartup(e);

        // Before settings are loaded: an exiting instance saves them on the way out, and when the paths go to a
        // running instance this process must do nothing else.
        var arguments = StartupArguments.Parse(e.Args);
        if (!arguments.NewInstance)
        {
            _singleInstance = new SingleInstanceService(
                SingleInstanceService.DefaultInstanceName(), onError: ex => errorLog.Write("SingleInstance", ex));
            if (_singleInstance.Negotiate(arguments.Paths) == SingleInstanceResult.HandedOver)
            {
                Shutdown();
                return;
            }
        }

        // Every window (MainWindow and every dialog, present and future) gets its title bar dark-mode
        // flag set as soon as it loads, matching whatever theme is active at that moment — this is what
        // covers dialogs opened after a theme switch, not just the ones open when Apply() last ran.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnAnyWindowLoaded));

        // AvalonDock document tab headers are plain TabItems styled by its GenericTheme (see MainWindow.xaml),
        // which isn't aware of our dynamic dark/light brushes — its unselected-tab foreground stays a fixed
        // dark color, unreadable once MainWindow forces the tab's own background dark too (only the currently
        // *selected* tab happened to come out legible). A class handler reaches every TabItem app-wide,
        // including ones inside AvalonDock's separate floating-window Windows that MainWindow's own visual
        // tree walk (SyncActiveDocumentTabBackground) can't see, and re-fires on every selection change.
        EventManager.RegisterClassHandler(typeof(TabItem), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnAnyDocumentTabItemStyled));
        EventManager.RegisterClassHandler(typeof(TabItem), Selector.SelectedEvent, new RoutedEventHandler(OnAnyDocumentTabItemStyled));
        EventManager.RegisterClassHandler(typeof(TabItem), Selector.UnselectedEvent, new RoutedEventHandler(OnAnyDocumentTabItemStyled));

        var services = new ServiceCollection();
        services.AddSingleton<ISettingsStore>(_ => JsonSettingsStore.CreateDefault(errorLog));
        services.AddSingleton(sp => sp.GetRequiredService<ISettingsStore>().Load());
        services.AddSingleton<ThemeService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<IFullTextSearchService, FileFullTextSearchService>();
        services.AddSingleton<IEventLogSearchService, EventLogSearchService>();
        services.AddSingleton<IMultiFileSearchService, MultiFileSearchService>();
        services.AddSingleton<IBlockScanService, FileBlockScanService>();
        services.AddSingleton<ISimilarBlockFinder, SimilarBlockFinder>();
        services.AddSingleton<IPatternFrequencyAnalyzer, FilePatternFrequencyAnalyzer>();
        services.AddSingleton<ILineWindowReader, FileLineWindowReader>();
        services.AddSingleton<ISoundAlertPlayer, SoundAlertPlayer>();
        services.AddSingleton<LogViewer.Core.Annotations.ILineAnnotationStore>(
            _ => new LogViewer.Core.Annotations.LineAnnotationStore(LogViewer.Core.Annotations.LineAnnotationStore.DefaultPath));
        services.AddSingleton<LogViewer.Core.Tailing.IContainerCli, LogViewer.Core.Tailing.ContainerCli>();
        services.AddSingleton<WindowsNotificationService>();
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<WindowsNotificationService>());
        services.AddSingleton<DockingWindowModeHost>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<WpfOpenDocumentCatalog>();
        services.AddSingleton<IOpenDocumentCatalog>(sp => sp.GetRequiredService<WpfOpenDocumentCatalog>());
        services.AddSingleton<MainWindow>();

        _serviceProvider = services.BuildServiceProvider();

        var settings = _serviceProvider.GetRequiredService<AppSettings>();

        // Large files browsed in the whole-file view (or queried over MCP) keep their line index on disk, so
        // reopening them only scans what was appended since.
        LogViewer.Core.Indexing.FileLineIndex.PersistDirectory = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LogViewer", "index-cache");

        // Must run before the first window is constructed — LocExtension resolves strings at XAML parse time.
        Localization.Loc.Initialize(settings.Language);

        var themeService = _serviceProvider.GetRequiredService<ThemeService>();
        themeService.Apply(themeService.ResolveActiveTheme(settings));

        Controls.ColorPickerButton.LoadCustomColors(settings.CustomColors);
        Controls.ColorPickerButton.CustomColorsChanged += () =>
        {
            settings.CustomColors = [.. Controls.ColorPickerButton.CustomColors];
            _serviceProvider.GetRequiredService<ISettingsStore>().Save(settings);
        };

        var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        mainWindow.DataContext = mainViewModel;
        // A closing window can't show forwarded files: from here on a new launch waits and then starts its own.
        mainWindow.Closing += (_, _) => _singleInstance?.StopListening();
        mainWindow.Show();

        // Below Loaded priority, so the saved dock layout is already applied when these open. Forwarded requests
        // wait in the queue until then, keeping them after the command-line paths.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            OpenPaths(mainWindow, arguments.Paths, errorLog);
            ComponentDispatcher.LeaveThreadModal += (_, _) =>
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => OpenForwardedPaths(mainWindow, errorLog));
            _singleInstance?.Attach(paths => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                _forwardedPaths.Enqueue(paths);
                OpenForwardedPaths(mainWindow, errorLog);
            }));
        });

        if (settings.Mcp.Enabled)
        {
            _mcpServerHost = new McpServerHost(
                settings.Mcp,
                _serviceProvider.GetRequiredService<IOpenDocumentCatalog>(),
                _serviceProvider.GetRequiredService<IFullTextSearchService>(),
                _serviceProvider.GetRequiredService<IBlockScanService>(),
                _serviceProvider.GetRequiredService<ISimilarBlockFinder>(),
                _serviceProvider.GetRequiredService<IPatternFrequencyAnalyzer>(),
                _serviceProvider.GetRequiredService<ILineWindowReader>(),
                _serviceProvider.GetRequiredService<WpfOpenDocumentCatalog>());

            _ = StartMcpServerAsync(_mcpServerHost, mainViewModel, errorLog);
        }
    }

    /// <summary>Opens what other launches sent, one request at a time. While a modal dialog is open they wait for it
    /// to close: activating the main window under it would, for one, dismiss the picker of a zip that is being
    /// opened (Explorer sends each selected file as its own request).</summary>
    private void OpenForwardedPaths(MainWindow mainWindow, ErrorLog errorLog)
    {
        while (!ComponentDispatcher.IsThreadModal && _forwardedPaths.TryDequeue(out var paths))
        {
            mainWindow.BringToFront();
            OpenPaths(mainWindow, paths, errorLog);
        }

        if (_forwardedPaths.Count > 0)
        {
            // Show the user the dialog that is holding things up.
            Windows.OfType<Window>().LastOrDefault(w => w != mainWindow && w.IsVisible)?.Activate();
        }
    }

    private static void OpenPaths(MainWindow mainWindow, IReadOnlyList<string> paths, ErrorLog errorLog)
    {
        foreach (var path in paths)
        {
            try
            {
                mainWindow.OpenExternalPath(path);
            }
            catch (Exception ex)
            {
                errorLog.Write("Open path", ex);
            }
        }
    }

    private static async Task StartMcpServerAsync(McpServerHost host, MainViewModel mainViewModel, ErrorLog errorLog)
    {
        // Deliberately no ConfigureAwait(false): the continuation must resume on the WPF dispatcher
        // thread to set mainViewModel.StatusMessage, which is bound to the UI.
        var started = await host.StartAsync(CancellationToken.None);
        if (!started)
        {
            errorLog.Write("MCP start", host.StartupException?.ToString() ?? host.StartupError ?? "(unknown)");
            mainViewModel.StatusMessage = Localization.Loc.Format("Vm_Mcp_StartFailed", host.StartupError);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.StopListening();
        _mcpServerHost?.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _serviceProvider?.GetService<MainViewModel>()?.SaveAndDispose();
        _serviceProvider?.Dispose();
        _singleInstance?.Dispose(); // Last: a new launch may only take over once settings are saved.
        base.OnExit(e);
    }

    private static void OnAnyWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window)
        {
            return;
        }

#pragma warning disable WPF0001 // ThemeMode is experimental in this SDK.
        DarkTitleBar.Apply(window, Current.ThemeMode == ThemeMode.Dark);
#pragma warning restore WPF0001
    }

    private static void OnAnyDocumentTabItemStyled(object sender, RoutedEventArgs e)
    {
        if (sender is not TabItem tabItem)
        {
            return;
        }

        tabItem.SetResourceReference(Control.ForegroundProperty, "Theme.LogForeground");
        tabItem.SetResourceReference(Control.BackgroundProperty, tabItem.IsSelected ? "Theme.LogBackground" : "Theme.WorkspaceBackground");
    }
}
