namespace Si.ModInspector;

internal sealed record ScanConfiguration
{
    public required int SchemaVersion { get; init; }
    public string[] SourceRoots { get; init; } = [];
    public CompiledOutputRoot[] CompiledOutputRoots { get; init; } = [];
    public string[] SteamLibraries { get; init; } = [];
    public string? ClientInstallPath { get; init; }
    public string? DedicatedServerInstallPath { get; init; }
    public SteamManifestSelection[] SelectedManifests { get; init; } = [];
    public ModMapping[] Mods { get; init; } = [];
    public string? CompatibilityFile { get; init; }
}

internal sealed record CompiledOutputRoot
{
    public required SilicaSide Side { get; init; }
    public required string Path { get; init; }
}

internal sealed record SteamManifestSelection
{
    public required SilicaSide Side { get; init; }
    public required string Path { get; init; }
}

internal sealed record ModMapping
{
    public required string ModId { get; init; }
    public required string DisplayLabel { get; init; }
    public required SilicaSide Side { get; init; }
    public required string AssemblyName { get; init; }
    public string? ProjectPath { get; init; }
    public string? CompiledPath { get; init; }
    public string? InstalledPath { get; init; }
    public DependencyPath[] Dependencies { get; init; } = [];
}

internal sealed record DependencyPath
{
    public required string DependencyId { get; init; }
    public required string Path { get; init; }
}

internal enum CompatibilityOutcome
{
    Validated,
    Incompatible
}

internal sealed record CompatibilityFile
{
    public required int SchemaVersion { get; init; }
    public required CompatibilityRecord[] Records { get; init; }
}

internal sealed record CompatibilityRecord
{
    public required string RecordId { get; init; }
    public required string ModId { get; init; }
    public required SilicaSide Side { get; init; }
    public required string AppId { get; init; }
    public required string ArtifactSha256 { get; init; }
    public required string BuildId { get; init; }
    public required DependencyFingerprint[] Dependencies { get; init; }
    public required CompatibilityOutcome Outcome { get; init; }
    public required DateOnly ValidationDate { get; init; }
    public required string Scenario { get; init; }
    public required string EvidenceReference { get; init; }
}

internal sealed record DependencyFingerprint
{
    public required string DependencyId { get; init; }
    public required string Sha256 { get; init; }
}
