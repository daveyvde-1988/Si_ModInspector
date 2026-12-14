namespace Si.ModInspector;

internal enum LocationOrigin
{
    Automatic,
    Manual
}

internal sealed record AdditionalLocations(string[] Libraries, string[] Installations, EvidenceFinding[] Findings);

internal sealed record LocatedGames(
    GameObservation[] Games,
    IReadOnlyDictionary<SilicaSide, LocationOrigin> Origins,
    string[] AdditionalLibraries,
    EvidenceFinding[] Findings);

/// <summary>Combines automatic Steam discovery with the locations a user has added or selected.</summary>
internal static class GameLocator
{
    /// <summary>Sorts user-added folders into Steam libraries and standalone installations.</summary>
    internal static AdditionalLocations Classify(IReadOnlyList<string> locations)
    {
        var libraries = new List<string>();
        var installations = new List<string>();
        var findings = new List<EvidenceFinding>();
        foreach (var location in locations.Select(ScanFiles.Normalize).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(location))
            {
                findings.Add(new("custom-location-missing", "The added folder was not found.", location));
                continue;
            }

            if (File.Exists(Path.Combine(location, "Silica.exe")))
            {
                installations.Add(location);
                continue;
            }

            var steamApps = Path.Combine(location, "steamapps");
            var library = Directory.Exists(steamApps) ? steamApps : location;
            if (!IsSteamLibrary(library))
            {
                findings.Add(new("custom-location-unrecognized",
                    "No Steam library or Silica installation was found in the added folder.", location));
                continue;
            }
            libraries.Add(library);
        }

        return new([.. libraries], [.. installations], [.. findings]);
    }

    internal static LocatedGames Locate(ScanConfiguration configuration, IReadOnlyList<string> automaticLibraries)
    {
        var added = Classify(configuration.SteamLibraries);
        var findings = added.Findings.ToList();
        var libraries = automaticLibraries.Concat(added.Libraries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var read = SteamReader.Read(libraries, configuration.SelectedManifests);
        findings.AddRange(read.Findings);

        var standalone = added.Installations
            .Select(path => (Path: path, Side: SteamReader.InstallationSide(path))).ToArray();
        findings.AddRange(standalone.Where(item => item.Side is null).Select(item => new EvidenceFinding(
            "custom-location-unrecognized",
            "The added folder could not be identified as a client or a server. Select it as one of them instead.",
            item.Path)));

        var origins = new Dictionary<SilicaSide, LocationOrigin>();
        var games = read.Items.Select(game =>
        {
            var side = game.Side;
            var folders = standalone.Where(item => item.Side == side).Select(item => item.Path).ToArray();
            var selected = SteamReader.SelectedFolder(configuration, side);
            if (selected is null && game.InstallationPath is null && folders.Length == 1)
            {
                selected = folders[0];
            }

            if (selected is not null)
            {
                origins[side] = LocationOrigin.Manual;
                return SteamReader.ReadInstallation(side, selected);
            }

            if (game.InstallationPath is null && folders.Length > 1)
            {
                findings.Add(new("custom-location-ambiguous",
                    $"Several added folders hold a Silica {SteamReader.Label(side)} installation. " +
                    $"Select the {SteamReader.Label(side)} folder to choose one."));
            }
            else
            {
                findings.AddRange(folders.Where(path =>!path.Equals(game.InstallationPath, StringComparison.OrdinalIgnoreCase))
                    .Select(path => new EvidenceFinding("custom-location-unused",
                        $"Another {SteamReader.Label(side)} installation was found first. " +
                        $"Select this folder as the {SteamReader.Label(side)} folder to inspect it.", path)));
            }

            var fromAutomatic = configuration.SelectedManifests.All(selection => selection.Side != side)
                && (game.ManifestPath is not { } manifest
                    || automaticLibraries.Contains(Path.GetDirectoryName(manifest), StringComparer.OrdinalIgnoreCase));
            origins[side] = fromAutomatic ? LocationOrigin.Automatic : LocationOrigin.Manual;
            return game;
        }).ToArray();

        return new(games, origins, added.Libraries, [.. findings]);
    }

    /// <summary>Findings that point at a location the user configured and can correct.</summary>
    internal static bool IsPathWarning(string code) =>
        code.StartsWith("custom-location-", StringComparison.Ordinal)
        || code.StartsWith("installation-path-", StringComparison.Ordinal)
        || code is "source-root-missing" or "compiled-root-missing";

    private static bool IsSteamLibrary(string directory)
    {
        try
        {
            return Directory.Exists(Path.Combine(directory, "common"))
                || Directory.EnumerateFiles(directory, "appmanifest_*.acf").Any();
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            return false;
        }
    }
}
