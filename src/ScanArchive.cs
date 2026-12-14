using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Si.ModInspector;

internal sealed record HistoryMod(
    string Id, string Name, string? InstalledHash, string? InstalledPath, string? CompiledHash, string? CompiledPath,
    FileEvidence[] Dependencies, string[] GameReferences, string[] ApiFindings, bool ApiUsable)
{
    public string[] ApiSignatures { get; init; } = [];
}

internal sealed record HistorySide(
    SilicaSide Side, string? Installation, string? Build, bool ModsComplete, bool CatalogComplete, bool ApiTrustworthy,
    FileEvidence[] Assemblies, FileEvidence[] NativeInputs, HistoryMod[] Mods);

internal sealed record HistorySnapshot(int SchemaVersion, DateTimeOffset ScannedUtc, HistorySide[] Sides, bool Failed);

internal sealed record HistoryChanges(string Builds, string[] Summary, IReadOnlyDictionary<(SilicaSide, string), string[]> ByMod);

internal sealed class ScanArchive
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal ScanArchive(string root)
    {
        Root = Path.Combine(root, "Archive");
        if (Directory.Exists(Root) && !DesktopDiscovery.IsDirect(Root))
        {
            throw new IOException("Archive is a reparse point.");
        }

        Directory.CreateDirectory(Root);
        var name = DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss.fff'Z'", CultureInfo.InvariantCulture);
        RunPath = Path.Combine(Root, name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(RunPath);
    }

    internal string Root { get; }
    internal string RunPath { get; }

    internal IEnumerable<HistorySnapshot> Previous(Action<string> log)
    {
        foreach (var dir in Directory.EnumerateDirectories(Root).OrderDescending(StringComparer.Ordinal))
        {
            if (dir.Equals(RunPath, StringComparison.OrdinalIgnoreCase) || !DesktopDiscovery.IsDirect(dir))
            {
                continue;
            }

            var path = Path.Combine(dir, "comparison.json");
            if (!File.Exists(path) || !DesktopDiscovery.IsDirect(path))
            {
                continue;
            }

            HistorySnapshot? snapshot;
            try
            {
                var (bytes, changed) = ScanFiles.ReadStable(path, 32 * 1024 * 1024);
                snapshot = changed ? null : JsonSerializer.Deserialize<HistorySnapshot>(bytes);
                if (snapshot is not { SchemaVersion: 1 } || !Valid(snapshot))
                {
                    log($"Skipped unusable history {Path.GetFileName(dir)}.");
                    continue;
                }
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is JsonException or InvalidDataException)
            {
                log($"Skipped unreadable history {Path.GetFileName(dir)}. {ex.Message}");
                continue;
            }

            yield return snapshot;
        }
    }

    internal void Write(string report, string log, HistorySnapshot snapshot)
    {
        File.WriteAllText(Path.Combine(RunPath, "results.txt"), report, Encoding.UTF8);
        File.WriteAllText(Path.Combine(RunPath, "scan.log"), log, Encoding.UTF8);
        // comparison.json is the completion marker. Interrupted runs leave diagnostics only.
        var pending = Path.Combine(RunPath, "comparison.tmp");
        using (var stream = File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, snapshot, Json);
        }
        File.Move(pending, Path.Combine(RunPath, "comparison.json"));
    }

    private static bool Valid(HistorySnapshot snapshot) =>
        snapshot.Sides is { Length: <= 2 } && snapshot.Sides.All(side =>
            side is not null && Enum.IsDefined(side.Side) && ValidFiles(side.Assemblies) && ValidFiles(side.NativeInputs)
            && side.Mods is not null && side.Mods.All(mod =>
                mod is not null && !string.IsNullOrWhiteSpace(mod.Id) && mod.Name is not null
                && ValidFiles(mod.Dependencies) && mod.GameReferences is not null && mod.ApiFindings is not null
                && mod.ApiSignatures is not null));

    private static bool ValidFiles(FileEvidence[]? files) => files is not null
        && files.All(file => file?.Id is not null && file.Path is not null && file.Hash is { Length: 64 });
}

internal static class HistoryComparison
{
    internal static HistoryChanges Compare(HistorySnapshot current, IReadOnlyList<HistorySnapshot> history)
    {
        var summary = new List<string>();
        var buildChanges = new List<string>();
        var comparableBuilds = 0;
        var observedBuilds = 0;
        var byMod = new Dictionary<(SilicaSide, string), string[]>();

        foreach (var side in current.Sides)
        {
            if (side.Installation is null || side.Build is null)
            {
                continue;
            }

            observedBuilds++;
            var previous = history.Where(snapshot => !snapshot.Failed).SelectMany(snapshot => snapshot.Sides).Where(old =>
                old.Side == side.Side && old.Build is not null
                && string.Equals(old.Installation, side.Installation, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (previous.FirstOrDefault() is not { } latest)
            {
                summary.Add($"{SideName(side.Side)} has no previous comparable scan.");
                continue;
            }

            comparableBuilds++;
            if (latest.Build != side.Build)
            {
                buildChanges.Add($"{SideName(side.Side)} {latest.Build} → {side.Build}");
            }

            var changedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (side.CatalogComplete && previous.FirstOrDefault(old => old.CatalogComplete) is { } catalog)
            {
                changedAssemblies = ChangedFiles(catalog.Assemblies, side.Assemblies);
                if (changedAssemblies.Count > 0)
                {
                    summary.Add($"{SideName(side.Side)} managed assemblies or interop changed ({changedAssemblies.Count}): " +
                        string.Join(", ", changedAssemblies.Order(StringComparer.OrdinalIgnoreCase)));
                }
            }

            var changedNative = side.NativeInputs.Where(file =>
                previous.SelectMany(old => old.NativeInputs).FirstOrDefault(old =>
                    old.Id.Equals(file.Id, StringComparison.OrdinalIgnoreCase)) is { } oldFile
                && !SameHash(oldFile.Hash, file.Hash)).Select(file => file.Id).ToArray();
            if (changedNative.Length > 0)
            {
                summary.Add($"{SideName(side.Side)} native inputs changed: {string.Join(", ", changedNative)}.");
            }

            if (side.ModsComplete && previous.FirstOrDefault(old => old.ModsComplete) is { } oldListing)
            {
                var currentIds = side.Mods.Where(mod => mod.InstalledHash is not null).Select(mod => mod.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var old in oldListing.Mods.Where(mod => mod.InstalledHash is not null && !currentIds.Contains(mod.Id)))
                {
                    if (!side.Mods.Any(mod => mod.Id.Equals(old.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        summary.Add($"{SideName(side.Side)} installed mod no longer observed: {old.Name}.");
                    }
                }
            }

            foreach (var mod in side.Mods)
            {
                var changes = new List<string>();
                var previousMods = previous.SelectMany(old => old.Mods)
                    .Where(old => old.Id.Equals(mod.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
                var lastInstalled = previousMods.FirstOrDefault(old => old.InstalledHash is not null);
                if (mod.InstalledHash is not null)
                {
                    if (lastInstalled is not null &&
                        (!SameHash(lastInstalled.InstalledHash, mod.InstalledHash) ||
                         !string.Equals(lastInstalled.InstalledPath, mod.InstalledPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        changes.Add("Installed DLL changed since last observed.");
                    }
                    else if (lastInstalled is null && previous.Any(old => old.ModsComplete))
                    {
                        changes.Add("Installed DLL newly observed.");
                    }
                }

                var lastCompiled = previousMods.FirstOrDefault(old => old.CompiledHash is not null
                    && string.Equals(old.CompiledPath, mod.CompiledPath, StringComparison.OrdinalIgnoreCase));
                if (mod.CompiledHash is not null && lastCompiled is not null &&
                    !SameHash(lastCompiled.CompiledHash, mod.CompiledHash))
                {
                    changes.Add("Compiled DLL changed since last observed.");
                }

                foreach (var dependency in mod.Dependencies)
                {
                    var before = previousMods.SelectMany(old => old.Dependencies).FirstOrDefault(old =>
                        old.Id.Equals(dependency.Id, StringComparison.OrdinalIgnoreCase)
                        && old.Path.Equals(dependency.Path, StringComparison.OrdinalIgnoreCase));
                    if (before is not null && !SameHash(before.Hash, dependency.Hash))
                    {
                        changes.Add($"Dependency changed: {dependency.Id}.");
                    }
                }

                var affected = mod.GameReferences.Where(changedAssemblies.Contains).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                if (affected.Length > 0)
                {
                    changes.Add($"References changed game assemblies: {string.Join(", ", affected)}.");
                }
                else if (changedNative.Length > 0 && mod.GameReferences.Length > 0)
                {
                    changes.Add("Native client inputs changed. Managed references alone cannot establish the impact.");
                }

                if ((affected.Length > 0 || changedNative.Length > 0) && mod.InstalledHash is not null && mod.ApiUsable &&
                    previous.Where(old => old.ApiTrustworthy == side.ApiTrustworthy && old.CatalogComplete)
                        .SelectMany(old => old.Mods).FirstOrDefault(old => old.ApiUsable
                            && old.Id.Equals(mod.Id, StringComparison.OrdinalIgnoreCase)
                            && SameHash(old.InstalledHash, mod.InstalledHash)) is { } oldApi
                    && (!oldApi.ApiFindings.ToHashSet(StringComparer.Ordinal).SetEquals(mod.ApiFindings)
                        || !oldApi.ApiSignatures.ToHashSet(StringComparer.Ordinal).SetEquals(mod.ApiSignatures)))
                {
                    changes.Add("Static API resolution or observed signatures changed for these same installed bytes.");
                }

                if (changes.Count > 0)
                {
                    byMod[(side.Side, mod.Id)] = [.. changes];
                }
            }
        }

        return new(buildChanges.Count > 0 ? string.Join("; ", buildChanges)
                // A client-only or server-only computer has nothing to compare on the other side.
                : comparableBuilds == 0 ? "Awaiting repeat scan"
                : comparableBuilds == observedBuilds ? "No build change"
                : "One side unchanged", [.. summary], byMod);
    }

    private static HashSet<string> ChangedFiles(FileEvidence[] old, FileEvidence[] current)
    {
        var previous = old.GroupBy(file => file.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Hash, StringComparer.OrdinalIgnoreCase);
        var changes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in current)
        {
            if (!previous.Remove(file.Id, out var hash) || !SameHash(hash, file.Hash))
            {
                changes.Add(file.Id);
            }
        }

        changes.UnionWith(previous.Keys);
        return changes;
    }

    private static bool SameHash(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static string SideName(SilicaSide side) => side == SilicaSide.Client ? "Client" : "Server";
}
