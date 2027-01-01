using CommunityToolkit.Mvvm.ComponentModel;
using LogViewer.Core.Search;

namespace LogViewer.App.ViewModels;

/// <summary>A row of the results list: a file header or one of its matches.</summary>
public abstract class SearchInFilesRow : ObservableObject;

public sealed partial class SearchFileGroup(int targetIndex, string name, string folder, bool isBufferOnly, SearchResultSource source)
    : SearchInFilesRow
{
    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    private string _countText = string.Empty;

    [ObservableProperty]
    private bool _isLimited;

    [ObservableProperty]
    private string? _error;

    public int TargetIndex => targetIndex;

    public string Name => name;

    public string Folder => folder;

    public bool IsBufferOnly => isBufferOnly;

    public SearchResultSource Source => source;

    public List<SearchMatchRow> Matches { get; } = [];

    // What screen readers (and UI tests) call the row.
    public override string ToString() => $"{Name} {CountText}";
}

public sealed class SearchMatchRow(SearchFileGroup group, MultiSearchMatch match) : SearchInFilesRow
{
    public SearchFileGroup Group => group;

    public MultiSearchMatch Match => match;

    public long LineNumber => match.LineNumber;

    /// <summary>One row per match, even for a multi-line event.</summary>
    public string DisplayText { get; } = match.Text.ReplaceLineEndings(" ");

    public override string ToString() => $"{LineNumber}: {DisplayText}";
}
