using Si.ModInspector;
using static Check;

internal static class ScanTests
{
    internal static (string, Action)[] All =>
    [
        ("scan: all readers report together, repeatably and read-only", MixedScan)
    ];

    private static void MixedScan()
    {
        using var fixture = new Fixture();
        var repository = SourceTests.Repository(fixture, "source/mod");
        SteamTests.Install(fixture, "steamapps", "1494420", "Silica", "27195161");
        fixture.Write("steamapps/appmanifest_2738040.acf", "broken");
        var built = fixture.Copy(Path.Combine(AppContext.BaseDirectory, "ArtifactFixture.dll"), "build/ArtifactFixture.dll");
        fixture.Copy(built, "steamapps/common/Silica/Mods/ArtifactFixture.dll");
        ArtifactTests.Emit(fixture.Full("build/Hostile.dll"), "Hostile", "1.0\n\u001b[31mforged line");
        var config = fixture.Write("scan.json", """
            {"schemaVersion":1,"sourceRoots":["source"],
             "compiledOutputRoots":[{"side":"client","path":"build"}],
             "steamLibraries":["steamapps"]}
            """);
        var before = fixture.Snapshot();

        var first = Run(config);
        var second = Run(config);

        Equal(second, first, "repeated output");
        Require(before.SequenceEqual(fixture.Snapshot()), "The scan changed an input.");
        foreach (var expected in new[]
                 {
                     "1 source projects, 3 DLLs, 1 game installations observed",
                     "client (app 1494420): build 27195161",
                     "dedicatedServer (app 2738040): build not observed",
                     "manifest-malformed",
                     repository,
                     "declared version: 1.2.0",
                     "checkout: Branch, worktree Clean",
                     "client compiled:",
                     "client installed:",
                     "informational version: 1.2.3+0123456789abcdef0123456789abcdef01234567",
                     "informational version: 1.0??[31mforged line"
                 })
        {
            Contains(first, expected);
        }
        Require(!first.Contains('\u001b'), "Control characters from inspected files reached the report.");
    }

    private static string Run(string config)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Equal(Application.Run([config], output, errors), 0, "exit code");
        Equal(errors.ToString(), "", "stderr");
        return output.ToString();
    }
}
