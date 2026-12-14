# Builds the self-contained Windows x64 package: dist\SilicaModInspector\ and its ZIP.
# Needs the .NET 10 SDK and, on first use, access to nuget.org for the runtime packs.
# Update the default to the latest .NET 10 patch before building a release.
param([string]$RuntimeVersion = '10.0.16')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'SilicaModInspector'
$zip = Join-Path $dist 'SilicaModInspector-win-x64.zip'

# Start clean so earlier build output, which records local paths, cannot reach the package.
$stale = @($stage, $zip) + @(
    'src\bin\Release\net10.0\win-x64', 'src\obj\Release\net10.0\win-x64',
    'desktop\bin\Release\net10.0-windows\win-x64', 'desktop\obj\Release\net10.0-windows\win-x64' |
        ForEach-Object { Join-Path $root $_ })
foreach ($path in $stale) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}

# No debug data: it would record this computer's folders and the source repository address.
dotnet publish (Join-Path $root 'desktop\Si.ModInspector.Desktop.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none -p:DebugSymbols=false "-p:RuntimeFrameworkVersion=$RuntimeVersion" -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
# The referenced console project leaves its launch settings behind. The desktop app does not use them.
Remove-Item -LiteralPath (Join-Path $stage 'Si.ModInspector.runtimeconfig.json') -ErrorAction SilentlyContinue

$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$runtime = Join-Path $packages "microsoft.netcore.app.runtime.win-x64\$RuntimeVersion"
Copy-Item -LiteralPath (Join-Path $runtime 'LICENSE.TXT') (Join-Path $stage 'DOTNET-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $runtime 'THIRD-PARTY-NOTICES.TXT') (Join-Path $stage 'DOTNET-THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath (Join-Path $root 'portable\README.txt') $stage

# The package must hold the application and its documents only: no settings, scan history or symbols.
$expected = 'DOTNET-LICENSE.txt', 'DOTNET-THIRD-PARTY-NOTICES.txt', 'README.txt', 'Si.ModInspector.Desktop.exe'
$actual = @(Get-ChildItem -LiteralPath $stage -Recurse -Force -File | ForEach-Object { $_.FullName.Substring($stage.Length + 1) })
$unexpected = @(Compare-Object $expected $actual | ForEach-Object { "$($_.InputObject) $($_.SideIndicator)" })
if ($unexpected.Count -gt 0) { throw "Unexpected package contents: $($unexpected -join ', ')" }

# Windows' own tar writes standard ZIP entry names; Compress-Archive in Windows PowerShell does not.
& (Join-Path $env:SystemRoot 'System32\tar.exe') -a -c -f $zip -C $dist (Split-Path $stage -Leaf)
if ($LASTEXITCODE -ne 0) { throw "Creating the ZIP failed with exit code $LASTEXITCODE." }
Get-Item -LiteralPath $zip | Select-Object FullName, Length
Get-FileHash -LiteralPath $zip -Algorithm SHA256 | Select-Object Hash
