param(
    # Builds the package without the Certum signature (local layout checks
    # only: Windows refuses to install an unsigned package).
    [switch]$Unsigned,
    [string]$OutputDirectory
)

# Builds src\ToolsForSteam.GamingHome into ToolsForSteam.GamingHome.msix: the
# small package that lets Windows list Tools for Steam as home app of the Xbox
# full screen experience. TFS registers it per user only when the user turns
# the integration on (Settings > General). Nothing here installs anything.

$ErrorActionPreference = "Stop"

$projectRoot = Split-Path -Parent $PSScriptRoot
$sourceRoot = Join-Path $projectRoot "src\ToolsForSteam.GamingHome"
$projectPath = Join-Path $projectRoot "src\SteamLoader.App\SteamLoader.App.csproj"
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $projectRoot "dist\portable\GamingHome"
}
$stagingRoot = Join-Path $projectRoot "dist\gaming-home-staging"
$packagePath = Join-Path $OutputDirectory "ToolsForSteam.GamingHome.msix"
$expectedPublisher = "CN=Open Source Developer Luis Antonio Garcia Roque, O=Open Source Developer, L=Alfdorf, S=Baden-W" + [char]0x00FC + "rttemberg, C=DE"

function Get-WindowsKitTool([string]$Name) {
    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    $candidate = Get-ChildItem -LiteralPath $kitsRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName "x64\$Name" } |
        Where-Object { Test-Path -LiteralPath $_ } |
        Select-Object -First 1
    if (-not $candidate) {
        throw "$Name was not found in the Windows 10/11 SDK."
    }
    return $candidate
}

# Package versions need four numeric parts; prerelease suffixes are dropped.
$projectVersion = ([xml](Get-Content -LiteralPath $projectPath)).Project.PropertyGroup.Version |
    Where-Object { $_ } |
    Select-Object -First 1
$numericVersion = ([string]$projectVersion).Trim() -replace '[-+].*$', ''
$parts = @($numericVersion.Split('.') | Where-Object { $_ -ne '' })
if ($parts.Count -lt 1 -or $parts.Count -gt 4 -or ($parts | Where-Object { $_ -notmatch '^\d+$' })) {
    throw "The app version '$projectVersion' cannot become a package version."
}
while ($parts.Count -lt 4) { $parts += "0" }
$packageVersion = $parts -join "."

$compiler = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $compiler)) {
    throw "The .NET Framework C# compiler was not found at $compiler."
}
$makeAppx = Get-WindowsKitTool "makeappx.exe"

if (Test-Path -LiteralPath $stagingRoot) {
    Remove-Item -LiteralPath $stagingRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$manifest = [System.IO.File]::ReadAllText((Join-Path $sourceRoot "AppxManifest.xml"), [System.Text.Encoding]::UTF8)
if (-not $manifest.Contains("__VERSION__")) {
    throw "AppxManifest.xml has no __VERSION__ placeholder."
}
$manifest = $manifest.Replace("__VERSION__", $packageVersion)
[xml]$manifestXml = $manifest
if ($manifestXml.Package.Identity.Publisher -cne $expectedPublisher) {
    throw "The package publisher does not match the Certum certificate subject."
}
[System.IO.File]::WriteAllText(
    (Join-Path $stagingRoot "AppxManifest.xml"),
    $manifest,
    (New-Object System.Text.UTF8Encoding($false)))
Copy-Item -LiteralPath (Join-Path $sourceRoot "CustomCapability.SCCD") -Destination $stagingRoot
Copy-Item -LiteralPath (Join-Path $sourceRoot "Assets") -Destination $stagingRoot -Recurse
Copy-Item -LiteralPath (Join-Path $sourceRoot "Public") -Destination $stagingRoot -Recurse

& $compiler /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ `
    ("/win32icon:" + (Join-Path $projectRoot "src\SteamLoader.App\AppIcon.ico")) `
    ("/out:" + (Join-Path $stagingRoot "ToolsForSteamGamingHome.exe")) `
    (Join-Path $sourceRoot "ToolsForSteamGamingHome.cs")
if ($LASTEXITCODE -ne 0) {
    throw "Compiling the Gaming Home launcher failed."
}

if (-not $Unsigned) {
    # The launcher is signed too, so Windows and antivirus see a known publisher.
    & (Join-Path $PSScriptRoot "sign-file.ps1") -Path (Join-Path $stagingRoot "ToolsForSteamGamingHome.exe") -Description "Tools for Steam Gaming Home"
    if ($LASTEXITCODE -ne 0) {
        throw "Signing the Gaming Home launcher failed."
    }
}

if (Test-Path -LiteralPath $packagePath) {
    Remove-Item -LiteralPath $packagePath -Force
}
& $makeAppx pack /o /d $stagingRoot /p $packagePath
if ($LASTEXITCODE -ne 0) {
    throw "makeappx failed to pack the Gaming Home package."
}

if (-not $Unsigned) {
    & (Join-Path $PSScriptRoot "sign-file.ps1") -Path $packagePath -Description "Tools for Steam Gaming Home"
    if ($LASTEXITCODE -ne 0) {
        throw "Signing the Gaming Home package failed."
    }
}

Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "Gaming Home package created ($packageVersion$(if ($Unsigned) { ', UNSIGNED' })):"
Write-Host "  $packagePath"
