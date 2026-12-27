# Build ReShadeInjector and pack a Playnite extension (.pext).
# Usage:
#   .\pack.ps1
#   .\pack.ps1 -Configuration Release
#
# Requires the .NET SDK and Tools\7za.exe (or another bundled 7za.exe).

param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$SevenZipPath = "",
    [switch]$NoPause
)

$ErrorActionPreference = "Stop"
$Root = (Resolve-Path $PSScriptRoot).Path
$Project = Join-Path $Root "ReShadeInjector.csproj"
$Yaml = Join-Path $Root "extension.yaml"
$OutDir = Join-Path $Root "bin\$Configuration"
$DistDir = Join-Path $Root "dist"

if (-not (Test-Path -LiteralPath $Project)) { throw "ReShadeInjector.csproj not found in $Root" }
if (-not (Test-Path -LiteralPath $Yaml)) { throw "extension.yaml not found in $Root" }

function Find-SevenZa {
    param([string]$Explicit)
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) { $candidates += $Explicit }
    $candidates += @(
        (Join-Path $Root "Tools\7za.exe"),
        (Join-Path $Root "7za.exe"),
        (Join-Path $OutDir "Tools\7za.exe"),
        (Join-Path $OutDir "7za.exe"),
        (Join-Path $Root "bin\Debug\Tools\7za.exe"),
        (Join-Path $Root "bin\Release\Tools\7za.exe")
    )
    foreach ($candidate in $candidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
        if (Test-Path -LiteralPath $candidate) {
            $item = Get-Item -LiteralPath $candidate
            if ($item.Length -gt 100000) { return $item.FullName }
        }
    }
    return $null
}

$sevenZa = Find-SevenZa -Explicit $SevenZipPath
if (-not $sevenZa) { throw "7za.exe not found. Put it in Tools\7za.exe or bin\$Configuration\Tools\7za.exe" }

$version = "0.0.0"
$id = "ReShade_Manager"
$name = "ReShade_Manager"
foreach ($line in Get-Content -LiteralPath $Yaml) {
    if ($line -match '^\s*Version:\s*(.+)\s*$') { $version = $Matches[1].Trim() }
    if ($line -match '^\s*Id:\s*(.+)\s*$') { $id = $Matches[1].Trim() }
    if ($line -match '^\s*Name:\s*(.+)\s*$') { $name = $Matches[1].Trim() }
}
$versionSafe = $version -replace '[^\w\.\-]', '_'
$baseName = if ($id -match '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$') {
    $name -replace '[^A-Za-z0-9_\-]+', '_'
} else { $id -replace '[^A-Za-z0-9_\-]+', '_' }
$pextName = "${baseName}_${versionSafe}.pext"

Write-Host "Building ReShade Manager ($Configuration)..." -ForegroundColor Cyan
dotnet build $Project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

# SDK-style WPF builds may write to bin\Release\net462 while the archive
# also contains an older bin\Release\ReShadeInjector.dll. Always choose the
# newest build output so the package cannot silently contain the old UI.
$dll = Get-ChildItem -LiteralPath (Join-Path $Root "bin") -Filter "ReShadeInjector.dll" -Recurse -File |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $dll -or -not (Test-Path -LiteralPath $dll)) { throw "Output DLL not found under $Root\bin" }
$OutDir = Split-Path -Parent $dll

$stage = Join-Path $env:TEMP ("ReShadeInjector_pack_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
try {
    Copy-Item -LiteralPath $dll -Destination $stage -Force
    Copy-Item -LiteralPath $Yaml -Destination (Join-Path $stage "extension.yaml") -Force

    $dependencyDirs = @($OutDir, (Join-Path $Root "bin\Release")) |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -Unique
    foreach ($dependencyDir in $dependencyDirs) {
        Get-ChildItem -LiteralPath $dependencyDir -Filter "*.dll" -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notin @("ReShadeInjector.dll", "Playnite.SDK.dll", "DxvkInjector.dll") } |
            ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $stage -Force }
    }

    $stageTools = Join-Path $stage "Tools"
    New-Item -ItemType Directory -Path $stageTools -Force | Out-Null
    Copy-Item -LiteralPath $sevenZa -Destination (Join-Path $stageTools "7za.exe") -Force
    # Full 7-Zip (7z.exe + 7z.dll, with the RAR decoder) so .rar archives can be imported, plus the license it must travel with.
    foreach ($extraTool in @("7z.exe", "7z.dll", "7-Zip-License.txt")) {
        $toolPath = Join-Path $Root ("Tools\" + $extraTool)
        if (Test-Path -LiteralPath $toolPath) { Copy-Item -LiteralPath $toolPath -Destination (Join-Path $stageTools $extraTool) -Force }
    }

    foreach ($extra in @("Resources", "Localization")) {
        $src = Join-Path $OutDir $extra
        if (-not (Test-Path -LiteralPath $src)) { $src = Join-Path $Root $extra }
        if (Test-Path -LiteralPath $src) {
            Copy-Item -LiteralPath $src -Destination (Join-Path $stage $extra) -Recurse -Force
        }
    }

    if (-not (Test-Path -LiteralPath $DistDir)) {
        New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
    }
    $pextPath = Join-Path $DistDir $pextName
    if (Test-Path -LiteralPath $pextPath) { Remove-Item -LiteralPath $pextPath -Force }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stage, $pextPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)

    $zip = [System.IO.Compression.ZipFile]::OpenRead($pextPath)
    try {
        $entries = @($zip.Entries | ForEach-Object { $_.FullName })
        if (-not ($entries -contains "Tools/7za.exe" -or $entries -contains "Tools\7za.exe")) {
            throw "Pack verification failed: Tools/7za.exe is missing from $pextPath"
        }
    } finally { $zip.Dispose() }

    Write-Host "Packed: $pextPath" -ForegroundColor Green
    Write-Host ("Size:   {0:N1} MB" -f ((Get-Item $pextPath).Length / 1MB)) -ForegroundColor DarkGray
} finally {
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
