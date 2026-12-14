using System.Text.Json;

namespace Si.ModInspector;

internal static class Application
{
    internal static int Run(string[] args, TextWriter output, TextWriter errors)
    {
        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            errors.WriteLine("Usage: Si.ModInspector <scan-config.json>");
            return 2;
        }

        ScanConfiguration configuration;
        try
        {
            configuration = InputReader.ReadConfiguration(args[0]);
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            errors.WriteLine($"Cannot read scan configuration '{args[0]}': {ex.Message}");
            return 2;
        }

        var findings = new List<EvidenceFinding>();
        var baseline = LoadBaseline(configuration.CompatibilityFile, findings);
        var inventory = InventoryScanner.Scan(configuration);
        var comparison = Comparison.Compare(configuration, inventory, baseline?.Records ?? []);
        WriteReport(output, configuration, inventory, baseline, comparison, findings);
        return 0;
    }

    private static CompatibilityFile? LoadBaseline(string? path, List<EvidenceFinding> findings)
    {
        if (path is null)
        {
            findings.Add(new("baseline-not-configured", "No compatibility file configured."));
            return null;
        }

        try
        {
            return InputReader.ReadCompatibilityFile(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            findings.Add(new("baseline-missing", "Compatibility file is missing.", path));
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            findings.Add(new("baseline-unavailable", $"Cannot read compatibility file: {ex.Message}", path));
        }
        return null;
    }

    private static bool IsInputError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ArgumentException or NotSupportedException;

    private static void WriteReport(
        TextWriter output, ScanConfiguration configuration, Inventory inventory,
        CompatibilityFile? baseline, ComparisonResult comparison, IReadOnlyList<EvidenceFinding> findings)
    {
        output.WriteLine("Silica Mod Inspector");
        output.WriteLine("Mode: read-only inventory and compatibility classification (V1).");
        output.WriteLine($"Configured locations: {configuration.SourceRoots.Length} source, " +
            $"{configuration.CompiledOutputRoots.Length} compiled output, {configuration.SteamLibraries.Length} Steam libraries.");
        output.WriteLine($"Inventory: {inventory.Sources.Count} source projects, {inventory.Artifacts.Count} DLLs, " +
            $"{inventory.Games.Count(game => game.BuildId is not null)} game installations observed.");
        output.WriteLine($"Compatibility records loaded: {baseline?.Records.Length ?? 0}.");

        foreach (var finding in findings)
        {
            var location = finding.Path is null ? "" : $" [{finding.Path}]";
            output.WriteLine($"{finding.Message}{location}");
        }

        InventoryReport.Write(output, inventory);
        ComparisonReport.Write(output, comparison);
    }
}
