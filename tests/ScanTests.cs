using System.Security.Cryptography;
using Si.ModInspector;
using static Check;

internal static class ScanTests
{
    internal static (string, Action)[] All =>
    [
        ("scan: all readers report together, repeatably and read-only", MixedScan),
        ("scan: both sides classify in a mixed-success scan and the baseline re-reads", MixedSuccess)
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

    // Both sides resolve; the client tuple is validated while its source changed and the server
    // mod has no artifacts. The known build change in the baseline then prompts review.
    private static void MixedSuccess()
    {
        using var fixture = new Fixture();
        var repository = SourceTests.Repository(fixture, "source/client-mod");
        fixture.Write("source/client-mod/Example.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><AssemblyName>ArtifactFixture</AssemblyName><Version>1.2.0</Version>
                <TargetFramework>netstandard2.1</TargetFramework></PropertyGroup>
            </Project>
            """); // A source change on top of the committed checkout.
        SteamTests.Install(fixture, "steamapps", "1494420", "Silica", "100");
        SteamTests.Install(fixture, "steamapps", "2738040", "Silica Dedicated Server", "200");
        var built = fixture.Copy(Path.Combine(AppContext.BaseDirectory, "ArtifactFixture.dll"), "build/ClientMod.dll");
        var installed = fixture.Copy(built, "steamapps/common/Silica/Mods/ClientMod.dll");
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(built)));

        var config = fixture.Write("scan.json", """
            {"schemaVersion":1,"sourceRoots":["source"],
             "compiledOutputRoots":[{"side":"client","path":"build"}],
             "steamLibraries":["steamapps"],
             "mods":[
               {"modId":"client-mod","displayLabel":"Client Mod","side":"client","assemblyName":"ArtifactFixture",
                "compiledPath":"build/ClientMod.dll","installedPath":"steamapps/common/Silica/Mods/ClientMod.dll"},
               {"modId":"server-mod","displayLabel":"Server Mod","side":"dedicatedServer","assemblyName":"ServerMod"}
             ],
             "compatibilityFile":"baseline.json"}
            """);
        string Baseline(string buildId) => $$"""
            {"schemaVersion":1,"records":[{"recordId":"first","modId":"client-mod","side":"client","appId":"1494420",
             "artifactSha256":"{{hash}}","buildId":"{{buildId}}","dependencies":[],"outcome":"validated",
             "validationDate":"2026-12-01","scenario":"Fresh campaign","evidenceReference":"Owner note"}]}
            """;
        var baseline = fixture.Write("baseline.json", Baseline("100"));

        fixture.Write("source/client-mod/Other.csproj", "<Project />");
        var before = fixture.Snapshot();
        var first = Run(config);
        var second = Run(config);
        Equal(second, first, "repeated output");
        foreach (var expected in new[]
                 {
                     "Mod Client Mod (client-mod) — client",
                     "source: unique assembly name match",
                     "compiled and installed hashes match.",
                     "compatibility: VALIDATED — Record 'first' validated this exact tuple on 2026-12-01: Fresh campaign",
                     "! repository-dirty",
                     "Mod Server Mod (server-mod) — dedicatedServer",
                     "compatibility: UNKNOWN — No installed artifact",
                     "client (app 1494420): build 100",
                     "dedicatedServer (app 2738040): build 200"
                 })
        {
            Contains(first, expected);
        }
        Require(before.SequenceEqual(fixture.Snapshot()), "The scan changed an input or the baseline.");
        Equal(first.Split("! repository-dirty").Length - 1, 1, "one dirty finding for both projects");

        // A known change in the recorded game build prompts review on the next scan.
        File.WriteAllText(baseline, Baseline("99"));
        var third = Run(config);
        Contains(third, "compatibility: REVIEW REQUIRED");
        Contains(third, "validated this artifact on build 99; the current build is 100.");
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
