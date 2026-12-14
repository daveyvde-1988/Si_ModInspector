namespace Si.ModInspector;

/// <summary>Plain listing of the observations. Matching and classification are not performed here.</summary>
internal static class InventoryReport
{
    internal static void Write(TextWriter output, Inventory inventory)
    {
        Section(output, "Game installations");
        foreach (var game in inventory.Games)
        {
            output.WriteLine($"{Side(game.Side)} (app {game.AppId}): build {Value(game.BuildId)}");
            Field(output, "manifest", game.ManifestPath);
            Field(output, "installation", game.InstallationPath);
            Findings(output, game.Findings);
        }

        Section(output, "Source projects");
        foreach (var source in inventory.Sources)
        {
            output.WriteLine(Value(source.ProjectPath));
            Field(output, "project name", source.ProjectName);
            Field(output, "declared assembly", source.DeclaredAssemblyName);
            Field(output, "declared version", source.DeclaredVersion);
            Field(output, "target framework", source.DeclaredTargetFramework);
            Field(output, "side", source.Side is { } side ? $"{Side(side)} ({source.SideEvidence})" : null);
            Field(output, "repository", source.RepositoryRoot);
            Field(output, "checkout", $"{source.Checkout}, worktree {source.Worktree}");
            Field(output, "branch", source.Branch);
            Field(output, "revision", source.Revision);
            Findings(output, source.Findings);
        }

        Section(output, "DLLs");
        foreach (var artifact in inventory.Artifacts)
        {
            output.WriteLine($"{Side(artifact.Side)} {artifact.Role.ToString().ToLowerInvariant()}: {Value(artifact.Path)}");
            Field(output, "assembly", artifact.AssemblyName);
            Field(output, "assembly version", artifact.AssemblyVersion);
            Field(output, "informational version", artifact.InformationalVersion);
            Field(output, "recorded revision", artifact.RecordedRevision);
            Field(output, "sha256", artifact.Sha256);
            Findings(output, artifact.Findings);
        }

        Section(output, "Dependencies");
        foreach (var dependency in inventory.Dependencies)
        {
            output.WriteLine($"{Side(dependency.Side)} {Value(dependency.ModId)} / {Value(dependency.DependencyId)}: {Value(dependency.Path)}");
            Field(output, "sha256", dependency.Sha256);
            Findings(output, dependency.Findings);
        }

        Section(output, "Location findings");
        Findings(output, inventory.Findings);
    }

    private static void Section(TextWriter output, string title)
    {
        output.WriteLine();
        output.WriteLine($"== {title} ==");
    }

    private static void Field(TextWriter output, string name, string? value) =>
        output.WriteLine($"  {name}: {Value(value)}");

    private static void Findings(TextWriter output, IReadOnlyList<EvidenceFinding> findings)
    {
        foreach (var finding in findings)
        {
            var location = finding.Path is null ? "" : $" [{Value(finding.Path)}]";
            output.WriteLine($"  ! {finding.Code}: {Value(finding.Message)}{location}");
        }
    }

    private static string Side(SilicaSide side) => side == SilicaSide.Client ? "client" : "dedicatedServer";

    // Inspected files supply these strings, so control characters must not reach the terminal.
    private static string Value(string? value) =>
        value is null ? "not observed" : string.Concat(value.Select(c => char.IsControl(c) ? '?' : c));
}
