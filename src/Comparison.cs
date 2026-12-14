namespace Si.ModInspector;

internal enum MatchBasis
{
    ExplicitSelector,
    UniqueCandidate,
    Ambiguous,
    Unmatched
}

internal sealed record RoleMatch(
    MatchBasis Basis,
    ArtifactObservation? Artifact,
    IReadOnlyList<ArtifactObservation> Candidates)
{
    internal static readonly RoleMatch Unmatched = new(MatchBasis.Unmatched, null, []);
}

internal sealed record SourceMatch(
    MatchBasis Basis,
    SourceObservation? Source,
    IReadOnlyList<SourceObservation> Candidates)
{
    internal static readonly SourceMatch Unmatched = new(MatchBasis.Unmatched, null, []);
}

internal enum CompatibilityState
{
    Validated,
    Incompatible,
    ReviewRequired,
    Unknown
}

internal sealed record CompatibilityResult(CompatibilityState State, string Reason);

internal sealed record ModMatch(
    ModMapping Mapping,
    SourceMatch Source,
    RoleMatch Compiled,
    RoleMatch Installed,
    IReadOnlyList<EvidenceFinding> Discrepancies,
    CompatibilityResult Compatibility);

internal sealed record ComparisonResult(
    IReadOnlyList<ModMatch> Mods,
    IReadOnlyList<SourceObservation> UnmatchedSources,
    IReadOnlyList<ArtifactObservation> UnmatchedArtifacts);

/// <summary>
/// Pairs observations with configured mods and classifies installed artifacts against
/// compatibility records. Consumes evidence only; it performs no file I/O.
/// </summary>
internal static class Comparison
{
    internal static ComparisonResult Compare(
        ScanConfiguration configuration, Inventory inventory, IReadOnlyList<CompatibilityRecord> records)
    {
        var mods = configuration.Mods
            .OrderBy(mod => mod.Side)
            .ThenBy(mod => mod.ModId, StringComparer.OrdinalIgnoreCase)
            .Select(mod => Match(mod, inventory, records))
            .ToArray();

        var claimedSources = new HashSet<SourceObservation>();
        var claimedArtifacts = new HashSet<ArtifactObservation>();
        foreach (var mod in mods)
        {
            if (mod.Source.Source is { } source)
            {
                claimedSources.Add(source);
            }

            foreach (var candidate in mod.Source.Candidates)
            {
                claimedSources.Add(candidate);
            }

            if (mod.Compiled.Artifact is { } compiled)
            {
                claimedArtifacts.Add(compiled);
            }

            if (mod.Installed.Artifact is { } installed)
            {
                claimedArtifacts.Add(installed);
            }

            foreach (var candidate in mod.Compiled.Candidates)
            {
                claimedArtifacts.Add(candidate);
            }

            foreach (var candidate in mod.Installed.Candidates)
            {
                claimedArtifacts.Add(candidate);
            }
        }

        return new(
            mods,
            [.. inventory.Sources.Where(source => !claimedSources.Contains(source))
                .OrderBy(source => source.ProjectPath, StringComparer.OrdinalIgnoreCase)],
            [.. inventory.Artifacts.Where(artifact => !claimedArtifacts.Contains(artifact))
                .OrderBy(artifact => artifact.Path, StringComparer.OrdinalIgnoreCase)]);
    }

    private static ModMatch Match(ModMapping mod, Inventory inventory, IReadOnlyList<CompatibilityRecord> records)
    {
        var source = MatchSource(mod, inventory.Sources);
        var compiled = MatchArtifact(mod, inventory.Artifacts, ArtifactRole.Compiled);
        var installed = MatchArtifact(mod, inventory.Artifacts, ArtifactRole.Installed);
        var game = inventory.Games.FirstOrDefault(game => game.Side == mod.Side);
        var dependencies = inventory.Dependencies
            .Where(dependency => dependency.ModId.Equals(mod.ModId, StringComparison.OrdinalIgnoreCase)
                && dependency.Side == mod.Side)
            .ToArray();

        return new(mod, source, compiled, installed,
            Discrepancies(mod, source, compiled, installed),
            Evaluate(mod, installed, game, dependencies, records));
    }

    private static SourceMatch MatchSource(ModMapping mod, IReadOnlyList<SourceObservation> sources)
    {
        if (mod.ProjectPath is { } selector)
        {
            var explicitSources = sources
                .Where(source => source.ProjectPath.Equals(selector, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (explicitSources.Length == 1)
            {
                return new(MatchBasis.ExplicitSelector, explicitSources[0], explicitSources);
            }

            return SourceMatch.Unmatched;
        }

        var candidates = sources
            .Where(source => source.DeclaredAssemblyName is { } assembly
                && assembly.Equals(mod.AssemblyName, StringComparison.OrdinalIgnoreCase)
                && (source.Side is null || source.Side == mod.Side))
            .ToArray();
        return candidates.Length switch
        {
            0 => SourceMatch.Unmatched,
            1 => new(MatchBasis.UniqueCandidate, candidates[0], candidates),
            _ => new(MatchBasis.Ambiguous, null, candidates)
        };
    }

    private static RoleMatch MatchArtifact(
        ModMapping mod, IReadOnlyList<ArtifactObservation> artifacts, ArtifactRole role)
    {
        var selector = role == ArtifactRole.Compiled ? mod.CompiledPath : mod.InstalledPath;
        if (selector is { } path)
        {
            var explicitArtifacts = artifacts
                .Where(artifact => artifact.Side == mod.Side && artifact.Role == role
                    && artifact.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (explicitArtifacts.Length == 1)
            {
                return new(MatchBasis.ExplicitSelector, explicitArtifacts[0], explicitArtifacts);
            }

            return RoleMatch.Unmatched;
        }

        var candidates = artifacts
            .Where(artifact => artifact.Side == mod.Side && artifact.Role == role
                && artifact.AssemblyName is { } assembly
                && assembly.Equals(mod.AssemblyName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return candidates.Length switch
        {
            0 => RoleMatch.Unmatched,
            1 => new(MatchBasis.UniqueCandidate, candidates[0], candidates),
            _ => new(MatchBasis.Ambiguous, null, candidates)
        };
    }

    private static EvidenceFinding[] Discrepancies(
        ModMapping mod, SourceMatch source, RoleMatch compiled, RoleMatch installed)
    {
        var findings = new List<EvidenceFinding>();
        if (mod.ProjectPath is { } project && source.Source is null)
        {
            findings.Add(new("project-not-observed",
                "Configured project was not observed; it may lie outside the configured source roots.", project));
        }

        if (source.Source is { } checkout)
        {
            if (checkout.Worktree == WorktreeState.Dirty)
            {
                findings.Add(new("source-dirty", "The checkout has uncommitted changes.", checkout.ProjectPath));
            }

            if (checkout.Revision is { } revision
                && compiled.Artifact?.RecordedRevision is { } built
                && !revision.Equals(built, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new("source-revision-differs",
                    $"Source revision {revision} differs from the compiled artifact's recorded revision {built}.",
                    checkout.ProjectPath));
            }
        }

        if (compiled.Artifact is { } builtArtifact && installed.Artifact is { } installedArtifact)
        {
            switch ((builtArtifact.Sha256, installedArtifact.Sha256))
            {
                case ( { } compiledHash, { } installedHash ) when compiledHash.Equals(installedHash, StringComparison.OrdinalIgnoreCase):
                    break;
                case ( { } compiledHash, { } installedHash ):
                    var detail = builtArtifact.AssemblyVersion is { } version
                        && version.Equals(installedArtifact.AssemblyVersion, StringComparison.OrdinalIgnoreCase)
                        ? $" although both declare assembly version {version}"
                        : "";
                    findings.Add(new("compiled-installed-hash-differs",
                        $"Compiled and installed bytes differ{detail}.",
                        installedArtifact.Path));
                    break;
                default:
                    if (!builtArtifact.Findings.Any(finding => finding.Code == "artifact-missing")
                        && !installedArtifact.Findings.Any(finding => finding.Code == "artifact-missing"))
                    {
                        findings.Add(new("hash-comparison-unavailable",
                            "Compiled and installed artifacts could not be compared because a hash is unavailable.",
                            installedArtifact.Path));
                    }

                    break;
            }
        }

        return [.. findings];
    }

    private static CompatibilityResult Evaluate(
        ModMapping mod, RoleMatch installed, GameObservation? game,
        IReadOnlyList<DependencyObservation> dependencies, IReadOnlyList<CompatibilityRecord> records)
    {
        if (installed.Basis == MatchBasis.Ambiguous)
        {
            return Unknown($"Installed artifact is ambiguous: {installed.Candidates.Count} candidates " +
                $"({Paths(installed.Candidates)}).");
        }

        if (installed.Artifact is not { } artifact)
        {
            return Unknown("No installed artifact was observed for this mod.");
        }

        if (artifact.Sha256 is not { } artifactHash)
        {
            return Unknown("The installed artifact hash is unavailable, so no record can apply.");
        }

        if (game?.BuildId is not { } build)
        {
            return Unknown("The current game build for this side is unresolved, so no record can apply.");
        }

        var applicable = records
            .Where(record => record.ModId.Equals(mod.ModId, StringComparison.OrdinalIgnoreCase)
                && record.Side == mod.Side)
            .ToArray();
        if (applicable.Length == 0)
        {
            return Unknown($"No compatibility record for mod '{mod.ModId}' on this side.");
        }

        var configuredIds = mod.Dependencies.Select(dependency => dependency.DependencyId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var current = dependencies.ToDictionary(dependency => dependency.DependencyId, dependency => dependency.Sha256,
            StringComparer.OrdinalIgnoreCase);
        var comparable = applicable.Where(record => SameSet(record.Dependencies.Select(d => d.DependencyId), configuredIds)).ToArray();
        var otherSets = applicable.Length - comparable.Length;

        var exact = comparable
            .Where(record => record.ArtifactSha256.Equals(artifactHash, StringComparison.OrdinalIgnoreCase)
                && record.BuildId == build
                && record.Dependencies.All(dependency =>
                    current.TryGetValue(dependency.DependencyId, out var hash)
                    && hash is { } observed
                    && observed.Equals(dependency.Sha256, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(record => record.RecordId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (exact.Length > 0)
        {
            var outcomes = exact.Select(record => record.Outcome).Distinct().ToArray();
            if (outcomes.Length > 1)
            {
                return Unknown($"Applicable records conflict on the same observed tuple: {Ids(exact)}.");
            }

            return outcomes[0] == CompatibilityOutcome.Validated
                ? Validated(exact[0])
                : Incompatible(exact[0]);
        }

        // A validation of this exact artifact still identifies the installed bytes even when the
        // environment moved; that is a review, not a validation of the current tuple.
        var successful = comparable
            .Where(record => record.Outcome == CompatibilityOutcome.Validated
                && record.ArtifactSha256.Equals(artifactHash, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(record => record.ValidationDate)
            .ThenBy(record => record.RecordId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (successful is [var record, ..])
        {
            if (record.BuildId != build)
            {
                return new(CompatibilityState.ReviewRequired,
                    $"Record '{record.RecordId}' validated this artifact on build {record.BuildId}; " +
                    $"the current build is {build}.");
            }

            var changed = record.Dependencies.FirstOrDefault(dependency =>
                current.TryGetValue(dependency.DependencyId, out var hash)
                && hash is { } observed
                && !observed.Equals(dependency.Sha256, StringComparison.OrdinalIgnoreCase));
            if (changed is not null)
            {
                return new(CompatibilityState.ReviewRequired,
                    $"Record '{record.RecordId}' validated dependency '{changed.DependencyId}' as " +
                    $"{changed.Sha256}; the current hash differs.");
            }

            return Unknown($"Record '{record.RecordId}' validated this artifact, but the current build or " +
                $"dependency evidence is incomplete, so the recorded tuple cannot be confirmed.");
        }

        var note = otherSets > 0
            ? $" {otherSets} record(s) use a different dependency set and require new evidence."
            : "";
        return Unknown($"No comparable record matches the installed artifact hash.{note}");
    }

    private static bool SameSet(IEnumerable<string> left, IReadOnlySet<string> right)
    {
        var set = left.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return set.Count == right.Count && set.SetEquals(right);
    }

    private static CompatibilityResult Validated(CompatibilityRecord record) =>
        new(CompatibilityState.Validated,
            $"Record '{record.RecordId}' validated this exact tuple on {record.ValidationDate:yyyy-MM-dd}: " +
            $"{record.Scenario} (evidence: {record.EvidenceReference}).");

    private static CompatibilityResult Incompatible(CompatibilityRecord record) =>
        new(CompatibilityState.Incompatible,
            $"Record '{record.RecordId}' marked this exact tuple incompatible on " +
            $"{record.ValidationDate:yyyy-MM-dd}: {record.Scenario} (evidence: {record.EvidenceReference}).");

    private static CompatibilityResult Unknown(string reason) => new(CompatibilityState.Unknown, reason);

    private static string Ids(IEnumerable<CompatibilityRecord> records) =>
        string.Join(", ", records.Select(record => $"'{record.RecordId}'"));

    private static string Paths(IEnumerable<ArtifactObservation> artifacts) =>
        string.Join(", ", artifacts.Select(artifact => artifact.Path));
}
