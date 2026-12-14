namespace Si.ModInspector;

internal enum SilicaSide
{
    Client,
    DedicatedServer
}

internal enum CheckoutState
{
    Branch,
    Detached,
    Unborn,
    NoRepository,
    Unavailable
}

internal enum WorktreeState
{
    Clean,
    Dirty,
    Unavailable
}

internal enum ArtifactRole
{
    Compiled,
    Installed
}

internal sealed record EvidenceFinding(string Code, string Message, string? Path = null);

internal sealed record SourceObservation(
    string ProjectPath,
    string ProjectName,
    string? DeclaredAssemblyName,
    string? DeclaredVersion,
    string? DeclaredTargetFramework,
    SilicaSide? Side,
    string? SideEvidence,
    string? RepositoryRoot,
    string? Branch,
    string? Revision,
    CheckoutState Checkout,
    WorktreeState Worktree,
    IReadOnlyList<EvidenceFinding> Findings)
{
    internal string? ConventionalAssemblyName { get; init; }
}

internal sealed record ArtifactObservation(
    SilicaSide Side,
    ArtifactRole Role,
    string Path,
    string? AssemblyName,
    string? AssemblyVersion,
    string? InformationalVersion,
    string? RecordedRevision,
    string? Sha256,
    IReadOnlyList<EvidenceFinding> Findings);

internal sealed record GameObservation(
    SilicaSide Side,
    string AppId,
    string? ManifestPath,
    string? InstallationPath,
    string? BuildId,
    IReadOnlyList<EvidenceFinding> Findings);

internal sealed record DependencyObservation(
    SilicaSide Side,
    string ModId,
    string DependencyId,
    string Path,
    string? Sha256,
    IReadOnlyList<EvidenceFinding> Findings);

internal sealed record ReaderResult<T>(
    IReadOnlyList<T> Items,
    IReadOnlyList<EvidenceFinding> Findings);

// Findings holds gaps that belong to a configured location rather than to one observation.
internal sealed record Inventory(
    IReadOnlyList<SourceObservation> Sources,
    IReadOnlyList<ArtifactObservation> Artifacts,
    IReadOnlyList<DependencyObservation> Dependencies,
    IReadOnlyList<GameObservation> Games,
    IReadOnlyList<EvidenceFinding> Findings);
