namespace TagEverything.Core.Services;

public sealed record FolderImportResult(IReadOnlyList<string> Paths, long TotalBytes, int SkippedEntries);

public static class FolderImportDiscovery
{
    public static FolderImportResult Discover(IEnumerable<string> paths, string libraryRoot, CancellationToken token = default)
    {
        var library = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryRoot));
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var files = new HashSet<string>(comparer);
        var folders = new HashSet<string>(comparer);
        var pending = new Stack<string>();
        long bytes = 0;
        var skipped = 0;

        void Visit(FileSystemInfo entry)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.TrimEndingDirectorySeparator(entry.FullName);
            var relative = Path.GetRelativePath(library, path);
            if (LibraryPaths.IsInside(relative) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                (entry is DirectoryInfo && entry.Name.Equals(LibraryPaths.DataDirectory, StringComparison.OrdinalIgnoreCase)))
            {
                skipped++;
                return;
            }
            if (entry is DirectoryInfo)
            {
                if (folders.Add(path)) pending.Push(path);
            }
            else if (!files.Contains(path))
            {
                bytes += ((FileInfo)entry).Length;
                files.Add(path);
            }
        }

        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var attributes = File.GetAttributes(path);
                FileSystemInfo entry = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(path) : new FileInfo(path);
                if (HasLinkedParent(entry.FullName)) { skipped++; continue; }
                Visit(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        }
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var directory = new DirectoryInfo(folder);
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++; continue; }
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    try { Visit(entry); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        }
        return new(files.Order(comparer).ToArray(), bytes, skipped);
    }

    private static bool HasLinkedParent(string path)
    {
        for (var parent = Directory.GetParent(path); parent != null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        return false;
    }
}
