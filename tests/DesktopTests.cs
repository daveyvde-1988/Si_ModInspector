using Si.ModInspector;
using static Check;

internal static class DesktopTests
{
    internal static (string, Action)[] All =>
    [
        ("desktop: automatic mod matches, archive files and repeat history are read-only", RepeatScan),
        ("desktop: failed and partial scans preserve comparable history", PartialHistory),
        ("desktop: client interop cannot establish authoritative incompatibility", InteropEvidence)
    ];

    private static void RepeatScan()
    {
        using var fixture = new Fixture();
        var repo = fixture.Folder("inspector");
        var library = fixture.Folder("steamapps");
        var server = fixture.Full("steamapps/common/Silica Dedicated Server");
        SteamTests.Install(fixture, "steamapps", "2738040", "Silica Dedicated Server", "103");
        var mod = fixture.Copy(Path.Combine(AppContext.BaseDirectory, "ArtifactFixture.dll"),
            "steamapps/common/Silica Dedicated Server/Mods/ArtifactFixture.dll");
        fixture.Copy(mod, "steamapps/common/Silica Dedicated Server/Silica-1283/Example/bin/Release/net10.0/ArtifactFixture.dll");
        fixture.Write("steamapps/common/Silica Dedicated Server/Silica-1283/Example/ArtifactFixture.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        fixture.Folder("steamapps/common/Silica Dedicated Server/Silica_Data/Managed");
        ArtifactTests.Emit(fixture.Full("steamapps/common/Silica Dedicated Server/Silica_Data/Managed/SilicaCore.dll"), "SilicaCore", null);
        var config = fixture.Write("inspector/scan.local.json", """{"schemaVersion":1,"steamLibraries":["../steamapps"]}""");
        string[] InputSnapshot() => fixture.Snapshot().Where(line =>
            line.StartsWith(library, StringComparison.OrdinalIgnoreCase) || line.StartsWith(config, StringComparison.OrdinalIgnoreCase)).ToArray();
        var before = InputSnapshot();

        // No Steam folders: only the fixture library in the settings file is visible to these scans.
        var initial = DesktopScan.Run(repo, _ => { }, steamRoots: []);
        var row = initial.Mods.Single();
        Require(!initial.Failed, initial.Report);
        Equal(row.Name, "ArtifactFixture", "automatically inventoried mod");
        Equal(row.Deployment, "Matches Release", "automatically matched the existing build");
        Contains(initial.Report, "no previous comparable scan");
        var initialArchive = Directory.GetDirectories(initial.ArchivePath).Single();
        foreach (var file in new[] { "results.txt", "scan.log", "comparison.json" })
        {
            Require(File.Exists(Path.Combine(initialArchive, file)), $"Archive is missing {file}.");
        }

        var repeated = DesktopScan.Run(repo, _ => { }, steamRoots: []);
        Equal(repeated.GameUpdates, "No build change", "repeat build comparison for a server-only installation");
        Require(before.SequenceEqual(InputSnapshot()), "Desktop scan changed inspected files.");

        var manifest = SteamTests.Install(fixture, "steamapps", "2738040", "Silica Dedicated Server", "104");
        File.AppendAllText(mod, "duplicate-overlay-bytes");
        var changed = DesktopScan.Run(repo, _ => { }, steamRoots: []);
        Contains(changed.GameUpdates, "103");
        Contains(changed.GameUpdates, "104");
        Contains(changed.Mods.Single().Details, "Installed DLL changed since last observed.");
        Equal(changed.Mods.Single().Deployment, "Differs from Release", "new discrepancy");
        Require(File.Exists(manifest) && Directory.Exists(server), "Fixture game evidence remains in place.");
    }

    private static void PartialHistory()
    {
        var oldMod = new HistoryMod("mod", "Mod", "old", "mod.dll", "release-old", "build.dll",
            [new("loader", "loader.dll", "loader-old")], ["SilicaCore"], [], true);
        var partialMod = oldMod with { InstalledHash = null, CompiledHash = null, Dependencies = [], ApiUsable = false };
        var newMod = oldMod with { InstalledHash = "new", CompiledHash = "release-new",
            Dependencies = [new("loader", "loader.dll", "loader-new")] };
        HistorySide Side(string? build, HistoryMod mod, bool complete, string hash) => new(SilicaSide.DedicatedServer,
            "game", build, complete, complete, true, [new("SilicaCore", "SilicaCore.dll", hash)], [], [mod]);

        var old = new HistorySnapshot(1, DateTimeOffset.UtcNow, [Side("103", oldMod, true, "game-old")], false);
        var partial = old with { Sides = [Side("103", partialMod, false, "uncertain")] };
        var failed = old with { Failed = true, Sides = [Side("999", oldMod, true, "uncertain")] };
        var current = old with { Sides = [Side("104", newMod, true, "game-new")] };
        var changes = HistoryComparison.Compare(current, [failed, partial, old]);
        Contains(changes.Builds, "103");
        Require(!changes.Builds.Contains("999", StringComparison.Ordinal), "Failed scan was compared.");
        var modChanges = string.Join(" ", changes.ByMod[(SilicaSide.DedicatedServer, "mod")]);
        Contains(modChanges, "Installed DLL changed");
        Contains(modChanges, "Compiled DLL changed");
        Contains(modChanges, "Dependency changed: loader");
        Contains(modChanges, "References changed game assemblies: SilicaCore");

        using var fixture = new Fixture();
        var root = fixture.Folder("app");
        fixture.Write("app/scan.local.json", "{broken");
        var result = DesktopScan.Run(root, _ => { }, steamRoots: []);
        Require(result.Failed, "Broken config should be reported as a failed scan.");
        var archive = Directory.GetDirectories(result.ArchivePath).Single();
        Contains(File.ReadAllText(Path.Combine(archive, "results.txt")), "scan could not finish");
        Contains(File.ReadAllText(Path.Combine(archive, "scan.log")), "Scan could not finish");
        Contains(File.ReadAllText(Path.Combine(archive, "comparison.json")), "\"Failed\": true");
    }

    private static void InteropEvidence()
    {
        using var fixture = new Fixture();
        var client = fixture.Folder("client");
        fixture.Write("client/GameAssembly.dll", "native fixture");
        fixture.Write("client/Silica_Data/il2cpp_data/Metadata/global-metadata.dat", "metadata fixture");
        var path = fixture.Full("client/MelonLoader/Il2CppAssemblies/Il2CppSilicaCore.dll");
        ArtifactTests.Emit(path, "Il2CppSilicaCore", null);
        var game = new GameObservation(SilicaSide.Client, "1494420", "manifest", client, "101", []);
        var findings = new List<EvidenceFinding>();
        var basis = DesktopGameApi.Read(game, findings);
        Require(!basis.Trustworthy, "Unverified generated client interop must not be authoritative.");
        Equal(basis.NativeInputs.Length, 2, "tracked native inputs");
        Equal(basis.Assemblies.Single().Path, path, "catalog path");
        HasCode(findings, "interop-provisional");
    }
}
