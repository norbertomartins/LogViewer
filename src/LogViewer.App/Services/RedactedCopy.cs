using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LogViewer.Core.Structured;

namespace LogViewer.App.Services;

/// <summary>A view-model whose view shows log text that can be copied natively.</summary>
public interface IRedactedCopyHost
{
    RedactionService Redaction { get; }

    string? StatusMessage { get; set; }

    /// <summary>The event the shown text came from, when the box isn't bound to it.</summary>
    StructuredLogEvent? CopyContext => null;
}

/// <summary>Makes the native copy (Ctrl+C, context menu, drag, cut) of a text box redacted. Set on boxes that show
/// log content: <c>RedactedCopy.IsEnabled="True"</c> plus <c>Host</c> bound to the view-model.</summary>
public static class RedactedCopy
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(RedactedCopy), new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty HostProperty = DependencyProperty.RegisterAttached(
        "Host", typeof(IRedactedCopyHost), typeof(RedactedCopy));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static IRedactedCopyHost? GetHost(DependencyObject element) => (IRedactedCopyHost?)element.GetValue(HostProperty);

    public static void SetHost(DependencyObject element, IRedactedCopyHost? value) => element.SetValue(HostProperty, value);

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox box)
        {
            return;
        }

        DataObject.RemoveCopyingHandler(box, OnCopying);
        CommandManager.RemovePreviewExecutedHandler(box, OnPreviewExecuted);
        if ((bool)e.NewValue)
        {
            DataObject.AddCopyingHandler(box, OnCopying);
            CommandManager.AddPreviewExecutedHandler(box, OnPreviewExecuted);
        }
    }

    private static void OnCopying(object sender, DataObjectCopyingEventArgs e)
    {
        var box = (TextBox)sender;
        var host = GetHost(box);

        // No host means we can't know the settings: copy nothing.
        if (host is null)
        {
            e.CancelCommand();
            return;
        }

        if (!host.Redaction.IsEnabled)
        {
            return;
        }

        // A drag is simply cancelled.
        e.CancelCommand();
        if (!e.IsDragDrop)
        {
            Copy(box, host);
        }
    }

    /// <summary>A cancelled copy would also cancel the cut of an editable box, so cut is done here.</summary>
    private static void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        var box = (TextBox)sender;
        if (e.Command == ApplicationCommands.Cut && !box.IsReadOnly && GetHost(box) is { Redaction.IsEnabled: true } host)
        {
            e.Handled = true;
            Copy(box, host);
            box.SelectedText = string.Empty;
        }
    }

    private static void Copy(TextBox box, IRedactedCopyHost host)
    {
        var (text, start, length) = (box.Text, box.SelectionStart, box.SelectionLength);

        // The detail panel's boxes are bound to the event, whose properties name what is secret.
        var structured = box.DataContext as StructuredLogEvent ?? host.CopyContext;
        _ = host.Redaction.CopyAsync(
            redactor => redactor is null ? text.Substring(start, length)
                : redactor.RedactRange(text, start, length, structured is null ? null : redactor.SecretsOf(structured)),
            itemCount: 1,
            doneMessage: null,
            status => host.StatusMessage = status,
            textSize: text.Length);
    }
}
