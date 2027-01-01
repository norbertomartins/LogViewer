using System.IO;
using System.Windows;
using LogViewer.App.Localization;
using LogViewer.App.Models;
using LogViewer.App.ViewModels;
using LogViewer.Core.Redaction;

namespace LogViewer.App.Services;

/// <summary>
/// The one place where text leaves the app as a copy or an export: applies the current redaction settings (read on
/// every operation) and fails closed, so that when something goes wrong nothing is copied or written.
/// </summary>
public sealed class RedactionService(
    Func<RedactionSettings?> settings,
    IDialogService? dialogs,
    Action<string>? setClipboard = null)
{
    /// <summary>Above this many lines the text is built off the UI thread while redaction is on.</summary>
    public const int BackgroundThreshold = 2000;

    /// <summary>Above this many characters too: a few very long lines cost as much as many short ones.</summary>
    public const long BackgroundTextSize = 200_000;

    private readonly Action<string> _setClipboard = setClipboard ?? Clipboard.SetText;
    private bool _busy;

    /// <summary>Redaction off: what a view-model uses until the shell attaches the real one.</summary>
    public static RedactionService Off { get; } = new(() => null, null);

    public bool IsEnabled => settings()?.Enabled == true;

    /// <summary>The settings object in force, to tell whether they changed since something was redacted with them.
    /// Saving the editor replaces it.</summary>
    public RedactionSettings? Settings => settings();

    /// <summary>A redactor for one operation, or null when redaction is off.</summary>
    /// <exception cref="InvalidRedactionRuleException">An enabled custom rule can't be used.</exception>
    public Redactor? CreateRedactor() => settings() is { Enabled: true } current ? new Redactor(current) : null;

    /// <summary>Copies what <paramref name="build"/> returns; it gets the redactor to apply, or null when redaction is
    /// off. <paramref name="build"/> must only touch data snapshotted by the caller: large ones run in the background.</summary>
    public Task CopyAsync(
        Func<Redactor?, string> build, int itemCount, string? doneMessage, Action<string?> status, long textSize = 0) =>
        RunAsync(status, async () =>
        {
            var redactor = CreateRedactor();
            var text = await BuildAsync(redactor, build, itemCount, textSize, status);
            _setClipboard(text);
            var message = redactor is null ? doneMessage : WithHiddenCount(doneMessage, redactor);
            if (message is not null)
            {
                status(message);
            }
        });

    /// <summary>Saves the given lines to a file the user picks. With redaction on, the exact content is previewed first.</summary>
    public Task ExportLinesAsync(string title, IReadOnlyList<LogLineViewModel> lines, Action<string?> status) =>
        RunAsync(status, async () =>
        {
            if (dialogs is null)
            {
                return;
            }

            var redactor = CreateRedactor();
            var content = await BuildAsync(redactor, r => LogLineExportFormatter.ToPlainText(lines, r), lines.Count, TextSize(lines), status);
            var suggested = $"{title}-{DateTime.Now:yyyyMMdd-HHmmss}.log";
            string? hidden = null;
            if (redactor is not null)
            {
                // Taken before redacting the file name, so that the counts are those of the content.
                var preview = new RedactionPreviewViewModel(content, redactor.Summary);
                hidden = WithHiddenCount(null, redactor);
                suggested = redactor.Redact(title) + suggested[title.Length..];
                status(null);
                if (!dialogs.ShowRedactionPreview(preview))
                {
                    status(Loc.Get("Vm_Redaction_Cancelled"));
                    return;
                }
            }

            var target = dialogs.ShowSaveLogDialog(ToFileName(suggested));
            if (target is null)
            {
                return;
            }

            File.WriteAllText(target, content);
            var done = Loc.Format("Vm_Export_Done", lines.Count, Path.GetFileName(target));
            status(hidden is null ? done : $"{done} — {hidden}");
        });

    /// <summary>Runs one copy/export at a time and turns every failure into a status message.</summary>
    public async Task RunAsync(Action<string?> status, Func<Task> operation)
    {
        if (_busy)
        {
            status(Loc.Get("Vm_Redaction_Busy"));
            return;
        }

        _busy = true;
        try
        {
            await operation();
        }
        catch (InvalidRedactionRuleException ex)
        {
            status(Loc.Format("Vm_Redaction_InvalidRule", ex.RuleName));
        }
        catch (RedactionException ex)
        {
            status(Loc.Format("Vm_Redaction_Failed", ex.Message));
        }
        catch (Exception ex)
        {
            // Anything else (clipboard busy, disk full, a bug): report it; the original text is never used instead.
            status(Loc.Format("Vm_Export_Failed", ex.Message));
        }
        finally
        {
            _busy = false;
        }
    }

    public static string ToFileName(string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    public static string WithHiddenCount(string? message, Redactor redactor)
    {
        var hidden = Loc.Format("Vm_Redaction_Hidden", redactor.Summary.Total);
        return message is null ? hidden : $"{message} — {hidden}";
    }

    public static long TextSize(IReadOnlyList<LogLineViewModel> lines) => lines.Sum(l => (long)l.Text.Length);

    private static async Task<string> BuildAsync(
        Redactor? redactor, Func<Redactor?, string> build, int itemCount, long textSize, Action<string?> status)
    {
        // Without redaction this stays synchronous, as copying and exporting always were.
        if (redactor is null || (itemCount <= BackgroundThreshold && textSize <= BackgroundTextSize))
        {
            return build(redactor);
        }

        status(Loc.Get("Vm_Redaction_Working"));
        return await Task.Run(() => build(redactor));
    }
}
