using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Si.ModInspector;
using static Check;

internal static class ArtifactTests
{
    internal static (string, Action)[] All =>
    [
        ("artifact: exact versions, revision and hash without executing the assembly", ManagedWithoutExecution),
        ("artifact: informational version suffixes are recognized strictly", RevisionSuffixes),
        ("artifact: native, damaged, locked and missing files stay isolated", BadFiles),
        ("artifact: compiled discovery ignores intermediate and reference output", CompiledDiscovery),
        ("artifact: installed discovery follows the verified MelonLoader folder layouts", Installed),
        ("artifact: installed selectors cannot borrow a different installation", InstalledSelectors),

        ("artifact: dependency files are hashed per mapping", Dependencies)
    ];

    private static string FixtureDll => Path.Combine(AppContext.BaseDirectory, "ArtifactFixture.dll");

    private static void ManagedWithoutExecution()
    {
        using var fixture = new Fixture();
        var dll = fixture.Copy(FixtureDll, "out/ArtifactFixture.dll");
        var sentinel = fixture.Full("executed.txt");
        Environment.SetEnvironmentVariable("SI_INSPECTOR_FIXTURE_SENTINEL", sentinel);
        try
        {
            var artifact = Compiled(fixture.Full("out")).Artifacts.Single();
            Equal(artifact.AssemblyName, "ArtifactFixture", "assembly name");
            Equal(artifact.AssemblyVersion, "4.5.6.0", "assembly version");
            Equal(artifact.InformationalVersion, "1.2.3+0123456789abcdef0123456789abcdef01234567", "informational version");
            Equal(artifact.RecordedRevision, "0123456789abcdef0123456789abcdef01234567", "revision");
            Equal(artifact.Sha256, Sha(dll), "sha256");
            Equal(artifact.Findings.Count, 0, "findings");
            Require(!File.Exists(sentinel), "Inspection executed the fixture.");
            Require(AppDomain.CurrentDomain.GetAssemblies().All(a => a.GetName().Name != "ArtifactFixture"),
                "Inspection loaded the fixture assembly.");

            // Positive control: running code from the same bytes does trip the sentinel.
            var context = new AssemblyLoadContext("sentinel", isCollectible: true);
            using (var stream = new MemoryStream(File.ReadAllBytes(dll)))
            {
                context.LoadFromStream(stream).GetType("ArtifactFixture.Sentinel")!.GetMethod("Touch")!.Invoke(null, null);
            }
            context.Unload();
            Require(File.Exists(sentinel), "The activation sentinel is not effective.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SI_INSPECTOR_FIXTURE_SENTINEL", null);
        }
    }

    private static void RevisionSuffixes()
    {
        using var fixture = new Fixture();
        var full = new string('a', 40);
        var cases = new (string? Informational, string? Revision)[]
        {
            ($"3.20.0+{full.ToUpperInvariant()}", full),
            ($"3.20.0+build.7.{full}", full),
            ($"3.20.0+{new string('b', 64)}", new string('b', 64)),
            ("3.20.0+abc1234", null),
            ($"3.20.0+{full}.dirty", null),
            ($"3.20.0-{full}", null),
            ("3.20.0", null),
            (null, null)
        };
        for (var i = 0; i < cases.Length; i++)
        {
            Emit(fixture.Full($"out/{i}.dll"), $"Variant{i}", cases[i].Informational);
        }

        var artifacts = Compiled(fixture.Full("out")).Artifacts;
        for (var i = 0; i < cases.Length; i++)
        {
            Equal(artifacts[i].InformationalVersion, cases[i].Informational, $"case {i} raw value");
            Equal(artifacts[i].RecordedRevision, cases[i].Revision, $"case {i} revision");
            Equal(artifacts[i].Findings.Any(f => f.Code == "artifact-revision-not-recorded"), cases[i].Revision is null,
                $"case {i} finding");
        }
    }

    private static void BadFiles()
    {
        using var fixture = new Fixture();
        fixture.Copy(FixtureDll, "out/good.dll");
        var native = fixture.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), "out/native.dll");
        var text = fixture.Write("out/text.dll", "not a PE image");
        var truncated = fixture.Full("out/truncated.dll");
        File.WriteAllBytes(truncated, File.ReadAllBytes(FixtureDll)[..600]);
        var locked = fixture.Copy(FixtureDll, "out/locked.dll");
        var mapped = fixture.Full("elsewhere/absent.dll");

        using var handle = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var scan = ArtifactReader.Read(new()
        {
            SchemaVersion = 1,
            CompiledOutputRoots = [new() { Side = SilicaSide.Client, Path = fixture.Full("out") }],
            Mods = [new() { ModId = "m", DisplayLabel = "M", Side = SilicaSide.Client, AssemblyName = "M", CompiledPath = mapped }]
        }, []);
        var files = scan.Artifacts.ToDictionary(artifact => Path.GetFileName(artifact.Path));

        HasCode(files["native.dll"].Findings, "artifact-not-managed");
        Equal(files["native.dll"].Sha256, Sha(native), "native hash is preserved");
        HasCode(files["text.dll"].Findings, "artifact-metadata-unreadable");
        Equal(files["text.dll"].Sha256, Sha(text), "corrupt hash is preserved");
        HasCode(files["truncated.dll"].Findings, "artifact-metadata-unreadable");
        HasCode(files["locked.dll"].Findings, "artifact-locked");
        Equal(files["locked.dll"].Sha256, null, "locked hash");
        HasCode(files["absent.dll"].Findings, "artifact-missing");
        Equal(files["good.dll"].AssemblyName, "ArtifactFixture", "unaffected artifact");
        Equal(scan.Artifacts.Count, 6, "artifact count");
    }

    private static void CompiledDiscovery()
    {
        using var fixture = new Fixture();
        fixture.Copy(FixtureDll, "out/net10.0/Mod.dll");
        fixture.Copy(FixtureDll, "out/obj/Intermediate.dll");
        fixture.Copy(FixtureDll, "out/ref/Surface.dll");
        Emit(fixture.Full("out/Reference.dll"), "Reference", null, referenceAssembly: true);
        var mappedReference = fixture.Full("mapped/Reference.dll");
        Emit(mappedReference, "Reference", null, referenceAssembly: true);

        var scan = ArtifactReader.Read(new()
        {
            SchemaVersion = 1,
            CompiledOutputRoots =
            [
                new() { Side = SilicaSide.Client, Path = fixture.Full("out") },
                new() { Side = SilicaSide.Client, Path = fixture.Full("out/net10.0") },
                new() { Side = SilicaSide.DedicatedServer, Path = fixture.Full("absent") }
            ],
            Mods =
            [
                new()
                {
                    ModId = "m", DisplayLabel = "M", Side = SilicaSide.Client, AssemblyName = "Reference",
                    CompiledPath = mappedReference
                }
            ]
        }, []);

        Equal(string.Join(",", scan.Artifacts.Select(a => Path.GetFileName(a.Path))), "Reference.dll,Mod.dll",
            "explicit selector kept, discovered output de-duplicated");
        HasCode(scan.Findings, "reference-assembly-skipped");
        HasCode(scan.Findings, "compiled-root-missing");
    }

    private static void Installed()
    {
        using var fixture = new Fixture();
        fixture.Copy(FixtureDll, "client/Mods/Same.dll");
        fixture.Copy(FixtureDll, "client/Mods/Package/Nested/Valid.dll");
        fixture.Copy(FixtureDll, "client/Mods/Loose/NotByDefault.dll");
        fixture.Copy(FixtureDll, "client/Mods/Package/Disabled/Old.dll");
        fixture.Copy(FixtureDll, "client/Mods/Package/Plugins/Plugin.dll");
        fixture.Write("client/Mods/Package/manifest.json", "{}");
        Emit(fixture.Full("client/MelonLoader/net6/MelonLoader.dll"), "MelonLoader", null, version: new(0, 7, 3));
        Emit(fixture.Full("server/MelonLoader/net35/MelonLoader.dll"), "MelonLoader", null, version: new(0, 7, 1));
        Emit(fixture.Full("server/Mods/Same.dll"), "ArtifactFixture", null);
        fixture.Copy(FixtureDll, "server/Mods/Package/Nested/Valid.dll");
        fixture.Copy(FixtureDll, "server/Mods/~disabled/Old.dll");
        fixture.Write("server/Mods/notes.txt", "not a DLL");

        GameObservation[] games =
        [
            new(SilicaSide.Client, "1494420", null, fixture.Full("client"), "1", []),
            new(SilicaSide.DedicatedServer, "2738040", null, fixture.Full("server"), "2", [])
        ];
        ArtifactScan Scan() => ArtifactReader.Read(new() { SchemaVersion = 1 }, games);
        var scan = Scan();
        Equal(scan.Artifacts.Count, 4, "top-level and eligible nested DLLs");
        Require(scan.Artifacts.All(a => a.Role == ArtifactRole.Installed), "Installed role.");
        Equal(scan.Artifacts.Count(a => a.Side == SilicaSide.Client && Path.GetFileName(a.Path) == "Valid.dll"), 1, "client manifest");
        Equal(scan.Artifacts.Count(a => a.Side == SilicaSide.DedicatedServer && Path.GetFileName(a.Path) == "Valid.dll"), 1, "server recursion");
        Require(scan.Artifacts.Where(a => Path.GetFileName(a.Path) == "Same.dll").Select(a => a.Sha256).Distinct().Count() == 2,
            "Different bytes on the two sides must have different hashes.");

        fixture.Write("client/UserData/Loader.cfg", "[loader]\ndisable_subfolder_manifest = true # override\n");
        Equal(Scan().Artifacts.Count, 5, "client manifest override");
        fixture.Write("client/UserData/Loader.cfg", "[loader]\ndisable_subfolder_load = true\n");
        Equal(Scan().Artifacts.Count, 3, "client nested loading disabled");
        fixture.Write("client/UserData/Loader.cfg", "[loader]\ndisable_subfolder_load = perhaps\n");
        var malformed = Scan();
        Equal(malformed.Artifacts.Count, 3, "malformed settings leave top-level inventory usable");
        HasCode(malformed.Findings, "mods-subfolders-unverified");
    }

    private static void InstalledSelectors()
    {
        using var fixture = new Fixture();
        var installed = fixture.Copy(FixtureDll, "first/Mods/Actual.dll");
        var other = fixture.Copy(FixtureDll, "second/Mods/Other.dll");
        var prefixSibling = fixture.Copy(FixtureDll, "first/Mods-old/Old.dll");
        var client = new GameObservation(SilicaSide.Client, "1494420", null, fixture.Full("first"), "100", []);
        var config = new ScanConfiguration
        {
            SchemaVersion = 1,
            Mods = [new() { ModId = "m", DisplayLabel = "M", Side = SilicaSide.Client, AssemblyName = "ArtifactFixture" }]
        };

        foreach (var path in new[] { other, prefixSibling })
        {
            var selected = config with { Mods = [config.Mods[0] with { InstalledPath = path }] };
            var scan = ArtifactReader.Read(selected, [client]);
            Equal(scan.Artifacts.Single().Path, installed, "only the resolved installation was inspected");
            HasCode(scan.Findings, "installed-path-unverified");
            var result = Comparison.Compare(selected, new([], scan.Artifacts, [], [client], scan.Findings), []).Mods.Single();
            Equal(result.Installed.Basis, MatchBasis.Unmatched, "outside selector cannot fall back to another DLL");
            Equal(result.Compatibility.State, CompatibilityState.Unknown, "ineligible installed path");
        }

        var valid = config with { Mods = [config.Mods[0] with { InstalledPath = installed }] };
        Require(ArtifactReader.Read(valid, [client]).Findings.Count == 0, "In-installation selector should be accepted.");
    }


    private static void Dependencies()
    {
        using var fixture = new Fixture();
        var loader = fixture.Write("game/Loader.dll", "loader bytes");
        var scan = ArtifactReader.Read(new()
        {
            SchemaVersion = 1,
            Mods =
            [
                new()
                {
                    ModId = "m", DisplayLabel = "M", Side = SilicaSide.Client, AssemblyName = "M",
                    Dependencies =
                    [
                        new() { DependencyId = "loader", Path = loader },
                        new() { DependencyId = "absent", Path = fixture.Full("game/Absent.dll") }
                    ]
                }
            ]
        }, []);

        Equal(scan.Dependencies[0].DependencyId, "absent", "order");
        Equal(scan.Dependencies[0].Sha256, null, "missing dependency hash");
        HasCode(scan.Dependencies[0].Findings, "dependency-missing");
        Equal(scan.Dependencies[1].Sha256, Sha(loader), "dependency hash");
        Equal(scan.Artifacts.Count, 0, "dependencies are not mod artifacts");
    }

    private static ArtifactScan Compiled(string root) => ArtifactReader.Read(new()
    {
        SchemaVersion = 1,
        CompiledOutputRoots = [new() { Side = SilicaSide.Client, Path = root }]
    }, []);

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    internal static void Emit(string path, string name, string? informational, bool referenceAssembly = false, Version? version = null)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name) { Version = version ?? new(1, 0, 0, 0) }, typeof(object).Assembly);
        assembly.DefineDynamicModule(name).DefineType($"{name}.Marker", TypeAttributes.Public).CreateType();
        if (informational is not null)
        {
            assembly.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!, [informational]));
        }
        if (referenceAssembly)
        {
            assembly.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(System.Runtime.CompilerServices.ReferenceAssemblyAttribute).GetConstructor(Type.EmptyTypes)!, []));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        assembly.Save(path);
    }
}
