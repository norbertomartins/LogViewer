using System.Windows.Threading;
using LogViewer.Core.EventLogging;

namespace LogViewer.App.ViewModels;

/// <summary>"Go to this line" for a document that may still be loading.</summary>
public sealed partial class TailDocumentViewModel
{
    private sealed record PendingNavigation(long LineNumber, long? SelectedLineNumber, bool WasFollowing, Action Unavailable);

    private PendingNavigation? _pendingNavigation;
    private volatile bool _sourceHasDelivered;
    private bool _initialLoadComplete;
    private DispatcherTimer? _navigationTimeout;

    /// <summary>How long a line past the end of the buffer is waited for: it may have just been written.</summary>
    public TimeSpan NavigationTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The buffered line of each event a channel search returned; null for the ones not in the buffer.</summary>
    public IReadOnlyList<long?> LocateEvents(IReadOnlyList<(string Text, bool IsExcerpt)> results) =>
        BufferedEventLocator.Locate(Lines.Where(l => l.LineNumber > 0).Select(l => (l.LineNumber, l.Text)), results);

    /// <summary>Goes to <paramref name="lineNumber"/> now, or as soon as it is loaded. Calls
    /// <paramref name="unavailable"/> when the line turns out not to be in the buffer. Nothing happens if meanwhile the
    /// user selects or scrolls elsewhere, asks for another line, or <see cref="CancelPendingNavigation"/> is called.</summary>
    public void GoToLineWhenLoaded(long lineNumber, Action unavailable)
    {
        CancelPendingNavigation();
        _pendingNavigation = new PendingNavigation(lineNumber, SelectedLine?.LineNumber, IsFollowingTail, unavailable);
        CheckPendingNavigation();
    }

    public void CancelPendingNavigation()
    {
        _pendingNavigation = null;
        _navigationTimeout?.Stop();
        _navigationTimeout = null;
    }

    private bool IsInitialLoadComplete => _source is EvtxFileSource evtx
        ? evtx.Completion.IsCompleted && _sink.IsEmpty
        : _initialLoadComplete;

    /// <summary>An event log is read in the background and may end without a last batch to react to.</summary>
    private void CheckPendingNavigationWhenRead()
    {
        if (_source is EvtxFileSource evtx)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = evtx.Completion.ContinueWith(
                _ => dispatcher.BeginInvoke(DispatcherPriority.Background, CheckPendingNavigation), TaskScheduler.Default);
        }
    }

    private void CheckPendingNavigation()
    {
        if (_pendingNavigation is not { } pending || _isReprocessing)
        {
            return;
        }

        if (HasMovedOn(pending))
        {
            CancelPendingNavigation();
            return;
        }

        var lineNumber = pending.LineNumber;
        if (Lines.FindByLineNumber(lineNumber) is { } line)
        {
            CancelPendingNavigation();
            IsFollowingTail = false; // or the next lines would scroll away from it
            TryNavigateToLineNumber(lineNumber);

            // Again once the view has loaded: one that was only just created missed the first request.
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (SelectedLine == line)
                {
                    ScrollToLineRequested?.Invoke(line);
                }
            });
        }
        else if (Lines.Count > 0 && Lines[0].LineNumber > lineNumber)
        {
            GiveUp(pending); // evicted
        }
        else if (IsInitialLoadComplete)
        {
            // An event log file is over once read; a tailed source may still deliver a line past the end.
            if (_source is EvtxFileSource || (Lines.Count > 0 && Lines[^1].LineNumber >= lineNumber))
            {
                GiveUp(pending);
            }
            else if (_navigationTimeout is null)
            {
                _navigationTimeout = new DispatcherTimer(DispatcherPriority.Background) { Interval = NavigationTimeout };
                _navigationTimeout.Tick += (_, _) =>
                {
                    if (_pendingNavigation is not { } waiting)
                    {
                        return;
                    }

                    if (HasMovedOn(waiting))
                    {
                        CancelPendingNavigation();
                    }
                    else
                    {
                        GiveUp(waiting);
                    }
                };
                _navigationTimeout.Start();
            }
        }
    }

    private bool HasMovedOn(PendingNavigation pending) =>
        SelectedLine?.LineNumber != pending.SelectedLineNumber || (pending.WasFollowing && !IsFollowingTail);

    private void GiveUp(PendingNavigation pending)
    {
        CancelPendingNavigation();
        pending.Unavailable();
    }
}
