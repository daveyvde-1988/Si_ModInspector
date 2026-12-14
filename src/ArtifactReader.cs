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
            var selections = configuration.Mods.Where(mod => mod.Side == game.Side)
                .Select(mod => mod.InstalledPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
            if (game.InstallationPath is { } installation)
            {
                foreach (var path in InstalledDlls(game.Side, installation, findings))
                {
                    Add(game.Side, ArtifactRole.Installed, path, discovered: true);
                }
            }

            foreach (var path in selections)
            {
                if (artifacts.ContainsKey((game.Side, ArtifactRole.Installed, path.ToUpperInvariant())))
                {
                    continue;
                }

                var message = game.InstallationPath is null
                    ? "The configured installed DLL cannot be tied to a resolved game installation."
                    : !IsUnderMods(game.InstallationPath, path)
                        ? "The configured installed DLL is outside the detected game's Mods directory."
                        : "The configured installed DLL was missing or outside the inventoried Mods layout.";
                findings.Add(new("installed-path-unverified", message, path));
            }
        }

        foreach (var mod in configuration.Mods)
        {
            if (mod.CompiledPath is not null)
            {
                Add(mod.Side, ArtifactRole.Compiled, mod.CompiledPath, discovered: false);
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

    internal static bool IsUnderMods(string installation, string path)
    {
        var relative = Path.GetRelativePath(Path.Combine(installation, "Mods"), path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && Path.GetExtension(relative).Equals(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> InstalledDlls(SilicaSide side, string installation, List<EvidenceFinding> findings)
    {
        var mods = Path.Combine(installation, "Mods");
        if (!Directory.Exists(mods))
        {
            yield break; // The Steam reader reports this.
        }

        if (IsReparsePoint(new DirectoryInfo(installation), findings)
            || IsReparsePoint(new DirectoryInfo(mods), findings))
        {
            yield break;
        }

        // Settings and folder rules affect only nested discovery. Top-level files are still inventoried.
        var folders = new MelonFolders(side, installation, findings);
        foreach (var (_, entries) in ScanFiles.Walk(mods, folders.Descend, findings))
        {
            foreach (var file in entries.OfType<FileInfo>().Where(IsDll))
            {
                if (!IsReparsePoint(file, findings))
                {
                    yield return file.FullName;
                }
            }
        }
    }

    private static bool IsReparsePoint(FileSystemInfo entry, List<EvidenceFinding> findings)
    {
        if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return false;
        }

        findings.Add(new("reparse-point-skipped", "Installed path is a reparse point and was not followed.", entry.FullName));
        return true;
    }


    // These are the standard Mods layouts verified for the local 0.7.1 and 0.7.3 installations.
    // The scan reports on disk locations and does not resolve a game's launch-time overrides.
    private sealed class MelonFolders(SilicaSide side, string installation, List<EvidenceFinding> findings)
    {
        private readonly string mods = Path.Combine(installation, "Mods");
        private (Version? Version, bool Disabled, bool RequireManifest)? rules;

        internal bool Descend(DirectoryInfo child)
        {
            if (child.Name.StartsWith('~'))
            {
                return false;
            }

            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return true; // Walk reports the junction here and skips it.
            }

            var (version, disabled, requireManifest) = rules ??= ReadRules();
            if (disabled)
            {
                return false;
            }

            if (version is { Build: 1 })
            {
                return true;
            }

            if (child.Name.StartsWith('.') || child.Name is "Broken" or "Retired" or "Disabled" or "Plugins" or "UserLibs")
            {
                return false;
            }

            return !requireManifest || !child.Parent!.FullName.Equals(mods, StringComparison.OrdinalIgnoreCase)
                || File.Exists(Path.Combine(child.FullName, "manifest.json"));
        }

        private (Version? Version, bool Disabled, bool RequireManifest) ReadRules()
        {
            var runtime = side == SilicaSide.Client ? "net6" : "net35";
            var loader = Path.Combine(installation, "MelonLoader", runtime, "MelonLoader.dll");
            var (artifact, _) = Inspect(side, ArtifactRole.Installed, loader);
            if (artifact.AssemblyName != "MelonLoader" || !Version.TryParse(artifact.AssemblyVersion, out var version)
                || version is not { Major: 0, Minor: 7, Build: 1 or 3 })
            {
                findings.Add(new("mods-subfolders-unverified",
                    "Nested Mods folders were omitted because the MelonLoader folder rules could not be established.", mods));
                return (null, true, true);
            }

            if (version.Build == 1)
            {
                return (version, false, false);
            }

            var config = Path.Combine(installation, "UserData", "Loader.cfg");
            try
            {
                var (content, changed) = ScanFiles.ReadStable(config, 1024 * 1024);
                if (changed)
                {
                    throw new InvalidDataException("Loader settings changed during inspection.");
                }

                var settings = ReadFolderSettings(System.Text.Encoding.UTF8.GetString(content));
                return (version,
                    settings.GetValueOrDefault("disable_subfolder_load"),
                    !settings.GetValueOrDefault("disable_subfolder_manifest"));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return (version, false, true);
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is InvalidDataException)
            {
                findings.Add(new("mods-subfolders-unverified",
                    $"Nested Mods folders were omitted because the folder settings could not be read: {ex.Message}", config));
                return (version, true, true);
            }
        }

        private static Dictionary<string, bool> ReadFolderSettings(string content)
        {
            var settings = new Dictionary<string, bool>(StringComparer.Ordinal);
            var inLoader = false;
            foreach (var line in content.TrimStart('\uFEFF').Split('\n'))
            {
                var value = line.Split('#', 2)[0].Trim();
                if (value.StartsWith('['))
                {
                    inLoader = value == "[loader]";
                }
                else if (inLoader)
                {
                    var setting = value.Split('=', 2, StringSplitOptions.TrimEntries);
                    if (setting[0] is "disable_subfolder_load" or "disable_subfolder_manifest"
                        && (setting.Length != 2 || setting[1] is not ("true" or "false")
                            || !settings.TryAdd(setting[0], setting[1] == "true")))
                    {
                        throw new InvalidDataException($"Invalid or duplicate setting '{setting[0]}'.");
                    }
                }
            }

            return settings;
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

    internal static ArtifactObservation? ReadCompiledCandidate(SilicaSide side, string path)
    {
        var (observation, isReference) = Inspect(side, ArtifactRole.Compiled, path);
        return isReference ? null : observation;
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
