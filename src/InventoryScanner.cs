namespace Si.ModInspector;

/// <summary>Runs the three readers and combines their observations.</summary>
internal static class InventoryScanner
{
    internal static Inventory Scan(ScanConfiguration configuration, GitClient? git = null)
    {
        var sources = SourceReader.Read(configuration.SourceRoots, git ?? new GitClient());
        var games = SteamReader.Read(configuration.SteamLibraries, configuration.SelectedManifests);
        var installations = SteamReader.ApplyInstallPaths(games.Items, configuration);
        var artifacts = ArtifactReader.Read(configuration, installations);
        return new(
            sources.Items,
            artifacts.Artifacts,
            artifacts.Dependencies,
            installations,
            [.. sources.Findings, .. games.Findings, .. artifacts.Findings]);
    }
}
