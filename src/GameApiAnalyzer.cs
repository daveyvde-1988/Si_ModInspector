using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Si.ModInspector;

public enum ApiSeverity
{
    Information,
    Warning,
    Incompatible
}

public sealed record ApiFinding(ApiSeverity Severity, string Code, string Message);
public sealed record ApiUsage(string Assembly, string Signature);
public sealed record ApiInspection(
    IReadOnlyList<ApiFinding> Findings,
    IReadOnlyList<ApiUsage> Usages,
    IReadOnlyList<string> References);

/// <summary>
/// Compares managed metadata references in a mod with an indexed set of game assemblies.
/// No target assembly is loaded or executed. The catalog is built once and reused for scans.
/// </summary>
public sealed class GameApiAnalyzer
{
    private readonly Dictionary<string, GameAssembly> _assemblies = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expected;
    private readonly HashSet<string> _unreadableExpected = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ambiguousExpected = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _trustworthy;

    public GameApiAnalyzer(IReadOnlyList<string> gameAssemblyPaths, IReadOnlySet<string> expectedGameAssemblies, bool trustworthy)
    {
        _expected = new HashSet<string>(expectedGameAssemblies, StringComparer.OrdinalIgnoreCase);
        _trustworthy = trustworthy;
        foreach (var path in gameAssemblyPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var pe = new PEReader(stream);
                if (!pe.HasMetadata)
                {
                    MarkUnavailableByFileName(path);
                    continue;
                }
                var reader = pe.GetMetadataReader();
                if (!reader.IsAssembly)
                {
                    MarkUnavailableByFileName(path);
                    continue;
                }
                var name = reader.GetString(reader.GetAssemblyDefinition().Name);
                var data = ReadAssembly(reader, name);
                // Prefer the first valid catalog occurrence for a simple assembly identity. Callers
                // select the correct side/build before constructing the reusable analyzer.
                if (_ambiguousExpected.Contains(name)) continue;
                if (!_assemblies.TryAdd(name, data))
                {
                    _ambiguousExpected.Add(name);
                    _assemblies.Remove(name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
            {
                // An unreadable candidate is not evidence that an API is absent. Expected names
                // remain visible and will resolve to an uncertainty finding when referenced.
                MarkUnavailableByFileName(path);
            }
        }
    }

    public ApiInspection Analyze(string modPath)
    {
        var findings = new List<ApiFinding>();
        var usages = new List<ApiUsage>();
        var references = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.Open(modPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return Result([new(ApiSeverity.Warning, "NOT_MANAGED", "The file has no managed metadata; game API usage could not be inspected.")], usages, references);
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly) return Result([new(ApiSeverity.Warning, "NOT_ASSEMBLY", "The managed module is not an assembly; game API usage could not be inspected.")], usages, references);
            var modName = reader.GetString(reader.GetAssemblyDefinition().Name);
            foreach (var handle in reader.AssemblyReferences)
                references.Add(reader.GetString(reader.GetAssemblyReference(handle).Name));

            var provider = new SignatureNames(modName);
            var knownMissingAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assemblyName in references)
            {
                if (_expected.Contains(assemblyName) && !_assemblies.ContainsKey(assemblyName))
                {
                    knownMissingAssemblies.Add(assemblyName);
                    var missing = _trustworthy && !_unreadableExpected.Contains(assemblyName) && !_ambiguousExpected.Contains(assemblyName);
                    findings.Add(new(missing ? ApiSeverity.Incompatible : ApiSeverity.Warning,
                        missing ? "GAME_ASSEMBLY_MISSING" : "GAME_ASSEMBLY_UNAVAILABLE",
                        missing
                            ? $"Referenced game assembly '{assemblyName}' is expected for this environment but no catalog path was supplied."
                            : $"Referenced game assembly '{assemblyName}' is expected, but its supplied path is unreadable or ambiguous; API resolution is incomplete."));
                }
            }

            // TypeRefs include signatures even when no MemberRef was emitted for a direct use.
            foreach (var handle in reader.TypeReferences)
            {
                var tr = reader.GetTypeReference(handle);
                var assembly = GetResolutionAssembly(reader, tr.ResolutionScope);
                if (assembly is null || !IsGameAssembly(assembly)) continue;
                var typeName = TypeReferenceName(reader, handle);
                var identity = Qualified(assembly, typeName);
                usages.Add(new(assembly, "type:" + identity));
                if (_assemblies.TryGetValue(assembly, out var game) && !ResolveType(game, typeName, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
                {
                    if (HasUnresolvedForwarder(game, typeName, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
                        findings.Add(new(ApiSeverity.Warning, "GAME_API_UNRESOLVED", $"Could not conclusively resolve type '{identity}' because its forwarded-to assembly is unavailable."));
                    else
                        findings.Add(new(SeverityForEvidence, "GAME_TYPE_MISSING", $"Referenced type '{identity}' is absent from the current catalog."));
                }
                else if (knownMissingAssemblies.Contains(assembly))
                    AddOnce(findings, new(ApiSeverity.Warning, "GAME_API_UNRESOLVED", $"Could not resolve type '{identity}' because its expected assembly is unavailable."));
            }

            var usesReflection = false;
            foreach (var handle in reader.MemberReferences)
            {
                var member = reader.GetMemberReference(handle);
                var target = GetMemberTarget(reader, provider, member.Parent, modName);
                if (target is { Type: "HarmonyLib.AccessTools" or "System.Type" or "System.Reflection.Assembly" }
                    && reader.GetString(member.Name) is "Method" or "Field" or "Property" or "TypeByName"
                        or "GetMethod" or "GetField" or "GetProperty" or "GetType" or "Load")
                {
                    usesReflection = true;
                }
                if (target is null || !IsGameAssembly(target.Value.Assembly)) continue;
                var targetType = target.Value.Type;
                if (member.GetKind() == MemberReferenceKind.Method)
                {
                    MethodSignature<string> signature;
                    try { signature = member.DecodeMethodSignature(provider, modName); }
                    catch (BadImageFormatException)
                    {
                        AddOnce(findings, new(ApiSeverity.Warning, "SIGNATURE_UNSUPPORTED", $"Could not decode method reference on '{Qualified(target.Value.Assembly, targetType)}'; this usage was not classified."));
                        continue;
                    }
                    var methodName = reader.GetString(member.Name);
                    var signatureText = MethodIdentity(target.Value.Assembly, targetType, methodName, signature);
                    usages.Add(new(target.Value.Assembly, signatureText));
                    if (!_assemblies.TryGetValue(target.Value.Assembly, out var assemblyData))
                    {
                        if (knownMissingAssemblies.Contains(target.Value.Assembly)) AddOnce(findings, new(ApiSeverity.Warning, "GAME_API_UNRESOLVED", $"Could not resolve method '{signatureText}' because its expected assembly is unavailable."));
                        continue;
                    }
                    var candidates = FindMembers(assemblyData, targetType, methodName, isMethod: true, new HashSet<string>(StringComparer.Ordinal), out var unresolvedBase);
                    if (candidates.Any(candidate => MemberApiShape(candidate) == MemberApiShape(signatureText)))
                    {
                        continue;
                    }
                    if (unresolvedBase || targetType.Contains('`'))
                    {
                        findings.Add(new(ApiSeverity.Warning, "GAME_API_UNRESOLVED", $"Could not conclusively resolve method '{signatureText}' because an inherited or generic target is incomplete."));
                        continue;
                    }
                    {
                        var sameName = candidates.Order(StringComparer.Ordinal).Take(5).ToArray();
                        var code = candidates.Count == 0 ? "GAME_METHOD_MISSING" : "GAME_METHOD_SIGNATURE_CHANGED";
                        var details = sameName.Length == 0 ? "No current method with that name was found." : "Current same-name candidates: " + string.Join(" | ", sameName) + (candidates.Count > sameName.Length ? " | …" : "");
                        findings.Add(new(SeverityForEvidence, code, $"Referenced method '{signatureText}' is unavailable. {details}"));
                    }
                }
                else
                {
                    string fieldType;
                    try { fieldType = member.DecodeFieldSignature(provider, modName); }
                    catch (BadImageFormatException)
                    {
                        AddOnce(findings, new(ApiSeverity.Warning, "SIGNATURE_UNSUPPORTED", $"Could not decode field reference on '{Qualified(target.Value.Assembly, targetType)}'; this usage was not classified."));
                        continue;
                    }
                    var fieldName = reader.GetString(member.Name);
                    var signatureText = FieldIdentity(target.Value.Assembly, targetType, fieldName, fieldType);
                    usages.Add(new(target.Value.Assembly, signatureText));
                    if (!_assemblies.TryGetValue(target.Value.Assembly, out var assemblyData))
                    {
                        if (knownMissingAssemblies.Contains(target.Value.Assembly)) AddOnce(findings, new(ApiSeverity.Warning, "GAME_API_UNRESOLVED", $"Could not resolve field '{signatureText}' because its expected assembly is unavailable."));
                        continue;
                    }
                    var candidates = FindMembers(assemblyData, targetType, fieldName, isMethod: false, new HashSet<string>(StringComparer.Ordinal), out var unresolvedBase);
                    if (candidates.Any(candidate => MemberApiShape(candidate) == MemberApiShape(signatureText)))
                    {
                        continue;
                    }
                    if (unresolvedBase || targetType.Contains('`'))
                    {
                        findings.Add(new(ApiSeverity.Warning, "GAME_API_UNRESOLVED", $"Could not conclusively resolve field '{signatureText}' because an inherited or generic target is incomplete."));
                        continue;
                    }
                    {
                        var sameName = candidates.Order(StringComparer.Ordinal).Take(5).ToArray();
                        var code = candidates.Count == 0 ? "GAME_FIELD_MISSING" : "GAME_FIELD_TYPE_CHANGED";
                        var details = sameName.Length == 0 ? "No current field with that name was found." : "Current same-name candidates: " + string.Join(" | ", sameName) + (candidates.Count > sameName.Length ? " | …" : "");
                        findings.Add(new(SeverityForEvidence, code, $"Referenced field '{signatureText}' is unavailable. {details}"));
                    }
                }
            }

            DetectHarmonyDeclarations(reader, provider, findings, usages);
            if (usesReflection)
            {
                findings.Add(new(ApiSeverity.Information, "REFLECTION_SCOPE",
                    "The DLL references reflection or Harmony lookup APIs. Runtime-resolved targets were not interpreted."));
            }
            return Result(Deduplicate(findings), usages, references);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            findings.Add(new(ApiSeverity.Warning, "ASSEMBLY_READ_FAILED", $"Could not inspect '{Path.GetFileName(modPath)}': {ex.Message}"));
            return Result(Deduplicate(findings), usages, references);
        }
    }

    private ApiSeverity SeverityForEvidence => _trustworthy ? ApiSeverity.Incompatible : ApiSeverity.Warning;

    private void MarkUnavailableByFileName(string path)
    {
        var fileIdentity = Path.GetFileNameWithoutExtension(path);
        if (_expected.Contains(fileIdentity)) _unreadableExpected.Add(fileIdentity);
    }

    private bool IsGameAssembly(string name) => _expected.Contains(name) || _assemblies.ContainsKey(name);

    private void DetectHarmonyDeclarations(
        MetadataReader reader, SignatureNames provider, List<ApiFinding> findings, List<ApiUsage> usages)
    {
        var count = 0;
        var named = 0;
        foreach (var handle in reader.CustomAttributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (AttributeTypeName(reader, attribute.Constructor) is not ("HarmonyLib.HarmonyPatch" or "Harmony.HarmonyPatch"))
            {
                continue;
            }

            count++;
            try
            {
                var signature = attribute.Constructor.Kind == HandleKind.MemberReference
                    ? reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).DecodeMethodSignature(provider, null)
                    : reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).DecodeSignature(provider, null);
                var parameters = signature.ParameterTypes;
                if (parameters is not (["System.Type", "System.String"] or ["System.Type", "System.String", "System.Type[]"]))
                {
                    continue;
                }

                var blob = reader.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1)
                {
                    continue;
                }
                var qualified = blob.ReadSerializedString()?.Split(',', 3, StringSplitOptions.TrimEntries);
                var method = blob.ReadSerializedString();
                if (qualified is not [var typeName, var assemblyName, ..] || typeName.Contains('[') || string.IsNullOrEmpty(method)
                    || !IsGameAssembly(assemblyName))
                {
                    continue;
                }

                named++;
                typeName = typeName.Replace('+', '/');
                var target = Qualified(assemblyName, typeName) + "::" + method;
                usages.Add(new(assemblyName, "harmony-name:" + target));
                if (_assemblies.TryGetValue(assemblyName, out var assembly) && !_unreadableExpected.Contains(assemblyName))
                {
                    var candidates = FindMembers(assembly, typeName, method, isMethod: true, new HashSet<string>(StringComparer.Ordinal),
                        out var unresolved);
                    if (candidates.Count == 0 && !unresolved)
                    {
                        findings.Add(new(ApiSeverity.Warning, "HARMONY_NAMED_TARGET_UNAVAILABLE",
                            $"Direct Harmony declaration names '{target}', but that method name was absent from the inspected catalog."));
                    }
                }
            }
            catch (BadImageFormatException)
            {
                // Keep malformed attribute data in the unclassified total.
            }
        }

        if (count > 0)
        {
            findings.Add(new(ApiSeverity.Information, "HARMONY_SCOPE",
                $"Found {count} direct HarmonyPatch declarations. {named} named a game type and method explicitly. Overload selection, other target forms and patch application need runtime evidence."));
        }
    }


    private static string? AttributeTypeName(MetadataReader reader, EntityHandle constructor)
    {
        EntityHandle parent;
        if (constructor.Kind == HandleKind.MemberReference) parent = reader.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        else if (constructor.Kind == HandleKind.MethodDefinition)
        {
            var typeHandle = reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();
            return TypeDefinitionName(reader, typeHandle);
        }
        else return null;
        return parent.Kind switch
        {
            HandleKind.TypeReference => TypeReferenceName(reader, (TypeReferenceHandle)parent),
            HandleKind.TypeDefinition => TypeDefinitionName(reader, (TypeDefinitionHandle)parent),
            _ => null
        };
    }

    private static List<ApiFinding> Deduplicate(List<ApiFinding> findings) => findings
        .DistinctBy(f => (f.Severity, f.Code, f.Message)).ToList();

    private static void AddOnce(List<ApiFinding> findings, ApiFinding finding)
    {
        if (!findings.Any(f => f.Code == finding.Code && f.Message == finding.Message)) findings.Add(finding);
    }

    private static ApiInspection Result(IEnumerable<ApiFinding> findings, List<ApiUsage> usages, IEnumerable<string> references) => new(
        findings.ToArray(), usages.Distinct().OrderBy(u => u.Assembly, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Signature, StringComparer.Ordinal).ToArray(),
        references.Order(StringComparer.OrdinalIgnoreCase).ToArray());

    private static GameAssembly ReadAssembly(MetadataReader reader, string assemblyName)
    {
        var provider = new SignatureNames(assemblyName);
        var result = new GameAssembly(assemblyName);
        foreach (var handle in reader.TypeDefinitions)
        {
            var definition = reader.GetTypeDefinition(handle);
            var typeName = TypeDefinitionName(reader, handle);
            string? baseType = null;
            var unresolvedBase = false;
            try { baseType = BaseType(reader, provider, definition.BaseType, assemblyName); }
            catch (BadImageFormatException) { unresolvedBase = !definition.BaseType.IsNil; }
            var type = new GameType(typeName, baseType, unresolvedBase);
            foreach (var methodHandle in definition.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                try { type.Methods.Add(MethodIdentity(assemblyName, typeName, reader.GetString(method.Name), method.DecodeSignature(provider, assemblyName))); }
                catch (BadImageFormatException) { }
            }
            foreach (var fieldHandle in definition.GetFields())
            {
                var field = reader.GetFieldDefinition(fieldHandle);
                try { type.Fields.Add(FieldIdentity(assemblyName, typeName, reader.GetString(field.Name), field.DecodeSignature(provider, assemblyName))); }
                catch (BadImageFormatException) { }
            }
            result.Types[typeName] = type;
        }
        // Type forwarders are common in facades. Retain the destination assembly and resolve
        // them after all input assemblies have been indexed.
        foreach (var handle in reader.ExportedTypes)
        {
            var exported = reader.GetExportedType(handle);
            if (!exported.IsForwarder) continue;
            if (exported.Implementation.Kind != HandleKind.AssemblyReference) continue;
            result.Forwarders[ExportedTypeName(reader, handle)] = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation).Name);
        }
        return result;
    }

    private static string ExportedTypeName(MetadataReader reader, ExportedTypeHandle handle)
    {
        var type = reader.GetExportedType(handle);
        var name = reader.GetString(type.Name);
        return type.Implementation.Kind == HandleKind.ExportedType
            ? ExportedTypeName(reader, (ExportedTypeHandle)type.Implementation) + "/" + name
            : JoinType(reader.GetString(type.Namespace), name);
    }

    private static string? BaseType(MetadataReader reader, SignatureNames provider, EntityHandle handle, string currentAssembly)
    {
        if (handle.IsNil) return null;
        return handle.Kind switch
        {
            HandleKind.TypeDefinition => Qualified(currentAssembly, TypeDefinitionName(reader, (TypeDefinitionHandle)handle)),
            HandleKind.TypeReference => Qualified(GetResolutionAssembly(reader, reader.GetTypeReference((TypeReferenceHandle)handle).ResolutionScope) ?? "?", TypeReferenceName(reader, (TypeReferenceHandle)handle)),
            HandleKind.TypeSpecification => provider.DecodeType(reader, (TypeSpecificationHandle)handle, currentAssembly),
            _ => null
        };
    }

    private (string Assembly, string Type)? GetMemberTarget(MetadataReader reader, SignatureNames provider, EntityHandle parent, string currentAssembly)
    {
        if (parent.Kind == HandleKind.TypeReference)
        {
            var handle = (TypeReferenceHandle)parent;
            var tr = reader.GetTypeReference(handle);
            var assembly = GetResolutionAssembly(reader, tr.ResolutionScope);
            return assembly is null ? null : (assembly, TypeReferenceName(reader, handle));
        }
        if (parent.Kind == HandleKind.TypeDefinition) return (currentAssembly, TypeDefinitionName(reader, (TypeDefinitionHandle)parent));
        if (parent.Kind == HandleKind.TypeSpecification)
        {
            var name = provider.DecodeType(reader, (TypeSpecificationHandle)parent, currentAssembly);
            var separator = name.IndexOf("::", StringComparison.Ordinal);
            if (separator > 0)
            {
                var qualified = name[(separator + 2)..];
                var generic = qualified.IndexOf('<');
                return (name[..separator], generic < 0 ? qualified : qualified[..generic]);
            }
            // Generic type specifications are frequently local to one game assembly. Resolve by
            // exact type name only when a catalog assembly contains one unambiguous owner.
            var plain = name[(name.IndexOf(':') + 1)..];
            var cut = plain.IndexOf('<');
            if (cut >= 0) plain = plain[..cut];
            var owners = _assemblies.Values.Where(a => a.Types.ContainsKey(plain)).Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return owners.Length == 1 ? (owners[0], plain) : null;
        }
        return null;
    }

    private static string? GetResolutionAssembly(MetadataReader reader, EntityHandle scope)
    {
        if (scope.Kind == HandleKind.AssemblyReference)
            return reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
        if (scope.Kind == HandleKind.TypeReference)
            return GetResolutionAssembly(reader, reader.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope);
        return null;
    }

    private static string TypeDefinitionName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        var declaring = type.GetDeclaringType();
        return declaring.IsNil ? JoinType(reader.GetString(type.Namespace), name) : TypeDefinitionName(reader, declaring) + "/" + name;
    }

    private static string TypeReferenceName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        return type.ResolutionScope.Kind == HandleKind.TypeReference
            ? TypeReferenceName(reader, (TypeReferenceHandle)type.ResolutionScope) + "/" + name
            : JoinType(reader.GetString(type.Namespace), name);
    }

    private static string JoinType(string ns, string name) => string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    private static string Qualified(string assembly, string type) => assembly + "::" + type;

    private static string MethodIdentity(string assembly, string type, string name, MethodSignature<string> signature) =>
        $"{Qualified(assembly, type)}::{name} [{(signature.Header.IsInstance ? "instance" : "static")}; generic={signature.GenericParameterCount}; required={signature.RequiredParameterCount}]({string.Join(",", signature.ParameterTypes)}) -> {signature.ReturnType}";
    private static string FieldIdentity(string assembly, string type, string name, string fieldType) =>
        $"{Qualified(assembly, type)}::{name} : {fieldType}";

    private List<string> FindMembers(GameAssembly assembly, string typeName, string memberName, bool isMethod, HashSet<string> visited, out bool unresolvedBase)
    {
        unresolvedBase = false;
        var key = assembly.Name + "::" + typeName;
        if (!visited.Add(key)) return [];
        if (!ResolveType(assembly, typeName, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out var resolvedAssembly, out var type))
        {
            unresolvedBase = HasUnresolvedForwarder(assembly, typeName, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return [];
        }
        var members = isMethod ? type.Methods : type.Fields;
        var results = members.Where(signature => MemberName(signature) == memberName).ToList();
        if (memberName is ".ctor" or ".cctor")
        {
            return results;
        }
        if (type.BaseType is null)
        {
            unresolvedBase = type.UnresolvedBase;
            return results;
        }
        var separator = type.BaseType.IndexOf("::", StringComparison.Ordinal);
        var baseAssembly = separator < 0 ? resolvedAssembly.Name : type.BaseType[..separator];
        var baseType = separator < 0 ? type.BaseType : type.BaseType[(separator + 2)..];
        if (_assemblies.TryGetValue(baseAssembly, out var baseData))
        {
            var inherited = FindMembers(baseData, baseType, memberName, isMethod, visited, out unresolvedBase);
            results.AddRange(inherited);
        }
        else if (_expected.Contains(baseAssembly)) unresolvedBase = true;
        return results;
    }

    private bool ResolveType(GameAssembly assembly, string typeName, HashSet<string> visited) =>
        ResolveType(assembly, typeName, visited, out _, out _);

    private bool HasUnresolvedForwarder(GameAssembly assembly, string typeName, HashSet<string> visited)
    {
        if (!visited.Add(assembly.Name + "::" + typeName)) return false;
        if (!assembly.Forwarders.TryGetValue(typeName, out var destination)) return false;
        if (!_assemblies.TryGetValue(destination, out var target) || _unreadableExpected.Contains(destination)) return true;
        return HasUnresolvedForwarder(target, typeName, visited);
    }

    private bool ResolveType(GameAssembly assembly, string typeName, HashSet<string> visited, out GameAssembly resolvedAssembly, out GameType resolvedType)
    {
        resolvedAssembly = assembly;
        resolvedType = null!;
        if (!visited.Add(assembly.Name + "::" + typeName)) return false;
        if (assembly.Types.TryGetValue(typeName, out var found))
        {
            resolvedType = found;
            return true;
        }
        if (assembly.Forwarders.TryGetValue(typeName, out var forwardedTo) && _assemblies.TryGetValue(forwardedTo, out var target))
            return ResolveType(target, typeName, visited, out resolvedAssembly, out resolvedType);
        return false;
    }
    private static string MemberName(string signature)
    {
        var i = signature.IndexOf("::", StringComparison.Ordinal);
        i = i < 0 ? i : signature.IndexOf("::", i + 2, StringComparison.Ordinal);
        if (i < 0) return string.Empty;
        var tail = signature[(i + 2)..];
        var paren = tail.IndexOf('(');
        var colon = tail.IndexOf(" : ", StringComparison.Ordinal);
        var metadata = tail.IndexOf(" [", StringComparison.Ordinal);
        var end = new[] { paren, colon, metadata }.Where(index => index >= 0).DefaultIfEmpty(tail.Length).Min();
        return tail[..end];
    }

    private static string MemberApiShape(string signature)
    {
        var i = signature.IndexOf("::", StringComparison.Ordinal);
        i = i < 0 ? i : signature.IndexOf("::", i + 2, StringComparison.Ordinal);
        return i < 0 ? signature : signature[(i + 2)..];
    }

    private sealed class GameAssembly(string name)
    {
        public string Name { get; } = name;
        public Dictionary<string, GameType> Types { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Forwarders { get; } = new(StringComparer.Ordinal);
    }
    private sealed class GameType(string name, string? baseType, bool unresolvedBase)
    {
        public string Name { get; } = name;
        public string? BaseType { get; } = baseType;
        public bool UnresolvedBase { get; } = unresolvedBase;
        public List<string> Methods { get; } = [];
        public List<string> Fields { get; } = [];
    }

    private sealed class SignatureNames(string defaultAssembly) : ISignatureTypeProvider<string, string?>
    {
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', Math.Max(0, shape.Rank - 1)) + "]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fn(" + string.Join(",", signature.ParameterTypes) + ")->" + signature.ReturnType;
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetGenericMethodParameter(string? genericContext, int index) => "!!" + index;
        public string GetGenericTypeParameter(string? genericContext, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")";
        public string GetPinnedType(string elementType) => elementType + " pinned";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Void => "System.Void", PrimitiveTypeCode.Boolean => "System.Boolean", PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.SByte => "System.SByte", PrimitiveTypeCode.Byte => "System.Byte", PrimitiveTypeCode.Int16 => "System.Int16",
            PrimitiveTypeCode.UInt16 => "System.UInt16", PrimitiveTypeCode.Int32 => "System.Int32", PrimitiveTypeCode.UInt32 => "System.UInt32",
            PrimitiveTypeCode.Int64 => "System.Int64", PrimitiveTypeCode.UInt64 => "System.UInt64", PrimitiveTypeCode.Single => "System.Single",
            PrimitiveTypeCode.Double => "System.Double", PrimitiveTypeCode.String => "System.String", PrimitiveTypeCode.TypedReference => "System.TypedReference",
            PrimitiveTypeCode.IntPtr => "System.IntPtr", PrimitiveTypeCode.UIntPtr => "System.UIntPtr", PrimitiveTypeCode.Object => "System.Object",
            _ => "System.<?>"
        };
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetTypeFromDefinition(MetadataReader metadataReader, TypeDefinitionHandle handle, byte rawTypeKind) => Qualified(defaultAssembly, TypeDefinitionName(metadataReader, handle));
        public string GetTypeFromReference(MetadataReader metadataReader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = metadataReader.GetTypeReference(handle);
            var assembly = GetResolutionAssembly(metadataReader, type.ResolutionScope) ?? "?";
            var name = TypeReferenceName(metadataReader, handle);
            return IsFrameworkFacade(assembly) && name.StartsWith("System.", StringComparison.Ordinal)
                ? name
                : Qualified(assembly, name);
        }
        public string GetTypeFromSpecification(MetadataReader metadataReader, string? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            metadataReader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public string DecodeType(MetadataReader metadataReader, TypeSpecificationHandle handle, string? context) =>
            metadataReader.GetTypeSpecification(handle).DecodeSignature(this, context);

        private static bool IsFrameworkFacade(string assembly) => assembly.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || assembly.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || assembly.Equals("System", StringComparison.OrdinalIgnoreCase)
            || assembly.StartsWith("System.", StringComparison.OrdinalIgnoreCase);
    }
}
