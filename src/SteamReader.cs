using System.Text;

namespace Si.ModInspector;

/// <summary>Reads the installed app build per side from local Steam manifests.</summary>
internal static class SteamReader
{
    private const int MaximumBytes = 1024 * 1024;

    internal static string AppId(SilicaSide side) => side == SilicaSide.Client ? "1494420" : "2738040";

    /// <summary>Returns one observation for each side, resolved or not.</summary>
    internal static ReaderResult<GameObservation> Read(
        IReadOnlyList<string> steamLibraries, IReadOnlyList<SteamManifestSelection> selections, Action? afterRead = null)
    {
        var findings = new List<EvidenceFinding>();
        var libraries = steamLibraries.Select(ScanFiles.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        findings.AddRange(libraries.Where(library => !Directory.Exists(library)).Select(library =>
            new EvidenceFinding("steam-library-missing", "Steam library does not exist or is not accessible.", library)));

        var games = new[] { SilicaSide.Client, SilicaSide.DedicatedServer }
            .Select(side => ReadSide(side, libraries, selections.FirstOrDefault(entry => entry.Side == side), afterRead))
            .ToArray();
        return new(games, findings);
    }

    private static GameObservation ReadSide(
        SilicaSide side, string[] libraries, SteamManifestSelection? selection, Action? afterRead)
    {
        var appId = AppId(side);
        if (selection is null && libraries.Length == 0)
        {
            return Unresolved(side, null, "steam-not-configured", "No Steam library or manifest is configured.");
        }

        var paths = selection is not null
            ? [selection.Path]
            : libraries.Select(library => Path.Combine(library, $"appmanifest_{appId}.acf")).ToArray();

        var candidates = new List<(string Path, byte[]? Content, bool Changed, string? Error)>();
        foreach (var path in paths)
        {
            try
            {
                var (content, changed) = ScanFiles.ReadStable(path, MaximumBytes, afterRead);
                candidates.Add((path, content, changed, null));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Not a candidate; reported below when no library holds the manifest.
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is InvalidDataException)
            {
                candidates.Add((path, null, false, ex.Message));
            }
        }

        if (candidates.Count == 0)
        {
            return Unresolved(side, selection?.Path, "manifest-missing", $"No app manifest was found for app {appId}.");
        }

        if (candidates.Count > 1)
        {
            var listed = string.Join("; ", candidates.Select(candidate => candidate.Path));
            return Unresolved(side, null, "manifest-ambiguous",
                $"Several manifests exist for app {appId}; select one with selectedManifests: {listed}");
        }

        var (manifest, bytes, moved, error) = candidates[0];
        if (bytes is null)
        {
            return Unresolved(side, manifest, "manifest-unreadable", $"Cannot read the app manifest: {error}");
        }

        if (moved)
        {
            return Unresolved(side, manifest, "manifest-changed", "The app manifest changed during the scan.");
        }

        string manifestAppId, installDirectory, buildId;
        try
        {
            var root = KeyValues.Parse(Encoding.UTF8.GetString(bytes));
            if (root is not [{ Children: { } state } only] || !only.Key.Equals("AppState", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Expected a single top-level AppState block.");
            }

            manifestAppId = Required(state, "appid");
            installDirectory = Required(state, "installdir");
            buildId = Required(state, "buildid");
            if (!IsPositiveNumber(manifestAppId) || !IsPositiveNumber(buildId))
            {
                throw new InvalidDataException("appid and buildid must be positive decimal numbers.");
            }

            if (installDirectory is "" or "." or ".." || installDirectory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new InvalidDataException("installdir must be a single directory name.");
            }
        }
        catch (InvalidDataException ex)
        {
            return Unresolved(side, manifest, "manifest-malformed", $"Malformed app manifest: {ex.Message}");
        }

        if (manifestAppId != appId)
        {
            return Unresolved(side, manifest, "manifest-app-mismatch", $"Manifest is for app {manifestAppId}, expected {appId}.");
        }

        var installation = Path.Combine(Path.GetDirectoryName(manifest)!, "common", installDirectory);
        if (!Directory.Exists(installation))
        {
            return Unresolved(side, manifest, "installation-missing",
                $"Manifest reports build {buildId}, but the installation directory is missing: {installation}");
        }

        if (!File.Exists(Path.Combine(installation, "Silica.exe")))
        {
            return Unresolved(side, manifest, "executable-missing",
                $"Manifest reports build {buildId}, but Silica.exe is missing in: {installation}");
        }

        var findings = new List<EvidenceFinding>();
        var mods = Path.Combine(installation, "Mods");
        if (!Directory.Exists(mods))
        {
            findings.Add(new("mods-directory-missing", "The installation has no Mods directory.", mods));
        }

        return new(side, appId, manifest, installation, buildId, findings);
    }

    private static GameObservation Unresolved(SilicaSide side, string? manifest, string code, string message) =>
        new(side, AppId(side), manifest, null, null, [new(code, message, manifest)]);

    private static string Required(IReadOnlyList<KeyValueEntry> state, string key)
    {
        var matches = state.Where(entry => entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches switch
        {
            [{ Value: { } value }] => value,
            [] => throw new InvalidDataException($"AppState has no '{key}'."),
            [_] => throw new InvalidDataException($"AppState '{key}' is not a value."),
            _ => throw new InvalidDataException($"AppState declares '{key}' more than once.")
        };
    }

    private static bool IsPositiveNumber(string value) =>
        value.Length > 0 && value[0] != '0' && value.All(char.IsAsciiDigit);
}
