using Si.ModInspector;
using static Check;

var tests = new (string Name, Action Run)[]
{
    ("empty configuration produces a report", EmptyConfiguration),
    ("bad invocation fails with usage", BadInvocation),
    ("missing configuration fails with a diagnostic", MissingConfiguration),
    ("configuration directory fails with a diagnostic", UnreadableConfiguration),
    ("malformed configuration fails with a diagnostic", MalformedConfiguration),
    ("unsupported schema and duplicate keys are rejected", InvalidConfigurationShape),
    ("null collection entries are rejected", NullEntries),
    ("mapped paths resolve relative to the configuration", RelativePaths),
    ("duplicate mapping identifiers are rejected per side", DuplicateMappings),
    ("missing optional baseline leaves the report usable", MissingBaseline),
    ("malformed optional baseline leaves the report usable", InvalidBaseline),
    ("valid baseline stays byte-identical across two runs", ReadOnlyBaseline),
    ("duplicate record and dependency identifiers are rejected", DuplicateBaselineIdentifiers),
    ("invalid record evidence is rejected", InvalidRecord)
};

// Keep fixture and inspector Git calls independent of this machine's configuration.
using var gitHome = new Fixture();
Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", gitHome.Write("gitconfig", """
    [user]
        name = Fixture
        email = fixture@example.invalid
    """));
tests = [.. tests, .. SourceTests.All, .. ArtifactTests.All, .. SteamTests.All, .. ComparisonTests.All, .. ScanTests.All, .. DesktopTests.All, .. GameApiTests.All, .. PortabilityTests.All];

var failures = 0;
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed.");
return failures == 0 ? 0 : 1;

static void EmptyConfiguration()
{
    using var fixture = new Fixture();
    var config = fixture.Write("scan.json", """{"schemaVersion":1}""");
    var result = Run(config);
    Require(result.ExitCode == 0 && result.Error.Length == 0, "Empty configuration should succeed.");
    Contains(result.Output, "read-only inventory and compatibility classification (V1)");
    Contains(result.Output, "0 source projects, 0 DLLs, 0 game installations observed");
    Contains(result.Output, "No compatibility file configured");
}

static void BadInvocation()
{
    foreach (var args in new[] { Array.Empty<string>(), new[] { "" }, new[] { "one.json", "two.json" } })
    {
        var result = Run(args);
        Require(result.ExitCode == 2 && result.Output.Length == 0, "Bad invocation should fail without a report.");
        Contains(result.Error, "Usage:");
    }
}

static void MissingConfiguration()
{
    using var fixture = new Fixture();
    var config = Path.Combine(fixture.Root, "missing.json");
    var result = Run(config);
    Require(result.ExitCode == 2, "Missing configuration should fail.");
    Contains(result.Error, "Cannot read scan configuration");
    Contains(result.Error, "missing.json");
}

static void UnreadableConfiguration()
{
    using var fixture = new Fixture();
    var result = Run(fixture.Root);
    Require(result.ExitCode == 2, "A directory cannot be read as a file.");
    Contains(result.Error, "Cannot read scan configuration");
}

static void MalformedConfiguration()
{
    using var fixture = new Fixture();
    var result = Run(fixture.Write("bad.json", """{"schemaVersion":"""));
    Require(result.ExitCode == 2, "Malformed configuration should fail.");
    Contains(result.Error, "Cannot read scan configuration");
}

static void InvalidConfigurationShape()
{
    using var fixture = new Fixture();
    var unsupported = Run(fixture.Write("unsupported.json", """{"schemaVersion":2}"""));
    Require(unsupported.ExitCode == 2, "Unsupported schema should fail.");
    Contains(unsupported.Error, "Unsupported schemaVersion 2");

    foreach (var json in new[] { "{}",
        """{"schemaVersion":1,"schemaVersion":1}""",
        """{"schemaVersion":1,"sourceRots":[]}""",
        """{"schemaVersion":1,"compiledOutputRoots":[{"side":0,"path":"output"}]}""" })
    {
        var result = Run(fixture.Write("invalid.json", json));
        Require(result.ExitCode == 2, $"Invalid configuration should fail: {json}");
        Contains(result.Error, "Cannot read scan configuration");
    }
}

static void NullEntries()
{
    using var fixture = new Fixture();
    foreach (var property in new[] { "sourceRoots", "compiledOutputRoots", "steamLibraries", "selectedManifests", "mods" })
    {
        var result = Run(fixture.Write("null.json", $$"""{"schemaVersion":1,"{{property}}":[null]}"""));
        Require(result.ExitCode == 2, $"Null entry in {property} should fail with a diagnostic.");
        Contains(result.Error, "Cannot read scan configuration");
    }

    var config = fixture.Write("scan.json", """{"schemaVersion":1,"compatibilityFile":"baseline.json"}""");
    fixture.Write("baseline.json", """{"schemaVersion":1,"records":[null]}""");
    var invalidBaseline = Run(config);
    Require(invalidBaseline.ExitCode == 0, "An invalid optional baseline must not stop the report.");
    Contains(invalidBaseline.Output, "Cannot read compatibility file");
}

static void RelativePaths()
{
    using var fixture = new Fixture();
    var path = fixture.Write("scan.json", """
        {
          "schemaVersion": 1,
          "sourceRoots": ["source"],
          "compiledOutputRoots": [{"side": "client", "path": "output"}],
          "steamLibraries": ["steam/steamapps"],
          "selectedManifests": [{"side": "client", "path": "steam/steamapps/appmanifest_1494420.acf"}],
          "mods": [{
            "modId": "example", "displayLabel": "Example", "side": "client", "assemblyName": "Example",
            "projectPath": "source/example.csproj", "compiledPath": "output/Example.dll",
            "installedPath": "game/Mods/Example.dll",
            "dependencies": [{"dependencyId": "loader", "path": "game/Loader.dll"}]
          }],
          "compatibilityFile": "baseline.json"
        }
        """);
    var config = InputReader.ReadConfiguration(path);
    var mod = config.Mods.Single();
    var paths = new (string? Actual, string Expected)[]
    {
        (config.SourceRoots.Single(), "source"),
        (config.CompiledOutputRoots.Single().Path, "output"),
        (config.SteamLibraries.Single(), "steam/steamapps"),
        (config.SelectedManifests.Single().Path, "steam/steamapps/appmanifest_1494420.acf"),
        (mod.ProjectPath, "source/example.csproj"),
        (mod.CompiledPath, "output/Example.dll"),
        (mod.InstalledPath, "game/Mods/Example.dll"),
        (mod.Dependencies.Single().Path, "game/Loader.dll"),
        (config.CompatibilityFile, "baseline.json")
    };
    foreach (var (actual, expected) in paths)
    {
        Require(actual == Path.GetFullPath(expected, fixture.Root), $"Path did not resolve: {expected}");
    }
    Require(Run(path).ExitCode == 0, "Nonexistent configured inventory roots should not invalidate the configuration.");
}

static void DuplicateMappings()
{
    using var fixture = new Fixture();
    const string duplicate = """
        {"schemaVersion":1,"mods":[
          {"modId":"Example","displayLabel":"One","side":"client","assemblyName":"One"},
          {"modId":"example","displayLabel":"Two","side":"client","assemblyName":"Two"}
        ]}
        """;
    var result = Run(fixture.Write("scan.json", duplicate));
    Require(result.ExitCode == 2, "Duplicate mod IDs on the same side should fail.");
    Contains(result.Error, "Duplicate mod IDs");
    var distinctSides = duplicate.Replace(""" "side":"client","assemblyName":"Two" """.Trim(),
        """ "side":"dedicatedServer","assemblyName":"Two" """.Trim(), StringComparison.Ordinal);
    Require(distinctSides != duplicate && Run(fixture.Write("two-sides.json", distinctSides)).ExitCode == 0,
        "One stable mod ID should be valid on both sides.");
}

static void MissingBaseline()
{
    using var fixture = new Fixture();
    var config = fixture.Write("scan.json", """{"schemaVersion":1,"compatibilityFile":"missing.json"}""");
    var result = Run(config);
    Require(result.ExitCode == 0 && result.Error.Length == 0, "Missing optional baseline must not stop the report.");
    Contains(result.Output, "Compatibility file is missing");
    Contains(result.Output, "Inventory:");
    Contains(result.Output, "Compatibility records loaded: 0");
}

static void InvalidBaseline()
{
    using var fixture = new Fixture();
    var config = fixture.Write("scan.json", """{"schemaVersion":1,"compatibilityFile":"bad.json"}""");
    foreach (var json in new[] { "not JSON", """{"schemaVersion":2,"records":[]}""" })
    {
        fixture.Write("bad.json", json);
        var result = Run(config);
        Require(result.ExitCode == 0 && result.Error.Length == 0, "Invalid optional baseline must not stop the report.");
        Contains(result.Output, "Cannot read compatibility file");
        Contains(result.Output, "Inventory:");
        Contains(result.Output, "Compatibility records loaded: 0");
    }
}

static void ReadOnlyBaseline()
{
    using var fixture = new Fixture();
    var config = fixture.Write("scan.json", """{"schemaVersion":1,"compatibilityFile":"baseline.json"}""");
    var baseline = fixture.Write("baseline.json", Baseline(Record()));
    var before = File.ReadAllBytes(baseline);
    var configBefore = File.ReadAllBytes(config);
    var first = Run(config);
    var second = Run(config);
    Require(first.ExitCode == 0 && second == first, "A second run should produce the same successful report.");
    Contains(first.Output, "Compatibility records loaded: 1");
    Require(before.SequenceEqual(File.ReadAllBytes(baseline)), "Baseline changed during the scan.");
    Require(configBefore.SequenceEqual(File.ReadAllBytes(config)), "Configuration changed during the scan.");
    Require(Directory.GetFileSystemEntries(fixture.Root).Length == 2, "The scan created extra files.");
}

static void DuplicateBaselineIdentifiers()
{
    AssertBadRecord(Baseline(Record() + "," + Record()), "Duplicate record IDs");
    var hash = new string('b', 64);
    var dependencies = $$"""[{"dependencyId":"Loader","sha256":"{{hash}}"},{"dependencyId":"loader","sha256":"{{hash}}"}]""";
    AssertBadRecord(Baseline(Record(dependencies: dependencies)), "Duplicate dependency IDs");
}

static void InvalidRecord()
{
    AssertBadRecord(Baseline(Record(appId: "2738040")), "must use Steam app ID 1494420");
    AssertBadRecord(Baseline(Record(hash: "invalid")), "64 hexadecimal characters");
    AssertBadRecord(Baseline(Record(buildId: "0")), "positive decimal buildId");
    AssertBadRecord(Baseline(Record(dependencies: "[null]")), "cannot contain null entries");
    AssertBadRecord(Baseline(Record().Replace("\"dependencies\":[],", "", StringComparison.Ordinal)), "dependencies");
}

static void AssertBadRecord(string baseline, string diagnostic)
{
    using var fixture = new Fixture();
    var config = fixture.Write("scan.json", """{"schemaVersion":1,"compatibilityFile":"baseline.json"}""");
    fixture.Write("baseline.json", baseline);
    var result = Run(config);
    Require(result.ExitCode == 0, "Invalid baseline record must not stop the report.");
    Contains(result.Output, diagnostic);
    Contains(result.Output, "Compatibility records loaded: 0");
}

static string Baseline(string records) => $$"""{"schemaVersion":1,"records":[{{records}}]}""";

static string Record(string appId = "1494420", string? hash = null, string buildId = "123", string dependencies = "[]") =>
    $$"""
    {"recordId":"first","modId":"example","side":"client","appId":"{{appId}}",
     "artifactSha256":"{{hash ?? new string('a', 64)}}","buildId":"{{buildId}}",
     "dependencies":{{dependencies}},"outcome":"validated","validationDate":"2026-01-01",
     "scenario":"Example scenario","evidenceReference":"Example owner note"}
    """;

static (int ExitCode, string Output, string Error) Run(params string[] args)
{
    using var output = new StringWriter();
    using var errors = new StringWriter();
    var exitCode = Application.Run(args, output, errors);
    return (exitCode, output.ToString(), errors.ToString());
}

