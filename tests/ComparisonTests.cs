using Si.ModInspector;
using static Check;

internal static class ComparisonTests
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string HashC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    internal static (string, Action)[] All =>
    [
        ("match: explicit selectors win and unique candidates pair", ExplicitAndUnique),
        ("match: same-name candidates on one side are ambiguous", Ambiguous),
        ("match: the other side and unidentified files are ineligible", Ineligible),
        ("match: hash-equal pairs match and hash-different pairs are discrepant", HashPairs),
        ("match: source revision and declared version are separate findings", SourceFindings),
        ("match: conflicting mappings cannot claim the same source or DLL", MappingClaims),
        ("match: side-neutral source can be shared explicitly across sides", SourceSides),
        ("compatibility: older records can establish drift despite incomplete newer records", OlderEvidence),

        ("compatibility: the classification matrix covers every rule", Matrix),
        ("compatibility: a validated artifact survives source drift", ValidatedDespiteSource)
    ];

    private static void ExplicitAndUnique()
    {
        var mapped = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mapped.dll", sha: HashA);
        var other = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Other.dll", sha: HashB);
        var installed = Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mapped.dll", sha: HashA);
        var source = Source(side: SilicaSide.Client);
        var inventory = Inventory([source], [mapped, other, installed]);
        var config = new ScanConfiguration
        {
            SchemaVersion = 1,
            Mods = [Mapping(compiledPath: mapped.Path, installedPath: installed.Path, projectPath: source.ProjectPath)]
        };

        var match = Comparison.Compare(config, inventory, []).Mods.Single();
        Equal(match.Source.Basis, MatchBasis.ExplicitSelector, "source basis");
        Equal(match.Source.Source, source, "source observation");
        Equal(match.Compiled.Basis, MatchBasis.ExplicitSelector, "compiled basis");
        Equal(match.Compiled.Artifact, mapped, "mapped artifact wins");
        Equal(match.Installed.Basis, MatchBasis.ExplicitSelector, "installed basis");
        Require(match.Discrepancies.Count == 0, "A matching pair has no discrepancy.");
        Contains(match.Compatibility.Reason, "No compatibility record");

        var implicitMatch = Comparison.Compare(config with { Mods = [Mapping()] }, Inventory([source], [mapped, installed]),
            []).Mods.Single();
        Equal(implicitMatch.Compiled.Basis, MatchBasis.UniqueCandidate, "unique candidate");
        Equal(implicitMatch.Compiled.Artifact, mapped, "unique candidate observation");
        Equal(implicitMatch.Source.Basis, MatchBasis.UniqueCandidate, "unique source candidate");
    }

    private static void Ambiguous()
    {
        var first = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\One.dll");
        var second = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Two.dll");
        var installedOne = Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\One.dll", sha: HashA);
        var installedTwo = Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Two.dll", sha: HashB);
        var config = new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] };

        var match = Comparison.Compare(config, Inventory([], [first, second]), []).Mods.Single();
        Equal(match.Compiled.Basis, MatchBasis.Ambiguous, "compiled basis");
        Equal(match.Compiled.Artifact, null, "no chosen artifact");
        Equal(match.Compiled.Candidates.Count, 2, "candidates");

        var ambiguousInstall = Comparison.Compare(config,
            Inventory([], [installedOne, installedTwo]), []).Mods.Single();
        Contains(ambiguousInstall.Compatibility.Reason, "ambiguous");
        Equal(ambiguousInstall.Compatibility.State, CompatibilityState.Unknown, "ambiguous installed state");

        // An explicit selector still resolves the pair and claims only the mapped file.
        var mapped = Comparison.Compare(
            config with { Mods = [Mapping(compiledPath: first.Path)] }, Inventory([], [first, second]), []).Mods.Single();
        Equal(mapped.Compiled.Basis, MatchBasis.ExplicitSelector, "explicit selector wins");
        Equal(mapped.Compiled.Artifact, first, "mapped artifact chosen");
        Contains(mapped.Compatibility.Reason, "No installed artifact");
    }

    private static void Ineligible()
    {
        var server = Artifact(SilicaSide.DedicatedServer, ArtifactRole.Compiled, @"C:\server\Mod.dll");
        var native = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Native.dll", assembly: null, sha: HashA);
        var config = new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] };

        var match = Comparison.Compare(config, Inventory([], [server, native]), []).Mods.Single();
        Equal(match.Compiled.Basis, MatchBasis.Unmatched, "other side and unidentified files are ineligible");

        var comparison = Comparison.Compare(new ScanConfiguration { SchemaVersion = 1 }, Inventory([Source()], [server, native]), []);
        Equal(comparison.UnmatchedSources.Count, 1, "unmatched source");
        Equal(comparison.UnmatchedArtifacts.Count, 2, "unmatched artifacts");
    }

    private static void HashPairs()
    {
        var equal = Comparison.Compare(new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] },
            Inventory([], [Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll", sha: HashA),
                Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", sha: HashA)]), [])
            .Mods.Single();
        Require(equal.Discrepancies.Count == 0, "Hash-equal pairs are not discrepant.");

        var sameVersion = Comparison.Compare(new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] },
            Inventory([], [Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll", version: "1.0.0.0", sha: HashA),
                Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", version: "1.0.0.0", sha: HashB)]), [])
            .Mods.Single();
        HasCode(sameVersion.Discrepancies, "compiled-installed-hash-differs");
        Contains(sameVersion.Discrepancies.Single().Message, "1.0.0.0");

        var differentVersion = Comparison.Compare(new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] },
            Inventory([], [Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll", version: "1.0.0.0", sha: HashA),
                Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", version: "2.0.0.0", sha: HashB)]), [])
            .Mods.Single();
        HasCode(differentVersion.Discrepancies, "compiled-installed-hash-differs");
        Require(!differentVersion.Discrepancies.Single().Message.Contains("1.0.0.0"), "Different versions need no same-version note.");

        var unavailable = Comparison.Compare(new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] },
            Inventory([], [Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll", sha: null),
                Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", sha: HashB)]), [])
            .Mods.Single();
        HasCode(unavailable.Discrepancies, "hash-comparison-unavailable");

        var missing = Comparison.Compare(new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] },
            Inventory([], [Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll",
                findings: [new("artifact-missing", "File does not exist.")]),
                Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", sha: HashB)]), [])
            .Mods.Single();
        Require(!missing.Discrepancies.Any(finding => finding.Code == "hash-comparison-unavailable"),
            "A missing file is already reported as artifact-missing.");
    }

    private static void SourceFindings()
    {
        var source = Source(revision: new string('1', 40)) with { DeclaredVersion = "1.2.3-beta" };
        var compiled = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll",
            revision: new string('2', 40), version: "9.0.0.0") with { InformationalVersion = "1.2.3+abcdef" };
        var config = new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] };
        var drifted = Comparison.Compare(config, Inventory([source], [compiled]), []).Mods.Single();
        HasCode(drifted.Discrepancies, "source-revision-differs");
        HasCode(drifted.Discrepancies, "source-version-differs");
        Contains(drifted.Discrepancies.Single(finding => finding.Code == "source-version-differs").Message,
            "informational version");
        Require(drifted.Discrepancies.All(finding => finding.Code != "source-dirty"), "Git state belongs to the repository.");

        var aligned = Comparison.Compare(config, Inventory(
            [source with { DeclaredVersion = "1.2.3.0", Revision = compiled.RecordedRevision }], [compiled]), []).Mods.Single();
        Require(aligned.Discrepancies.Count == 0, "Zero-padded versions and build metadata should not cause drift.");

        var fallback = Comparison.Compare(config, Inventory(
            [source with { DeclaredVersion = "1.2.3" }], [compiled with { InformationalVersion = null }]), []).Mods.Single();
        HasCode(fallback.Discrepancies, "source-version-differs");
        var unknown = Comparison.Compare(config, Inventory(
            [source with { DeclaredVersion = null }], [compiled]), []).Mods.Single();
        Require(unknown.Discrepancies.All(finding => finding.Code != "source-version-differs"), "Missing source version is not drift.");

        var selected = config with { Mods = [Mapping(projectPath: @"C:\elsewhere\Example.csproj")] };
        HasCode(Comparison.Compare(selected, Inventory(), []).Mods.Single().Discrepancies, "project-not-observed");
    }

    private static void MappingClaims()
    {
        var source = Source();
        var compiled = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll");
        var installed = Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll");
        var explicitMapping = Mapping(source.ProjectPath, compiled.Path, installed.Path);
        var otherMapping = Mapping() with { ModId = "other" };
        var configuration = new ScanConfiguration { SchemaVersion = 1, Mods = [explicitMapping, otherMapping] };
        var inventory = Inventory([source], [compiled, installed]) with { Dependencies = [Dependency("loader", HashB)] };

        foreach (var match in Comparison.Compare(configuration, inventory, [Record("pass")]).Mods)
        {
            Equal(match.Source.Basis, MatchBasis.Ambiguous, "contested project");
            Equal(match.Compiled.Basis, MatchBasis.Ambiguous, "contested compiled artifact");
            Equal(match.Installed.Basis, MatchBasis.Ambiguous, "contested installation");
            Equal(match.Discrepancies.Count(finding => finding.Code == "mapping-conflict"), 3, "one finding per contested role");
            Equal(match.Compatibility.State, CompatibilityState.Unknown, "contested installed evidence cannot validate");
        }

        // Two different roles can refer to the same file, and dependency paths can be reused.
        var direct = installed with { Role = ArtifactRole.Compiled };
        var legitimate = Comparison.Compare(configuration with { Mods = [Mapping()] },
            inventory with { Artifacts = [direct, installed] }, [Record("pass")]).Mods.Single();
        Equal(legitimate.Compatibility.State, CompatibilityState.Validated, "role sharing");
    }

    private static void SourceSides()
    {
        var source = Source();
        var compiled = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll");
        var client = Mapping(projectPath: source.ProjectPath, compiledPath: compiled.Path);
        var server = client with { Side = SilicaSide.DedicatedServer };
        var config = new ScanConfiguration { SchemaVersion = 1, Mods = [client, server] };
        var shared = Comparison.Compare(config,
            Inventory([source], [compiled, compiled with { Side = SilicaSide.DedicatedServer }]), []).Mods;
        Require(shared.All(match => match.Source.Basis == MatchBasis.ExplicitSelector
            && match.Compiled.Basis == MatchBasis.ExplicitSelector), "Shared explicit build inputs are legitimate.");

        var inference = config with { Mods = [client with { ProjectPath = null }, server with { ProjectPath = null }] };
        Require(Comparison.Compare(inference, Inventory([source]), []).Mods.All(match => match.Source.Basis == MatchBasis.Ambiguous),
            "Cross-side claims need explicit shared mappings.");
        var unambiguous = Comparison.Compare(inference with { Mods = [inference.Mods[1]] }, Inventory([source]), []).Mods.Single();
        Equal(unambiguous.Source.Basis, MatchBasis.UniqueCandidate, "a side-neutral source is eligible for the server");
        var conflicting = source with { Findings = [new("project-side-conflicting", "Conflicting side evidence")] };
        Equal(Comparison.Compare(config, Inventory([conflicting]), []).Mods[0].Source.Basis, MatchBasis.Ambiguous,
            "conflicting side evidence cannot become unknown side");
        var clientSource = source with { Side = SilicaSide.Client };
        var serverMatch = Comparison.Compare(config, Inventory([clientSource]), []).Mods[1];
        Equal(serverMatch.Source.Basis, MatchBasis.Ambiguous, "explicit opposite side");
        HasCode(serverMatch.Discrepancies, "project-side-mismatch");
    }

    private static void OlderEvidence()
    {
        var mapping = Mapping() with
        {
            Dependencies = [Mapping().Dependencies[0], new() { DependencyId = "missing", Path = @"C:\game\Missing.dll" }]
        };
        var inventory = Inventory(artifacts: [Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll")])
            with { Dependencies = [Dependency("loader", HashB), Dependency("missing", null)] };
        var config = new ScanConfiguration { SchemaVersion = 1, Mods = [mapping] };
        var newer = Record("newer", dependencies: [("loader", HashB), ("missing", HashC)])
            with { ValidationDate = new(2026, 12, 14) };
        var older = Record("older-change", dependencies: [("loader", HashC), ("missing", HashC)]);
        var middle = newer with { RecordId = "middle-build", BuildId = "199", ValidationDate = new(2026, 12, 8) };
        var result = Comparison.Compare(config, inventory, [newer, older]).Mods.Single().Compatibility;
        Equal(result.State, CompatibilityState.ReviewRequired, "older known dependency drift");
        Contains(result.Reason, "older-change");
        var latestChange = Comparison.Compare(config, inventory, [older, newer, middle]).Mods.Single().Compatibility;
        Equal(latestChange.State, CompatibilityState.ReviewRequired, "latest relevant drift");
        Contains(latestChange.Reason, "middle-build");
    }


    // Every row of the architecture's classification table, in order. The current tuple is
    // artifact HashA on build 200 with observed dependency 'loader' = HashB.
    private static void Matrix()
    {
        var cases = new (string Name, CompatibilityState State, string Reason, CompatibilityRecord[] Records, DependencyObservation[]? Dependencies)[]
        {
            ("exact validated", CompatibilityState.Validated, "record 'pass'",
                [Record("pass", outcome: CompatibilityOutcome.Validated)], null),
            ("exact incompatibility", CompatibilityState.Incompatible, "record 'fail'",
                [Record("fail", outcome: CompatibilityOutcome.Incompatible, scenario: "Crashes on load")], null),
            ("conflicting records", CompatibilityState.Unknown, "conflict",
                [Record("one", outcome: CompatibilityOutcome.Validated), Record("two", outcome: CompatibilityOutcome.Incompatible)], null),
            ("game build drift", CompatibilityState.ReviewRequired, "build 100; the current build is 200",
                [Record("old-build", buildId: "100")], null),
            ("dependency drift", CompatibilityState.ReviewRequired, "dependency 'loader'",
                [Record("old-dep", dependencies: [("loader", HashC)])], null),
            ("incomplete observations", CompatibilityState.Unknown, "incomplete",
                [Record("partial")], []),
            ("changed dependency set", CompatibilityState.Unknown, "different dependency set",
                [Record("other-set", dependencies: [("other", HashA)])], null),
            ("new artifact hash", CompatibilityState.Unknown, "No comparable record",
                [Record("unseen", artifactSha: HashC)], null),
            ("no records", CompatibilityState.Unknown, "No compatibility record", [], null)
        };

        foreach (var (name, state, reason, records, dependencies) in cases)
        {
            var compatibility = Classify(records, dependencies: dependencies ?? [Dependency("loader", HashB)]);
            Equal(compatibility.State, state, $"{name} state");
            Contains(compatibility.Reason, reason);
        }

        // Scenario and evidence surface with the result that cites them.
        var validated = Classify([Record("pass", scenario: "Fresh campaign", evidence: "Owner note 2026-12-14")],
            dependencies: [Dependency("loader", HashB)]);
        Contains(validated.Reason, "Fresh campaign");
        Contains(validated.Reason, "Owner note 2026-12-14");

        // Ambiguous installed artifact and unresolved build are unknown before records are consulted.
        var ambiguous = new Inventory([],
            [
                Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\One.dll", sha: HashA),
                Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Two.dll", sha: HashB)
            ],
            [], [Game(SilicaSide.Client, "200")], []);
        var ambiguousResult = Comparison.Compare(
            new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] }, ambiguous, [Record("pass")]).Mods.Single().Compatibility;
        Equal(ambiguousResult.State, CompatibilityState.Unknown, "ambiguous installed state");
        Contains(ambiguousResult.Reason, "ambiguous");

        var unresolved = new Inventory([],
            [Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", sha: HashA)], [], [], []);
        var unresolvedResult = Comparison.Compare(
            new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] }, unresolved, [Record("pass")]).Mods.Single().Compatibility;
        Equal(unresolvedResult.State, CompatibilityState.Unknown, "unresolved build state");
        Contains(unresolvedResult.Reason, "unresolved");
    }

    private static void ValidatedDespiteSource()
    {
        // The installed tuple matches a validation record while the source checkout moved on.
        var source = Source(revision: new string('2', 40));
        var compiled = Artifact(SilicaSide.Client, ArtifactRole.Compiled, @"C:\out\Mod.dll", revision: new string('3', 40), sha: HashA);
        var installed = Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", revision: new string('1', 40), sha: HashA);
        var records = new[] { Record("pass") };
        var inventory = new Inventory(
            [source], [compiled, installed], [Dependency("loader", HashB)], [Game(SilicaSide.Client, "200")], []);
        var config = new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] };

        var match = Comparison.Compare(config, inventory, records).Mods.Single();
        Equal(match.Compatibility.State, CompatibilityState.Validated, "installed tuple still validates");
        HasCode(match.Discrepancies, "source-revision-differs");
    }

    private static CompatibilityResult Classify(CompatibilityRecord[] records, DependencyObservation[] dependencies)
    {
        var inventory = new Inventory([],
            [Artifact(SilicaSide.Client, ArtifactRole.Installed, @"C:\game\Mods\Mod.dll", sha: HashA)],
            dependencies, [Game(SilicaSide.Client, "200")], []);
        return Comparison.Compare(
            new ScanConfiguration { SchemaVersion = 1, Mods = [Mapping()] }, inventory, records).Mods.Single().Compatibility;
    }

    private static Inventory Inventory(
        SourceObservation[]? sources = null, ArtifactObservation[]? artifacts = null) => new(
        sources ?? [], artifacts ?? [], [], [Game(SilicaSide.Client, "200")], []);

    private static ModMapping Mapping(
        string? projectPath = null, string? compiledPath = null, string? installedPath = null) => new()
    {
        ModId = "example",
        DisplayLabel = "Example",
        Side = SilicaSide.Client,
        AssemblyName = "Mod",
        ProjectPath = projectPath,
        CompiledPath = compiledPath,
        InstalledPath = installedPath,
        Dependencies = [new() { DependencyId = "loader", Path = @"C:\game\Loader.dll" }]
    };

    private static SourceObservation Source(
        SilicaSide? side = null, string? revision = null, WorktreeState worktree = WorktreeState.Clean) => new(
        @"C:\source\Example.csproj", "Example", "Mod", "1.0.0", "net6.0", side, side is null ? null : "reference path",
        @"C:\source", "main", revision, CheckoutState.Branch, worktree, []);

    private static ArtifactObservation Artifact(
        SilicaSide side, ArtifactRole role, string path, string? assembly = "Mod", string? version = "1.0.0.0",
        string? revision = null, string? sha = HashA, EvidenceFinding[]? findings = null) => new(
        side, role, path, assembly, version, null, revision, sha, findings ?? []);

    private static GameObservation Game(SilicaSide side, string? buildId) => new(
        side, side == SilicaSide.Client ? "1494420" : "2738040", @"C:\steam\appmanifest.acf",
        @"C:\game", buildId, []);

    private static DependencyObservation Dependency(string id, string? sha) => new(
        SilicaSide.Client, "example", id, $@"C:\game\{id}.dll", sha, []);

    private static CompatibilityRecord Record(
        string id, string? artifactSha = null, string buildId = "200",
        (string Id, string Sha)[]? dependencies = null,
        CompatibilityOutcome outcome = CompatibilityOutcome.Validated,
        string scenario = "Example scenario", string evidence = "Example owner note") => new()
    {
        RecordId = id,
        ModId = "example",
        Side = SilicaSide.Client,
        AppId = "1494420",
        ArtifactSha256 = artifactSha ?? HashA,
        BuildId = buildId,
        // The default tuple matches the mapping's configured 'loader' dependency with its observed hash.
        Dependencies = (dependencies ?? [("loader", HashB)]).Select(dependency => new DependencyFingerprint
        {
            DependencyId = dependency.Id,
            Sha256 = dependency.Sha
        }).ToArray(),
        Outcome = outcome,
        ValidationDate = new(2026, 12, 1),
        Scenario = scenario,
        EvidenceReference = evidence
    };
}
