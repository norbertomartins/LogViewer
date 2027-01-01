using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LogViewer.App.ViewModels;

namespace LogViewer.App.Views.Dialogs;

public partial class SearchInFilesView : Window
{
    public SearchInFilesView()
    {
        InitializeComponent();
        Loaded += (_, _) => PatternBox.Focus();
        Closed += (_, _) => (DataContext as SearchInFilesViewModel)?.Close();
    }

    private SearchInFilesViewModel? ViewModel => DataContext as SearchInFilesViewModel;

    /// <summary>Enter opens (here, not in a key binding, so that the default Search button doesn't take it), Left and
    /// Right collapse and expand, Ctrl+C copies.</summary>
    private void OnResultsKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            viewModel.OpenSelectedCommand.Execute(null);
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            viewModel.CopySelectedCommand.Execute(ResultsList.SelectedItems);
        }
        else if (e.Key == Key.Left && viewModel.SelectedRow is SearchMatchRow match)
        {
            Select(match.Group);
        }
        else if (e.Key is Key.Left or Key.Right && viewModel.SelectedRow is SearchFileGroup group)
        {
            viewModel.SetExpanded(group, e.Key == Key.Right);
        }
        else
        {
            return;
        }

        e.Handled = true;
    }

    private void Select(SearchInFilesRow row)
    {
        ResultsList.SelectedItems.Clear();
        ResultsList.SelectedItem = row;
        ResultsList.ScrollIntoView(row);
        ResultsList.UpdateLayout();
        (ResultsList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus();
    }

    private void OnResultsDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Not a double click on the scroll bar or on the empty space.
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(ResultsList, source) is ListBoxItem)
        {
            ViewModel?.OpenSelectedCommand.Execute(null);
        }
    }

    private void OnCopySelectedClick(object sender, RoutedEventArgs e) =>
        ViewModel?.CopySelectedCommand.Execute(ResultsList.SelectedItems);

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
