using System.Text;
using System.Text.Json;

namespace Si.ModInspector;

internal enum DesktopSeverity { Clear, Unavailable, Warning, Incompatible }

internal sealed record DesktopMod(
    string Name, string Side, string SourceBuild, string Deployment, string Api, string Issues, string Action,
    string Details, DesktopSeverity Severity);

internal sealed record DesktopResult(
    string ClientBuild, string ServerBuild, string GameUpdates, IReadOnlyList<DesktopMod> Mods,
    string Report, string ArchivePath, bool Failed)
{
    internal int PathWarnings { get; init; }
    internal bool NoInstallation { get; init; }
    internal CompiledOutputRoot[] AutomaticOutputs { get; init; } = [];
}

internal static class DesktopScan
{
    /// <param name="dataRoot">Holds the settings file and the scan archive.</param>
    /// <param name="steamRoots">Steam folders to discover libraries from. Null uses this computer's.</param>
    internal static DesktopResult Run(string dataRoot, Action<string> log, IReadOnlyList<string>? steamRoots = null)
    {
        var root = ScanFiles.Normalize(dataRoot);
        var started = DateTimeOffset.UtcNow;
        var activity = new StringBuilder();
        var report = new StringBuilder();
        ScanArchive? archive = null;
        HistorySnapshot snapshot = new(1, started, [], true);
        var result = new DesktopResult("Unavailable", "Unavailable", "Scan incomplete", [], "",
            Path.Combine(root, "Archive"), true);
        Log($"Started {started:u}. Reading local files only.");
        try
        {
            archive = new(root);
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            Log($"Archive unavailable. {ex.Message}");
        }

        try
        {
            var history = archive?.Previous(Log).Where(old => !old.Failed).ToArray() ?? [];
            var scan = Inspect(root, started, history, steamRoots, Log, report);
            result = scan.Result;
            snapshot = scan.Snapshot;
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is JsonException or InvalidDataException)
        {
            Log($"Scan could not finish. {ex.Message}");
            report.AppendLine("The scan could not finish.").AppendLine(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log($"Scan stopped unexpectedly. {ex.GetType().Name}: {ex.Message}");
            report.AppendLine("The scan stopped unexpectedly.").AppendLine(ex.Message);
        }

        Log($"Finished with {result.Mods.Count} mod candidates.");
        if (archive is not null)
        {
            try
            {
                report.AppendLine().Append("Saved scan folder: ").AppendLine(archive.RunPath);
                Log($"Saving report, log and comparison evidence to {archive.RunPath}.");
                archive.Write(report.ToString(), activity.ToString(), snapshot);
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is JsonException or NotSupportedException)
            {
                Log($"Archive could not be saved completely. {ex.Message}");
                report.AppendLine($"Archive could not be saved completely. {ex.Message}");
                result = result with { Failed = true };
            }
        }
        else
        {
            report.AppendLine("Archive is unavailable. The scan could not be saved.");
            result = result with { Failed = true };
        }

        return result with { Report = report.ToString(), ArchivePath = archive?.Root ?? Path.Combine(root, "Archive") };

        void Log(string message)
        {
            message = Safe(message);
            activity.Append(DateTimeOffset.Now.ToString("HH:mm:ss")).Append("  ").AppendLine(message);
            log(message);
        }
    }

    private static (DesktopResult Result, HistorySnapshot Snapshot) Inspect(
        string root, DateTimeOffset started, HistorySnapshot[] history, IReadOnlyList<string>? steamRoots,
        Action<string> log, StringBuilder report)
    {
        var findings = new List<EvidenceFinding>();
        var local = Path.Combine(root, SettingsStore.FileName);
        var configuration = File.Exists(local) ? InputReader.ReadConfiguration(local) : new ScanConfiguration { SchemaVersion = 1 };
        var automaticLibraries = DesktopDiscovery.SteamLibraries(findings, steamRoots);

        log("Finding the current Steam client and dedicated server builds.");
        var located = GameLocator.Locate(configuration, automaticLibraries);
        var games = located.Games;
        findings.AddRange(located.Findings);
        report.AppendLine("Silica Mod Inspector").AppendLine($"Scanned {started:u}").AppendLine();
        report.AppendLine("Game installations");

        foreach (var game in games)
        {
            var side = HistoryComparison.SideName(game.Side);
            var origin = Origin(located.Origins[game.Side]);
            var line = game.InstallationPath is null
                ? $"{side} not found ({origin})"
                : $"{side} build {game.BuildId ?? "unknown"} ({origin})";
            report.AppendLine($"{line}  {Safe(game.InstallationPath ?? "")}");
            log(line);
            if (game.InstallationPath is null && located.Origins[game.Side] == LocationOrigin.Automatic)
            {
                log($"If the {SteamReader.Label(game.Side)} is installed, select its folder under Configure paths.");
            }
            findings.AddRange(game.Findings);
        }

        var automaticSources = DesktopDiscovery.SourceRoots(games, root, findings);
        var sourceRoots = automaticSources.Concat(configuration.SourceRoots.Select(ScanFiles.Normalize))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        report.AppendLine().AppendLine("Search locations");
        foreach (var library in automaticLibraries)
        {
            report.AppendLine($"Steam library (automatic)  {Safe(library)}");
        }
        foreach (var location in configuration.SteamLibraries)
        {
            report.AppendLine($"Steam library or installation (manual)  {Safe(location)}");
        }
        foreach (var path in sourceRoots)
        {
            var origin = automaticSources.Contains(path, StringComparer.OrdinalIgnoreCase) ? "automatic" : "manual";
            report.AppendLine($"Source folder ({origin})  {Safe(path)}");
            log($"Reading local source and Git state at {path}.");
        }
        foreach (var output in configuration.CompiledOutputRoots)
        {
            report.AppendLine($"{HistoryComparison.SideName(output.Side)} build output (manual)  {Safe(output.Path)}");
        }

        var sources = SourceReader.Read(sourceRoots, new GitClient());
        findings.AddRange(sources.Findings);
        if (sources.Items.Any(source => source.Findings.Any(finding => finding.Code == "git-unavailable")))
        {
            log("Git is not available. Source revision and worktree status are omitted.");
        }
        log($"Read {sources.Items.Count} source projects. Reading installed DLLs and configured build outputs.");
        var disk = ArtifactReader.Read(configuration, games);
        findings.AddRange(disk.Findings);

        var mappings = DesktopDiscovery.AddMappings(configuration, disk.Artifacts.Where(item => item.Role == ArtifactRole.Installed).ToArray());
        var artifacts = DesktopDiscovery.FindBuilds(mappings, sources.Items, disk.Artifacts.ToArray());
        log($"Found {mappings.Length} mod candidates and {artifacts.Count(item => item.Role == ArtifactRole.Compiled)} compiled DLLs.");

        // Source and build output are optional. Their absence is only worth flagging for someone who has some.
        var developerEvidence = sources.Items.Count > 0 || configuration.SourceRoots.Length > 0
            || configuration.CompiledOutputRoots.Length > 0 || configuration.Mods.Length > 0
            || artifacts.Any(item => item.Role == ArtifactRole.Compiled);
        if (!developerEvidence)
        {
            var note = "No local mod source or build output was found. Both are optional. Installed DLLs and game API references are inspected.";
            report.AppendLine(note);
            log(note);
        }

        var records = Array.Empty<CompatibilityRecord>();
        if (configuration.CompatibilityFile is { } baseline)
        {
            try
            {
                records = InputReader.ReadCompatibilityFile(baseline).Records;
            }
            catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is JsonException or InvalidDataException)
            {
                findings.Add(new("compatibility-file-unavailable", ex.Message, baseline));
            }
        }
        var confirmedSources = DesktopDiscovery.ConfirmConventionalSources(sources.Items, artifacts);
        var inventory = new Inventory(confirmedSources, artifacts, disk.Dependencies, games, findings);
        var matches = Comparison.Compare(configuration with { Mods = mappings }, inventory, records);
        var state = new List<HistorySide>();
        var rows = new List<(SilicaSide Side, ModMatch Match, ApiInspection Api, FileEvidence[] Dependencies, bool Trustworthy)>();
        var assembler = new Dictionary<string, FileEvidence?>(StringComparer.OrdinalIgnoreCase);
        var catalogDescriptions = new Dictionary<SilicaSide, string>();
        foreach (var game in games)
        {
            var name = HistoryComparison.SideName(game.Side);
            log($"Reading {name.ToLowerInvariant()} game assembly metadata and mod API references.");
            var catalog = DesktopGameApi.Read(game, findings);
            catalogDescriptions.Add(game.Side, catalog.Basis);
            var expected = catalog.Expected.Concat(history.SelectMany(old => old.Sides)
                .Where(old => old.Side == game.Side && old.CatalogComplete && old.Installation is not null
                    && old.Installation.Equals(game.InstallationPath, StringComparison.OrdinalIgnoreCase))
                .SelectMany(old => old.Assemblies).Select(file => file.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var analyzer = new GameApiAnalyzer(catalog.Assemblies.Select(file => file.Path).ToArray(), expected, catalog.Trustworthy);
            var sideMods = new List<HistoryMod>();
            foreach (var match in matches.Mods.Where(match => match.Mapping.Side == game.Side))
            {
                var installed = match.Installed.Artifact;
                var compiled = match.Compiled.Artifact;
                ApiInspection api = new([], [], []);
                var usable = false;
                if (game.InstallationPath is not null && installed?.Sha256 is not null && installed.AssemblyName is not null)
                {
                    api = analyzer.Analyze(installed.Path);
                    usable = catalog.Complete && api.Usages.Count > 0 && !api.Findings.Any(finding =>
                        finding.Code is "ASSEMBLY_READ_FAILED" or "GAME_ASSEMBLY_UNAVAILABLE" or "SIGNATURE_UNSUPPORTED" or "GAME_API_UNRESOLVED");
                    if (api.Findings.Count > 0)
                    {
                        log($"{match.Mapping.DisplayLabel}: {api.Findings.Count} static API findings.");
                    }
                }

                var references = api.References;
                if (game.Side == SilicaSide.Client && references.Contains("Il2CppInterop.Runtime", StringComparer.OrdinalIgnoreCase))
                {
                    references = [.. references, "Il2CppInterop.Common"];
                }

                var dependencies = CollectDependencies(game, match, references, expected, inventory.Dependencies, assembler, findings);
                var gameReferences = api.References.Concat(api.Usages.Select(use => use.Assembly))
                    .Where(expected.Contains).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                rows.Add((game.Side, match, api, dependencies, catalog.Trustworthy));
                sideMods.Add(new(match.Mapping.ModId, match.Mapping.DisplayLabel, installed?.Sha256, installed?.Path,
                    compiled?.Sha256, compiled?.Path, dependencies, gameReferences,
                    api.Findings.Where(finding => finding.Severity != ApiSeverity.Information)
                        .Select(finding => finding.Code + ": " + finding.Message).Order(StringComparer.Ordinal).ToArray(), usable)
                {
                    ApiSignatures = [.. api.Usages.Select(use => use.Signature).Distinct().Order(StringComparer.Ordinal)]
                });
            }

            var modDir = game.InstallationPath is { } installation ? Path.Combine(installation, "Mods") : null;
            var modsComplete = modDir is not null && Directory.Exists(modDir) && DesktopDiscovery.IsDirect(modDir)
                && !disk.Findings.Any(finding => finding.Path is { } path && IsIn(modDir, path) &&
                    finding.Code is "directory-unreadable" or "reparse-point-skipped" or "mods-subfolders-unverified")
                && !disk.Artifacts.Any(item => item.Side == game.Side && item.Role == ArtifactRole.Installed &&
                    item.AssemblyName is null && item.Findings.Any(finding => finding.Code != "artifact-not-managed"));

            state.Add(new(game.Side, game.InstallationPath, game.BuildId, modsComplete, catalog.Complete, catalog.Trustworthy,
                catalog.Assemblies, catalog.NativeInputs, [.. sideMods]));
        }

        // If Steam changed the selected build while files were being inspected, do not advance that side's history.
        var rechecked = GameLocator.Locate(configuration, automaticLibraries);
        var unstable = games.Where(game => !rechecked.Games.Any(check => game.Side == check.Side
            && game.BuildId == check.BuildId && game.InstallationPath == check.InstallationPath)).Select(game => game.Side).ToHashSet();
        foreach (var side in unstable)
        {
            var index = state.FindIndex(item => item.Side == side);
            state[index] = state[index] with { Build = null, ModsComplete = false, CatalogComplete = false, ApiTrustworthy = false };
            findings.Add(new("game-changed-during-scan", $"{HistoryComparison.SideName(side)} changed during inspection. Rescan after Steam finishes."));
        }

        var snapshot = new HistorySnapshot(1, started, [.. state], false);
        var changes = HistoryComparison.Compare(snapshot, history);
        var mods = rows.Select(row => Present(row.Side, row.Match, row.Api, row.Dependencies,
                row.Trustworthy, unstable.Contains(row.Side), records.Length > 0, developerEvidence, changes))
            .OrderByDescending(mod => mod.Severity).ThenBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(mod => mod.Side, StringComparer.Ordinal).ToArray();

        report.AppendLine().AppendLine("Game API evidence");
        foreach (var (side, basis) in catalogDescriptions)
        {
            report.AppendLine($"{HistoryComparison.SideName(side)}: {basis}");
        }
        report.AppendLine("Static inspection tests metadata relationships. Runtime behavior and native or dynamic targets require runtime evidence.");
        report.AppendLine().AppendLine("Changes since a comparable scan").AppendLine(changes.Builds);
        foreach (var change in changes.Summary)
        {
            log(change);
            report.AppendLine(Safe(change));
        }

        report.AppendLine().AppendLine("Mod results");
        foreach (var mod in mods)
        {
            report.AppendLine().AppendLine(mod.Details);
        }

        report.AppendLine().AppendLine("Diagnostics");
        var diagnosticFindings = findings.Concat(sources.Items.SelectMany(source => source.Findings))
            .Concat(artifacts.SelectMany(artifact => artifact.Findings)).Distinct().ToArray();
        foreach (var finding in diagnosticFindings)
        {
            var text = $"{finding.Code}: {finding.Message}" + (finding.Path is null ? "" : $" [{finding.Path}]");
            report.AppendLine(Safe(text));
            if (finding.Code is not ("artifact-revision-not-recorded" or "packaging-tree-skipped"))
            {
                log(text);
            }
        }
        var failed = games.All(game => game.InstallationPath is null || unstable.Contains(game.Side));
        var result = new DesktopResult(Build(SilicaSide.Client), Build(SilicaSide.DedicatedServer), changes.Builds,
            mods, "", "", failed)
        {
            PathWarnings = findings.Where(finding => GameLocator.IsPathWarning(finding.Code)).Distinct().Count(),
            NoInstallation = games.All(game => game.InstallationPath is null),
            AutomaticOutputs = [.. artifacts.Where(item => item.Role == ArtifactRole.Compiled)
                .Select(item => new CompiledOutputRoot { Side = item.Side, Path = Path.GetDirectoryName(item.Path)! })
                .Where(output => !configuration.CompiledOutputRoots.Any(manual => manual.Side == output.Side && IsIn(manual.Path, output.Path)))
                .Distinct().OrderBy(output => output.Path, StringComparer.OrdinalIgnoreCase)]
        };
        return (result, snapshot);

        string Build(SilicaSide side) => state.First(item => item.Side == side).Build
            ?? (games.First(game => game.Side == side).InstallationPath is null ? "Not detected" : "Build unknown");
    }

    private static string Origin(LocationOrigin origin) => origin == LocationOrigin.Manual ? "manual" : "automatic";

    private static FileEvidence[] CollectDependencies(
        GameObservation game, ModMatch match, IReadOnlyList<string> references, IReadOnlySet<string> expectedGameAssemblies,
        IReadOnlyList<DependencyObservation> explicitlyConfigured, Dictionary<string, FileEvidence?> cache, List<EvidenceFinding> findings)
    {
        var files = new List<FileEvidence>();
        foreach (var dependency in explicitlyConfigured.Where(item => item.Side == game.Side &&
                     item.ModId.Equals(match.Mapping.ModId, StringComparison.OrdinalIgnoreCase)))
        {
            if (dependency.Sha256 is { } hash)
            {
                files.Add(new(dependency.DependencyId, dependency.Path, hash));
            }
            findings.AddRange(dependency.Findings);
        }

        if (game.InstallationPath is not { } root || match.Installed.Artifact is not { } mod)
        {
            return [.. files];
        }

        var runner = game.Side == SilicaSide.Client ? "net6" : "net35";
        var dirs = new[] { Path.Combine(root, "MelonLoader", runner), Path.Combine(root, "UserLibs"),
            Path.Combine(root, "Plugins"), Path.Combine(root, "Mods"), Path.GetDirectoryName(mod.Path)!,
            Path.Combine(root, "Silica_Data", "Managed") }
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(DesktopDiscovery.IsDirect).ToArray();

        // Framework references are supplied by the runtime. Game members and hashes have their own catalog.
        foreach (var reference in references.Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(name => DesktopDiscovery.IsFileName(name) && !expectedGameAssemblies.Contains(name)
                         && !name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
                         && name is not ("netstandard" or "mscorlib")))
        {
            foreach (var path in dirs.Select(dir => Path.Combine(dir, reference + ".dll")).Where(File.Exists))
            {
                if (files.Any(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!cache.TryGetValue(path, out var file))
                {
                    // Observe the available copies. Presence is not evidence that the game bound to one.
                    var id = reference + " [" + Path.GetRelativePath(root, path) + "]";
                    cache[path] = file = DesktopGameApi.Fingerprint(id, path, findings, "dependency-unavailable");
                }

                if (file is not null)
                {
                    files.Add(file);
                }
            }
        }

        return [.. files.OrderBy(file => file.Id, StringComparer.OrdinalIgnoreCase)];
    }

    private static DesktopMod Present(
        SilicaSide side, ModMatch match, ApiInspection api, FileEvidence[] dependencies, bool authoritative,
        bool unstable, bool manualRecords, bool developerEvidence, HistoryChanges changes)
    {
        var mod = match.Mapping.DisplayLabel;
        var installed = match.Installed.Artifact;
        var compiled = match.Compiled.Artifact;
        var source = match.Source.Source;
        var issues = new List<string>();
        var severity = DesktopSeverity.Clear;
        var action = "Retest as needed";
        var mismatch = match.Discrepancies.FirstOrDefault(finding => finding.Code == "compiled-installed-hash-differs");
        var sourceDiffers = match.Discrepancies.Any(finding => finding.Code is "source-revision-differs" or "source-version-differs");
        var sourceLabel = match.Source.Basis == MatchBasis.Ambiguous ? "Source ambiguous"
            : source is null ? "Source unavailable"
            : sourceDiffers ? "Source differs"
            : compiled is null ? "Release DLL unavailable"
            : "Source and Release observed";
        if (match.Compiled.Basis == MatchBasis.Ambiguous)
        {
            sourceLabel = "Release DLL ambiguous";
        }

        var deployment = match.Installed.Basis == MatchBasis.Ambiguous ? "Several DLL candidates"
            : installed is null ? "Not observed"
            : installed.Sha256 is null ? "DLL unreadable"
            : compiled?.Sha256 is null ? "Installed"
            : mismatch is null ? "Matches Release" : "Differs from Release";
        if (sourceDiffers)
        {
            Raise(DesktopSeverity.Warning, "Source revision or declared version differs.", "Review the source and build");
        }

        if (mismatch is not null)
        {
            Raise(DesktopSeverity.Warning, "Release and installed DLLs differ.", "Check the intended deployment");
        }

        if (developerEvidence && (source is null || compiled is null))
        {
            Raise(match.Source.Basis == MatchBasis.Ambiguous || match.Compiled.Basis == MatchBasis.Ambiguous
                ? DesktopSeverity.Warning : DesktopSeverity.Unavailable, sourceLabel + ".", "Check the source or Release location");
        }

        if (installed?.Sha256 is null)
        {
            Raise(match.Installed.Basis == MatchBasis.Ambiguous ? DesktopSeverity.Warning : DesktopSeverity.Unavailable,
                deployment + ".", "Check the installed DLL");
        }

        var breaks = unstable ? 0 : api.Findings.Count(finding => finding.Severity == ApiSeverity.Incompatible);
        var warnings = api.Findings.Count(finding => finding.Severity == ApiSeverity.Warning);
        var apiLabel = unstable ? "Build changed"
            : breaks > 0 ? $"{breaks} static issue(s)"
            : api.Usages.Count == 0 && warnings == 0 ? "Evidence unavailable"
            : !authoritative ? "Provisional"
            : warnings > 0 ? "Review required" : "No static breaks found";
        if (unstable)
        {
            Raise(DesktopSeverity.Warning, "Steam build changed during inspection.", "Rescan after Steam finishes");
        }
        else if (breaks > 0)
        {
            Raise(DesktopSeverity.Incompatible, $"{breaks} confirmed static API issue(s).", "Review the broken API references");
        }
        else if (warnings > 0)
        {
            Raise(DesktopSeverity.Warning, $"{warnings} API warning(s).", "Review static API findings");
        }
        else if (!authoritative || api.Usages.Count == 0)
        {
            Raise(DesktopSeverity.Unavailable, apiLabel + ".", "Verify reference evidence");
        }

        if (!unstable && manualRecords && match.Compatibility.State == CompatibilityState.Incompatible)
        {
            Raise(DesktopSeverity.Incompatible, "A manual record marks the exact tuple incompatible.", "Review the recorded runtime failure");
        }
        else if (!unstable && manualRecords && match.Compatibility.State == CompatibilityState.ReviewRequired)
        {
            Raise(DesktopSeverity.Warning, "A previously recorded runtime environment changed.", "Review the prior runtime record");
        }

        if (changes.ByMod.TryGetValue((side, match.Mapping.ModId), out var history))
        {
            Raise(DesktopSeverity.Warning, history[0], "Review changes since the last scan");
        }

        // Primary high-severity cause appears first even when several independent observations exist.
        if (breaks > 0)
        {
            var urgent = $"{breaks} confirmed static API issue(s).";
            issues.Remove(urgent);
            issues.Insert(0, urgent);
        }

        var details = new StringBuilder().AppendLine($"{mod} — {HistoryComparison.SideName(side)}")
            .AppendLine($"Source/build: {sourceLabel}").AppendLine($"Deployment: {deployment}").AppendLine($"Game API: {apiLabel}")
            .AppendLine($"Suggested action: {action}");
        if (source is not null)
        {
            details.AppendLine($"Source: {source.ProjectPath}, version {source.DeclaredVersion ?? "unavailable"}, HEAD {source.Revision ?? "unavailable"}");
            foreach (var finding in source.Findings.Where(finding => finding.Code == "source-sdk-name-confirmed"))
            {
                details.AppendLine(finding.Message);
            }
            if (source.Worktree == WorktreeState.Dirty)
            {
                details.AppendLine("The repository has uncommitted changes.");
            }
        }
        foreach (var artifact in new[] { compiled, installed }.OfType<ArtifactObservation>())
        {
            details.AppendLine($"{artifact.Role}: {artifact.Path}, version {artifact.InformationalVersion ?? artifact.AssemblyVersion ?? "unavailable"}");
            details.AppendLine($"  SHA-256 {artifact.Sha256 ?? "unavailable"}");
        }
        if (match.Installed.Basis == MatchBasis.Ambiguous || match.Compiled.Basis == MatchBasis.Ambiguous)
        {
            details.AppendLine("DLL candidates:");
            foreach (var candidate in match.Installed.Candidates.Concat(match.Compiled.Candidates))
            {
                details.AppendLine($"  {candidate.Role}: {candidate.Path}");
            }
        }
        if (match.Source.Basis == MatchBasis.Ambiguous)
        {
            details.AppendLine("Source candidates:");
            foreach (var candidate in match.Source.Candidates)
            {
                details.AppendLine($"  {candidate.ProjectPath}");
            }
        }
        foreach (var finding in match.Discrepancies)
        {
            details.AppendLine(finding.Message);
        }
        foreach (var finding in api.Findings)
        {
            details.AppendLine($"{(unstable && finding.Severity == ApiSeverity.Incompatible ? "Provisional" : finding.Severity.ToString())}: {finding.Message}");
        }
        if (history is not null)
        {
            details.AppendLine("Changes:");
            foreach (var change in history)
            {
                details.AppendLine($"  {change}");
            }
        }
        if (dependencies.Length > 0)
        {
            details.AppendLine("Local dependency candidates:");
            foreach (var dependency in dependencies)
            {
                details.AppendLine($"  {dependency.Path}  {dependency.Hash}");
            }
        }
        if (manualRecords)
        {
            details.AppendLine(unstable ? "Manual record comparison unavailable because the build moved during the scan."
                : $"Manual runtime records: {match.Compatibility.State}. {match.Compatibility.Reason}");
        }

        var shortIssues = issues.Count == 0 ? "—" : issues[0] + (issues.Count > 1 ? $" (+{issues.Count - 1})" : "");
        return new(Safe(mod), HistoryComparison.SideName(side), sourceLabel, deployment, apiLabel, Safe(shortIssues),
            action, Safe(details.ToString(), multiline: true), severity);

        void Raise(DesktopSeverity level, string issue, string next)
        {
            if (level > severity)
            {
                issues.Insert(0, issue);
                severity = level;
                action = next;
            }
            else
            {
                issues.Add(issue);
            }
        }
    }

    private static bool IsIn(string parent, string path)
    {
        var relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string Safe(string value, bool multiline = false) => string.Concat(value.Select(character =>
        !char.IsControl(character) || (multiline && character is '\r' or '\n' or '\t') ? character : '?'));
}
