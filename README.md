# Silica Mod Inspector

A read-only Windows tool for checking which installed Silica mods need attention after a game update. It detects the client and dedicated-server Steam builds, matches installed DLLs with local source and Release builds where the evidence supports an association, and compares actual managed API references with the applicable game assemblies. A computer with only the client or only the dedicated server is supported.

## Download and run

Download `SilicaModInspector-win-x64.zip` from the [latest release](https://github.com/daveyvde-1988/Si_ModInspector/releases/latest). The portable package is built with [publish-portable.ps1](publish-portable.ps1). Extract it to a writable folder and double-click `Si.ModInspector.Desktop.exe`. It contains the .NET runtime, so users need neither .NET nor Git. Its [end-user notes](portable/README.txt) are included in the ZIP. The executable is not code-signed, so Windows SmartScreen can warn about a downloaded copy.

The app starts a background scan automatically and can be launched from any working directory. The summary shows both builds, changes since a comparable scan, the number of mod candidates and how many have warnings or confirmed issues. Double-click a row to see source, DLL hashes, API findings, dependencies and historical changes. Use **Rescan**, **Copy results**, **Open archive** or **Configure paths** from the main window.

Each scan creates a UTC-stamped folder in `Archive/` with `results.txt`, `scan.log` and `comparison.json`. The initial scan supplies evidence for the next run. Subsequent comparisons match the installation and available evidence, including game and native files, DLLs, dependencies and API findings for unchanged installed bytes. Incomplete evidence leaves prior usable observations available. Result files can still be saved when scanning fails. The application writes only its archive and, when you save paths, `scan.local.json`.

Both live beside the executable. In a source checkout, an executable published to `App/` keeps them at the repository root instead. Git ignores the archive, `App/`, `dist/` and `*.local.json` files.

## Configure paths

All paths are optional. Automatic discovery is the default, and the window marks each location **Automatic** or **Manual**. Saving rescans at once.

| Setting | Effect of a manual value |
| --- | --- |
| Silica client folder, dedicated server folder | Replaces discovery for that side. An invalid folder produces a warning and no silent fallback. The build ID comes from a manifest in the folder (SteamCMD) or in its Steam library. Without one the folder is still inspected, the build is unknown and results are provisional. |
| Steam libraries and other Silica locations | Added to the automatic libraries. A standalone Silica folder is used for its side when no other installation is found. |
| Mod source folders | Added to the automatically discovered checkouts. Any folder layout works. |
| Compiled mod output folders | Added to the conventional Release paths, per side. |

**Use automatic discovery** removes all manual paths when saved. Settings the window does not edit, such as `mods` or `compatibilityFile`, are kept. A settings file that cannot be read is copied to `scan.invalid.local.json` before it is replaced.

## Discovery and game API checks

- The desktop app finds Steam from the Windows registry and the standard Program Files folders, then reads Steam's library list. Automatic source discovery looks at direct project or checkout folders under a detected installation's `Silica-1283` folder and its `ClientMods` subfolder, a modding convention that most computers will not have. It checks conventional Release DLL paths. A unique project identity or an SDK-default name corroborated by the matching Release DLL supports an automatic association. Ambiguous, nonstandard or missing locations appear in the report.
- Source, build output and Git are optional. Without any source or build output, their absence is not counted as a mod issue. Without Git, revision and worktree status are omitted.
- Game assemblies are inspected as metadata without loading target code. When the evidence is authoritative, a referenced assembly, type, method or field absent from the game can be reported as a static incompatibility. The method check compares signatures, including return and parameter shapes, and the field check compares declared types. Common inherited and forwarded types are considered. An unresolved base or catalog entry leaves a warning.
- Server checks use the installed Mono managed files. Client checks use generated IL2CPP wrappers and track the installed native DLL and global metadata. A loader record matching the native DLL hash is partial evidence. Wrapper findings remain provisional because that record does not attest the metadata and generated outputs.
- The scanner checks the existence of method names in simple typed, named Harmony declarations. Overload choice, split and dynamic patch declarations, reflection lookups, native behavior and runtime semantics require other evidence. An API match describes the inspected metadata.

Explicit mod mappings in `scan.local.json` take precedence, and other installed candidates are still discovered. A compatibility file is optional. Only add an outcome when there is owner-confirmed runtime evidence.

## Rebuild or run in a terminal

To build the portable package from the repository root:

```powershell
.\publish-portable.ps1
```

It writes `dist/SilicaModInspector/` and `dist/SilicaModInspector-win-x64.zip`, without settings, scan history or debug data. The first run downloads the runtime packs from nuget.org. Set the script's `RuntimeVersion` to the latest .NET 10 patch before a release.

For a local framework-dependent build that uses the installed .NET 10 Desktop Runtime:

```powershell
dotnet publish -c Release desktop/Si.ModInspector.Desktop.csproj --self-contained false -o App
```

The original console entry point still accepts one explicit configuration path and produces a text report. Its optional runtime classification is based on the configured compatibility records. Unlike the desktop app, it discovers nothing: it reads only what the configuration lists.

Use the .NET 10 SDK. The fixture tests also need Git on `PATH`. From the repository root in PowerShell, run:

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
| `steamLibraries` | Array of `steamapps` directories. The desktop app also accepts a library's parent folder or a standalone Silica folder, and adds these to what it discovers |
| `clientInstallPath`, `dedicatedServerInstallPath` | Optional installation folders that replace discovery for that side |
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

Classification precedence: an ambiguous artifact, unresolved build, or conflicting records is `UNKNOWN`; an exact tuple match then yields the recorded outcome; the same artifact with a known build or dependency change against a successful record is `REVIEW REQUIRED`, citing the newest comparable success that demonstrates a change; anything else is `UNKNOWN` with the evidence needed to refine it.

## The report

The report shows both Steam game builds and the observed repositories, projects, DLLs, and dependencies. Git worktree status applies to the whole repository. Each configured mod then lists its source and DLL matches, version or revision discrepancies, compiled-versus-installed SHA-256 comparison, and compatibility state with the reason. Unmatched observations appear at the end. Output is stable for fixed inputs and contains no timestamp.

An exact selector takes precedence over assembly-name matching for its mapping. Conflicting claims on the same project or DLL are reported as ambiguous. Two sides can share a source project with no conflicting side evidence, or a compiled DLL, by explicitly selecting it under the same mod ID on both sides. A conflict over the installed DLL leaves compatibility `UNKNOWN`.

Declared project `Version` is compared with the compiled DLL's version separately from its Git revision. The comparison prefers the version in the DLL's informational metadata and ignores build metadata after `+`. It falls back to the numeric assembly version when the project version has no prerelease suffix and the informational version is unavailable or unparseable.

## What a scan reads

Configure only locations you trust. A scan reads files and runs read-only Git queries; it does not load inspected assemblies, evaluate MSBuild, fetch, or write to any input. Gaps are reported as findings for the affected path or side, and the exit code stays 0.

| Input | Behaviour |
| --- | --- |
| Source roots | Finds `.csproj` files and `.git` markers. Skips dot-directories, `bin`, `obj`, `node_modules` and directory junctions or links. Also skips, and reports, `packages`, `artifacts`, `dist`, `publish`, `release`, `releases` and `DistributionSources`. |
| Project files | Reports literal, unconditional `AssemblyName`, `Version` and `TargetFramework`. Conditions and expressions are left unresolved. |
| Git | Git's ownership check applies; add `safe.directory` yourself if you want a rejected checkout inspected. Worktree status is unavailable when a clean or process filter is assigned to a tracked file, and cannot be clean when the checkout has submodules. |
| Compiled roots | Reads `*.dll` recursively, skipping `obj`, `ref`, `refint` and reference assemblies. Point these at the intended output folder, such as `bin/Release/net6.0`. |
| Installed mods | Reads DLL candidates under the detected installation's `Mods` directory. An explicit `installedPath` must select an inventoried DLL in that installation. Reparse points in the installed tree are skipped. |
| Steam | Looks for each side's app manifest in `steamLibraries`. A side with several candidates stays unresolved until `selectedManifests` picks one. |

A slow first scan followed by faster repeat scans was observed during development. The cause is unresolved.

For MelonLoader 0.7.1, the Inspector includes nested folders and skips names starting with `~`. For 0.7.3, the first folder below `Mods` needs a `manifest.json` by default, and the Inspector reads the two subfolder settings in `UserData/Loader.cfg`. It skips excluded folders and nested `Plugins` and `UserLibs` trees. If it cannot establish the folder rules, it reports the gap and inventories the top level. This is a disk inventory. Actual loading also depends on the loader, launch options, and which assembly the loader selects.

## Repository layout

- [Program.cs](src/Program.cs) is the console entry point.
- [ScanInputs.cs](src/ScanInputs.cs) and [InputReader.cs](src/InputReader.cs) define and load the input contracts.
- [Observations.cs](src/Observations.cs) defines the evidence the readers produce.
- [SourceReader.cs](src/SourceReader.cs), [ProjectFile.cs](src/ProjectFile.cs) and [GitClient.cs](src/GitClient.cs) read projects and checkouts.
- [ArtifactReader.cs](src/ArtifactReader.cs) hashes DLLs and reads managed metadata, including configured dependency files.
- [SteamReader.cs](src/SteamReader.cs) and [KeyValues.cs](src/KeyValues.cs) read Steam app manifests and selected installation folders.
- [DesktopDiscovery.cs](src/DesktopDiscovery.cs) and [GameLocator.cs](src/GameLocator.cs) combine automatic discovery with manual locations. [PathSettings.cs](src/PathSettings.cs) saves them and [PathChecks.cs](src/PathChecks.cs) validates them.
- [DesktopScan.cs](src/DesktopScan.cs) runs the desktop scan. [desktop/](desktop/) holds the Windows Forms windows.
- [InventoryScanner.cs](src/InventoryScanner.cs) combines the readers, [InventoryReport.cs](src/InventoryReport.cs) lists their observations, [Comparison.cs](src/Comparison.cs) matches mods and classifies compatibility without file I/O, and [ComparisonReport.cs](src/ComparisonReport.cs) renders the mod sections.
- [Application.cs](src/Application.cs) orchestrates input loading and the report.
- [tests/](tests/) contains the fixture harness and its compiled [fixture project](tests/fixtures/ArtifactFixture/), and [examples/](examples/) contains synthetic inputs.

Follow [AGENTS.md](AGENTS.md) to retrieve the approved architecture, implementation plan, current status and handoff from the Knowledge Library before changing these contracts.
