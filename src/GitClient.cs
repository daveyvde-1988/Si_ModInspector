using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Si.ModInspector;

internal sealed record RepositoryState(
    CheckoutState Checkout,
    WorktreeState Worktree,
    string? Branch,
    string? Revision,
    IReadOnlyList<EvidenceFinding> Findings);

/// <summary>
/// Reads repository state through the installed Git CLI without writing to the repository and
/// without letting a configured filter or monitor command run.
/// </summary>
internal sealed class GitClient
{
    private static readonly string[] RedirectingVariables =
        ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY", "GIT_ATTR_SOURCE"];

    private readonly string? executable;
    private readonly TimeSpan timeout;

    internal GitClient(string? executable = null, TimeSpan? timeout = null)
    {
        this.executable = executable ?? FindOnPath();
        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    internal RepositoryState Inspect(string root)
    {
        var findings = new List<EvidenceFinding>();
        try
        {
            var location = Require(root, "rev-parse", "--is-inside-work-tree", "--show-prefix").Split('\n');
            if (location.Length < 2 || location[0] != "true" || location[1].Length != 0)
            {
                throw new GitFailure("git-root-mismatch", "Git does not confirm this directory as the worktree root.");
            }

            try
            {
                return ReadStatus(root, findings);
            }
            catch (GitFailure failure)
            {
                findings.Add(new(failure.Code, failure.Message, root));
                return ReadHead(root, findings);
            }
        }
        catch (GitFailure failure)
        {
            findings.Add(new(failure.Code, failure.Message, root));
            return new(CheckoutState.Unavailable, WorktreeState.Unavailable, null, null, findings);
        }
    }

    private RepositoryState ReadStatus(string root, List<EvidenceFinding> findings)
    {
        var index = Require(root, "ls-files", "--stage", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var paths = index.Select(entry => entry[(entry.IndexOf('\t') + 1)..]).Distinct(StringComparer.Ordinal).ToArray();
        var hasSubmodules = index.Any(entry => entry.StartsWith("160000 ", StringComparison.Ordinal));
        RequireNoActiveFilter(root, paths);

        var records = Require(root, "-c", "status.submoduleSummary=false", "status", "--porcelain=v2", "--branch",
                "-z", "--untracked-files=normal", "--ignore-submodules=dirty")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var headers = records.Where(record => record.StartsWith("# ", StringComparison.Ordinal)).ToArray();
        var oid = Header(headers, "# branch.oid ");
        var head = Header(headers, "# branch.head ");
        var unborn = oid == "(initial)";
        var detached = head == "(detached)";
        var dirty = records.Length > headers.Length;

        var worktree = dirty ? WorktreeState.Dirty : WorktreeState.Clean;
        if (hasSubmodules)
        {
            findings.Add(new("git-submodule-not-inspected",
                "Submodule worktrees are not inspected, so a clean result cannot be established.", root));
            worktree = dirty ? WorktreeState.Dirty : WorktreeState.Unavailable;
        }

        return new(
            unborn ? CheckoutState.Unborn : detached ? CheckoutState.Detached : CheckoutState.Branch,
            worktree,
            detached ? null : head,
            unborn ? null : oid,
            findings);
    }

    private RepositoryState ReadHead(string root, List<EvidenceFinding> findings)
    {
        var symbolic = Run(root, null, "symbolic-ref", "-q", "--short", "HEAD");
        var commit = Run(root, null, "rev-parse", "--verify", "-q", "HEAD^{commit}");
        if (symbolic.ExitCode > 1 || commit.ExitCode > 1)
        {
            throw Failure(symbolic.ExitCode > 1 ? symbolic : commit);
        }

        var branch = symbolic.ExitCode == 0 ? symbolic.Output.Trim() : null;
        var revision = commit.ExitCode == 0 ? commit.Output.Trim() : null;
        var checkout = (branch, revision) switch
        {
            (null, null) => CheckoutState.Unavailable,
            (null, _) => CheckoutState.Detached,
            (_, null) => CheckoutState.Unborn,
            _ => CheckoutState.Branch
        };
        return new(checkout, WorktreeState.Unavailable, branch, revision, findings);
    }

    // git status runs clean and process filters for changed tracked files, which is arbitrary code.
    private void RequireNoActiveFilter(string root, string[] paths)
    {
        var configured = Run(root, null, "config", "--null", "--get-regexp", @"^filter\..*\.(clean|process)$");
        if (configured.ExitCode == 1)
        {
            return;
        }

        if (configured.ExitCode != 0)
        {
            throw Failure(configured);
        }

        var filters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in configured.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\n');
            if (separator < 0 || entry[(separator + 1)..].Length == 0)
            {
                continue;
            }

            var key = entry[..separator];
            var start = "filter.".Length;
            filters.Add(key[start..key.LastIndexOf('.')]);
        }

        if (filters.Count == 0 || paths.Length == 0)
        {
            return;
        }

        var input = string.Concat(paths.Select(path => path + '\0'));
        var attributes = Run(root, input, "check-attr", "-z", "--stdin", "filter");
        if (attributes.ExitCode != 0)
        {
            throw Failure(attributes);
        }

        var fields = attributes.Output.Split('\0');
        if (fields.Length != paths.Length * 3 + 1)
        {
            throw new GitFailure("git-filter-preflight-failed", "Cannot establish filter assignments for tracked files.");
        }

        for (var i = 2; i < fields.Length; i += 3)
        {
            if (filters.Contains(fields[i]))
            {
                throw new GitFailure("git-filter-assigned",
                    $"Worktree status is unavailable: filter '{fields[i]}' is assigned to '{fields[i - 2]}' and could run external code.");
            }
        }
    }

    private static string Header(string[] headers, string prefix) =>
        headers.FirstOrDefault(header => header.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..]
        ?? throw new GitFailure("git-failed", $"Git status omitted '{prefix.Trim()}'.");

    private string Require(string root, params string[] arguments)
    {
        var result = Run(root, null, arguments);
        return result.ExitCode == 0 ? result.Output : throw Failure(result);
    }

    private static GitFailure Failure((int ExitCode, string Output, string Error) result)
    {
        var detail = result.Error.Trim().Split('\n')[0].Trim();
        return result.Error.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase)
            ? new GitFailure("git-ownership-rejected", "Git rejected this checkout because of its ownership (safe.directory).")
            : new GitFailure("git-failed", $"Git exited with code {result.ExitCode}: {detail}");
    }

    private (int ExitCode, string Output, string Error) Run(string root, string? input, params string[] arguments)
    {
        if (executable is null)
        {
            throw new GitFailure("git-unavailable", "Git was not found on PATH.");
        }

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in (string[])["--no-optional-locks", "-c", "core.fsmonitor=false", "-C", root, .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var variable in RedirectingVariables)
        {
            start.Environment.Remove(variable);
        }
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";

        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            throw new GitFailure("git-unavailable", $"Cannot start Git: {ex.Message}");
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            var written = Task.Run(() =>
            {
                try
                {
                    if (input is not null)
                    {
                        process.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes(input));
                    }
                    process.StandardInput.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // Git closed the pipe early; its exit code carries the failure.
                }
            });

            if (!Task.WaitAll([output, error, written, process.WaitForExitAsync()], timeout))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // The process ended between the timeout and the kill.
                }
                throw new GitFailure("git-timeout", $"Git did not finish within {timeout.TotalSeconds:0.###} seconds.");
            }

            return (process.ExitCode, output.Result, error.Result);
        }
    }

    // Resolved from PATH only, so a git.exe in the current or application directory is never picked up.
    private static string? FindOnPath() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Trim().Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(entry => Path.Combine(entry, OperatingSystem.IsWindows() ? "git.exe" : "git"))
            .FirstOrDefault(File.Exists);

    private sealed class GitFailure(string code, string message) : Exception(message)
    {
        internal string Code { get; } = code;
    }
}
