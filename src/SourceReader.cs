namespace Si.ModInspector;

/// <summary>Finds projects under the configured source roots and attaches their checkout state.</summary>
internal static class SourceReader
{
    private static readonly HashSet<string> GeneratedDirectories =
        new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules" };

    private static readonly HashSet<string> PackagingDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "packages", "artifacts", "dist", "publish", "release", "releases", "DistributionSources"
    };

    internal static ReaderResult<SourceObservation> Read(IReadOnlyList<string> sourceRoots, GitClient git)
    {
        var findings = new List<EvidenceFinding>();
        var roots = sourceRoots.Select(ScanFiles.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var projects = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkouts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                findings.Add(new("source-root-missing", "Source root does not exist or is not accessible.", root));
                continue;
            }

            foreach (var (directory, entries) in ScanFiles.Walk(root, child => Descend(child, findings), findings))
            {
                // A .git directory marks a checkout; a .git file marks a linked worktree or submodule.
                if (entries.Any(entry => entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                {
                    checkouts.Add(directory);
                }

                foreach (var file in entries.OfType<FileInfo>()
                             .Where(file => file.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)))
                {
                    projects.Add(file.FullName);
                }
            }
        }

        var states = new Dictionary<string, RepositoryState>(StringComparer.OrdinalIgnoreCase);
        var observations = new List<SourceObservation>();
        foreach (var project in projects)
        {
            var declaration = ProjectFile.Read(project);
            var projectFindings = new List<EvidenceFinding>(declaration.Findings);
            var repository = FindCheckout(Path.GetDirectoryName(project)!, roots, checkouts);
            RepositoryState? state = null;
            if (repository is not null)
            {
                if (!states.TryGetValue(repository, out state))
                {
                    states.Add(repository, state = git.Inspect(repository));
                }
                projectFindings.AddRange(state.Findings);
            }
            else if (AncestorCheckout(Path.GetDirectoryName(project)!) is { } ancestor)
            {
                projectFindings.Add(new("ancestor-repository-not-assigned",
                    "A checkout exists above the configured source roots and was not assigned.", ancestor));
            }

            var includesDirectoryBuild = HasDirectoryBuildFile(Path.GetDirectoryName(project)!, roots);
            if (includesDirectoryBuild)
            {
                projectFindings.Add(new("project-directory-build-not-evaluated",
                    "A Directory.Build file applies and is not evaluated.", project));
            }

            observations.Add(new(
                project,
                Path.GetFileNameWithoutExtension(project),
                declaration.AssemblyName,
                declaration.Version,
                declaration.TargetFramework,
                declaration.Side,
                declaration.SideEvidence,
                repository,
                state?.Branch,
                state?.Revision,
                state?.Checkout ?? CheckoutState.NoRepository,
                state?.Worktree ?? WorktreeState.Unavailable,
                projectFindings)
            {
                ConventionalAssemblyName = declaration.UsesSdkAssemblyDefault && !includesDirectoryBuild
                    ? Path.GetFileNameWithoutExtension(project) : null
            });
        }

        findings.AddRange(checkouts.Where(checkout => !states.ContainsKey(checkout)).Select(checkout =>
            new EvidenceFinding("repository-without-project", "Checkout has no discovered project of its own.", checkout)));
        return new(observations, findings);
    }

    private static bool Descend(DirectoryInfo directory, List<EvidenceFinding> findings)
    {
        if (directory.Name.StartsWith('.') || GeneratedDirectories.Contains(directory.Name))
        {
            return false;
        }

        if (!PackagingDirectories.Contains(directory.Name))
        {
            return true;
        }

        findings.Add(new("packaging-tree-skipped", "Packaging or historical tree was not searched for source.", directory.FullName));
        return false;
    }

    private static string? FindCheckout(string directory, string[] roots, SortedSet<string> checkouts)
    {
        for (var current = directory; current is not null && IsWithin(current, roots); current = Path.GetDirectoryName(current))
        {
            if (checkouts.Contains(current))
            {
                return current;
            }
        }
        return null;
    }

    private static string? AncestorCheckout(string directory)
    {
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            var marker = Path.Combine(current, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                return current;
            }
        }
        return null;
    }

    private static bool HasDirectoryBuildFile(string directory, string[] roots)
    {
        for (var current = directory; current is not null && IsWithin(current, roots); current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "Directory.Build.props"))
                || File.Exists(Path.Combine(current, "Directory.Build.targets")))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsWithin(string directory, string[] roots) => roots.Any(root =>
        directory.Equals(root, StringComparison.OrdinalIgnoreCase)
        || directory.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));
}
