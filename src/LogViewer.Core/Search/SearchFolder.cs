using System.IO.Enumeration;
using LogViewer.Core.EventLogging;
using LogViewer.Core.Tailing;

namespace LogViewer.Core.Search;

/// <summary>What a folder holds to be searched, and how many of its folders couldn't be read.</summary>
public sealed record SearchFolderListing(IReadOnlyList<SearchTarget> Targets, int UnreadableFolders);

/// <summary>Lists the search targets of a folder.</summary>
public static class SearchFolder
{
    public const string DefaultPatterns = "*.log*;*.txt";

    /// <summary>The files matching any of the <c>;</c>-separated <paramref name="patterns"/>, each once, sorted by path;
    /// a zip archive becomes one target per entry. Directories that can't be listed are counted and skipped, and links
    /// to directories aren't followed. Blocking: call it off the UI thread.</summary>
    /// <exception cref="DirectoryNotFoundException">The folder itself doesn't exist.</exception>
    public static SearchFolderListing Enumerate(
        string folder, string patterns, bool includeSubfolders, CancellationToken cancellationToken)
    {
        var root = new DirectoryInfo(Path.GetFullPath(folder));
        if (!root.Exists)
        {
            throw new DirectoryNotFoundException($"Folder not found: {root.FullName}");
        }

        var expressions = (string.IsNullOrWhiteSpace(patterns) ? DefaultPatterns : patterns)
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(FileSystemName.TranslateWin32Expression)
            .ToList();

        var files = new List<string>();
        var pending = new Stack<DirectoryInfo>([root]);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.None, IgnoreInaccessible = false };
        var unreadable = 0;
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var info in directory.EnumerateFileSystemInfos("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (info is DirectoryInfo child)
                    {
                        // LinkTarget is set for junctions and symbolic links, not for cloud-storage folders.
                        try
                        {
                            if (includeSubfolders && child.LinkTarget is null)
                            {
                                pending.Push(child);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            unreadable++; // this one only: its siblings are still listed
                        }
                    }
                    else if (expressions.Any(e => FileSystemName.MatchesWin32Expression(e, info.Name, ignoreCase: true)))
                    {
                        files.Add(info.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable or gone: the rest of the tree is still searched.
                unreadable++;
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        var targets = new List<SearchTarget>(files.Count);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddTargets(targets, file);
        }

        return new SearchFolderListing(targets, unreadable);
    }

    private static void AddTargets(List<SearchTarget> targets, string file)
    {
        if (EvtxFile.IsEvtx(file))
        {
            targets.Add(SearchTarget.Evtx(file));
            return;
        }

        if (CompressedLogFile.Detect(file) == CompressionKind.Zip)
        {
            try
            {
                targets.AddRange(CompressedLogFile.ListZipEntries(file)
                    .Select(e => e.FullName)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .Select(entry => SearchTarget.ZipEntry(file, entry, skipBinary: true)));
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Searched as a file, which reports what is wrong with it.
            }
        }

        targets.Add(SearchTarget.File(file, skipBinary: true));
    }
}
