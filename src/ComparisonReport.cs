namespace Si.ModInspector;

/// <summary>Renders matched mods, their discrepancies and compatibility classification.</summary>
internal static class ComparisonReport
{
    internal static void Write(TextWriter output, ComparisonResult comparison)
    {
        Section(output, "Mods and compatibility");
        foreach (var mod in comparison.Mods)
        {
            WriteMod(output, mod);
        }

        if (comparison.Mods.Count == 0)
        {
            output.WriteLine("No mods are configured.");
        }

        Section(output, "Unmatched observations");
        foreach (var source in comparison.UnmatchedSources)
        {
            output.WriteLine($"source: {Value(source.ProjectPath)} (project name {Value(source.ProjectName)})");
        }

        foreach (var artifact in comparison.UnmatchedArtifacts)
        {
            output.WriteLine($"{Side(artifact.Side)} {artifact.Role.ToString().ToLowerInvariant()}: {Value(artifact.Path)}");
        }

        if (comparison.UnmatchedSources.Count == 0 && comparison.UnmatchedArtifacts.Count == 0)
        {
            output.WriteLine("none");
        }
    }

    private static void WriteMod(TextWriter output, ModMatch mod)
    {
        var mapping = mod.Mapping;
        output.WriteLine();
        output.WriteLine($"Mod {Value(mapping.DisplayLabel)} ({Value(mapping.ModId)}) — {Side(mapping.Side)}");
        Field(output, "assembly", mapping.AssemblyName);

        output.WriteLine($"  source: {Basis(mod.Source.Basis)}");
        if (mod.Source.Source is { } source)
        {
            output.WriteLine($"    {Value(source.ProjectPath)}");
            Field(output, "repository", source.RepositoryRoot);
            Field(output, "declared version", source.DeclaredVersion);
            Field(output, "revision", source.Revision);
        }
        else if (mod.Source.Candidates.Count > 0)
        {
            foreach (var candidate in mod.Source.Candidates)
            {
                output.WriteLine($"    {Value(candidate.ProjectPath)}");
            }
        }

        WriteArtifact(output, "compiled", mod.Compiled);
        WriteArtifact(output, "installed", mod.Installed);

        if (mod.Compiled.Artifact is { } compiled && mod.Installed.Artifact is { } installed
            && compiled.Sha256 is { } compiledHash && installed.Sha256 is { } installedHash
            && compiledHash.Equals(installedHash, StringComparison.OrdinalIgnoreCase))
        {
            output.WriteLine("  compiled and installed hashes match.");
        }

        foreach (var finding in mod.Discrepancies)
        {
            var location = finding.Path is null ? "" : $" [{Value(finding.Path)}]";
            output.WriteLine($"  ! {finding.Code}: {Value(finding.Message)}{location}");
        }

        output.WriteLine($"  compatibility: {Label(mod.Compatibility.State)} — {Value(mod.Compatibility.Reason)}");
    }

    private static string Label(CompatibilityState state) => state switch
    {
        CompatibilityState.Validated => "VALIDATED",
        CompatibilityState.Incompatible => "INCOMPATIBLE",
        CompatibilityState.ReviewRequired => "REVIEW REQUIRED",
        _ => "UNKNOWN"
    };

    private static void WriteArtifact(TextWriter output, string role, RoleMatch match)
    {
        output.WriteLine($"  {role}: {Basis(match.Basis)}");
        if (match.Artifact is not { } artifact)
        {
            foreach (var candidate in match.Candidates)
            {
                WriteArtifactDetail(output, candidate);
            }

            return;
        }

        WriteArtifactDetail(output, artifact);
    }

    private static void WriteArtifactDetail(TextWriter output, ArtifactObservation artifact)
    {
        output.WriteLine($"    {Value(artifact.Path)}");
        Field(output, "assembly", artifact.AssemblyName);
        Field(output, "assembly version", artifact.AssemblyVersion);
        Field(output, "informational version", artifact.InformationalVersion);
        Field(output, "recorded revision", artifact.RecordedRevision);
        Field(output, "sha256", artifact.Sha256);
        Findings(output, artifact.Findings);
    }

    private static string Basis(MatchBasis basis) => basis switch
    {
        MatchBasis.ExplicitSelector => "explicit selector",
        MatchBasis.UniqueCandidate => "unique assembly name match",
        MatchBasis.Ambiguous => "ambiguous",
        _ => "not observed"
    };

    private static void Section(TextWriter output, string title)
    {
        output.WriteLine();
        output.WriteLine($"== {title} ==");
    }

    private static void Field(TextWriter output, string name, string? value) =>
        output.WriteLine($"    {name}: {Value(value)}");

    private static void Findings(TextWriter output, IReadOnlyList<EvidenceFinding> findings)
    {
        foreach (var finding in findings)
        {
            var location = finding.Path is null ? "" : $" [{Value(finding.Path)}]";
            output.WriteLine($"    ! {finding.Code}: {Value(finding.Message)}{location}");
        }
    }

    private static string Side(SilicaSide side) => side == SilicaSide.Client ? "client" : "dedicatedServer";

    // Inspected files supply these strings, so control characters must not reach the terminal.
    private static string Value(string? value) =>
        value is null ? "not observed" : string.Concat(value.Select(c => char.IsControl(c) ? '?' : c));
}
