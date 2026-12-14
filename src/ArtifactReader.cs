using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Si.ModInspector;

internal sealed record ArtifactScan(
    IReadOnlyList<ArtifactObservation> Artifacts,
    IReadOnlyList<DependencyObservation> Dependencies,
    IReadOnlyList<EvidenceFinding> Findings);

/// <summary>
/// Hashes trusted local DLLs and reads their managed metadata as data. No inspected assembly is
/// loaded into the runtime.
/// </summary>
internal static partial class ArtifactReader
{
    private static readonly HashSet<string> IntermediateDirectories =
        new(StringComparer.OrdinalIgnoreCase) { "obj", "ref", "refint" };

    internal static ArtifactScan Read(ScanConfiguration configuration, IReadOnlyList<GameObservation> games)
    {
        var findings = new List<EvidenceFinding>();
        var artifacts = new Dictionary<(SilicaSide, ArtifactRole, string), ArtifactObservation>();

        void Add(SilicaSide side, ArtifactRole role, string path, bool discovered)
        {
            var full = Path.GetFullPath(path);
            var key = (side, role, full.ToUpperInvariant());
            if (artifacts.ContainsKey(key))
            {
                return;
            }

            var (observation, isReference) = Inspect(side, role, full);
            if (discovered && role == ArtifactRole.Compiled && isReference)
            {
                findings.Add(new("reference-assembly-skipped", "Reference assembly was not inventoried.", full));
                return;
            }
            artifacts.Add(key, observation);
        }

        foreach (var output in configuration.CompiledOutputRoots)
        {
            if (!Directory.Exists(output.Path))
            {
                findings.Add(new("compiled-root-missing", "Compiled output root does not exist or is not accessible.", output.Path));
                continue;
            }

            var tree = ScanFiles.Walk(output.Path, child => !IntermediateDirectories.Contains(child.Name), findings);
            foreach (var (_, entries) in tree)
            {
                foreach (var file in entries.OfType<FileInfo>().Where(IsDll))
                {
                    Add(output.Side, ArtifactRole.Compiled, file.FullName, discovered: true);
                }
            }
        }

        foreach (var game in games)
        {
            if (game.InstallationPath is null)
            {
                continue;
            }

            foreach (var path in InstalledDlls(Path.Combine(game.InstallationPath, "Mods"), findings))
            {
                Add(game.Side, ArtifactRole.Installed, path, discovered: true);
            }
        }

        foreach (var mod in configuration.Mods)
        {
            if (mod.CompiledPath is not null)
            {
                Add(mod.Side, ArtifactRole.Compiled, mod.CompiledPath, discovered: false);
            }

            if (mod.InstalledPath is not null)
            {
                Add(mod.Side, ArtifactRole.Installed, mod.InstalledPath, discovered: false);
            }
        }

        var dependencies = configuration.Mods
            .SelectMany(mod => mod.Dependencies.Select(dependency => InspectDependency(mod, dependency)))
            .OrderBy(dependency => dependency.Side)
            .ThenBy(dependency => dependency.ModId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(dependency => dependency.DependencyId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var ordered = artifacts.Values
            .OrderBy(artifact => artifact.Side)
            .ThenBy(artifact => artifact.Role)
            .ThenBy(artifact => artifact.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(ordered, dependencies, findings);
    }

    private static bool IsDll(FileInfo file) => file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);

    // Only top-level DLLs are inventoried; subfolders hold backups and disabled copies on this host.
    private static string[] InstalledDlls(string mods, List<EvidenceFinding> findings)
    {
        if (!Directory.Exists(mods))
        {
            return []; // The game reader reports the missing directory for its side.
        }

        try
        {
            var directory = new DirectoryInfo(mods);
            foreach (var child in directory.GetDirectories().OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    findings.Add(new("reparse-point-skipped", "Directory reparse point was not followed.", child.FullName));
                    continue;
                }

                var nested = ScanFiles.Walk(child.FullName, _ => true, findings)
                    .SelectMany(level => level.Entries.OfType<FileInfo>())
                    .Count(IsDll);
                if (nested > 0)
                {
                    findings.Add(new("mods-subfolder-not-inventoried",
                        $"Subfolder holds {nested} DLL file(s) that were not inventoried.", child.FullName));
                }
            }

            return directory.GetFiles().Where(IsDll).Select(file => file.FullName).ToArray();
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            findings.Add(new("directory-unreadable", $"Cannot list directory: {ex.Message}", mods));
            return [];
        }
    }

    private static DependencyObservation InspectDependency(ModMapping mod, DependencyPath dependency)
    {
        var findings = new List<EvidenceFinding>();
        string? hash = null;
        try
        {
            using var stream = Open(dependency.Path);
            hash = Hash(stream);
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            findings.Add(ReadFailure("dependency", ex, dependency.Path));
        }

        return new(mod.Side, mod.ModId, dependency.DependencyId, dependency.Path, hash, findings);
    }

    // Allowing only shared reads keeps the hashed bytes and the parsed metadata identical.
    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static string Hash(Stream stream) => Convert.ToHexStringLower(SHA256.HashData(stream));

    private static EvidenceFinding ReadFailure(string subject, Exception exception, string path)
    {
        const int SharingViolation = unchecked((int)0x80070020);
        const int LockViolation = unchecked((int)0x80070021);
        return exception switch
        {
            FileNotFoundException or DirectoryNotFoundException => new($"{subject}-missing", "File does not exist.", path),
            IOException { HResult: SharingViolation or LockViolation } =>
                new($"{subject}-locked", "File is in use by another process.", path),
            UnauthorizedAccessException => new($"{subject}-access-denied", "Access to the file was denied.", path),
            _ => new($"{subject}-unreadable", $"Cannot read file: {exception.Message}", path)
        };
    }

    private static (ArtifactObservation Observation, bool IsReference) Inspect(SilicaSide side, ArtifactRole role, string path)
    {
        var findings = new List<EvidenceFinding>();
        var observation = new ArtifactObservation(side, role, path, null, null, null, null, null, findings);
        FileStream stream;
        string hash;
        try
        {
            stream = Open(path);
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            findings.Add(ReadFailure("artifact", ex, path));
            return (observation, false);
        }

        using (stream)
        {
            try
            {
                hash = Hash(stream);
                stream.Position = 0;
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex))
            {
                findings.Add(ReadFailure("artifact", ex, path));
                return (observation, false);
            }

            observation = observation with { Sha256 = hash };
            try
            {
                return ReadMetadata(stream, observation, findings);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A damaged image can fail in several ways; the hash of the readable bytes remains evidence.
                findings.Add(new("artifact-metadata-unreadable", $"Cannot read PE metadata: {ex.Message}", path));
                return (observation, false);
            }
        }
    }

    private static (ArtifactObservation, bool) ReadMetadata(
        Stream stream, ArtifactObservation observation, List<EvidenceFinding> findings)
    {
        using var image = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!image.HasMetadata)
        {
            findings.Add(new("artifact-not-managed", "PE file has no managed metadata.", observation.Path));
            return (observation, false);
        }

        var reader = image.GetMetadataReader();
        if (!reader.IsAssembly)
        {
            findings.Add(new("artifact-not-assembly", "Managed module has no assembly definition.", observation.Path));
            return (observation, false);
        }

        var assembly = reader.GetAssemblyDefinition();
        string? informational = null;
        var isReference = false;
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            switch (AttributeName(reader, attribute))
            {
                case "System.Reflection.AssemblyInformationalVersionAttribute":
                    var value = reader.GetBlobReader(attribute.Value);
                    if (value.ReadUInt16() == 1)
                    {
                        informational = value.ReadSerializedString();
                    }
                    break;
                case "System.Runtime.CompilerServices.ReferenceAssemblyAttribute":
                    isReference = true;
                    break;
            }
        }

        var revision = informational is null ? null : RevisionSuffix().Match(informational) is { Success: true } match
            ? match.Groups[1].Value.ToLowerInvariant()
            : null;
        if (revision is null)
        {
            findings.Add(new("artifact-revision-not-recorded",
                "No full source revision is recorded in the informational version.", observation.Path));
        }

        return (observation with
        {
            AssemblyName = reader.GetString(assembly.Name),
            AssemblyVersion = assembly.Version.ToString(),
            InformationalVersion = informational,
            RecordedRevision = revision
        }, isReference);
    }

    private static string? AttributeName(MetadataReader reader, CustomAttribute attribute)
    {
        StringHandle space, name;
        if (attribute.Constructor.Kind == HandleKind.MemberReference)
        {
            var parent = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference)
            {
                return null;
            }
            var type = reader.GetTypeReference((TypeReferenceHandle)parent);
            (space, name) = (type.Namespace, type.Name);
        }
        else
        {
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
            var type = reader.GetTypeDefinition(method.GetDeclaringType());
            (space, name) = (type.Namespace, type.Name);
        }

        return $"{reader.GetString(space)}.{reader.GetString(name)}";
    }

    // The .NET SDK appends the source revision after '+', or after '.' when build metadata already exists.
    [GeneratedRegex(@"\+(?:[0-9A-Za-z.\-]*\.)?([0-9a-fA-F]{64}|[0-9a-fA-F]{40})\z", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionSuffix();
}
