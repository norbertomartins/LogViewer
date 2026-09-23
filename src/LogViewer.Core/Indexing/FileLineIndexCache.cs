namespace LogViewer.Core.Indexing;

/// <summary>
/// Process-wide cache of <see cref="FileLineIndex"/> instances by full path, so everything reading the same file
/// shares one index: a <see cref="Tailing.FileTailSource"/> opening the file (which has to count its lines anyway),
/// the full-file browser, MCP queries and incident reports. The file is scanned once; afterwards each user only
/// scans appended bytes. Bounded to <see cref="Capacity"/> files, least recently used evicted first (an evicted
/// index keeps working for whoever holds it; the next lookup just starts a new one).
/// </summary>
public static class FileLineIndexCache
{
    public const int Capacity = 64;

    private static readonly object Sync = new();
    private static readonly LinkedList<FileLineIndex> Lru = new();

    /// <summary>Returns an up-to-date index for <paramref name="path"/> (created or incrementally updated).</summary>
    public static async Task<FileLineIndex> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        var index = GetOrCreate(path);
        await index.UpdateAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return index;
    }

    /// <summary>Returns the shared index for <paramref name="path"/> as it is (the caller updates it).</summary>
    public static FileLineIndex GetOrCreate(string path)
    {
        var fullPath = Path.GetFullPath(path);
        lock (Sync)
        {
            var node = Find(fullPath);
            if (node is null)
            {
                node = new LinkedListNode<FileLineIndex>(new FileLineIndex(fullPath));
                if (Lru.Count >= Capacity)
                {
                    Lru.RemoveLast();
                }
            }
            else
            {
                Lru.Remove(node);
            }

            Lru.AddFirst(node);
            return node.Value;
        }
    }

    /// <summary>Marks the cached index for <paramref name="path"/> (if any) stale — e.g. the file was rotated.</summary>
    public static void Invalidate(string path)
    {
        var fullPath = Path.GetFullPath(path);
        lock (Sync)
        {
            Find(fullPath)?.Value.Invalidate();
        }
    }

    private static LinkedListNode<FileLineIndex>? Find(string fullPath)
    {
        var node = Lru.First;
        while (node is not null && !string.Equals(node.Value.Path, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            node = node.Next;
        }

        return node;
    }
}
