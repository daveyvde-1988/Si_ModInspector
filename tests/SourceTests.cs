using System.Diagnostics;
using Si.ModInspector;
using static Check;

internal static class SourceTests
{
    internal static (string, Action)[] All =>
    [
        ("git: clean checkout reports branch and full revision", Clean),
        ("git: staged, unstaged and untracked changes are dirty", Dirty),
        ("git: detached and unborn checkouts are distinct", DetachedAndUnborn),
        ("git: a linked worktree marker is a checkout", LinkedWorktree),
        ("git: a source snapshot and an ancestor checkout are not assigned", NoRepository),
        ("git: failures, timeouts and ownership rejection become findings", Failures),
        ("git: assigned clean and process filters are never invoked", AssignedFilter),
        ("git: a stale index is read without being rewritten", IndexUntouched),
        ("git: uninspected submodules prevent a clean result", Submodule),
        ("project: literal values, side evidence and unresolved values", ProjectValues),
        ("project: unsafe or damaged XML is reported per project", BadProjects),
        ("source: generated and packaging trees are not searched", SkippedTrees),
        ("source: directory junctions are reported and not followed", Junction)
    ];

    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><AssemblyName>Si_Example</AssemblyName><Version>1.2.0</Version>
            <TargetFramework>netstandard2.1</TargetFramework></PropertyGroup>
        </Project>
        """;

    private static void Clean()
    {
        using var fixture = new Fixture();
        var repository = Repository(fixture, "mod");
        var source = Single(Read(fixture.Root));
        Equal(source.Checkout, CheckoutState.Branch, "checkout");
        Equal(source.Worktree, WorktreeState.Clean, "worktree");
        Equal(source.Branch, "main", "branch");
        Equal(source.Revision, Git(repository, "rev-parse", "HEAD"), "revision");
        Equal(source.RepositoryRoot, repository, "repository root");
        Equal(source.ProjectName, "Example", "project name");
        Equal(source.DeclaredAssemblyName, "Si_Example", "declared assembly");
    }

    private static void Dirty()
    {
        foreach (var change in new Action<Fixture, string>[]
                 {
                     (fixture, repo) => { fixture.Write("mod/Code.cs", "staged"); Git(repo, "add", "Code.cs"); },
                     (fixture, _) => fixture.Write("mod/Code.cs", "unstaged"),
                     (fixture, _) => fixture.Write("mod/New.cs", "untracked"),
                     (_, repo) => Git(repo, "mv", "Code.cs", "Renamed.cs")
                 })
        {
            using var fixture = new Fixture();
            change(fixture, Repository(fixture, "mod"));
            Equal(Single(Read(fixture.Root)).Worktree, WorktreeState.Dirty, "worktree");
        }
    }

    private static void DetachedAndUnborn()
    {
        using var fixture = new Fixture();
        var detached = Repository(fixture, "detached");
        Git(detached, "checkout", "-q", "--detach");
        var unborn = fixture.Folder("unborn");
        Git(unborn, "init", "-q", "-b", "main");
        fixture.Write("unborn/Example.csproj", Project);

        var sources = Read(fixture.Root).Items;
        Equal(sources[0].Checkout, CheckoutState.Detached, "detached checkout");
        Equal(sources[0].Branch, null, "detached branch");
        Equal(sources[0].Revision?.Length, 40, "detached revision length");
        Equal(sources[1].Checkout, CheckoutState.Unborn, "unborn checkout");
        Equal(sources[1].Branch, "main", "unborn branch");
        Equal(sources[1].Revision, null, "unborn revision");
    }

    private static void LinkedWorktree()
    {
        using var fixture = new Fixture();
        var repository = Repository(fixture, "main");
        var linked = fixture.Full("roots/linked");
        Git(repository, "worktree", "add", "-q", "-b", "side", linked);
        Require(File.Exists(Path.Combine(linked, ".git")), "A linked worktree should use a .git marker file.");

        var source = Single(Read(fixture.Full("roots")));
        Equal(source.Branch, "side", "branch");
        Equal(source.RepositoryRoot, linked, "repository root");
        Equal(source.Worktree, WorktreeState.Clean, "worktree");
    }

    private static void NoRepository()
    {
        using var fixture = new Fixture();
        fixture.Write("snapshot/Example.csproj", Project);
        var snapshot = Single(Read(fixture.Full("snapshot")));
        Equal(snapshot.Checkout, CheckoutState.NoRepository, "snapshot checkout");
        Equal(snapshot.RepositoryRoot, null, "snapshot root");

        Repository(fixture, "outer");
        fixture.Write("outer/sub/Inner.csproj", Project);
        var inner = Single(Read(fixture.Full("outer/sub")));
        Equal(inner.Checkout, CheckoutState.NoRepository, "project below the configured root's checkout");
        HasCode(inner.Findings, "ancestor-repository-not-assigned");
    }

    private static void Failures()
    {
        using var fixture = new Fixture();
        var repository = Repository(fixture, "outer");
        // An unusable .git directory makes Git walk up to the outer checkout.
        fixture.Folder("outer/broken/.git");
        fixture.Write("outer/broken/Broken.csproj", Project);
        fixture.Write("outer/dangling/.git", "gitdir: ../../nowhere");
        fixture.Write("outer/dangling/Dangling.csproj", Project);

        var sources = Read(fixture.Root).Items.ToDictionary(source => source.ProjectName);
        foreach (var (name, code) in new[] { ("Broken", "git-root-mismatch"), ("Dangling", "git-failed") })
        {
            Equal(sources[name].Checkout, CheckoutState.Unavailable, $"{name} checkout");
            Equal(sources[name].Revision, null, $"{name} revision");
            HasCode(sources[name].Findings, code);
        }
        Equal(sources["Example"].Checkout, CheckoutState.Branch, "unaffected checkout");

        foreach (var (client, code) in new[]
                 {
                     (new GitClient(timeout: TimeSpan.FromTicks(1)), "git-timeout"),
                     (new GitClient(executable: fixture.Full("missing-git.exe")), "git-unavailable")
                 })
        {
            var source = Single(SourceReader.Read([repository], client), "Example");
            Equal(source.Checkout, CheckoutState.Unavailable, code);
            HasCode(source.Findings, code);
        }

        Environment.SetEnvironmentVariable("GIT_TEST_ASSUME_DIFFERENT_OWNER", "1");
        try
        {
            var source = Single(Read(repository), "Example");
            Equal(source.Worktree, WorktreeState.Unavailable, "rejected checkout");
            HasCode(source.Findings, "git-ownership-rejected");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_TEST_ASSUME_DIFFERENT_OWNER", null);
        }
    }

    private static void AssignedFilter()
    {
        foreach (var kind in new[] { "clean", "process" })
        {
            using var fixture = new Fixture();
            var repository = Repository(fixture, "mod");
            fixture.Write("mod/.gitattributes", "*.cs filter=sentinel\n");
            Git(repository, "add", ".gitattributes");
            Git(repository, "commit", "-q", "-m", "attributes");
            var sentinel = fixture.Full("invoked.txt");
            Git(repository, "config", $"filter.sentinel.{kind}", $"echo invoked > '{sentinel.Replace('\\', '/')}'; cat");
            fixture.Write("mod/Code.cs", "changed"); // Same size as "content", so Git must filter it to compare.
            var before = fixture.Snapshot();

            var source = Single(Read(fixture.Root));
            Equal(source.Worktree, WorktreeState.Unavailable, $"{kind} worktree");
            Equal(source.Branch, "main", $"{kind} branch");
            Equal(source.Revision, Git(repository, "rev-parse", "HEAD"), $"{kind} revision");
            HasCode(source.Findings, "git-filter-assigned");
            Require(!File.Exists(sentinel), $"The {kind} filter ran during inspection.");
            Require(before.SequenceEqual(fixture.Snapshot()), $"The {kind} scan changed the fixture.");

            // Positive control: an ordinary status does run the filter.
            TryGit(repository, "status", "--porcelain");
            Require(File.Exists(sentinel), $"The {kind} sentinel filter is not effective.");
        }

        using var unassigned = new Fixture();
        var clean = Repository(unassigned, "mod");
        Git(clean, "config", "filter.sentinel.clean", "cat");
        Equal(Single(Read(unassigned.Root)).Worktree, WorktreeState.Clean, "configured but unassigned filter");
    }

    private static void IndexUntouched()
    {
        using var fixture = new Fixture();
        var repository = Repository(fixture, "mod");
        File.SetLastWriteTimeUtc(fixture.Full("mod/Code.cs"), new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var index = File.ReadAllBytes(fixture.Full("mod/.git/index"));
        var before = fixture.Snapshot();

        Equal(Single(Read(fixture.Root)).Worktree, WorktreeState.Clean, "worktree");
        Require(before.SequenceEqual(fixture.Snapshot()), "The scan changed the repository.");
        Git(repository, "status", "--porcelain");
        Require(!index.SequenceEqual(File.ReadAllBytes(fixture.Full("mod/.git/index"))),
            "Positive control: an ordinary status should refresh this stale index.");
    }

    private static void Submodule()
    {
        using var fixture = new Fixture();
        var repository = Repository(fixture, "mod");
        Git(repository, "update-index", "--add", "--cacheinfo", $"160000,{Git(repository, "rev-parse", "HEAD")},library");
        Git(repository, "commit", "-q", "-m", "gitlink");
        // A checked-out submodule with its own assigned filter and a change that would need it.
        var library = fixture.Folder("mod/library");
        Git(library, "init", "-q", "-b", "main");
        fixture.Write("mod/library/.gitattributes", "*.txt filter=sentinel\n");
        fixture.Write("mod/library/data.txt", "content");
        Git(library, "add", "-A");
        Git(library, "commit", "-q", "-m", "library");
        Git(repository, "update-index", "--cacheinfo", $"160000,{Git(library, "rev-parse", "HEAD")},library");
        Git(repository, "commit", "-q", "-m", "pin");
        var sentinel = fixture.Full("invoked.txt");
        Git(library, "config", "filter.sentinel.clean", $"echo invoked > '{sentinel.Replace('\\', '/')}'; cat");
        fixture.Write("mod/library/data.txt", "changed");

        var source = Single(Read(fixture.Root));
        Equal(source.Worktree, WorktreeState.Unavailable, "worktree");
        HasCode(source.Findings, "git-submodule-not-inspected");
        Require(!File.Exists(sentinel), "A submodule filter ran during inspection.");
        TryGit(library, "status", "--porcelain");
        Require(File.Exists(sentinel), "The submodule sentinel filter is not effective.");
    }

    private static void ProjectValues()
    {
        using var fixture = new Fixture();
        fixture.Write("src/Server.csproj", """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <PropertyGroup><Version>1.0.0</Version><Version>2.0.0</Version></PropertyGroup>
              <ItemGroup><Reference Include="$(ServerRoot)\Silica_Data\Managed\*.dll" /></ItemGroup>
            </Project>
            """);
        fixture.Write("src/Client.csproj", """
            <Project><Import Project="shared.props" />
              <PropertyGroup><AssemblyName>Client</AssemblyName><Version>1.0.0</Version></PropertyGroup>
              <PropertyGroup Condition="'$(Configuration)' == 'Release'"><Version>2.0.0</Version></PropertyGroup>
              <PropertyGroup><TargetFrameworks>net6.0;net8.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><Reference Include="Core"><HintPath>$(Root)/Il2CppAssemblies/Il2CppSilicaCore.dll</HintPath></Reference></ItemGroup>
            </Project>
            """);
        fixture.Write("src/Unresolved.csproj", """
            <Project>
              <PropertyGroup><AssemblyName>$(MSBuildProjectName).Mod</AssemblyName><Version Condition="'$(V)' == ''">3</Version></PropertyGroup>
              <ItemGroup><Reference Include="x/net35/MelonLoader.dll" /><Reference Include="x/net6/MelonLoader.dll" /></ItemGroup>
            </Project>
            """);

        var sources = Read(fixture.Root).Items.ToDictionary(source => source.ProjectName);
        var server = sources["Server"];
        Equal(server.DeclaredVersion, "2.0.0", "last unconditional definition");
        Equal(server.DeclaredAssemblyName, null, "undeclared assembly name");
        Equal(server.Side, SilicaSide.DedicatedServer, "server side");
        Require(server.SideEvidence is not null, "Side inference must cite its evidence.");

        var client = sources["Client"];
        Equal(client.Side, SilicaSide.Client, "client side");
        Equal(client.DeclaredAssemblyName, "Client", "assembly name");
        Equal(client.DeclaredVersion, null, "conditional version");
        Equal(client.DeclaredTargetFramework, null, "multiple frameworks");
        foreach (var code in new[] { "project-property-conditional", "project-multiple-frameworks", "project-imports-not-evaluated" })
        {
            HasCode(client.Findings, code);
        }

        var unresolved = sources["Unresolved"];
        Equal(unresolved.DeclaredAssemblyName, null, "expression assembly name");
        Equal(unresolved.DeclaredVersion, null, "conditional version");
        Equal(unresolved.Side, null, "conflicting side");
        HasCode(unresolved.Findings, "project-property-expression");
        HasCode(unresolved.Findings, "project-side-conflicting");
    }

    private static void BadProjects()
    {
        using var fixture = new Fixture();
        fixture.Write("src/Good.csproj", Project);
        fixture.Write("src/Broken.csproj", "<Project>");
        fixture.Write("src/Entity.csproj", """
            <!DOCTYPE Project [<!ENTITY outside SYSTEM "file:///C:/Windows/win.ini">]>
            <Project><PropertyGroup><AssemblyName>&outside;</AssemblyName></PropertyGroup></Project>
            """);
        fixture.Write("src/Other.csproj", "<NotAProject />");
        var locked = fixture.Write("src/Locked.csproj", Project);

        using var handle = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = SourceReader.Read([fixture.Root, fixture.Full("absent")], new GitClient());
        HasCode(result.Findings, "source-root-missing");
        var sources = result.Items.ToDictionary(source => source.ProjectName);
        foreach (var name in new[] { "Broken", "Entity", "Other", "Locked" })
        {
            HasCode(sources[name].Findings, "project-unreadable");
            Equal(sources[name].DeclaredAssemblyName, null, $"{name} assembly name");
        }
        Equal(sources["Good"].DeclaredAssemblyName, "Si_Example", "unaffected project");
    }

    private static void SkippedTrees()
    {
        using var fixture = new Fixture();
        foreach (var path in new[]
                 {
                     "src/Real.csproj", "src/tests/Checks.csproj", "src/bin/A.csproj", "src/obj/B.csproj",
                     "src/.local/C.csproj", "src/Releases/1.0/D.csproj", "src/DistributionSources/E.csproj"
                 })
        {
            fixture.Write(path, Project);
        }
        fixture.Folder("src/nested/.git");

        // Overlapping roots must not duplicate a project.
        var result = SourceReader.Read([fixture.Full("src"), fixture.Full("src/tests"), fixture.Full("src")], new GitClient());
        Equal(string.Join(",", result.Items.Select(source => source.ProjectName)), "Real,Checks", "projects");
        Equal(result.Findings.Count(finding => finding.Code == "packaging-tree-skipped"), 2, "skipped trees");
        HasCode(result.Findings, "repository-without-project");
    }

    private static void Junction()
    {
        using var fixture = new Fixture();
        fixture.Write("outside/Outside.csproj", Project);
        fixture.Write("outside/Outside.dll", "bytes");
        fixture.Write("src/Inside.csproj", Project);
        fixture.Folder("game/Mods");
        var links = new[] { fixture.Full("src/link"), fixture.Full("game/Mods/link") };
        try
        {
            foreach (var link in links)
            {
                using var process = Process.Start("cmd.exe", ["/d", "/c", "mklink", "/J", link, fixture.Full("outside")]);
                process.WaitForExit();
                Equal(process.ExitCode, 0, "mklink exit code");
            }

            var sources = Read(fixture.Full("src"));
            Equal(Single(sources).ProjectName, "Inside", "project");
            HasCode(sources.Findings, "reparse-point-skipped");

            var artifacts = ArtifactReader.Read(new() { SchemaVersion = 1 },
                [new(SilicaSide.Client, "1494420", null, fixture.Full("game"), "1", [])]);
            Equal(artifacts.Artifacts.Count, 0, "DLLs behind a junction");
            HasCode(artifacts.Findings, "reparse-point-skipped");
        }
        finally
        {
            // Recursive deletion cannot remove a junction, so unlink them before the fixture is disposed.
            foreach (var link in links.Where(Directory.Exists))
            {
                Directory.Delete(link);
            }
        }
    }

    private static ReaderResult<SourceObservation> Read(string root) => SourceReader.Read([root], new GitClient());

    private static SourceObservation Single(ReaderResult<SourceObservation> result, string? name = null) =>
        result.Items.Single(source => name is null || source.ProjectName == name);

    internal static string Repository(Fixture fixture, string name)
    {
        var root = fixture.Folder(name);
        Git(root, "init", "-q", "-b", "main");
        fixture.Write($"{name}/Example.csproj", Project);
        fixture.Write($"{name}/Code.cs", "content");
        Git(root, "add", "-A");
        Git(root, "commit", "-q", "-m", "fixture");
        return root;
    }

    private static string Git(string directory, params string[] arguments)
    {
        var (exitCode, output, error) = TryGit(directory, arguments);
        Require(exitCode == 0, $"git {string.Join(' ', arguments)} failed: {error}");
        return output.Trim();
    }

    private static (int, string, string) TryGit(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.Result);
    }
}
