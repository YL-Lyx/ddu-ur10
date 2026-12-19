<#
.SYNOPSIS
  Pushes ONE reviewed DDU-UR10 .yak to ONE named Yak server. Dry run unless -Execute.

.DESCRIPTION
  Guard rails (docs/release/RELEASE.md, gates B and C):
  - one exact file, no wildcards; its SHA-256 must equal -ExpectedSha256 and its release-record.json;
  - -Source must be named explicitly: the test server (wiped nightly) or the public server;
  - a prototype (no licence files) is never pushed to the public server, and to the test server only with
    -AllowPrototypeOnTestServer;
  - the public server also needs a passing test-report.json and -GateC pointing to the signed go/no-go file;
  - the operator logs in beforehand with "yak login" in a browser and confirms the account with -AccountConfirmed.
    This script never reads, prints or stores tokens (%APPDATA%\McNeel\yak.yml).
  Sequence with -Execute: search before, push, check exit code, search after; stops at the first problem.
  Every run (dry or not) is appended to publish-log.jsonl next to the package.

.EXAMPLE
  pwsh packaging/Publish-Package.ps1 -File <...>.yak -ExpectedSha256 <hash> -Source https://test.yak.rhino3d.com
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$File,
    [Parameter(Mandatory)][string]$ExpectedSha256,
    [Parameter(Mandatory)][ValidateSet('https://test.yak.rhino3d.com', 'https://yak.rhino3d.com')][string]$Source,
    [string]$Yak,
    [string]$GateC,
    [switch]$AccountConfirmed,
    [switch]$AllowPrototypeOnTestServer,
    [switch]$Execute
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
function Fail([string]$m) { throw "Publish-Package: $m" }

if ([Management.Automation.WildcardPattern]::ContainsWildcardCharacters($File)) { Fail 'wildcards are not allowed; name one file' }
if (-not (Test-Path -LiteralPath $File -PathType Leaf)) { Fail "no such file: $File" }
$File = (Resolve-Path -LiteralPath $File).Path
$dir = Split-Path $File
$rec = Get-Content -Raw -LiteralPath (Join-Path $dir 'release-record.json') | ConvertFrom-Json
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $File).Hash.ToLowerInvariant()
if ($hash -ne $ExpectedSha256.ToLowerInvariant()) { Fail "SHA-256 $hash does not match -ExpectedSha256" }
if ($hash -ne $rec.package.sha256 -or (Split-Path $File -Leaf) -ne $rec.package.file) { Fail 'file does not match release-record.json' }
$public = $Source -eq 'https://yak.rhino3d.com'
if ($rec.prototype -and ($public -or -not $AllowPrototypeOnTestServer)) { Fail 'this is a prototype without licence files' }
$reportPath = Join-Path $dir 'test-report.json'
if (-not (Test-Path -LiteralPath $reportPath)) { Fail 'run Test-Package.ps1 first (no test-report.json)' }
$report = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json
if ($report.sha256 -ne $hash -or $report.failed -ne 0) { Fail 'test-report.json is for another file or has failures' }
if ($public) {
    if (-not $GateC -or -not (Test-Path -LiteralPath $GateC)) { Fail 'the public server needs -GateC <go/no-go file>' }
    $gate = Get-Content -Raw -LiteralPath $GateC
    if ($gate -notmatch 'Decision:\s*GO' -or $gate -notmatch [regex]::Escape($hash)) { Fail 'the Gate C file must say "Decision: GO" and list this SHA-256' }
}
if (-not $Yak) {
    $programFiles = $env:ProgramW6432; if (-not $programFiles) { $programFiles = $env:ProgramFiles }
    $Yak = Join-Path $programFiles "Rhino $($rec.rhinoMajor)\System\Yak.exe"
}
if (-not [IO.Path]::IsPathRooted($Yak) -or -not (Test-Path -LiteralPath $Yak -PathType Leaf)) { Fail "Yak.exe must be an absolute, existing path: $Yak" }
$yakVersion = (& $Yak --version 2>&1 | Select-Object -First 1).ToString().Trim()
$name = $rec.name

$log = Join-Path $dir 'publish-log.jsonl'
function Log([string]$step, [int]$exit, [string]$output) {
    [ordered]@{ utc = (Get-Date).ToUniversalTime().ToString('o'); step = $step; source = $Source; file = (Split-Path $File -Leaf);
        sha256 = $hash; yak = $yakVersion; exit = $exit; dryRun = -not $Execute; output = $output } |
        ConvertTo-Json -Compress | Add-Content -LiteralPath $log -Encoding utf8
}

$plan = @(
    @('search', @('search', '--source', $Source, '--all', '--prerelease', $name)),
    @('push', @('push', '--source', $Source, $File)),
    @('search-after', @('search', '--source', $Source, '--all', '--prerelease', $name)))
Write-Host "$(if ($Execute) { 'EXECUTING' } else { 'DRY RUN' }): $name $($rec.version) [$($rec.tag)] -> $Source"
Write-Host "  file $File"; Write-Host "  sha256 $hash"; Write-Host "  yak $Yak ($yakVersion)"
if (-not $Execute) {
    foreach ($p in $plan) { Write-Host "  would run: `"$Yak`" $($p[1] -join ' ')" }
    Log 'dry-run' 0 ''
    return
}
if (-not $AccountConfirmed) { Fail 'log in with "yak login" in a browser, check it is the intended Rhino Account, then pass -AccountConfirmed' }
foreach ($p in $plan) {
    $output = (& $Yak @($p[1]) 2>&1 | Out-String).Trim()
    $code = $LASTEXITCODE
    Log $p[0] $code $output
    Write-Host "--- $($p[0]) (exit $code)"; Write-Host $output
    if ($code -ne 0) { Fail "$($p[0]) failed (exit $code). Check the server state before any retry." }
    if ($p[0] -eq 'search-after') {
        # The search index can lag behind a successful upload.
        # A matching version can also refer to another platform.
        $versionInfo = Invoke-RestMethod -Uri "$Source/versions/$name/$($rec.version)" -TimeoutSec 30
        $listed = @($versionInfo.distributions | Where-Object { $_.filename -eq $rec.package.file })
        if ($listed.Count -ne 1) {
            Log 'distribution' 1 "Missing $($rec.package.file)"
            Fail "distribution $($rec.package.file) not listed after the push; check the server before any retry"
        }
        Log 'distribution' 0 $listed[0].filename
        Write-Host "Verified distribution: $($listed[0].filename)"
    }
}
Write-Host "Pushed. Record the listing, UTC time and hash in docs/release/RELEASE_LOG.md; verify with a clean profile (gate D)."
