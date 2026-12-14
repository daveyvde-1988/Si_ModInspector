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
        var matches = configuration.Mods
            .OrderBy(mod => mod.Side)
            .ThenBy(mod => mod.ModId, StringComparer.OrdinalIgnoreCase)
            .Select(mod => (
                Mapping: mod,
                Source: MatchSource(mod, inventory.Sources),
                Compiled: MatchArtifact(mod, inventory.Artifacts, ArtifactRole.Compiled),
                Installed: MatchArtifact(mod, inventory.Artifacts, ArtifactRole.Installed)))
            .ToArray();

        var sourceClaims = matches.Where(match => match.Source.Source is not null)
            .ToLookup(match => match.Source.Source!.ProjectPath,
                match => (match.Mapping, match.Source.Basis), StringComparer.OrdinalIgnoreCase);
        var compiledClaims = matches.Where(match => match.Compiled.Artifact is not null)
            .ToLookup(match => match.Compiled.Artifact!.Path,
                match => (match.Mapping, match.Compiled.Basis), StringComparer.OrdinalIgnoreCase);
        var installedClaims = matches.Where(match => match.Installed.Artifact is not null)
            .ToLookup(match => match.Installed.Artifact!.Path,
                match => (match.Mapping, match.Installed.Basis), StringComparer.OrdinalIgnoreCase);

        var mods = new List<ModMatch>();
        foreach (var (mod, sourceMatch, compiledMatch, installedMatch) in matches)
        {
            var findings = new List<EvidenceFinding>();
            var source = sourceMatch;
            var compiled = compiledMatch;
            var installed = installedMatch;

            if (source.Source is { } project && ConflictingClaims(
                    sourceClaims[project.ProjectPath], project.Side is null, "source project", project.ProjectPath, findings))
            {
                source = new(MatchBasis.Ambiguous, null, source.Candidates);
            }

            if (compiled.Artifact is { } compiledDll && ConflictingClaims(
                    compiledClaims[compiledDll.Path], true, "compiled DLL", compiledDll.Path, findings))
            {
                compiled = new(MatchBasis.Ambiguous, null, compiled.Candidates);
            }

            if (installed.Artifact is { } installedDll && ConflictingClaims(
                    installedClaims[installedDll.Path], false, "installed DLL", installedDll.Path, findings))
            {
                installed = new(MatchBasis.Ambiguous, null, installed.Candidates);
            }

            var game = inventory.Games.FirstOrDefault(game => game.Side == mod.Side);
            var dependencies = inventory.Dependencies
                .Where(dependency => dependency.ModId.Equals(mod.ModId, StringComparison.OrdinalIgnoreCase)
                    && dependency.Side == mod.Side)
                .ToArray();
            AddDiscrepancies(mod, source, compiled, installed, findings);
            mods.Add(new(mod, source, compiled, installed, findings,
                Evaluate(mod, installed, game, dependencies, records)));
        }

        // Every selected observation is also present in its candidate list.
        var claimedSources = mods.SelectMany(mod => mod.Source.Candidates).ToHashSet();
        var claimedArtifacts = mods.SelectMany(mod => mod.Compiled.Candidates.Concat(mod.Installed.Candidates)).ToHashSet();
        return new(
            mods,
            [.. inventory.Sources.Where(source => !claimedSources.Contains(source))
                .OrderBy(source => source.ProjectPath, StringComparer.OrdinalIgnoreCase)],
            [.. inventory.Artifacts.Where(artifact => !claimedArtifacts.Contains(artifact))
                .OrderBy(artifact => artifact.Path, StringComparer.OrdinalIgnoreCase)]);
    }

    private static bool ConflictingClaims(
        IEnumerable<(ModMapping Mapping, MatchBasis Basis)> claims, bool allowShared, string role, string path,
        List<EvidenceFinding> findings)
    {
        var mappings = claims.ToArray();
        if (mappings.Length < 2)
        {
            return false;
        }

        if (allowShared && mappings.Length == 2 && mappings[0].Mapping.Side != mappings[1].Mapping.Side
            && mappings[0].Mapping.ModId.Equals(mappings[1].Mapping.ModId, StringComparison.OrdinalIgnoreCase)
            && mappings.All(claim => claim.Basis == MatchBasis.ExplicitSelector))
        {
            return false;
        }

        var labels = string.Join(", ", mappings.Select(claim => $"'{claim.Mapping.ModId}' ({claim.Mapping.Side})"));
        findings.Add(new("mapping-conflict", $"The same {role} is claimed by {labels}.", path));
        return true;
    }

    private static SourceMatch MatchSource(ModMapping mod, IReadOnlyList<SourceObservation> sources)
    {
        var candidates = mod.ProjectPath is { } selector
            ? sources.Where(source => source.ProjectPath.Equals(selector, StringComparison.OrdinalIgnoreCase)).ToArray()
            : sources.Where(source => source.DeclaredAssemblyName is { } assembly
                && assembly.Equals(mod.AssemblyName, StringComparison.OrdinalIgnoreCase)
                && (source.Side is null || source.Side == mod.Side)).ToArray();

        return candidates switch
        {
            [] => SourceMatch.Unmatched,
            [var candidate] when !ConflictingSourceSide(mod, candidate) =>
                new(mod.ProjectPath is null ? MatchBasis.UniqueCandidate : MatchBasis.ExplicitSelector, candidate, candidates),
            _ => new(MatchBasis.Ambiguous, null, candidates)
        };
    }

    private static bool ConflictingSourceSide(ModMapping mod, SourceObservation source) =>
        (source.Side is { } side && side != mod.Side)
        || source.Findings.Any(finding => finding.Code == "project-side-conflicting");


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

    private static void AddDiscrepancies(
        ModMapping mod, SourceMatch source, RoleMatch compiled, RoleMatch installed, List<EvidenceFinding> findings)
    {
        if (mod.ProjectPath is { } project && source.Basis == MatchBasis.Unmatched)
        {
            findings.Add(new("project-not-observed",
                "Configured project was not observed. Check the configured source roots.", project));
        }

        foreach (var candidate in source.Candidates.Where(candidate => candidate.Side is { } side && side != mod.Side))
        {
            findings.Add(new("project-side-mismatch",
                $"The configured {mod.Side} mapping conflicts with the project's {candidate.Side} evidence.",
                candidate.ProjectPath));
        }

        if (source.Source is { } checkout && compiled.Artifact is { } compiledDll)
        {
            if (checkout.Revision is { } revision && compiledDll.RecordedRevision is { } built
                && !revision.Equals(built, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new("source-revision-differs",
                    $"Source revision {revision} differs from the compiled artifact's recorded revision {built}.",
                    checkout.ProjectPath));
            }

            CheckDeclaredVersion(checkout, compiledDll, findings);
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
                    if (!HasHashReadFailure(builtArtifact) && !HasHashReadFailure(installedArtifact))
                    {
                        findings.Add(new("hash-comparison-unavailable",
                            "Compiled and installed artifacts could not be compared because a hash is unavailable.",
                            installedArtifact.Path));
                    }

                    break;
            }
        }

    }

    private static bool HasHashReadFailure(ArtifactObservation artifact) =>
        artifact.Sha256 is null && artifact.Findings.Any(finding =>
            finding.Code is "artifact-missing" or "artifact-locked" or "artifact-access-denied" or "artifact-unreadable");

    private static void CheckDeclaredVersion(
        SourceObservation source, ArtifactObservation compiled, List<EvidenceFinding> findings)
    {
        if (source.DeclaredVersion is not { } declared || ParseVersion(declared) is not { } sourceVersion)
        {
            return;
        }

        var reported = compiled.InformationalVersion;
        var origin = "informational version";
        var compiledVersion = reported is null ? null : ParseVersion(reported);
        if (compiledVersion is null && sourceVersion.Prerelease.Length == 0)
        {
            reported = compiled.AssemblyVersion;
            origin = "assembly version";
            compiledVersion = reported is null ? null : ParseVersion(reported);
        }

        if (compiledVersion is not null && sourceVersion != compiledVersion)
        {
            findings.Add(new("source-version-differs",
                $"Declared project Version {declared} differs from the compiled artifact's {origin} {reported}.",
                source.ProjectPath));
        }
    }

    private static (Version Number, string Prerelease)? ParseVersion(string text)
    {
        var version = text.Split('+', 2)[0].Split('-', 2);
        if (!Version.TryParse(version[0], out var number))
        {
            return null;
        }

        return (new(number.Major, number.Minor, Math.Max(number.Build, 0), Math.Max(number.Revision, 0)),
            version.Length == 2 ? version[1] : "");
    }


    private static CompatibilityResult Evaluate(
        ModMapping mod, RoleMatch installed, GameObservation? game,
        IReadOnlyList<DependencyObservation> dependencies, IReadOnlyList<CompatibilityRecord> records)
    {
        if (game?.BuildId is not { } build || game.InstallationPath is not { } installation)
        {
            return Unknown("The current game build for this side is unresolved, so no record can apply.");
        }

        if (installed.Basis == MatchBasis.Ambiguous)
        {
            return Unknown($"Installed artifact is ambiguous ({Paths(installed.Candidates)}).");
        }

        if (installed.Artifact is not { } artifact)
        {
            return Unknown("No installed artifact was observed for this mod.");
        }

        if (!ArtifactReader.IsUnderMods(installation, artifact.Path))
        {
            return Unknown("The artifact is outside the detected installation's Mods directory.");
        }

        if (artifact.Sha256 is not { } artifactHash)
        {
            return Unknown("The installed artifact hash is unavailable, so no record can apply.");
        }

        var applicable = records
            .Where(record => record.ModId.Equals(mod.ModId, StringComparison.OrdinalIgnoreCase)
                && record.Side == mod.Side && record.AppId == game.AppId)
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

        var successful = comparable
            .Where(record => record.Outcome == CompatibilityOutcome.Validated
                && record.ArtifactSha256.Equals(artifactHash, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(record => record.ValidationDate)
            .ThenBy(record => record.RecordId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var record in successful)
        {
            if (record.BuildId != build)
            {
                return new(CompatibilityState.ReviewRequired,
                    $"Record '{record.RecordId}' validated this artifact on build {record.BuildId}; " +
                    $"the current build is {build}.");
            }

            var changed = record.Dependencies.OrderBy(dependency => dependency.DependencyId, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(dependency => current.TryGetValue(dependency.DependencyId, out var hash)
                    && hash is { } observed
                    && !observed.Equals(dependency.Sha256, StringComparison.OrdinalIgnoreCase));
            if (changed is not null)
            {
                return new(CompatibilityState.ReviewRequired,
                    $"Record '{record.RecordId}' validated dependency '{changed.DependencyId}' as " +
                    $"{changed.Sha256}; the current hash differs.");
            }
        }

        if (successful is [var latest, ..])
        {
            return Unknown($"Record '{latest.RecordId}' validated this artifact, but the current " +
                "dependency evidence is incomplete, so the recorded tuple cannot be confirmed.");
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
