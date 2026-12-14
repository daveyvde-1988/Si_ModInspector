using System.Security.Cryptography;
using Si.ModInspector;

/// <summary>A temporary directory owned by one test and removed with everything in it.</summary>
internal sealed class Fixture : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("silica-inspector-test-").FullName;

    internal string Full(string name) => Path.GetFullPath(name, Root);

    internal string Folder(string name) => Directory.CreateDirectory(Full(name)).FullName;

    internal string Write(string name, string content)
    {
        var path = Full(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    internal string Copy(string source, string name)
    {
        var path = Full(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(source, path);
        return path;
    }

    /// <summary>Every file and directory with its content hash, for before/after comparison.</summary>
    internal string[] Snapshot() => Directory.EnumerateFileSystemEntries(Root, "*", new EnumerationOptions
    {
        RecurseSubdirectories = true,
        AttributesToSkip = 0
    })
        .Select(path => Directory.Exists(path)
            ? path
            : $"{path} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))} {File.GetLastWriteTimeUtc(path).Ticks}")
        .Order(StringComparer.Ordinal)
        .ToArray();

    public void Dispose()
    {
        // Git marks object files read-only, which blocks deletion on Windows.
        foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     AttributesToSkip = FileAttributes.ReparsePoint
                 }))
        {
            file.Attributes = FileAttributes.Normal;
        }
        Directory.Delete(Root, recursive: true);
    }
}

internal static class Check
{
    internal static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    internal static void Equal<T>(T actual, T expected, string what) =>
        Require(EqualityComparer<T>.Default.Equals(actual, expected), $"{what}: expected '{expected}', got '{actual}'.");

    internal static void Contains(string text, string expected) =>
        Require(text.Contains(expected, StringComparison.OrdinalIgnoreCase), $"Expected '{expected}' in '{text}'.");

    internal static void HasCode(IReadOnlyList<EvidenceFinding> findings, string code) =>
        Require(findings.Any(finding => finding.Code == code),
            $"Expected finding '{code}', got [{string.Join(", ", findings.Select(f => $"{f.Code}: {f.Message}"))}].");
}
