using System.Xml;
using System.Xml.Linq;

namespace Si.ModInspector;

internal sealed record ProjectDeclaration(
    string? AssemblyName,
    string? Version,
    string? TargetFramework,
    SilicaSide? Side,
    string? SideEvidence,
    IReadOnlyList<EvidenceFinding> Findings)
{
    internal bool UsesSdkAssemblyDefault { get; init; }
}

/// <summary>Reads declared values from project XML. Nothing is evaluated by MSBuild.</summary>
internal static class ProjectFile
{
    private const int MaximumBytes = 4 * 1024 * 1024;

    private static readonly string[] ClientReferences = ["Il2CppAssemblies/", "Il2CppSilicaCore", "/net6/MelonLoader.dll"];
    private static readonly string[] ServerReferences = ["Silica_Data/Managed/", "/net35/MelonLoader.dll"];

    internal static ProjectDeclaration Read(string path)
    {
        var findings = new List<EvidenceFinding>();
        XDocument document;
        try
        {
            var (content, changed) = ScanFiles.ReadStable(path, MaximumBytes);
            if (changed)
            {
                return Unavailable(new("project-changed", "Project file changed during the scan.", path));
            }

            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new MemoryStream(content), settings);
            document = XDocument.Load(reader);
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex) || ex is XmlException or InvalidDataException)
        {
            return Unavailable(new("project-unreadable", $"Cannot read project XML: {ex.Message}", path));
        }

        var root = document.Root!;
        if (root.Name.LocalName != "Project")
        {
            return Unavailable(new("project-unreadable", "Root element is not 'Project'.", path));
        }

        var assemblyName = Property(root, "AssemblyName", path, findings);
        var version = Property(root, "Version", path, findings);
        var framework = Property(root, "TargetFramework", path, findings);
        if (root.Descendants().Any(element => Is(element, "TargetFrameworks")))
        {
            findings.Add(new("project-multiple-frameworks", "Project declares TargetFrameworks; no single framework is reported.", path));
            framework = null;
        }

        var imports = root.Descendants().Any(element => Is(element, "Import"));
        if (imports)
        {
            findings.Add(new("project-imports-not-evaluated", "Explicit imports are not evaluated.", path));
        }

        var (side, evidence) = InferSide(root, path, findings);
        return new(assemblyName, version, framework, side, evidence, findings)
        {
            UsesSdkAssemblyDefault = (string?)root.Attribute("Sdk") == "Microsoft.NET.Sdk" && !imports
                && !root.Descendants().Any(element => Is(element, "AssemblyName") || Is(element, "Sdk"))
        };
    }

    private static ProjectDeclaration Unavailable(EvidenceFinding finding) => new(null, null, null, null, null, [finding]);

    private static bool Is(XElement element, string name) =>
        element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static string? Property(XElement root, string name, string path, List<EvidenceFinding> findings)
    {
        var definitions = root.Descendants()
            .Where(element => Is(element, name) && element.Parent is { } parent && Is(parent, "PropertyGroup"))
            .ToArray();
        if (definitions.Length == 0)
        {
            return null;
        }

        // A group outside the project root belongs to a Choose or Target and applies conditionally.
        if (definitions.Any(element => element.Attribute("Condition") is not null
                || element.Parent!.Attribute("Condition") is not null || element.Parent.Parent != root))
        {
            findings.Add(new("project-property-conditional", $"{name} has a conditional definition and is unresolved.", path));
            return null;
        }

        var value = definitions[^1].Value.Trim();
        if (value.Contains("$(", StringComparison.Ordinal) || value.Contains("@(", StringComparison.Ordinal)
            || value.Contains("%(", StringComparison.Ordinal))
        {
            findings.Add(new("project-property-expression", $"{name} uses the unevaluated expression '{value}'.", path));
            return null;
        }

        return value.Length == 0 ? null : value;
    }

    private static (SilicaSide?, string?) InferSide(XElement root, string path, List<EvidenceFinding> findings)
    {
        var references = root.Descendants()
            .Where(element => Is(element, "Reference"))
            .SelectMany(element => new[]
            {
                (string?)element.Attribute("Include"),
                element.Elements().FirstOrDefault(child => Is(child, "HintPath"))?.Value
            })
            .OfType<string>()
            .Select(value => value.Trim().Replace('\\', '/'))
            .ToArray();

        var client = references.FirstOrDefault(value => Matches(value, ClientReferences));
        var server = references.FirstOrDefault(value => Matches(value, ServerReferences));
        if (client is not null && server is not null)
        {
            findings.Add(new("project-side-conflicting", "References point to both client and server assemblies.", path));
            return (null, null);
        }

        return client is not null ? (SilicaSide.Client, $"reference '{client}'")
            : server is not null ? (SilicaSide.DedicatedServer, $"reference '{server}'")
            : (null, null);
    }

    private static bool Matches(string reference, string[] markers) =>
        markers.Any(marker => reference.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
