using System.Windows;

namespace LogViewer.App.Views.Dialogs;

public partial class RedactionEditorView : Window
{
    public RedactionEditorView()
    {
        InitializeComponent();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
