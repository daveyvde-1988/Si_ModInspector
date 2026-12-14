namespace Si.ModInspector;

/// <summary>Read-only filesystem helpers shared by the readers.</summary>
internal static class ScanFiles
{
    internal static bool IsAccessError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException;

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// Enumerates a directory tree. Directory reparse points are reported and never followed,
    /// and an unreadable directory affects only its own subtree.
    /// </summary>
    internal static IEnumerable<(string Path, FileSystemInfo[] Entries)> Walk(
        string root, Predicate<DirectoryInfo> descend, List<EvidenceFinding> findings)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(directory).GetFileSystemInfos();
            }
            catch (Exception ex) when (IsAccessError(ex))
            {
                findings.Add(new("directory-unreadable", $"Cannot list directory: {ex.Message}", directory));
                continue;
            }

            Array.Sort(entries, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            yield return (directory, entries);

            foreach (var child in entries.OfType<DirectoryInfo>())
            {
                if (!descend(child))
                {
                    continue;
                }

                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    findings.Add(new("reparse-point-skipped", "Directory reparse point was not followed.", child.FullName));
                    continue;
                }

                pending.Push(child.FullName);
            }
        }
    }

    /// <summary>
    /// Reads a small text input that another process may be rewriting. Changed is true when its
    /// length or write time moved during the read, so the content is uncertain.
    /// </summary>
    internal static (byte[] Content, bool Changed) ReadStable(string path, int maximumBytes, Action? afterRead = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var before = (stream.Length, File.GetLastWriteTimeUtc(path));
        if (before.Length > maximumBytes)
        {
            throw new InvalidDataException($"File exceeds the {maximumBytes} byte limit.");
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        afterRead?.Invoke();
        var info = new FileInfo(path);
        var changed = !info.Exists || (info.Length, info.LastWriteTimeUtc) != before || buffer.Length != before.Length;
        return (buffer.ToArray(), changed);
    }
}
