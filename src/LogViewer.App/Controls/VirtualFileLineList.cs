using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using LogViewer.App.Models;
using LogViewer.Core.Highlighting;
using LogViewer.Core.Indexing;

namespace LogViewer.App.Controls;

/// <summary>
/// Data-virtualized view of an entire file for a virtualizing <c>ListView</c>: it reports the file's full line
/// count, but only materializes the pages of lines the list actually asks for (the visible viewport plus a
/// little scroll-ahead), reading them on demand through a <see cref="FileLineIndex"/> and keeping a small LRU of
/// recently used pages. WPF's <c>ListCollectionView</c> over a plain <see cref="IList"/> with no sort/filter/group
/// never enumerates the source, so a 100M-line file costs the same memory as a 1K-line one.
/// </summary>
public sealed class VirtualFileLineList : IList, INotifyCollectionChanged, INotifyPropertyChanged
{
    private readonly FileLineIndex _index;
    private readonly Func<string, HighlightMatch?> _evaluateHighlight;
    private readonly int _pageSize;
    private readonly int _maxCachedPages;
    private readonly Dictionary<int, LinkedListNode<(int Page, LogLineViewModel[] Lines)>> _pages = new();
    private readonly LinkedList<(int Page, LogLineViewModel[] Lines)> _lru = new();
    private const int FilteredPageSize = 64;

    private int _count;
    private FilteredLineIndex? _filter;
    private int _filterVersion;
    private long _finalLines; // lines that could no longer change as of the last Refresh
    private string? _readError;

    public VirtualFileLineList(FileLineIndex index, Func<string, HighlightMatch?> evaluateHighlight, int pageSize = 256, int maxCachedPages = 32)
    {
        _index = index;
        _evaluateHighlight = evaluateHighlight;
        _pageSize = pageSize;
        _maxCachedPages = maxCachedPages;
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Count => _count;

    /// <summary>When set, the list shows only the filter's passing lines: list index and line number then differ.
    /// Setting it raises a single Reset.</summary>
    public FilteredLineIndex? Filter
    {
        get => _filter;
        set
        {
            if (!ReferenceEquals(_filter, value))
            {
                _filter = value;
                Refresh(contentChanged: true);
            }
        }
    }

    /// <summary>The filter threw its earlier results away since the last <see cref="Refresh"/>.</summary>
    public bool IsFilterStale => (_filter?.Version ?? 0) != _filterVersion;

    /// <summary>The message of the last page read that failed since the previous call, or null.</summary>
    public string? TakeReadError()
    {
        var error = _readError;
        _readError = null;
        return error;
    }

    // A filtered page is scattered over the file, so it is kept small: it is read on the UI thread.
    private int PageSize => _filter is null ? _pageSize : Math.Min(_pageSize, FilteredPageSize);

    /// <summary>Picks up the index's (or filter's) current line count and raises a single Reset.
    /// <paramref name="contentChanged"/> drops every cached page (file rebuilt / highlight rules changed);
    /// otherwise full pages of lines that were already final are kept.</summary>
    public void Refresh(bool contentChanged = false)
    {
        var filterVersion = _filter?.Version ?? 0;
        var finalLines = _filter?.ScannedLineCount ?? _index.CompleteLineCount;
        if (contentChanged || filterVersion != _filterVersion)
        {
            _pages.Clear();
            _lru.Clear();
        }
        else
        {
            // Lines are only ever appended, but a page read since the last refresh may hold a line that was still
            // being written then, even if it has been completed since.
            foreach (var (page, _) in _lru.Where(p => p.Lines.Length < PageSize || p.Lines[^1].LineNumber > _finalLines).ToList())
            {
                Evict(page);
            }
        }

        _finalLines = finalLines;
        _filterVersion = filterVersion;
        _count = (int)Math.Min(int.MaxValue, _filter?.Count ?? _index.LineCount);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public LogLineViewModel this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);

            var page = GetPage(index / PageSize);
            var offset = index % PageSize;
            return offset < page.Length ? page[offset] : Placeholder(index);
        }
    }

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    public int IndexOf(object? value) => value is LogLineViewModel line ? IndexOfLine(line.LineNumber) : -1;

    /// <summary>List index of a file line, or -1 when it isn't in the list.</summary>
    public int IndexOfLine(long lineNumber)
    {
        if (_filter is null)
        {
            return lineNumber >= 1 && lineNumber <= _count ? (int)(lineNumber - 1) : -1;
        }

        if (!_filter.Contains(lineNumber))
        {
            return -1;
        }

        var position = _filter.PositionAtOrAfter(lineNumber);
        return position < _count ? (int)position : -1;
    }

    public bool Contains(object? value) => IndexOf(value) >= 0;

    private LogLineViewModel[] GetPage(int page)
    {
        if (_pages.TryGetValue(page, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value.Lines;
        }

        var first = (long)page * PageSize;
        IReadOnlyList<IndexedLine> read;
        try
        {
            read = _filter is null
                ? _index.ReadLines(first + 1, PageSize)
                : _index.ReadLines(_filter.LinesFrom(first, PageSize));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // This runs inside WPF layout: placeholders, and try again the next time the row is asked for.
            _readError = ex.Message;
            return [];
        }
        var lines = read
            .Select(l => new LogLineViewModel(l.LineNumber, l.Text, structured: null, _evaluateHighlight(l.Text), isBookmarked: false))
            .ToArray();

        var added = _lru.AddFirst((page, lines));
        _pages[page] = added;
        while (_lru.Count > _maxCachedPages)
        {
            var last = _lru.Last!;
            _lru.RemoveLast();
            _pages.Remove(last.Value.Page);
        }

        return lines;
    }

    private void Evict(int page)
    {
        if (_pages.Remove(page, out var node))
        {
            _lru.Remove(node);
        }
    }

    private LogLineViewModel Placeholder(int index)
    {
        var line = _filter?.LinesFrom(index, 1) is [var filtered] ? filtered : index + 1L;
        return new LogLineViewModel(line, string.Empty, structured: null, match: null, isBookmarked: false);
    }

    public IEnumerator GetEnumerator()
    {
        for (var i = 0; i < _count; i++)
        {
            yield return this[i];
        }
    }

    public bool IsFixedSize => false;

    public bool IsReadOnly => true;

    public bool IsSynchronized => false;

    public object SyncRoot => this;

    public int Add(object? value) => throw new NotSupportedException();

    public void Clear() => throw new NotSupportedException();

    public void Insert(int index, object? value) => throw new NotSupportedException();

    public void Remove(object? value) => throw new NotSupportedException();

    public void RemoveAt(int index) => throw new NotSupportedException();

    public void CopyTo(Array array, int index) => throw new NotSupportedException();
}
