using System.Text.Json;
using System.Text.Json.Serialization;

namespace Si.ModInspector;

internal static class InputReader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter<SilicaSide>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<CompatibilityOutcome>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };

    internal static ScanConfiguration ReadConfiguration(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var configuration = ReadJson<ScanConfiguration>(fullPath);
        ValidateSchemaVersion(configuration.SchemaVersion);
        var directory = Path.GetDirectoryName(fullPath)!;
        RequireEntries(configuration.CompiledOutputRoots, "compiledOutputRoots");
        RequireEntries(configuration.SelectedManifests, "selectedManifests");
        RequireEntries(configuration.Mods, "mods");

        RequireUnique(configuration.SelectedManifests.Select(entry => entry.Side), "selected manifest sides");

        foreach (var side in configuration.Mods.GroupBy(mod => mod.Side))
        {
            RequireUniqueIds(side.Select(mod => mod.ModId), "mod IDs for a side");
        }

        return configuration with
        {
            SourceRoots = configuration.SourceRoots.Select(p => ResolvePath(p, directory)).ToArray(),
            CompiledOutputRoots = configuration.CompiledOutputRoots.Select(entry => entry with
            {
                Path = ResolvePath(entry.Path, directory)
            }).ToArray(),
            SteamLibraries = configuration.SteamLibraries.Select(p => ResolvePath(p, directory)).ToArray(),
            ClientInstallPath = ResolveOptionalPath(configuration.ClientInstallPath, directory),
            DedicatedServerInstallPath = ResolveOptionalPath(configuration.DedicatedServerInstallPath, directory),
            SelectedManifests = configuration.SelectedManifests.Select(entry => entry with
            {
                Path = ResolvePath(entry.Path, directory)
            }).ToArray(),
            Mods = configuration.Mods.Select(mod => ResolveMod(mod, directory)).ToArray(),
            CompatibilityFile = ResolveOptionalPath(configuration.CompatibilityFile, directory)
        };
    }

    internal static CompatibilityFile ReadCompatibilityFile(string path)
    {
        var baseline = ReadJson<CompatibilityFile>(path);
        ValidateSchemaVersion(baseline.SchemaVersion);
        RequireEntries(baseline.Records, "records");
        RequireUniqueIds(baseline.Records.Select(record => record.RecordId), "record IDs");

        foreach (var record in baseline.Records)
        {
            RequireText(record.ModId, "modId");
            RequireText(record.Scenario, "scenario");
            RequireText(record.EvidenceReference, "evidenceReference");
            ValidateSha256(record.ArtifactSha256, "artifactSha256");
            var expectedAppId = record.Side == SilicaSide.Client ? "1494420" : "2738040";
            if (record.AppId != expectedAppId)
            {
                throw new InvalidDataException($"Record '{record.RecordId}' must use Steam app ID {expectedAppId} for its side.");
            }

            if (record.BuildId.Length == 0 || record.BuildId[0] == '0' || !record.BuildId.All(char.IsAsciiDigit))
            {
                throw new InvalidDataException($"Record '{record.RecordId}' requires a positive decimal buildId string.");
            }

            RequireEntries(record.Dependencies, "record dependencies");
            RequireUniqueIds(record.Dependencies.Select(dependency => dependency.DependencyId), "dependency IDs");
            foreach (var dependency in record.Dependencies)
            {
                ValidateSha256(dependency.Sha256, "dependency sha256");
            }
        }

        return baseline;
    }

    private static ModMapping ResolveMod(ModMapping mod, string directory)
    {
        RequireText(mod.DisplayLabel, "displayLabel");
        RequireText(mod.AssemblyName, "assemblyName");
        RequireEntries(mod.Dependencies, "mod dependencies");
        RequireUniqueIds(mod.Dependencies.Select(dependency => dependency.DependencyId), "dependency IDs");

        return mod with
        {
            ProjectPath = ResolveOptionalPath(mod.ProjectPath, directory),
            CompiledPath = ResolveOptionalPath(mod.CompiledPath, directory),
            InstalledPath = ResolveOptionalPath(mod.InstalledPath, directory),
            Dependencies = mod.Dependencies.Select(dependency => dependency with
            {
                Path = ResolvePath(dependency.Path, directory)
            }).ToArray()
        };
    }

    private static T ReadJson<T>(string path) where T : class =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException("Expected a JSON object.");

    private static void ValidateSchemaVersion(int version)
    {
        if (version != 1)
        {
            throw new InvalidDataException($"Unsupported schemaVersion {version}. Expected 1.");
        }
    }

    private static void RequireEntries<T>(T[] entries, string name) where T : class
    {
        if (entries.Any(entry => entry is null))
        {
            throw new InvalidDataException($"'{name}' cannot contain null entries.");
        }
    }

    private static void RequireUnique<T>(IEnumerable<T> values, string name, IEqualityComparer<T>? comparer = null)
    {
        var seen = new HashSet<T>(comparer);
        foreach (var value in values)
        {
            if (!seen.Add(value))
            {
                throw new InvalidDataException($"Duplicate {name}: '{value}'.");
            }
        }
    }

    private static void RequireUniqueIds(IEnumerable<string> values, string name)
    {
        var ids = values.ToArray();
        foreach (var id in ids)
        {
            RequireText(id, name);
        }
        RequireUnique(ids, name, StringComparer.OrdinalIgnoreCase);
    }

    private static void RequireText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException($"Expected a non-empty value for {name}.");
        }
    }

    private static void ValidateSha256(string hash, string name)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException($"Expected 64 hexadecimal characters for {name}.");
        }
    }

    private static string ResolvePath(string path, string directory)
    {
        RequireText(path, "path");
        if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
        {
            throw new InvalidDataException($"Path '{path}' must be fully qualified or relative to the scan configuration.");
        }
        return Path.GetFullPath(path, directory);
    }

    private static string? ResolveOptionalPath(string? path, string directory) =>
        path is null ? null : ResolvePath(path, directory);
}
