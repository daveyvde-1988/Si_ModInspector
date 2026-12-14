namespace Si.ModInspector;

internal sealed record PathStatus(bool Warning, string Text);

/// <summary>Plain-language checks for paths a user enters.</summary>
internal static class PathChecks
{
    private const int MaximumFolders = 2000;

    /// <summary>Trims the spaces and quotes that come with a path copied from Explorer.</summary>
    internal static string Clean(string? text) => (text ?? "").Trim().Trim('"').Trim();

    /// <summary>Returns why a path cannot be saved, or null. A missing folder can still be saved.</summary>
    internal static string? Syntax(string path)
    {
        if (path.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return "The path contains characters that Windows does not allow.";
        }

        return Path.IsPathFullyQualified(path) ? null : @"Enter a full path, such as D:\Games\Silica.";
    }

    internal static PathStatus Installation(SilicaSide side, string path)
    {
        if (Syntax(path) is { } problem)
        {
            return new(true, problem);
        }

        var game = SteamReader.ReadInstallation(side, path);
        if (game.InstallationPath is null)
        {
            return new(true, game.Findings[0].Message);
        }

        return game.BuildId is null
            ? new(false, "Found. The build ID is unknown because no Steam app manifest describes this folder.")
            : new(false, $"Found, build {game.BuildId}.");
    }

    internal static PathStatus Location(string path)
    {
        if (Syntax(path) is { } problem)
        {
            return new(true, problem);
        }

        var added = GameLocator.Classify([path]);
        if (added.Findings.Length > 0)
        {
            return new(true, added.Findings[0].Code == "custom-location-missing" ? "Folder not found." : "Silica not found here.");
        }

        if (added.Installations.Length == 0)
        {
            return new(false, "Steam library");
        }

        return SteamReader.InstallationSide(added.Installations[0]) is { } side
            ? new(false, $"Silica {SteamReader.Label(side)}")
            : new(true, "Use a field above.");
    }

    internal static PathStatus SourceFolder(string path) =>
        Contains(path, ".csproj", "C# project files (.csproj)", "bin", "obj", "node_modules");

    internal static PathStatus OutputFolder(string path) => Contains(path, ".dll", "DLL files", "obj", "ref", "refint");

    private static PathStatus Contains(string path, string extension, string what, params string[] skipped)
    {
        if (Syntax(path) is { } problem)
        {
            return new(true, problem);
        }

        if (!Directory.Exists(path))
        {
            return new(true, "Folder not found.");
        }

        var visited = 0;
        var tree = ScanFiles.Walk(path, child => !child.Name.StartsWith('.')
            && !skipped.Contains(child.Name, StringComparer.OrdinalIgnoreCase), []);
        foreach (var (_, entries) in tree)
        {
            if (entries.OfType<FileInfo>().Any(file => file.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase)))
            {
                return new(false, "OK");
            }

            if (++visited >= MaximumFolders)
            {
                return new(false, "Large folder, not fully checked.");
            }
        }

        return new(true, $"No {what} found.");
    }
}
