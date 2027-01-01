using System.Windows;
using LogViewer.App.Models;
using LogViewer.App.ViewModels;
using LogViewer.App.Views.Dialogs;
using LogViewer.Core.Analysis;
using LogViewer.Core.BlockDiff;
using LogViewer.Core.Configuration;
using LogViewer.Core.EventLogging;
using LogViewer.Core.ExternalTools;
using LogViewer.Core.Highlighting;
using LogViewer.Core.Redaction;
using LogViewer.Core.Search;
using LogViewer.Core.Structured;
using LogViewer.Core.Tailing;
using Microsoft.Win32;

namespace LogViewer.App.Services;

public sealed class DialogService(ThemeService themeService, IContainerCli containerCli) : IDialogService
{
    public IReadOnlyList<string>? ShowOpenFileDialog()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Log files (*.log;*.txt;*.evtx)|*.log;*.txt;*.evtx|Windows event logs (*.evtx)|*.evtx|Compressed logs (*.gz;*.bz2;*.zst;*.zip)|*.gz;*.bz2;*.zst;*.zip|All files (*.*)|*.*",
            Multiselect = true,
        };

        return dialog.ShowDialog() == true ? dialog.FileNames : null;
    }

    public string? ShowOpenSoundFileDialog()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Wave files (*.wav)|*.wav|All files (*.*)|*.*",
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? ShowSaveIncidentReportDialog(string suggestedFileName)
    {
        var dialog = new SaveFileDialog
        {
            FileName = suggestedFileName,
            Filter = "Markdown (*.md)|*.md|HTML (*.html)|*.html",
            DefaultExt = ".md",
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? ShowSaveLogDialog(string suggestedFileName)
    {
        var dialog = new SaveFileDialog
        {
            FileName = suggestedFileName,
            Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = ".log",
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public bool ShowRedactionPreview(RedactionPreviewViewModel preview)
    {
        var window = new RedactionPreviewView
        {
            DataContext = preview,
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true;
    }

    public RedactionSettings? ShowRedactionEditor(RedactionSettings settings, IReadOnlyList<string> sampleLines)
    {
        var viewModel = new RedactionEditorViewModel(settings, sampleLines);
        var window = new RedactionEditorView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true ? viewModel.ToSettings() : null;
    }

    public IReadOnlyList<string>? ShowOpenMergedSourcesDialog()
    {
        var viewModel = new OpenMergedSourcesViewModel();
        var window = new OpenMergedSourcesView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true ? viewModel.ResolveFiles() : null;
    }

    public bool ShowHighlightPresetEditor(ICollection<HighlightPreset> presets)
    {
        var viewModel = new HighlightPresetEditorViewModel(presets);
        var window = new HighlightPresetEditorView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return false;
        }

        presets.Clear();
        foreach (var preset in viewModel.ToPresets())
        {
            presets.Add(preset);
        }

        return true;
    }

    public bool ShowExternalToolEditor(ICollection<ExternalToolDefinition> tools, IReadOnlyList<HighlightRule> availableHighlightRules)
    {
        var viewModel = new ExternalToolEditorViewModel(tools, availableHighlightRules);
        var window = new ExternalToolEditorView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return false;
        }

        tools.Clear();
        foreach (var tool in viewModel.ToDefinitions())
        {
            tools.Add(tool);
        }

        return true;
    }

    public bool ShowSettings(AppSettings settings)
    {
        var viewModel = new SettingsViewModel(settings, this);
        var window = new SettingsView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return false;
        }

        viewModel.ApplyTo(settings);
        themeService.Apply(themeService.ResolveActiveTheme(settings));
        return true;
    }

    public bool ShowThemeManager(AppSettings settings)
    {
        var viewModel = new ThemeManagerViewModel(settings);
        var window = new ThemeManagerView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return false;
        }

        settings.CustomThemes.Clear();
        settings.CustomThemes.AddRange(viewModel.ToCustomThemes());
        settings.ActiveThemeId = viewModel.ActiveThemeId;
        return true;
    }

    public DirectoryWatchSelection? ShowOpenDirectoryWatchDialog(string? initialDirectoryPath = null)
    {
        var viewModel = new OpenDirectoryWatchViewModel(initialDirectoryPath);
        var window = new OpenDirectoryWatchView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true
            ? new DirectoryWatchSelection(viewModel.DirectoryPath, viewModel.Pattern, viewModel.AutoSwitchToLatestFile)
            : null;
    }

    public EventLogSelection? ShowOpenEventLogDialog()
    {
        var viewModel = new OpenEventLogViewModel();
        var window = new OpenEventLogView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return null;
        }

        var filters = viewModel.Filters.Select(f => f.ToRule()).ToList();
        return new EventLogSelection(viewModel.ChannelName, filters);
    }

    public HttpTailSelection? ShowOpenHttpTailDialog()
    {
        var viewModel = new OpenHttpTailViewModel();
        var window = new OpenHttpTailView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true
            ? new HttpTailSelection(viewModel.Url.Trim(), viewModel.Mode, viewModel.HeaderLines)
            : null;
    }

    public ProcessTailSelection? ShowOpenProcessTailDialog()
    {
        var vm = new OpenProcessTailViewModel();
        var window = new OpenProcessTailView { DataContext = vm, Owner = Application.Current?.MainWindow };
        return window.ShowDialog() == true
            ? new ProcessTailSelection(vm.FileName.Trim(), vm.Arguments.Trim(), vm.RestartOnExit)
            : null;
    }

    public ContainerLogRequest? ShowOpenContainerLogsDialog()
    {
        var vm = new OpenContainerLogsViewModel(containerCli);
        var window = new OpenContainerLogsView { DataContext = vm, Owner = Application.Current?.MainWindow };
        return window.ShowDialog() == true && vm.IsValid ? vm.ToRequest() : null;
    }

    public SshTailSelection? ShowOpenSshTailDialog()
    {
        var vm = new OpenSshTailViewModel();
        var window = new OpenSshTailView { DataContext = vm, Owner = Application.Current?.MainWindow };
        return window.ShowDialog() == true
            ? new SshTailSelection(
                vm.Host.Trim(), vm.Port, vm.Username.Trim(),
                string.IsNullOrEmpty(vm.Password) ? null : vm.Password,
                string.IsNullOrWhiteSpace(vm.PrivateKeyPath) ? null : vm.PrivateKeyPath.Trim(),
                string.IsNullOrEmpty(vm.PrivateKeyPassphrase) ? null : vm.PrivateKeyPassphrase,
                vm.Command.Trim(),
                string.IsNullOrWhiteSpace(vm.HostKeyFingerprintSha256) ? null : vm.HostKeyFingerprintSha256.Trim(),
                vm.AcceptAnyHostKey)
            : null;
    }

    public EtwTailSelection? ShowOpenEtwTailDialog()
    {
        var vm = new OpenEtwTailViewModel();
        var window = new OpenEtwTailView { DataContext = vm, Owner = Application.Current?.MainWindow };
        return window.ShowDialog() == true
            ? new EtwTailSelection(vm.Provider.Trim(), vm.LevelValue)
            : null;
    }

    public PaletteCommand? ShowCommandPalette(IReadOnlyList<PaletteCommand> commands)
    {
        var window = new CommandPaletteView
        {
            DataContext = new CommandPaletteViewModel(commands),
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true ? window.ChosenCommand : null;
    }

    public string? ShowTextPrompt(string title, string prompt, string? initialValue = null)
    {
        var window = new TextPromptView(title, prompt, initialValue) { Owner = Application.Current?.MainWindow };
        return window.ShowDialog() == true ? window.Value : null;
    }

    public void ShowServicesDialog()
    {
        var window = new ServicesView
        {
            DataContext = new ServicesViewModel(),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public void ShowSearchDialog(TailDocumentViewModel document, IFullTextSearchService fileSearchService, IEventLogSearchService eventLogSearchService)
    {
        var window = new SearchView
        {
            DataContext = new SearchViewModel(document, fileSearchService, eventLogSearchService),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    private SearchInFilesView? _searchInFiles;

    public void ShowSearchInFilesDialog(Func<SearchInFilesViewModel> createViewModel)
    {
        if (_searchInFiles is { } open)
        {
            if (open.WindowState == WindowState.Minimized)
            {
                open.WindowState = WindowState.Normal;
            }

            open.Activate();
            return;
        }

        var window = new SearchInFilesView
        {
            DataContext = createViewModel(),
            Owner = Application.Current?.MainWindow,
        };
        window.Closed += (_, _) => _searchInFiles = null;
        _searchInFiles = window;
        window.Show();
    }

    public string? ShowOpenFolderDialog(string? initialDirectory)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = initialDirectory ?? string.Empty };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public void ShowSimilarBlockDialog(
        TailDocumentViewModel sourceDocument,
        LogLineViewModel anchorLine,
        IReadOnlyList<TailDocumentViewModel> openDocuments,
        ISimilarBlockFinder blockFinder)
    {
        var window = new SimilarBlockView
        {
            DataContext = new SimilarBlockViewModel(sourceDocument, anchorLine, openDocuments, blockFinder, this),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public void ShowCompareFilesDialog(Action<string, long> openPath)
    {
        var window = new CompareFilesView
        {
            DataContext = new CompareFilesViewModel(this, openPath),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public void ShowDocumentStatsDialog(TailDocumentViewModel document, IPatternFrequencyAnalyzer patternAnalyzer)
    {
        var window = new DocumentStatsView
        {
            DataContext = new DocumentStatsViewModel(document, patternAnalyzer),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public void ShowTraceTreeDialog(TailDocumentViewModel document, string? initialTraceId)
    {
        var window = new TraceTreeView
        {
            DataContext = new TraceTreeViewModel(document, initialTraceId),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public void ShowFileBrowserDialog(FileBrowserViewModel viewModel)
    {
        var window = new FileBrowserView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public void ShowExceptionGroupsDialog(TailDocumentViewModel document)
    {
        var window = new ExceptionGroupsView
        {
            DataContext = new ExceptionGroupsViewModel(document),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public void ShowStructuredGridDialog(TailDocumentViewModel document)
    {
        var window = new StructuredGridView
        {
            DataContext = new StructuredGridViewModel(document),
            Owner = Application.Current?.MainWindow,
        };

        window.Show();
    }

    public IReadOnlyList<CustomLogFormat>? ShowCustomFormatsEditor(
        IReadOnlyList<CustomLogFormat> formats, IReadOnlyList<string> sampleLines, RedactionService redaction)
    {
        var viewModel = new CustomFormatsEditorViewModel(formats, sampleLines, redaction);
        var window = new CustomFormatsEditorView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        return window.ShowDialog() == true ? viewModel.ToFormats() : null;
    }

    public bool ShowCustomizeDialog(TailDocumentViewModel document)
    {
        var viewModel = new DocumentCustomizeViewModel(document.CustomColorHex, document.CustomIconGlyph);
        var window = new DocumentCustomizeView
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        if (window.ShowDialog() != true)
        {
            return false;
        }

        document.CustomColorHex = viewModel.SelectedColorHex;
        document.CustomIconGlyph = viewModel.SelectedIconGlyph;
        return true;
    }
}
