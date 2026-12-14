using Si.ModInspector;
using static Check;

internal static class SteamTests
{
    internal static (string, Action)[] All =>
    [
        ("steam: top-level build per app across separate libraries", BothSides),
        ("steam: bad manifests leave only their own side unresolved", BadManifests),
        ("steam: several candidates are ambiguous until one is selected", Ambiguity),
        ("steam: missing installation evidence is reported", Installation),
        ("steam: a manifest changing or locked during the read is uncertain", Unstable)
    ];

    // Mirrors the nesting of a real manifest, including other build IDs that must be ignored.
    internal static string Manifest(string appId, string installDirectory, string buildId) => $$"""
        "AppState"
        {
        	"appid"		"{{appId}}"
        	"LauncherPath"		"C:\\Program Files (x86)\\Steam\\steam.exe"
        	"installdir"		"{{installDirectory}}"
        	"buildid"		"{{buildId}}"
        	"TargetBuildID"		"999"
        	"PrivateDepots"
        	{
        		"branches" { "test" { "buildid" "888" } }
        	}
        }
        """;

    internal static string Install(Fixture fixture, string library, string appId, string directory, string buildId)
    {
        fixture.Write($"{library}/common/{directory}/Silica.exe", "marker");
        fixture.Folder($"{library}/common/{directory}/Mods");
        return fixture.Write($"{library}/appmanifest_{appId}.acf", Manifest(appId, directory, buildId));
    }

    private static void BothSides()
    {
        using var fixture = new Fixture();
        Install(fixture, "one/steamapps", "1494420", "Silica", "27195161");
        Install(fixture, "two/steamapps", "2738040", "Silica Dedicated Server", "27195127");

        var games = Read(fixture, "one/steamapps", "two/steamapps").Items;
        Equal(games[0].Side, SilicaSide.Client, "first side");
        Equal(games[0].BuildId, "27195161", "client build");
        Equal(games[0].InstallationPath, fixture.Full("one/steamapps/common/Silica"), "client installation");
        Equal(games[1].BuildId, "27195127", "server build");
        Equal(games[1].AppId, "2738040", "server app");
        Require(games.All(game => game.Findings.Count == 0), "Valid manifests should have no findings.");
    }

    private static void BadManifests()
    {
        var good = Manifest("1494420", "Silica", "5");
        var cases = new (string Content, string Code)[]
        {
            (good.Replace("\"buildid\"\t\t\"5\"", ""), "manifest-malformed"),
            (good.Replace("\"buildid\"\t\t\"5\"", "\"buildid\" \"5\" \"BuildID\" \"6\""), "manifest-malformed"),
            (good.Replace("\"buildid\"\t\t\"5\"", "\"buildid\" \"0\""), "manifest-malformed"),
            (good.Replace("\"buildid\"\t\t\"5\"", "\"buildid\" { }"), "manifest-malformed"),
            (good.Replace("\"Silica\"", "\"..\""), "manifest-malformed"),
            (good.Replace("\"Silica\"", "\"a\\\\b\""), "manifest-malformed"),
            (good[..^2], "manifest-malformed"),
            (good + "}", "manifest-malformed"),
            (good + good, "manifest-malformed"),
            (string.Concat(Enumerable.Repeat("\"k\" {", 100)), "manifest-malformed"),
            (new string(' ', 2 * 1024 * 1024), "manifest-unreadable"),
            (Manifest("2738040", "Silica", "5"), "manifest-app-mismatch")
        };

        using var fixture = new Fixture();
        Install(fixture, "steamapps", "1494420", "Silica", "5");
        Install(fixture, "steamapps", "2738040", "Server", "7");
        foreach (var (content, code) in cases)
        {
            fixture.Write("steamapps/appmanifest_1494420.acf", content);
            var games = Read(fixture, "steamapps").Items;
            HasCode(games[0].Findings, code);
            Equal(games[0].BuildId, null, $"client build for {code}");
            Equal(games[1].BuildId, "7", "unaffected server");
        }

        File.Delete(fixture.Full("steamapps/appmanifest_1494420.acf"));
        var missing = Read(fixture, "steamapps", "absent");
        HasCode(missing.Items[0].Findings, "manifest-missing");
        HasCode(missing.Findings, "steam-library-missing");
        Equal(missing.Items[1].BuildId, "7", "server with a missing client");
        HasCode(SteamReader.Read([], []).Items[0].Findings, "steam-not-configured");
    }

    private static void Ambiguity()
    {
        using var fixture = new Fixture();
        Install(fixture, "one/steamapps", "1494420", "Silica", "1");
        var second = Install(fixture, "two/steamapps", "1494420", "Silica", "2");

        var ambiguous = Read(fixture, "one/steamapps", "two/steamapps").Items[0];
        HasCode(ambiguous.Findings, "manifest-ambiguous");
        Equal(ambiguous.BuildId, null, "ambiguous build");
        Equal(Read(fixture, "one/steamapps", "one/steamapps").Items[0].BuildId, "1", "repeated library");

        var selected = SteamReader.Read([fixture.Full("one/steamapps"), fixture.Full("two/steamapps")],
            [new() { Side = SilicaSide.Client, Path = second }]).Items[0];
        Equal(selected.BuildId, "2", "selected build");
        Equal(selected.InstallationPath, fixture.Full("two/steamapps/common/Silica"), "selected installation");
    }

    private static void Installation()
    {
        using var fixture = new Fixture();
        fixture.Write("steamapps/appmanifest_1494420.acf", Manifest("1494420", "Silica", "5"));
        var absent = Read(fixture, "steamapps").Items[0];
        HasCode(absent.Findings, "installation-missing");
        Equal(absent.BuildId, null, "build without installation");

        fixture.Folder("steamapps/common/Silica");
        HasCode(Read(fixture, "steamapps").Items[0].Findings, "executable-missing");

        fixture.Write("steamapps/common/Silica/Silica.exe", "marker");
        var noMods = Read(fixture, "steamapps").Items[0];
        Equal(noMods.BuildId, "5", "build without Mods");
        HasCode(noMods.Findings, "mods-directory-missing");
    }

    private static void Unstable()
    {
        using var fixture = new Fixture();
        var manifest = Install(fixture, "steamapps", "1494420", "Silica", "5");
        var rewritten = SteamReader.Read([fixture.Full("steamapps")], [],
            afterRead: () => File.AppendAllText(manifest, " ")).Items[0];
        HasCode(rewritten.Findings, "manifest-changed");
        Equal(rewritten.BuildId, null, "changed build");

        using var handle = new FileStream(manifest, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        HasCode(Read(fixture, "steamapps").Items[0].Findings, "manifest-unreadable");
    }

    private static ReaderResult<GameObservation> Read(Fixture fixture, params string[] libraries) =>
        SteamReader.Read(libraries.Select(fixture.Full).ToArray(), []);
}
