using System.Diagnostics;
using Si.ModInspector;
using static Check;

internal static class GameApiTests
{
    internal static (string, Action)[] All =>
    [
        ("game API: detects missing types, methods, fields and changed signatures", MissingAndChangedMembers),
        ("game API: matching signatures resolve without incompatibility", MatchingApi),
        ("game API: untrusted catalog downgrades breaks and unreadable candidates stay unresolved", UntrustedEvidence)
    ];

    private static void MissingAndChangedMembers()
    {
        using var fixture = new ApiFixture();
        var (oldApi, currentApi, mod) = fixture.Build();
        var analysis = new GameApiAnalyzer([currentApi], new HashSet<string>(["Fixture.Game"]), trustworthy: true).Analyze(mod);
        HasApiCode(analysis, "GAME_TYPE_MISSING");
        HasApiCode(analysis, "GAME_METHOD_MISSING");
        HasApiCode(analysis, "GAME_METHOD_SIGNATURE_CHANGED");
        HasApiCode(analysis, "GAME_FIELD_MISSING");
        HasApiCode(analysis, "GAME_FIELD_TYPE_CHANGED");
        HasApiCode(analysis, "HARMONY_NAMED_TARGET_UNAVAILABLE");
        Require(analysis.Findings.Any(f => f.Code == "GAME_FIELD_TYPE_CHANGED" && f.Message.Contains("TypedChanged")),
            "An assembly-qualified change in field type must be detected.");
        Require(!analysis.Findings.Any(f => f.Message.Contains("UsePayload") || f.Message.Contains("StablePayload")),
            "Unchanged references with assembly-qualified types must resolve.");
        Require(analysis.Findings.Where(f => f.Code is "GAME_METHOD_SIGNATURE_CHANGED" or "GAME_FIELD_TYPE_CHANGED")
            .All(f => f.Message.Contains("Fixture.Game::Fixture.Api::", StringComparison.Ordinal)
                && f.Message.Contains("Current same-name candidates:", StringComparison.Ordinal)),
            "Mismatch findings must include fully qualified expected and current candidate signatures.");
        Require(analysis.Findings.Where(f => f.Code.StartsWith("GAME_", StringComparison.Ordinal))
            .All(f => f.Severity == ApiSeverity.Incompatible), "A trusted catalog should classify proven breaks as incompatible: " + string.Join(" | ", analysis.Findings.Select(f => $"{f.Severity} {f.Code}: {f.Message}")));
        Require(analysis.Usages.Any(u => u.Signature.Contains("Fixture.Game::Fixture.Api::Stable [instance; generic=0; required=0]() -> System.Void", StringComparison.Ordinal)),
            "Stable member usage should have a deterministic exact signature identity.");
        Require(analysis.References.Contains("Fixture.Game", StringComparer.OrdinalIgnoreCase), "Referenced assembly should be returned for dependency discovery.");
        Require(File.Exists(oldApi), "The old reference fixture should exist.");
    }

    private static void MatchingApi()
    {
        using var fixture = new ApiFixture();
        var (oldApi, _, mod) = fixture.Build();
        var result = new GameApiAnalyzer([oldApi],
            new HashSet<string>(["Fixture.Game"]), trustworthy: true).Analyze(mod);
        Require(!result.Findings.Any(f => f.Code.StartsWith("GAME_", StringComparison.Ordinal)),
            "Unchanged referenced API should not produce an incompatibility finding.");
    }

    private static void UntrustedEvidence()
    {
        using var fixture = new ApiFixture();
        var (_, currentApi, mod) = fixture.Build();
        var analyzer = new GameApiAnalyzer([currentApi], new HashSet<string>(["Fixture.Game"]), trustworthy: false);
        var result = analyzer.Analyze(mod);
        Require(result.Findings.Where(f => f.Code is "GAME_TYPE_MISSING" or "GAME_METHOD_MISSING" or "GAME_METHOD_SIGNATURE_CHANGED" or "GAME_FIELD_MISSING" or "GAME_FIELD_TYPE_CHANGED")
            .All(f => f.Severity == ApiSeverity.Warning), "Untrusted reference evidence must not produce confirmed incompatibilities.");
        var unavailable = new GameApiAnalyzer([], new HashSet<string>(["Fixture.Game"]), trustworthy: false).Analyze(mod);
        HasApiCode(unavailable, "GAME_ASSEMBLY_UNAVAILABLE");
        Require(unavailable.Findings.Where(f => f.Code is "GAME_ASSEMBLY_UNAVAILABLE" or "GAME_API_UNRESOLVED")
            .All(f => f.Severity == ApiSeverity.Warning), "Unavailable expected assemblies are uncertain warnings.");
        var provenAbsent = new GameApiAnalyzer([], new HashSet<string>(["Fixture.Game"]), trustworthy: true).Analyze(mod);
        HasApiCode(provenAbsent, "GAME_ASSEMBLY_MISSING");
        Require(provenAbsent.Findings.Any(f => f.Code == "GAME_ASSEMBLY_MISSING" && f.Severity == ApiSeverity.Incompatible),
            "A trusted complete catalog with no path for an expected referenced assembly proves an assembly-level break.");
        var unreadablePath = Path.Combine(fixture.Root, "corrupt", "Fixture.Game.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(unreadablePath)!);
        File.WriteAllText(unreadablePath, "not a PE file");
        var corrupt = new GameApiAnalyzer([unreadablePath], new HashSet<string>(["Fixture.Game"]), trustworthy: true).Analyze(mod);
        HasApiCode(corrupt, "GAME_ASSEMBLY_UNAVAILABLE");
        Require(corrupt.Findings.Any(f => f.Code == "GAME_ASSEMBLY_UNAVAILABLE" && f.Severity == ApiSeverity.Warning),
            "A supplied but unreadable candidate must remain uncertain even when the expected catalog was meant to be authoritative.");
    }

    private static void HasApiCode(ApiInspection inspection, string code) =>
        Require(inspection.Findings.Any(f => f.Code == code),
            $"Expected API finding '{code}', got [{string.Join(", ", inspection.Findings.Select(f => $"{f.Code}: {f.Message}"))}].");
}

internal sealed class ApiFixture : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("silica-api-test-").FullName;

    internal (string OldApi, string CurrentApi, string Mod) Build()
    {
        var oldDir = Path.Combine(Root, "old");
        var currentDir = Path.Combine(Root, "current");
        var modDir = Path.Combine(Root, "mod");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(currentDir);
        Directory.CreateDirectory(modDir);

        WriteGame(oldDir, """
            namespace Fixture;
            public class Api {
                public void Stable() { }
                public void Changed(int value) { }
                public void GoneMethod() { }
                public int ChangedField;
                public int GoneField;
                public Payload StablePayload;
                public Payload TypedChanged;
                public Payload UsePayload(Payload value) => value;
            }
            public class GoneType { }
            public class Payload { }
            public class OtherPayload { }
            """);
        BuildProject(oldDir);
        var oldApi = Path.Combine(oldDir, "out", "Fixture.Game.dll");

        WriteGame(currentDir, """
            namespace Fixture;
            public class Api {
                public void Stable() { }
                public void Changed(string value) { }
                public string ChangedField;
                public Payload StablePayload;
                public OtherPayload TypedChanged;
                public Payload UsePayload(Payload value) => value;
            }
            public class Payload { }
            public class OtherPayload { }
            """);
        BuildProject(currentDir);
        var currentApi = Path.Combine(currentDir, "out", "Fixture.Game.dll");

        File.WriteAllText(Path.Combine(modDir, "Fixture.Mod.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>disable</Nullable><AssemblyName>Fixture.Mod</AssemblyName></PropertyGroup>
              <ItemGroup><Reference Include="Fixture.Game"><HintPath>{{oldApi}}</HintPath></Reference></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(modDir, "Mod.cs"), """
            [HarmonyLib.HarmonyPatch(typeof(Fixture.Api), "GoneMethod")]
            public static class Mod {
                public static void Use() {
                    var api = new Fixture.Api();
                    api.Stable(); api.Changed(1); api.GoneMethod();
                    _ = api.ChangedField; _ = api.GoneField;
                    _ = api.StablePayload; _ = api.TypedChanged;
                    _ = api.UsePayload(new Fixture.Payload());
                    _ = new Fixture.GoneType();
                }
            }
            namespace HarmonyLib {
                public sealed class HarmonyPatch : System.Attribute {
                    public HarmonyPatch(System.Type target, string method) { }
                }
            }
            """);
        BuildProject(modDir);
        return (oldApi, currentApi, Path.Combine(modDir, "out", "Fixture.Mod.dll"));
    }

    private static void WriteGame(string directory, string source)
    {
        File.WriteAllText(Path.Combine(directory, "Fixture.Game.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>disable</Nullable><AssemblyName>Fixture.Game</AssemblyName></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "Api.cs"), source);
    }

    private static void BuildProject(string directory)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in new[] { "build", "--nologo", "-v:q", "-o", "out" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet for the controlled PE fixture.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(60000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException("Controlled game API fixture compilation timed out.");
        }
        if (process.ExitCode != 0) throw new InvalidOperationException($"Controlled API fixture compilation failed: {stdout}\n{stderr}");
    }

    public void Dispose()
    {
        foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            file.Attributes = FileAttributes.Normal;
        Directory.Delete(Root, recursive: true);
    }
}
