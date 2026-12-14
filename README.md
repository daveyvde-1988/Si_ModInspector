# Silica Mod Inspector

Standalone development tool for the local Silica modding environment. The console reads the configured source, DLL and Steam locations, pairs each configured mod with its source project and compiled and installed artifacts, reports discrepancies, and classifies each installed artifact against the optional compatibility file as `VALIDATED`, `INCOMPATIBLE`, `REVIEW REQUIRED` or `UNKNOWN`.

## Build, run and verify

Use the .NET 10 SDK and have Git on `PATH`. From the repository root in PowerShell, run:

```powershell
dotnet build src/Si.ModInspector.csproj
dotnet run --project src/Si.ModInspector.csproj -- examples/scan.example.json
dotnet run --project tests/Si.ModInspector.Tests.csproj
```

The test project is a package-free executable harness. It creates isolated temporary fixtures and returns a nonzero exit code if any check fails. The application returns 0 when it produces a report and 2 for an invalid invocation or inaccessible or invalid scan configuration. A missing or invalid optional compatibility file produces a finding in the report.

## Local inputs

Both JSON files use `schemaVersion: 1`. Copy the [scan example](examples/scan.example.json) and [compatibility example](examples/compatibility.example.json) to files ending in `.local.json` for local use. Point the copied scan config's `compatibilityFile` to the copied compatibility file. The examples contain synthetic values.

| Scan field | Value |
| --- | --- |
| `sourceRoots` | Array of trusted source directories |
| `compiledOutputRoots` | Array of `{ "side": "...", "path": "..." }` entries for compiled DLL locations |
| `steamLibraries` | Array of `steamapps` directories |
| `selectedManifests` | Optional per-side `{ "side": "...", "path": "..." }` selections |
| `mods` | Optional mappings with `modId`, `displayLabel`, `side`, `assemblyName`, optional `projectPath`, `compiledPath`, `installedPath`, and `dependencies` entries with `dependencyId` and `path` |
| `compatibilityFile` | Optional path to manually maintained compatibility records |

Use `client` or `dedicatedServer` for side. Paths are absolute or relative to the scan configuration file, and absent inventory directories are allowed. A minimal scan configuration is `{"schemaVersion":1}`.

A compatibility file contains a `records` array. Use the installed DLL's SHA-256, the app ID as a string (`1494420` for client, `2738040` for dedicated server), the installed build ID as a decimal string, and the dependency hashes confirmed for the scenario. Supply an explicit `dependencies` array, which may be empty when appropriate. Keep a unique `recordId` and record `validated` or `incompatible` only with owner-confirmed runtime evidence. See the [synthetic record](examples/compatibility.example.json) for all fields.

## Recording a compatibility record

The report is designed to be the source of the values you copy by hand:

1. Run a scan with a `mods` mapping for the mod, including every `dependencies` entry whose file you consider part of the validated scenario.
2. Perform or identify the owner-confirmed runtime validation.
3. From the report's mod section, copy the installed artifact's `sha256`, the side's current game build, and each dependency's `sha256` into a new record with a unique `recordId`, the mod's `modId` and side, the matching `appId`, `outcome`, `validationDate`, `scenario` and `evidenceReference`. Keep the record's dependency ID set identical to the mapping's `dependencies` entries; a different set is not comparable and cannot validate the tuple.
4. Re-run the scan. The mod should now report `VALIDATED` or `INCOMPATIBLE` for that exact tuple. The scan never writes to the compatibility file.

Classification precedence: an ambiguous artifact, unresolved build, or conflicting records is `UNKNOWN`; an exact tuple match then yields the recorded outcome; the same artifact with a known build or dependency change against a successful record is `REVIEW REQUIRED`; anything else is `UNKNOWN` with the evidence needed to refine it.

## The report

The report lists both game sides and their build evidence, then the raw inventory (source projects, DLLs, dependencies, location findings), then one section per configured mod with its matched source and compiled and installed artifacts, how each was matched (explicit selector, unique assembly name, ambiguous or unpaired), discrepancy findings such as a dirty checkout, source/compiled revision drift or a compiled/installed hash difference, and the compatibility state with its reason. Unmatched observations follow so nothing observed goes unreported. Output is stable for fixed inputs and contains no timestamp.

## What a scan reads

Configure only locations you trust. A scan reads files and runs read-only Git queries; it does not load inspected assemblies, evaluate MSBuild, fetch, or write to any input. Gaps are reported as findings for the affected path or side, and the exit code stays 0.

| Input | Behaviour |
| --- | --- |
| Source roots | Finds `.csproj` files and `.git` markers. Skips dot-directories, `bin`, `obj`, `node_modules` and directory junctions or links. Also skips, and reports, `packages`, `artifacts`, `dist`, `publish`, `release`, `releases` and `DistributionSources`. |
| Project files | Reports literal, unconditional `AssemblyName`, `Version` and `TargetFramework`. Conditions and expressions are left unresolved. |
| Git | Git's ownership check applies; add `safe.directory` yourself if you want a rejected checkout inspected. Worktree status is unavailable when a clean or process filter is assigned to a tracked file, and cannot be clean when the checkout has submodules. |
| Compiled roots | Reads `*.dll` recursively, skipping `obj`, `ref`, `refint` and reference assemblies. Point these at the intended output folder, such as `bin/Release/net6.0`. |
| Installed mods | Reads top-level `Mods/*.dll` in each resolved installation. Subfolders holding DLLs are reported and not read; an explicit `installedPath` can select one. |
| Steam | Looks for each side's app manifest in `steamLibraries`. A side with several candidates stays unresolved until `selectedManifests` picks one. |

The first scan after a build or restart can be much slower than later ones.

## Repository layout

- [Program.cs](src/Program.cs) is the console entry point.
- [ScanInputs.cs](src/ScanInputs.cs) and [InputReader.cs](src/InputReader.cs) define and load the input contracts.
- [Observations.cs](src/Observations.cs) defines the evidence the readers produce.
- [SourceReader.cs](src/SourceReader.cs), [ProjectFile.cs](src/ProjectFile.cs) and [GitClient.cs](src/GitClient.cs) read projects and checkouts.
- [ArtifactReader.cs](src/ArtifactReader.cs) hashes DLLs and reads managed metadata, including configured dependency files.
- [SteamReader.cs](src/SteamReader.cs) and [KeyValues.cs](src/KeyValues.cs) read Steam app manifests.
- [InventoryScanner.cs](src/InventoryScanner.cs) combines the readers, [InventoryReport.cs](src/InventoryReport.cs) lists their observations, [Comparison.cs](src/Comparison.cs) matches mods and classifies compatibility without file I/O, and [ComparisonReport.cs](src/ComparisonReport.cs) renders the mod sections.
- [Application.cs](src/Application.cs) orchestrates input loading and the report.
- [tests/](tests/) contains the fixture harness and its compiled [fixture project](tests/fixtures/ArtifactFixture/), and [examples/](examples/) contains synthetic inputs.

Follow [AGENTS.md](AGENTS.md) to retrieve the approved architecture, implementation plan, current status and handoff from the Knowledge Library before changing these contracts.
