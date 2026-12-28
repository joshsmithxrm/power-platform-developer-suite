namespace PPDS.Cli.Infrastructure;

/// <summary>Finds where a path really leads.</summary>
internal static class RealPath
{
    // More links than any real path has, so that links in a circle end.
    private const int MaxLinks = 64;

    /// <summary>
    /// The full path with every symbolic link followed, and every Windows junction, on the file itself and on each folder
    /// above it. The part of a path that doesn't exist is returned as written.
    /// </summary>
    /// <returns>The path; null when a link leads in a circle or a part of the path can't be looked at.</returns>
    internal static string? Resolve(string path)
    {
        path = Path.GetFullPath(path);
        var current = Path.GetPathRoot(path)!;
        var remaining = new Stack<string>();
        Push(path[current.Length..]);

        for (var links = 0; remaining.TryPop(out var part);)
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                // "current" has no links left, so its parent is the real one.
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, part);
            string? target;
            try
            {
                target = LinkTarget(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (target is null)
            {
                current = next;
                continue;
            }

            if (++links > MaxLinks)
                return null;
            // An absolute target starts again at its root. A relative one goes on from the folder that holds the link.
            var root = Path.GetPathRoot(target);
            if (!string.IsNullOrEmpty(root))
            {
                target = Path.IsPathFullyQualified(target) ? target : Path.GetFullPath(target, current);
                current = Path.GetPathRoot(target)!;
                target = target[current.Length..];
            }
            Push(target);
        }

        return current;

        void Push(string relative)
        {
            var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var i = parts.Length - 1; i >= 0; i--)
                remaining.Push(parts[i]);
        }
    }

    private static string? LinkTarget(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        try
        {
            // ResolveLinkTarget throws when the entry can't be looked at, where LinkTarget would say that it is no link.
            return info.ResolveLinkTarget(returnFinalTarget: false) is null ? null : info.LinkTarget;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
