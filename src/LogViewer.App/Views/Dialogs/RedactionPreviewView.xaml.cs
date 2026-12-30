using System.Windows;

namespace LogViewer.App.Views.Dialogs;

public partial class RedactionPreviewView : Window
{
    public RedactionPreviewView()
    {
        InitializeComponent();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
