using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Si.ModInspector;

internal sealed record FileEvidence(string Id, string Path, string Hash);
internal sealed record ApiCatalog(
    FileEvidence[] Assemblies, FileEvidence[] NativeInputs, string[] Expected, bool Complete, bool Trustworthy, string Basis);

internal static partial class DesktopGameApi
{
    internal static ApiCatalog Read(GameObservation game, List<EvidenceFinding> findings)
    {
        if (game.InstallationPath is not { } root)
        {
            return new([], [], [], false, false, "Installation unavailable.");
        }

        var client = game.Side == SilicaSide.Client;
        var directory = client ? Path.Combine(root, "MelonLoader", "Il2CppAssemblies")
            : Path.Combine(root, "Silica_Data", "Managed");
        var expected = new HashSet<string>(client
            ? ["Il2CppSilicaCore", "Il2CppAstarPathfindingProject", "Il2Cppmscorlib", "UnityEngine.CoreModule"]
            : ["SilicaCore", "AstarPathfindingProject", "UnityEngine.CoreModule"], StringComparer.OrdinalIgnoreCase);
        var files = new List<FileEvidence>();
        var native = new List<FileEvidence>();
        var complete = true;

        try
        {
            if (!DesktopDiscovery.IsDirect(root) || !DesktopDiscovery.IsDirect(Path.GetDirectoryName(directory)!)
                || !DesktopDiscovery.IsDirect(directory))
            {
                throw new IOException("Game API directory is unavailable or is a reparse point.");
            }

            foreach (var path in Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!IsGameApi(name, client))
                {
                    continue;
                }

                expected.Add(name);
                if (Fingerprint(name, path, findings, "game-assembly-unavailable") is { } file)
                {
                    files.Add(file);
                }
                else
                {
                    complete = false;
                }
            }
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            findings.Add(new("game-api-unavailable", ex.Message, directory));
            complete = false;
        }

        if (!client)
        {
            var trustworthy = complete && game.BuildId is not null;
            return new([.. files], [], [.. expected], complete, trustworthy,
                trustworthy ? "Managed assemblies in the detected Steam server installation."
                : complete ? "Server managed assemblies were read, but the build ID is unknown, so results are provisional."
                : "Server managed assembly evidence is incomplete.");
        }

        var nativeDll = Path.Combine(root, "GameAssembly.dll");
        var metadata = Path.Combine(root, "Silica_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        foreach (var path in new[] { nativeDll, metadata })
        {
            if (Fingerprint(Path.GetFileName(path), path, findings, "native-input-unavailable") is { } evidence)
            {
                native.Add(evidence);
            }
        }

        var basis = "Client interop is provisional. The installed build has no verified output provenance.";
        var generator = Path.Combine(root, "MelonLoader", "Dependencies", "Il2CppAssemblyGenerator", "Config.cfg");
        try
        {
            if (File.Exists(generator) && DesktopDiscovery.IsDirect(generator) && DesktopDiscovery.IsDirect(nativeDll))
            {
                var (bytes, changed) = ScanFiles.ReadStable(generator, 1024 * 1024);
                var hash = RecordedGameHash().Match(Encoding.UTF8.GetString(bytes));
                if (!changed && hash.Success)
                {
                    using var stream = File.Open(nativeDll, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var current = Convert.ToHexString(SHA512.HashData(stream));
                    basis = current.Equals(hash.Groups[1].Value, StringComparison.OrdinalIgnoreCase)
                        ? "Client interop is provisional. The generator's native DLL hash matches, but its record does not attest the metadata and generated DLLs."
                        : "The generator's native DLL hash differs. Client interop may be stale.";
                }
            }
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is InvalidDataException)
        {
            findings.Add(new("interop-provenance-unavailable", ex.Message, generator));
        }

        findings.Add(new("interop-provisional", basis, directory));
        return new([.. files], [.. native], [.. expected], complete, false, basis);
    }

    private static bool IsGameApi(string name, bool client)
    {
        if (name.StartsWith("Unity", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (client)
        {
            return name.StartsWith("Il2Cpp", StringComparison.OrdinalIgnoreCase);
        }

        // Compare shipped managed APIs. CLR facade files and libraries with alternate loader
        // copies are kept as dependency evidence rather than assumed game-binding targets.
        return !name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase)
            && name is not ("mscorlib" or "netstandard" or "Newtonsoft.Json" or "0Harmony");
    }

    internal static FileEvidence? Fingerprint(string id, string path, List<EvidenceFinding> findings, string code)
    {
        try
        {
            if (!DesktopDiscovery.IsDirect(path))
            {
                findings.Add(new(code, "The file is missing, inaccessible or a reparse point.", path));
                return null;
            }
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new(id, path, Convert.ToHexStringLower(SHA256.HashData(stream)));
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            findings.Add(new(code, ex.Message, path));
            return null;
        }
    }

    [GeneratedRegex(@"(?m)^\s*GameAssemblyHash\s*=\s*""([A-Fa-f0-9]{128})""[ \t\r]*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex RecordedGameHash();
}
