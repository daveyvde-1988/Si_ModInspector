using System.Text;
using Microsoft.Win32;

namespace Si.ModInspector;

internal static class DesktopDiscovery
{
    /// <summary>
    /// The folder that holds settings and scan history: the application folder, except for a source
    /// checkout's published App folder, which keeps them at the repository root.
    /// </summary>
    internal static string DataRoot(string applicationDirectory)
    {
        var application = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationDirectory));
        return Path.GetFileName(application).Equals("App", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(application) is { } parent
            && File.Exists(Path.Combine(parent, "desktop", "Si.ModInspector.Desktop.csproj"))
                ? parent
                : application;
    }

    /// <summary>Steam client folders known to Windows on this computer.</summary>
    internal static string[] SteamRoots(List<EvidenceFinding> findings)
    {
        var roots = new List<string>();
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            roots.Add(Path.Combine(Environment.GetFolderPath(folder), "Steam"));
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var (key, name) in new[]
            {
                (@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"),
                (@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath")
            })
            {
                try
                {
                    if (Registry.GetValue(key, name, null) is string directory)
                    {
                        roots.Add(directory);
                    }
                }
                catch (Exception ex) when (ScanFiles.IsAccessError(ex))
                {
                    findings.Add(new("steam-discovery", $"Cannot read Steam registry location: {ex.Message}"));
                }
            }
        }

        return [.. roots];
    }

    /// <summary>The library folders of each Steam installation, including those Steam lists elsewhere.</summary>
    internal static string[] SteamLibraries(List<EvidenceFinding> findings, IReadOnlyList<string>? steamRoots = null)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var steam in steamRoots ?? SteamRoots(findings))
        {
            AddSteam(steam);
        }

        return [.. roots.Order(StringComparer.OrdinalIgnoreCase)];

        void AddLibrary(string directory)
        {
            if (Path.IsPathFullyQualified(directory) && Directory.Exists(directory))
            {
                roots.Add(ScanFiles.Normalize(directory));
            }
        }

        void AddSteam(string directory)
        {
            if (!Path.IsPathFullyQualified(directory))
            {
                return;
            }

            var steamApps = Path.Combine(directory, "steamapps");
            AddLibrary(steamApps);
            var file = Path.Combine(steamApps, "libraryfolders.vdf");
            if (!File.Exists(file))
            {
                return;
            }

            try
            {
                var (bytes, changed) = ScanFiles.ReadStable(file, 1024 * 1024);
                if (changed)
                {
                    throw new InvalidDataException("Steam library list changed while reading it.");
                }

                var root = KeyValues.Parse(Encoding.UTF8.GetString(bytes))
                    .FirstOrDefault(entry => entry.Key.Equals("libraryfolders", StringComparison.OrdinalIgnoreCase))?.Children;
                foreach (var entry in root ?? [])
                {
                    var path = entry.Children?.FirstOrDefault(field =>
                        field.Key.Equals("path", StringComparison.OrdinalIgnoreCase))?.Value ?? entry.Value;
                    if (path is not null && Path.IsPathFullyQualified(path))
                    {
                        AddLibrary(Path.Combine(path, "steamapps"));
                    }
                }
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is InvalidDataException)
            {
                findings.Add(new("steam-discovery", $"Cannot read Steam library list: {ex.Message}", file));
            }
        }
    }

    /// <summary>Checkouts found by convention under the detected installations. Users can add others.</summary>
    internal static string[] SourceRoots(IReadOnlyList<GameObservation> games, string inspectorRoot, List<EvidenceFinding> findings)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var installation in games.Select(game => game.InstallationPath).OfType<string>())
        {
            var modding = Path.Combine(installation, "Silica-1283");
            AddCheckouts(modding);
            AddCheckouts(Path.Combine(modding, "ClientMods"));
        }

        return [.. roots.Order(StringComparer.OrdinalIgnoreCase)];

        void AddCheckouts(string directory)
        {
            if (!Directory.Exists(directory) || !IsDirect(directory))
            {
                return;
            }

            try
            {
                foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
                {
                    if (child.Name.StartsWith('.') || child.Name.StartsWith('~')
                        || child.Name.StartsWith("Disabled", StringComparison.OrdinalIgnoreCase)
                        || child.Name.Equals("Si_ModInspector", StringComparison.OrdinalIgnoreCase)
                        || child.FullName.Equals(inspectorRoot, StringComparison.OrdinalIgnoreCase)
                        || child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    if (Directory.Exists(Path.Combine(child.FullName, ".git"))
                        || File.Exists(Path.Combine(child.FullName, ".git"))
                        || child.EnumerateFiles("*.csproj").Any())
                    {
                        roots.Add(child.FullName);
                    }
                }
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex))
            {
                findings.Add(new("source-discovery", ex.Message, directory));
            }
        }
    }

    internal static ModMapping[] AddMappings(ScanConfiguration configuration, IReadOnlyList<ArtifactObservation> installed)
    {
        var mappings = configuration.Mods.ToList();
        var assigned = configuration.Mods.Select(mod => (mod.Side, mod.AssemblyName.ToUpperInvariant())).ToHashSet();
        foreach (var group in installed.Where(item => item.AssemblyName is not null)
                     .GroupBy(item => (item.Side, item.AssemblyName!.ToUpperInvariant())))
        {
            if (!assigned.Add(group.Key))
            {
                continue;
            }

            var item = group.First();
            var id = item.AssemblyName!;
            while (mappings.Any(mod => mod.Side == item.Side && mod.ModId.Equals(id, StringComparison.OrdinalIgnoreCase)))
            {
                id = "auto:" + id;
            }

            mappings.Add(new()
            {
                ModId = id,
                DisplayLabel = item.AssemblyName!,
                Side = item.Side,
                AssemblyName = item.AssemblyName!
            });
        }

        return [.. mappings];
    }

    internal static ArtifactObservation[] FindBuilds(
        IReadOnlyList<ModMapping> mappings, IReadOnlyList<SourceObservation> sources, ArtifactObservation[] explicitArtifacts)
    {
        var outputs = explicitArtifacts.ToList();
        var seen = outputs.Select(item => (item.Side, item.Role, item.Path.ToUpperInvariant())).ToHashSet();
        foreach (var mapping in mappings.Where(mapping => mapping.CompiledPath is null))
        {
            var projects = sources.Where(source =>
                (mapping.ProjectPath is { } selector
                    ? source.ProjectPath.Equals(selector, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(source.DeclaredAssemblyName ?? source.ConventionalAssemblyName, mapping.AssemblyName,
                        StringComparison.OrdinalIgnoreCase))
                && (source.Side is null || source.Side == mapping.Side)
                && !source.Findings.Any(finding => finding.Code == "project-side-conflicting"));

            if (!IsFileName(mapping.AssemblyName))
            {
                continue;
            }

            foreach (var project in projects)
            {
                var release = Path.Combine(Path.GetDirectoryName(project.ProjectPath)!, "bin", "Release");
                var folders = new List<string> { release };
                if (project.DeclaredTargetFramework is { } framework && IsFileName(framework))
                {
                    folders.Add(Path.Combine(release, framework));
                }

                foreach (var folder in folders)
                {
                    var file = Path.Combine(folder, mapping.AssemblyName + ".dll");
                    if (!File.Exists(file) || !IsDirect(file) || !IsDirect(folder) || !IsDirect(release)
                        || !IsDirect(Path.GetDirectoryName(release)!)
                        || !seen.Add((mapping.Side, ArtifactRole.Compiled, file.ToUpperInvariant())))
                    {
                        continue;
                    }

                    if (ArtifactReader.ReadCompiledCandidate(mapping.Side, file) is { } artifact)
                    {
                        outputs.Add(artifact);
                    }
                }
            }
        }

        return [.. outputs.OrderBy(item => item.Side).ThenBy(item => item.Role)
            .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)];
    }

    internal static SourceObservation[] ConfirmConventionalSources(
        IReadOnlyList<SourceObservation> sources, IReadOnlyList<ArtifactObservation> artifacts) =>
        [.. sources.Select(source =>
        {
            if (source.DeclaredAssemblyName is not null || source.ConventionalAssemblyName is not { } name)
            {
                return source;
            }

            var release = Path.Combine(Path.GetDirectoryName(source.ProjectPath)!, "bin", "Release") + Path.DirectorySeparatorChar;
            if (!artifacts.Any(artifact => artifact.Role == ArtifactRole.Compiled && artifact.Sha256 is not null
                && artifact.Path.StartsWith(release, StringComparison.OrdinalIgnoreCase)
                && string.Equals(artifact.AssemblyName, name, StringComparison.OrdinalIgnoreCase)))
            {
                return source;
            }

            return source with
            {
                DeclaredAssemblyName = name,
                Findings = [.. source.Findings, new("source-sdk-name-confirmed",
                    "The SDK-default project name agrees with the observed Release DLL identity.", source.ProjectPath)]
            };
        })];

    internal static bool IsFileName(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    // Mode bits are read without resolving the target of an installation symlink.
    internal static bool IsDirect(string path)
    {
        try
        {
            return !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            return false;
        }
    }
}
