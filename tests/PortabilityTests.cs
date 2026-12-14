using Si.ModInspector;
using static Check;

internal static class PortabilityTests
{
    private const string ClientApp = "1494420";
    private const string ServerApp = "2738040";
    private const string Project =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";

    internal static (string, Action)[] All =>
    [
        ("settings: custom paths persist, keep other keys and return to automatic discovery", SettingsRoundTrip),
        ("settings: an unreadable settings file is reported and copied aside before replacement", BrokenSettings),
        ("discovery: libraries come from the Steam folders alone, with no machine-specific fallback", SteamDiscovery),
        ("discovery: selected folders replace automatic installations in library and SteamCMD layouts", SelectedFolders),
        ("discovery: added locations, source folders and outputs extend automatic discovery", AddedLocations),
        ("paths: missing, incomplete and wrong-side folders warn without stopping the scan", InvalidPaths),
        ("portable: installed mods are inspected without Git, source or build output", WithoutDeveloperTools),
        ("portable: client-only and server-only computers scan and compare", SingleSide),
        ("portable: data stays beside the application except in a source checkout", DataRoot)
    ];

    private static void SettingsRoundTrip()
    {
        using var fixture = new Fixture();
        var root = fixture.Folder("app with space");
        Equal(SettingsStore.Load(root).Settings, PathSettings.Automatic, "no file means automatic discovery");

        fixture.Write("app with space/scan.local.json", """
            {"schemaVersion":1,"compatibilityFile":"baseline.json",
             "mods":[{"modId":"example","displayLabel":"Example","side":"client","assemblyName":"Example"}]}
            """);
        var saved = new PathSettings(fixture.Full("client"), fixture.Full("server"), [fixture.Full("library")],
            [fixture.Full("src \u00e9")], [new() { Side = SilicaSide.DedicatedServer, Path = fixture.Full("out") }]);
        SettingsStore.Save(root, saved);

        var (loaded, problem) = SettingsStore.Load(root);
        Equal(problem, null, "saved settings are readable");
        Equal(loaded.ClientInstallPath, saved.ClientInstallPath, "client folder");
        Equal(loaded.DedicatedServerInstallPath, saved.DedicatedServerInstallPath, "server folder");
        Require(loaded.Locations.SequenceEqual(saved.Locations), "locations");
        Require(loaded.SourceRoots.SequenceEqual(saved.SourceRoots), "source folders");
        Require(loaded.CompiledOutputRoots.SequenceEqual(saved.CompiledOutputRoots), "output folders");
        var file = InputReader.ReadConfiguration(Path.Combine(root, SettingsStore.FileName));
        Equal(file.Mods.Single().ModId, "example", "mappings the window does not edit survive");
        Equal(file.CompatibilityFile, Path.Combine(root, "baseline.json"), "compatibility file survives");

        SettingsStore.Save(root, PathSettings.Automatic);
        var text = File.ReadAllText(Path.Combine(root, SettingsStore.FileName));
        Require(!text.Contains("InstallPath", StringComparison.Ordinal) && !text.Contains("steamLibraries", StringComparison.Ordinal)
            && !text.Contains("sourceRoots", StringComparison.Ordinal) && !text.Contains("compiledOutputRoots", StringComparison.Ordinal),
            "Automatic discovery should remove every custom path.");
        Contains(text, "compatibilityFile");
    }

    private static void BrokenSettings()
    {
        using var fixture = new Fixture();
        var root = fixture.Folder("app");
        fixture.Write("app/scan.local.json", "{broken");
        var (settings, problem) = SettingsStore.Load(root);
        Equal(settings, PathSettings.Automatic, "unreadable settings fall back in the editor");
        Require(problem is not null, "The problem should be explained.");

        SettingsStore.Save(root, PathSettings.Automatic with { SourceRoots = [fixture.Full("source")] });
        Equal(File.ReadAllText(Path.Combine(root, SettingsStore.BackupName)), "{broken", "the old file is kept");
        Equal(SettingsStore.Load(root).Problem, null, "the replacement is readable");
    }

    private static void SteamDiscovery()
    {
        using var fixture = new Fixture();
        var steam = fixture.Folder("Steam");
        var other = fixture.Folder("Games");
        fixture.Folder("Steam/steamapps");
        fixture.Folder("Games/steamapps");
        fixture.Write("Steam/steamapps/libraryfolders.vdf",
            $"\"libraryfolders\" {{ \"1\" {{ \"path\" \"{other.Replace(@"\", @"\\")}\" }} " +
            "\"2\" { \"path\" \"Q:\\\\missing\" } }");

        var findings = new List<EvidenceFinding>();
        var libraries = DesktopDiscovery.SteamLibraries(findings, [steam]);
        Require(libraries.SequenceEqual(new[] { Path.Combine(other, "steamapps"), Path.Combine(steam, "steamapps") }),
            $"Unexpected libraries: {string.Join(", ", libraries)}");
        Equal(DesktopDiscovery.SteamLibraries(findings, []).Length, 0, "no Steam folder means no libraries");
        Equal(findings.Count, 0, "discovery findings");
    }

    private static void SelectedFolders()
    {
        using var fixture = new Fixture();
        var app = fixture.Folder("app");
        SteamTests.Install(fixture, "steamapps", ClientApp, "Silica", "11");
        SteamTests.Install(fixture, "steamapps", ServerApp, "Silica Dedicated Server", "12");
        SteamTests.Install(fixture, "second/steamapps", ClientApp, "Silica", "21");
        // SteamCMD keeps the server's manifest inside its own install folder.
        fixture.Write("cmd server/Silica.exe", "marker");
        fixture.Folder("cmd server/Mods");
        fixture.Write("cmd server/steamapps/appmanifest_2738040.acf",
            SteamTests.Manifest(ServerApp, "Silica Dedicated Server", "22"));

        var automatic = new[] { fixture.Full("steamapps") };
        var configuration = new ScanConfiguration { SchemaVersion = 1 };
        var games = GameLocator.Locate(configuration, automatic);
        Equal(games.Games[0].BuildId, "11", "automatic client");
        Equal(games.Origins[SilicaSide.Client], LocationOrigin.Automatic, "client origin");

        games = GameLocator.Locate(configuration with
        {
            ClientInstallPath = fixture.Full("second/steamapps/common/Silica"),
            DedicatedServerInstallPath = fixture.Full("cmd server")
        }, automatic);
        Equal(games.Games[0].BuildId, "21", "selected client replaces the automatic one");
        Equal(games.Games[1].BuildId, "22", "SteamCMD server build");
        Require(games.Origins.Values.All(origin => origin == LocationOrigin.Manual), "Selected folders are manual.");

        fixture.Write("copy/Silica.exe", "marker");
        var copied = SteamReader.ReadInstallation(SilicaSide.Client, fixture.Full("copy"));
        Equal(copied.InstallationPath, fixture.Full("copy"), "a folder without a manifest is still inspected");
        Equal(copied.BuildId, null, "its build stays unknown");
        HasCode(copied.Findings, "installation-build-unknown");
        Require(!GameLocator.IsPathWarning("installation-build-unknown"), "An unknown build is not a path problem.");

        // Two libraries with the same app stay ambiguous until the user chooses a folder.
        var both = new[] { fixture.Full("steamapps"), fixture.Full("second/steamapps") };
        Equal(GameLocator.Locate(configuration, both).Games[0].InstallationPath, null, "ambiguous client");
        Equal(GameLocator.Locate(configuration with { ClientInstallPath = fixture.Full("steamapps/common/Silica") }, both)
            .Games[0].BuildId, "11", "chosen client");

        SettingsStore.Save(app, PathSettings.Automatic with { DedicatedServerInstallPath = fixture.Full("cmd server") });
        var first = DesktopScan.Run(app, _ => { }, steamRoots: []);
        var second = DesktopScan.Run(app, _ => { }, steamRoots: []);
        Equal(first.ServerBuild, "22", "saved folder used");
        Equal(second.ServerBuild, "22", "saved folder reused by the next scan");
        Contains(second.Report, "Server build 22 (manual)");
        Equal(second.ClientBuild, "Not detected", "no client selected or discovered");
    }

    private static void AddedLocations()
    {
        using var fixture = new Fixture();
        var app = fixture.Folder("app");
        var steam = fixture.Folder("Steam");
        SteamTests.Install(fixture, "Steam/steamapps", ServerApp, "Silica Dedicated Server", "31");
        SteamTests.Install(fixture, "extra/steamapps", ClientApp, "Silica", "32");
        const string server = "Steam/steamapps/common/Silica Dedicated Server";
        var mod = fixture.Copy(Path.Combine(AppContext.BaseDirectory, "ArtifactFixture.dll"), server + "/Mods/ArtifactFixture.dll");
        // One source tree by convention and one anywhere else, with no particular folder names.
        fixture.Write(server + "/Silica-1283/Conventional/Conventional.csproj", Project);
        fixture.Write("elsewhere/deeply/nested/ArtifactFixture.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><AssemblyName>ArtifactFixture</AssemblyName></PropertyGroup></Project>");
        fixture.Copy(mod, "binaries/ArtifactFixture.dll");

        SettingsStore.Save(app, PathSettings.Automatic with
        {
            Locations = [fixture.Full("extra")],
            SourceRoots = [fixture.Full("elsewhere")],
            CompiledOutputRoots = [new() { Side = SilicaSide.DedicatedServer, Path = fixture.Full("binaries") }]
        });
        var result = DesktopScan.Run(app, _ => { }, steamRoots: [steam]);

        Require(!result.Failed, result.Report);
        Equal(result.ServerBuild, "31", "automatic server");
        Equal(result.ClientBuild, "32", "client from the added library");
        Contains(result.Report, "Server build 31 (automatic)");
        Contains(result.Report, "Client build 32 (manual)");
        Contains(result.Report, $"Source folder (automatic)  {fixture.Full(server + "/Silica-1283/Conventional")}");
        Contains(result.Report, $"Source folder (manual)  {fixture.Full("elsewhere")}");
        var row = result.Mods.Single();
        Equal(row.Deployment, "Matches Release", "output found in the added folder");
        Contains(row.Details, fixture.Full("elsewhere/deeply/nested/ArtifactFixture.csproj"));
        Equal(result.PathWarnings, 0, "valid paths have no warnings");
    }

    private static void InvalidPaths()
    {
        using var fixture = new Fixture();
        var app = fixture.Folder("app");
        SteamTests.Install(fixture, "steamapps", ServerApp, "Silica Dedicated Server", "41");
        fixture.Folder("empty");
        fixture.Write("native/Silica.exe", "marker");
        fixture.Write("native/GameAssembly.dll", "native");

        Require(PathChecks.Syntax("relative\\folder") is not null, "Relative paths cannot be saved.");
        Require(PathChecks.Syntax(@"C:\bad|name") is not null, "Disallowed characters cannot be saved.");
        Equal(PathChecks.Syntax(PathChecks.Clean($"  \"{fixture.Full("empty")}\"  ")), null, "copied quotes are removed");
        Require(PathChecks.Installation(SilicaSide.Client, fixture.Full("absent")).Warning, "missing folder");
        Contains(PathChecks.Installation(SilicaSide.Client, fixture.Full("empty")).Text, "Silica.exe");
        Contains(PathChecks.Installation(SilicaSide.DedicatedServer, fixture.Full("native")).Text, "client installation");
        Require(PathChecks.Location(fixture.Full("empty")).Warning, "not a library or installation");
        Require(PathChecks.SourceFolder(fixture.Full("empty")).Warning, "no projects");
        Require(PathChecks.OutputFolder(fixture.Full("absent")).Warning, "missing output folder");
        Require(!PathChecks.Location(fixture.Full("steamapps")).Warning, "a Steam library is valid");

        SettingsStore.Save(app, new(fixture.Full("absent"), null, [fixture.Full("steamapps"), fixture.Full("empty")],
            [fixture.Full("no-source")], [new() { Side = SilicaSide.Client, Path = fixture.Full("no-output") }]));
        var result = DesktopScan.Run(app, _ => { }, steamRoots: []);

        Require(!result.Failed, result.Report);
        Equal(result.ServerBuild, "41", "the valid side is still scanned");
        Equal(result.ClientBuild, "Not detected", "an invalid selection does not fall back silently");
        foreach (var code in new[] { "installation-path-missing", "custom-location-unrecognized", "source-root-missing", "compiled-root-missing" })
        {
            Contains(result.Report, code);
        }
        Equal(result.PathWarnings, 4, "one warning per invalid path");
    }

    private static void WithoutDeveloperTools()
    {
        using var fixture = new Fixture();
        var app = fixture.Folder("app");
        var steam = fixture.Folder("Steam");
        SteamTests.Install(fixture, "Steam/steamapps", ServerApp, "Silica Dedicated Server", "51");
        const string server = "Steam/steamapps/common/Silica Dedicated Server";
        fixture.Copy(Path.Combine(AppContext.BaseDirectory, "ArtifactFixture.dll"), server + "/Mods/ArtifactFixture.dll");
        ArtifactTests.Emit(EnsureParent(fixture.Full(server + "/Silica_Data/Managed/SilicaCore.dll")), "SilicaCore", null);

        var bare = DesktopScan.Run(app, _ => { }, steamRoots: [steam]);
        Require(!bare.Failed, bare.Report);
        var row = bare.Mods.Single();
        Equal(row.Deployment, "Installed", "installed mod inspected");
        Require(!row.Issues.Contains("Source", StringComparison.Ordinal), $"Missing source is not an issue: {row.Issues}");
        Contains(bare.Report, "Both are optional");

        fixture.Write(server + "/Silica-1283/Checkout/Checkout.csproj", Project);
        fixture.Folder(server + "/Silica-1283/Checkout/.git");
        var path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", "");
            var withoutGit = DesktopScan.Run(app, _ => { }, steamRoots: [steam]);
            Require(!withoutGit.Failed, withoutGit.Report);
            Contains(withoutGit.Report, "git-unavailable");
            Contains(withoutGit.Mods.Single().Issues, "Source unavailable");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }

    private static void SingleSide()
    {
        using var fixture = new Fixture();
        var app = fixture.Folder("app");
        var steam = fixture.Folder("Steam");
        SteamTests.Install(fixture, "Steam/steamapps", ClientApp, "Silica", "61");
        const string client = "Steam/steamapps/common/Silica";
        fixture.Copy(Path.Combine(AppContext.BaseDirectory, "ArtifactFixture.dll"), client + "/Mods/ArtifactFixture.dll");

        var first = DesktopScan.Run(app, _ => { }, steamRoots: [steam]);
        var second = DesktopScan.Run(app, _ => { }, steamRoots: [steam]);
        Require(!first.Failed && !second.Failed, second.Report);
        Equal(second.ClientBuild, "61", "client-only build");
        Equal(second.ServerBuild, "Not detected", "no server");
        Equal(second.GameUpdates, "No build change", "client-only comparison");
        Equal(second.Mods.Single().Side, "Client", "client mod");

        var nothing = DesktopScan.Run(fixture.Folder("other app"), _ => { }, steamRoots: []);
        Require(nothing.Failed && nothing.NoInstallation, "No installation should be reported.");
        Require(Directory.Exists(nothing.ArchivePath), "The archive is created when needed.");
    }

    private static void DataRoot()
    {
        using var fixture = new Fixture();
        var portable = fixture.Folder("Downloads/SilicaModInspector");
        var named = fixture.Folder("Downloads/App");
        var checkoutApp = fixture.Folder("checkout/App");
        fixture.Write("checkout/desktop/Si.ModInspector.Desktop.csproj", Project);

        Equal(DesktopDiscovery.DataRoot(portable + Path.DirectorySeparatorChar), portable, "extracted package");
        Equal(DesktopDiscovery.DataRoot(named), named, "a folder that is merely named App");
        Equal(DesktopDiscovery.DataRoot(checkoutApp), fixture.Full("checkout"), "source checkout");
    }

    private static string EnsureParent(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return file;
    }
}
