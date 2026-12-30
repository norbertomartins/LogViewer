using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using LogViewer.App.ViewModels;

namespace LogViewer.App.Views.Dialogs;

public partial class CommandPaletteView : Window
{
    public CommandPaletteView()
    {
        InitializeComponent();
        Loaded += (_, _) => QueryBox.Focus();
        Deactivated += (_, _) => CloseWithResult(accepted: false);
    }

    /// <summary>Set to the chosen command when the user accepts; null when cancelled.</summary>
    public PaletteCommand? ChosenCommand { get; private set; }

    private CommandPaletteViewModel? ViewModel => DataContext as CommandPaletteViewModel;

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                ViewModel?.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                ViewModel?.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                CloseWithResult(accepted: true);
                e.Handled = true;
                break;
            case Key.Escape:
                CloseWithResult(accepted: false);
                e.Handled = true;
                break;
        }
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e) => CloseWithResult(accepted: true);

    private bool _closing;

    /// <summary>Also covers a close that didn't come from <see cref="CloseWithResult"/> (e.g. Alt+F4): it raises
    /// Deactivated too, and by then DialogResult can no longer be set.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        _closing = true;
        base.OnClosing(e);
    }

    private void CloseWithResult(bool accepted)
    {
        // Setting DialogResult closes the window, which raises Deactivated and re-enters here; a second
        // DialogResult assignment on a closing dialog throws InvalidOperationException.
        if (!IsLoaded || _closing)
        {
            return;
        }

        _closing = true;
        ChosenCommand = accepted ? ViewModel?.Selected : null;
        DialogResult = accepted && ChosenCommand is not null;
    }
}
