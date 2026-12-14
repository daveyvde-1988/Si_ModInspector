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
                $"Several manifests exist for app {appId}; choose the {Label(side)} folder under Configure paths " +
                $"(or use selectedManifests): {listed}");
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
            (manifestAppId, installDirectory, buildId) = ParseManifest(bytes);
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
        CheckModsDirectory(installation, findings);
        return new(side, appId, manifest, installation, buildId, findings);
    }

    /// <summary>Replaces the discovered observation for each side that has a user-selected installation folder.</summary>
    internal static GameObservation[] ApplyInstallPaths(IReadOnlyList<GameObservation> games, ScanConfiguration configuration) =>
        [.. games.Select(game => SelectedFolder(configuration, game.Side) is { } folder ? ReadInstallation(game.Side, folder) : game)];

    internal static string? SelectedFolder(ScanConfiguration configuration, SilicaSide side) =>
        side == SilicaSide.Client ? configuration.ClientInstallPath : configuration.DedicatedServerInstallPath;

    internal static string Label(SilicaSide side) => side == SilicaSide.Client ? "client" : "dedicated server";

    /// <summary>
    /// Observes an installation folder chosen by the user. The build ID comes from a Steam manifest that
    /// describes that folder. A folder without one is still inspected, with an unknown build.
    /// </summary>
    internal static GameObservation ReadInstallation(SilicaSide side, string folder)
    {
        var label = Label(side);
        if (!Path.IsPathFullyQualified(folder))
        {
            return Rejected("installation-path-invalid", $"The selected {label} folder is not a full path.");
        }

        var installation = ScanFiles.Normalize(folder);
        if (!Directory.Exists(installation))
        {
            return Rejected("installation-path-missing", $"The selected {label} folder was not found.");
        }

        if (!File.Exists(Path.Combine(installation, "Silica.exe")))
        {
            return Rejected("installation-path-invalid", $"The selected {label} folder does not contain Silica.exe.");
        }

        var other = side == SilicaSide.Client ? SilicaSide.DedicatedServer : SilicaSide.Client;
        var manifest = DescribingManifest(side, installation);
        if (manifest is null && InstallationSide(installation) == other)
        {
            return Rejected("installation-path-wrong-side",
                $"The selected {label} folder holds a Silica {Label(other)} installation.");
        }

        var findings = new List<EvidenceFinding>();
        if (manifest is null)
        {
            findings.Add(new("installation-build-unknown",
                $"No Steam app manifest describes the selected {label} folder, so its build ID is unknown.", installation));
        }
        CheckModsDirectory(installation, findings);
        return new(side, AppId(side), manifest?.Path, installation, manifest?.BuildId, findings);

        GameObservation Rejected(string code, string message) =>
            new(side, AppId(side), null, null, null, [new(code, message, folder)]);
    }

    /// <summary>Identifies which side a folder holds, from its Steam manifest or its game files.</summary>
    internal static SilicaSide? InstallationSide(string installation)
    {
        var client = DescribingManifest(SilicaSide.Client, installation) is not null;
        var server = DescribingManifest(SilicaSide.DedicatedServer, installation) is not null;
        if (client != server)
        {
            return client ? SilicaSide.Client : SilicaSide.DedicatedServer;
        }

        // The client ships native IL2CPP code. The dedicated server ships managed Mono assemblies.
        return File.Exists(Path.Combine(installation, "GameAssembly.dll")) ? SilicaSide.Client
            : File.Exists(Path.Combine(installation, "Silica_Data", "Managed", "SilicaCore.dll")) ? SilicaSide.DedicatedServer
            : null;
    }

    private static (string Path, string BuildId)? DescribingManifest(SilicaSide side, string installation)
    {
        var name = $"appmanifest_{AppId(side)}.acf";
        var parent = Path.GetDirectoryName(installation);
        var library = parent is not null && Path.GetFileName(parent).Equals("common", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(parent)
            : null;

        // SteamCMD keeps the manifest inside the installation. A Steam library keeps it two levels up
        // and names the folder it describes.
        var candidates = new List<(string Path, string? Folder)> { (Path.Combine(installation, "steamapps", name), null) };
        if (library is not null)
        {
            candidates.Add((Path.Combine(library, name), Path.GetFileName(installation)));
        }

        foreach (var (path, folder) in candidates)
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                var (content, changed) = ScanFiles.ReadStable(path, MaximumBytes);
                var (appId, directory, buildId) = ParseManifest(content);
                if (!changed && appId == AppId(side)
                    && (folder is null || directory.Equals(folder, StringComparison.OrdinalIgnoreCase)))
                {
                    return (path, buildId);
                }
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is InvalidDataException)
            {
                // An unreadable manifest cannot describe the folder.
            }
        }

        return null;
    }

    private static (string AppId, string InstallDirectory, string BuildId) ParseManifest(byte[] content)
    {
        var root = KeyValues.Parse(Encoding.UTF8.GetString(content));
        if (root is not [{ Children: { } state } only] || !only.Key.Equals("AppState", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Expected a single top-level AppState block.");
        }

        var appId = Required(state, "appid");
        var installDirectory = Required(state, "installdir");
        var buildId = Required(state, "buildid");
        if (!IsPositiveNumber(appId) || !IsPositiveNumber(buildId))
        {
            throw new InvalidDataException("appid and buildid must be positive decimal numbers.");
        }

        if (installDirectory is "" or "." or ".." || installDirectory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("installdir must be a single directory name.");
        }

        return (appId, installDirectory, buildId);
    }

    private static void CheckModsDirectory(string installation, List<EvidenceFinding> findings)
    {
        var mods = Path.Combine(installation, "Mods");
        if (!Directory.Exists(mods))
        {
            findings.Add(new("mods-directory-missing", "The installation has no Mods directory.", mods));
        }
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
