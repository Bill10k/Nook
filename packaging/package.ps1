# Builds the self-contained Windows x64 package: artifacts\Nook-Portable-<version>.zip and,
# with Inno Setup 6 installed, artifacts\Nook-Setup-<version>.exe. Used locally and by the release workflow.
param(
    [string]$Version = '0.2.0',
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publish = Join-Path $artifacts 'publish\Nook-win-x64'
$zip = Join-Path $artifacts "Nook-Portable-$Version.zip"
$setup = Join-Path $artifacts "Nook-Setup-$Version.exe"
$helpers = 'liveshelf-agent', 'liveshelf-bridge'

function Invoke-Publish([string]$project, [string[]]$extra) {
    dotnet publish (Join-Path $root $project) --configuration Release --runtime win-x64 --self-contained true `
        "-p:Version=$Version" "-p:PublishDir=$publish\" -p:DebugType=none -p:DebugSymbols=false -nologo -v minimal @extra
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $project" }
}

foreach ($old in $publish, $zip, $setup) {
    if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force }
}

Invoke-Publish 'src\LiveShelf\LiveShelf.csproj' @()

# The helpers are copied on their own to %LOCALAPPDATA%\LiveShelf for the agent hooks, so each must be a
# single file that runs without the app folder or an installed .NET runtime.
foreach ($name in $helpers) {
    foreach ($leftover in "$name.dll", "$name.deps.json", "$name.runtimeconfig.json") {
        Remove-Item -LiteralPath (Join-Path $publish $leftover) -Force -ErrorAction SilentlyContinue
    }
}
Invoke-Publish 'src\LiveShelf.Agent\LiveShelf.Agent.csproj' @('-p:PublishSingleFile=true')
Invoke-Publish 'src\LiveShelf.Bridge\LiveShelf.Bridge.csproj' @('-p:PublishSingleFile=true')

Copy-Item (Join-Path $root 'assets\icon\nook.ico') $publish
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $publish 'LICENSE.txt')
Copy-Item (Join-Path $PSScriptRoot 'README.txt') $publish

# --- verify the folder ---
$required = 'Nook.exe', 'Nook.dll', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'PresentationFramework.dll',
    'System.Windows.Forms.dll', 'liveshelf-agent.exe', 'liveshelf-bridge.exe', 'nook.ico', 'README.txt', 'LICENSE.txt'
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $publish $name))) { throw "Missing release file: $name" }
}
foreach ($name in $helpers) {
    if ((Get-Item (Join-Path $publish "$name.exe")).Length -lt 10MB) { throw "$name.exe is not a standalone file" }
    if (Test-Path -LiteralPath (Join-Path $publish "$name.runtimeconfig.json")) { throw "$name has a stray runtimeconfig" }
}
if (Get-ChildItem -LiteralPath $publish -Filter *.pdb -Recurse) { throw 'Release package should not contain PDB files' }
foreach ($name in 'createdump.exe', 'mscordbi.dll', 'mscordaccore.dll') {
    if (Test-Path -LiteralPath (Join-Path $publish $name)) { throw "Release package should not contain: $name" }
}
$info = (Get-Item (Join-Path $publish 'Nook.exe')).VersionInfo
if ($info.ProductVersion -notlike "$Version*" -or $info.ProductName -ne 'Nook') {
    throw "Unexpected Nook.exe metadata: $($info.ProductName) $($info.ProductVersion)"
}

# --- portable zip ---
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entries = @($archive.Entries | ForEach-Object { $_.FullName.Replace('/', '\') })
    foreach ($name in $required) {
        if ($entries -notcontains $name) { throw "Portable zip missing: $name" }
    }
    $fileCount = @(Get-ChildItem -LiteralPath $publish -Recurse -File).Count
    if ($entries.Count -ne $fileCount) { throw "Portable zip has $($entries.Count) entries, folder has $fileCount" }
}
finally { $archive.Dispose() }

# --- installer ---
if (!$SkipInstaller) {
    $iscc = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (!$iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Install it or pass -SkipInstaller.' }
    # Antivirus can briefly lock the new Setup file ("EndUpdateResource failed"), so try again,
    # and never leave a half-written installer behind.
    foreach ($attempt in 1..3) {
        & $iscc /Qp "/DVersion=$Version" "/DNumericVersion=$($Version -replace '-.*')" "/DPublishDir=$publish" "/DOutputDir=$artifacts" (Join-Path $PSScriptRoot 'Nook.iss')
        if ($LASTEXITCODE -eq 0) { break }
        Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue
        if ($attempt -eq 3) { throw 'Installer build failed' }
        Write-Warning "Installer build failed (attempt $attempt of 3); retrying."
        Start-Sleep -Seconds 10
    }
    if (!(Test-Path -LiteralPath $setup)) { throw 'Installer was not created' }
}

Get-Item -LiteralPath $zip, $setup -ErrorAction SilentlyContinue |
    ForEach-Object { '{0}  {1:N1} MB  SHA256 {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash $_.FullName).Hash }
