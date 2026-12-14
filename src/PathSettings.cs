using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Si.ModInspector;

/// <summary>The paths a user can set. Empty values leave discovery automatic.</summary>
internal sealed record PathSettings(
    string? ClientInstallPath,
    string? DedicatedServerInstallPath,
    string[] Locations,
    string[] SourceRoots,
    CompiledOutputRoot[] CompiledOutputRoots)
{
    internal static readonly PathSettings Automatic = new(null, null, [], [], []);
}

/// <summary>Reads and writes the path settings held in the local scan configuration.</summary>
internal static class SettingsStore
{
    internal const string FileName = "scan.local.json";
    internal const string BackupName = "scan.invalid.local.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter<SilicaSide>(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Returns the saved paths, or automatic settings and the reason the file cannot be used.</summary>
    internal static (PathSettings Settings, string? Problem) Load(string root)
    {
        var path = Path.Combine(root, FileName);
        if (!File.Exists(path))
        {
            return (PathSettings.Automatic, null);
        }

        try
        {
            var saved = InputReader.ReadConfiguration(path);
            return (new(saved.ClientInstallPath, saved.DedicatedServerInstallPath, saved.SteamLibraries,
                saved.SourceRoots, saved.CompiledOutputRoots), null);
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is JsonException or InvalidDataException)
        {
            return (PathSettings.Automatic, ex.Message);
        }
    }

    /// <summary>
    /// Saves the paths and keeps the settings that this window does not edit. A file that cannot be
    /// read is copied aside before it is replaced.
    /// </summary>
    internal static void Save(string root, PathSettings settings)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, FileName);
        var document = new JsonObject();
        if (File.Exists(path))
        {
            if (Load(root).Problem is null)
            {
                document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            }
            else
            {
                File.Copy(path, Path.Combine(root, BackupName), overwrite: true);
            }
        }

        document["schemaVersion"] = 1;
        Set("clientInstallPath", settings.ClientInstallPath);
        Set("dedicatedServerInstallPath", settings.DedicatedServerInstallPath);
        Set("steamLibraries", settings.Locations.Length == 0 ? null : settings.Locations);
        Set("sourceRoots", settings.SourceRoots.Length == 0 ? null : settings.SourceRoots);
        Set("compiledOutputRoots", settings.CompiledOutputRoots.Length == 0 ? null : settings.CompiledOutputRoots);

        var pending = path + ".tmp";
        File.WriteAllText(pending, document.ToJsonString(Json));
        File.Move(pending, path, overwrite: true);

        void Set(string key, object? value)
        {
            if (value is null)
            {
                document.Remove(key);
            }
            else
            {
                document[key] = JsonSerializer.SerializeToNode(value, value.GetType(), Json);
            }
        }
    }
}
