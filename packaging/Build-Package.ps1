<#
.SYNOPSIS
  Builds one DDU-UR10 Yak distribution (one Rhino major, Windows or Mac) from a git commit, in an isolated staging folder.

.DESCRIPTION
  Local only: no upload, no package installation, no network access (NuGet.config has no sources).
  1. Exports the commit with git archive into a new staging folder (no stale obj/bin, no uncommitted files).
  2. Builds the plugin, the Robots adapter and the agent relay in Release against the given Rhino and Robots copies.
  3. Copies exactly the files listed in payload.json, writes manifest.yml from manifest.template.yml.
  4. Runs the host's own "yak build --platform <win|mac>" and checks the distribution tag it chose.
  5. Writes release-record.json: commit, tree, tool versions, payload and package hashes.
  Run Test-Package.ps1 on the result before anything else.

.EXAMPLE
  pwsh packaging/Build-Package.ps1 -RhinoMajor 8
  The Mac distribution holds the same assemblies, built here on Windows, without the files in "windowsOnly".

.EXAMPLE
  pwsh packaging/Build-Package.ps1 -RhinoMajor 8 -Platform mac
.EXAMPLE
  pwsh packaging/Build-Package.ps1 -RhinoMajor 9 -Commit release   # needs Rhino 9 and the .NET 10 SDK
#>
[CmdletBinding()]
param(
    [ValidateSet('8', '9')][string]$RhinoMajor = '8',
    [ValidateSet('win', 'mac')][string]$Platform = 'win',
    [string]$Commit = 'HEAD',
    [string]$RhinoSystemDir,
    [string]$GrasshopperDir,
    [string]$RobotsDir,
    [string]$TargetFramework,
    [string]$Yak,
    [string]$OutRoot,
    [switch]$AllowMissingLegal
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

function Fail([string]$message) { throw "Build-Package: $message" }
function Sha256([string]$path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant() }
function Invoke-Logged([string]$exe, [string[]]$arguments, [string]$log) {
    & $exe @arguments *>&1 | Tee-Object -FilePath $log | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "'$exe $($arguments -join ' ')' failed with exit $LASTEXITCODE; see $log" }
}

# ---------------------------------------------------------------- inputs
$repo = (& git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
if ($LASTEXITCODE -ne 0) { Fail 'not inside a git repository' }
$repo = [IO.Path]::GetFullPath($repo)
$sha = (& git -C $repo rev-parse --verify "$Commit^{commit}").Trim()
if ($LASTEXITCODE -ne 0) { Fail "unknown commit '$Commit'" }
$tree = (& git -C $repo rev-parse "$sha^{tree}").Trim()
$dirty = [bool](& git -C $repo status --porcelain --untracked-files=no)

$payloadSpec = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'payload.json') | ConvertFrom-Json
$hostSpec = $payloadSpec.hosts.$RhinoMajor
$programFiles = $env:ProgramW6432; if (-not $programFiles) { $programFiles = $env:ProgramFiles }
if (-not $RhinoSystemDir) { $RhinoSystemDir = Join-Path $programFiles "$($hostSpec.rhinoFolder)\System" }
if (-not $GrasshopperDir) { $GrasshopperDir = Join-Path $programFiles "$($hostSpec.rhinoFolder)\Plug-ins\Grasshopper" }
if (-not $Yak) { $Yak = Join-Path $RhinoSystemDir 'Yak.exe' }
if (-not $TargetFramework) { $TargetFramework = $hostSpec.defaultFramework }
foreach ($f in @((Join-Path $RhinoSystemDir 'RhinoCommon.dll'), (Join-Path $GrasshopperDir 'Grasshopper.dll'), $Yak)) {
    if (-not (Test-Path -LiteralPath $f -PathType Leaf)) { Fail "missing $f (Rhino $RhinoMajor installed? pass -RhinoSystemDir / -GrasshopperDir / -Yak)" }
}
if (-not $RobotsDir) {
    $robotsRoot = Join-Path $env:APPDATA "McNeel\Rhinoceros\packages\$($hostSpec.packagesFolder)\Robots"
    $candidate = Get-ChildItem -LiteralPath $robotsRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Robots.dll') } |
        Sort-Object { [version]($_.Name -replace '[^0-9.].*$', '') } -Descending | Select-Object -First 1
    if (-not $candidate) { Fail "Robots 2.x not found under $robotsRoot; install it from the Package Manager or pass -RobotsDir" }
    $RobotsDir = $candidate.FullName
}
if (-not (Test-Path -LiteralPath (Join-Path $RobotsDir 'Robots.gha'))) { Fail "no Robots.gha in $RobotsDir" }

$props = (& git -C $repo show "${sha}:Directory.Build.props") -join "`n"
if ($props -notmatch '<Version>([^<]+)</Version>') { Fail 'no <Version> in Directory.Build.props' }
$version = $Matches[1].Trim()
if ($version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { Fail "version '$version' is not plain SemVer (no build metadata)" }

$ghVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $GrasshopperDir 'Grasshopper.dll')).Version
$minRhino = "$($ghVersion.Major).$($ghVersion.Minor)"

if (-not $OutRoot) { $OutRoot = Join-Path $repo 'artifacts\release' }
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
$stage = Join-Path $OutRoot "$version\rh$RhinoMajor$(if ($Platform -eq 'mac') { '-mac' })\$($sha.Substring(0, 10))-$stamp"
if (Test-Path -LiteralPath $stage) { Fail "staging folder exists: $stage" }
$src = Join-Path $stage 'src'; $payload = Join-Path $stage 'payload'; $out = Join-Path $stage 'out'; $logs = Join-Path $stage 'logs'
New-Item -ItemType Directory -Force -Path $src, $payload, $out, $logs | Out-Null
Write-Host "Staging $version for Rhino $RhinoMajor ($Platform) from $sha$(if ($dirty) { ' (the working tree has uncommitted changes; they are NOT in this build)' })"

# ---------------------------------------------------------------- isolated snapshot
$zip = Join-Path $stage 'snapshot.zip'
& git -C $repo archive --format=zip -o $zip $sha
if ($LASTEXITCODE -ne 0) { Fail 'git archive failed' }
Expand-Archive -LiteralPath $zip -DestinationPath $src
Remove-Item -LiteralPath $zip

# ---------------------------------------------------------------- build
$common = @('-c', 'Release', '-nologo', '-v:minimal',
    "-p:RhinoSystemDir=$RhinoSystemDir", "-p:GrasshopperDir=$GrasshopperDir", "-p:RobotsDir=$RobotsDir",
    '-p:ContinuousIntegrationBuild=true', '-p:Deterministic=true',
    "-p:PathMap=$src=/_/")
if ($TargetFramework) { $common += "-p:TargetFramework=$TargetFramework" }
$projects = [ordered]@{
    plugin  = 'src\DDU.UR10.GH\DDU.UR10.GH.csproj'
    adapter = 'src\DDU.UR10.Robots\DDU.UR10.Robots.csproj'
    relay   = 'tools\DDU.UR10.AgentRelay\DDU.UR10.AgentRelay.csproj'
}
foreach ($p in $projects.GetEnumerator()) {
    Write-Host "  dotnet build $($p.Value)"
    Invoke-Logged 'dotnet' (@('build', (Join-Path $src $p.Value)) + $common) (Join-Path $logs "build-$($p.Key).log")
}
$built = Join-Path $src 'artifacts\plugin\Release'

# ---------------------------------------------------------------- payload (allowlist only)
$binaries = @($payloadSpec.binaries | Where-Object { $Platform -eq 'win' -or $payloadSpec.windowsOnly -notcontains $_ })
foreach ($name in $binaries) {
    $from = Join-Path $built $name
    if (-not (Test-Path -LiteralPath $from -PathType Leaf)) { Fail "build did not produce $name" }
    Copy-Item -LiteralPath $from -Destination $payload
}
$extras = Get-ChildItem -LiteralPath $built -File | Where-Object { $binaries -notcontains $_.Name } | ForEach-Object Name
$template = Get-Content -Raw -LiteralPath (Join-Path $src 'packaging\manifest.template.yml')
$manifest = ($template -split "`r?`n" | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
$manifest = $manifest.Replace('{{VERSION}}', $version).Replace('{{MIN_RHINO}}', $minRhino).TrimStart()
if ($manifest -match '\{\{') { Fail 'manifest template has an unfilled placeholder' }
[IO.File]::WriteAllText((Join-Path $payload 'manifest.yml'), $manifest, [Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $src 'packaging\icon.png') -Destination $payload
$missingLegal = @()
foreach ($name in $payloadSpec.legal) {
    $from = Join-Path $src "packaging\legal\$name"
    if (Test-Path -LiteralPath $from -PathType Leaf) { Copy-Item -LiteralPath $from -Destination $payload } else { $missingLegal += $name }
}
if ($missingLegal -and -not $AllowMissingLegal) { Fail "missing packaging\legal\$($missingLegal -join ', '): the owner must choose the licence first (or pass -AllowMissingLegal for a private prototype)" }

# ---------------------------------------------------------------- yak build
$yakVersion = (& $Yak --version 2>&1 | Select-Object -First 1).ToString().Trim()
Push-Location -LiteralPath $payload
try {
    & $Yak build --platform $Platform *>&1 | Tee-Object -FilePath (Join-Path $logs 'yak-build.log') | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "yak build failed with exit $LASTEXITCODE; see logs\yak-build.log" }
} finally { Pop-Location }
$yakFiles = @(Get-ChildItem -LiteralPath $payload -Filter '*.yak' -File)
if ($yakFiles.Count -ne 1) { Fail "expected one .yak from yak build, found $($yakFiles.Count)" }
$package = Join-Path $out $yakFiles[0].Name
Move-Item -LiteralPath $yakFiles[0].FullName -Destination $package
$pattern = '^' + [regex]::Escape($payloadSpec.name) + '-' + [regex]::Escape($version) + '-(' + $hostSpec.expectedTag + "-$Platform" + ')\.yak$'
if ($yakFiles[0].Name -notmatch $pattern) { Fail "unexpected package name or tag: $($yakFiles[0].Name) (want $pattern)" }
$tag = $Matches[1]

# ---------------------------------------------------------------- record
$files = [ordered]@{}
foreach ($f in Get-ChildItem -LiteralPath $payload -File | Sort-Object Name) { $files[$f.Name] = [ordered]@{ bytes = $f.Length; sha256 = Sha256 $f.FullName } }
# yak build rewrites manifest.yml inside the package (adds "platform: ...", reflows text): record the packaged copy.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipRead = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $entry = $zipRead.GetEntry('manifest.yml')
    $ms = [IO.MemoryStream]::new(); $s = $entry.Open(); $s.CopyTo($ms); $s.Dispose()
    $packedManifest = $ms.ToArray()
} finally { $zipRead.Dispose() }
[IO.File]::WriteAllBytes((Join-Path $out 'manifest.packaged.yml'), $packedManifest)
$files['manifest.yml'] = [ordered]@{ bytes = $packedManifest.Length; sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($packedManifest)).ToLowerInvariant(); staged = $files['manifest.yml'].sha256 }
$record = [ordered]@{
    name             = $payloadSpec.name
    version          = $version
    rhinoMajor       = [int]$RhinoMajor
    platform         = $Platform
    tag              = $tag
    minimumRhino     = $minRhino
    package          = [ordered]@{ file = (Split-Path $package -Leaf); bytes = (Get-Item -LiteralPath $package).Length; sha256 = Sha256 $package }
    commit           = $sha
    tree             = $tree
    workingTreeDirty = $dirty
    prototype        = [bool]$missingLegal
    missingLegal     = $missingLegal
    builtUtc         = (Get-Date).ToUniversalTime().ToString('o')
    tools            = [ordered]@{
        dotnetSdk    = (& dotnet --version).Trim()
        targetFramework = $(if ($TargetFramework) { $TargetFramework } else { 'project default' })
        yak          = $yakVersion
        rhinoCommon  = (Get-Item -LiteralPath (Join-Path $RhinoSystemDir 'RhinoCommon.dll')).VersionInfo.FileVersion
        grasshopper  = $ghVersion.ToString()
        robots       = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $RobotsDir 'Robots.dll')).Version.ToString()
        os           = [Environment]::OSVersion.VersionString
    }
    payload          = $files
    notShipped       = $extras
}
$recordPath = Join-Path $out 'release-record.json'
$record | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $recordPath -Encoding utf8
Write-Host "Built $package"
Write-Host "  tag $tag, sha256 $($record.package.sha256)$(if ($record.prototype) { '  [PRIVATE PROTOTYPE: licence files missing]' })"
Write-Host "  record $recordPath"
Write-Host "Next: pwsh packaging/Test-Package.ps1 -Package '$package'"
