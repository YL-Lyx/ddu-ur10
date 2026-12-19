<#
.SYNOPSIS
  Validates one DDU-UR10 .yak against payload.json and its release-record.json. Local only, read-only on the package.

.DESCRIPTION
  Checks: file name and tag, exact archive contents (allowlist, nothing host-provided, no PDBs), manifest fields,
  payload hashes against the record, the plugin assembly's references (must load without Robots), embedded web pages,
  and a privacy scan of every file (developer paths, user names, token-like text, IPv4 addresses).
  -Smoke also unpacks the package and runs the headless Grasshopper suite against the unpacked files
  (tests/DDU.UR10.GH.Smoke, built from the same repository).
  Exit code 0 only when every check passes. Writes test-report.json next to the package.

.EXAMPLE
  pwsh packaging/Test-Package.ps1 -Package artifacts/release/0.1.0/rh8/<stage>/out/DDU-UR10-0.1.0-rh8_31-win.yak -Smoke
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$Record,
    [switch]$Smoke,
    [string[]]$PrivateWords = @()
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$Package = (Resolve-Path -LiteralPath $Package).Path
if (-not $Record) { $Record = Join-Path (Split-Path $Package) 'release-record.json' }
$rec = Get-Content -Raw -LiteralPath $Record | ConvertFrom-Json
$spec = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'payload.json') | ConvertFrom-Json
$results = [Collections.Generic.List[object]]::new()
function Check([string]$id, [bool]$ok, [string]$detail) {
    $results.Add([ordered]@{ check = $id; pass = $ok; detail = $detail })
    Write-Host ("  {0}  {1}  {2}" -f $(if ($ok) { 'pass' } else { 'FAIL' }), $id, $detail)
}
function Sha256Bytes([byte[]]$b) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($b)).ToLowerInvariant() }

Write-Host "Testing $Package"
# ---------------------------------------------------------------- name, tag, hash
$leaf = Split-Path $Package -Leaf
$hostSpec = $spec.hosts.([string]$rec.rhinoMajor)
$platform = $rec.platform
$pattern = '^' + [regex]::Escape($spec.name) + '-' + [regex]::Escape($rec.version) + '-(' + $hostSpec.expectedTag + "-$platform" + ')\.yak$'
Check 'file-name' ($leaf -match $pattern) "$leaf ~ $pattern"
Check 'tag-not-any' ($leaf -notmatch '-any(-any)?\.yak$') 'one package per system: never tagged any'
$pkgHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $Package).Hash.ToLowerInvariant()
Check 'package-hash' ($pkgHash -eq $rec.package.sha256) "sha256 $pkgHash"

# ---------------------------------------------------------------- contents
$zip = [IO.Compression.ZipFile]::OpenRead($Package)
try {
    $entries = @{}
    foreach ($e in $zip.Entries) {
        if ($e.FullName.EndsWith('/')) { continue }
        $ms = [IO.MemoryStream]::new(); $s = $e.Open(); $s.CopyTo($ms); $s.Dispose()
        $entries[$e.FullName] = $ms.ToArray()
    }
} finally { $zip.Dispose() }
$expected = @($spec.binaries | Where-Object { $platform -eq 'win' -or $spec.windowsOnly -notcontains $_ }) + @($spec.metadata) + @($spec.legal | Where-Object { $rec.missingLegal -notcontains $_ })
$names = @($entries.Keys)
$unexpected = @($names | Where-Object { $expected -notcontains $_ })
$missing = @($expected | Where-Object { $names -notcontains $_ })
Check 'allowlist-exact' (-not $unexpected -and -not $missing) "unexpected [$($unexpected -join ', ')] missing [$($missing -join ', ')]"
Check 'no-subfolders' (-not ($names | Where-Object { $_ -match '[\\/]' })) 'all files at the package root'
$forbidden = @($names | Where-Object { $n = $_; $spec.neverShip | Where-Object { $n -like $_ } })
Check 'nothing-host-provided' (-not $forbidden) "forbidden [$($forbidden -join ', ')]"
$legalOk = -not $rec.prototype
Check 'licence-files' $legalOk $(if ($legalOk) { 'LICENSE.txt and THIRD-PARTY-NOTICES.txt present' } else { "PROTOTYPE ONLY: missing $($rec.missingLegal -join ', ') - never publish this file" })

$hashMismatch = @()
foreach ($n in $names) {
    $want = $rec.payload.$n.sha256
    if ($want -and (Sha256Bytes $entries[$n]) -ne $want) { $hashMismatch += $n }
}
Check 'payload-hashes' (-not $hashMismatch) "differs from staged payload: [$($hashMismatch -join ', ')]"

# ---------------------------------------------------------------- manifest
$manifest = [Text.Encoding]::UTF8.GetString($entries['manifest.yml'])
Check 'manifest-name' ($manifest -match "(?m)^name:\s*$([regex]::Escape($spec.name))\s*$") 'name'
Check 'manifest-version' ($manifest -match "(?m)^version:\s*$([regex]::Escape($rec.version))\s*$") "version $($rec.version)"
Check 'manifest-guid' ($manifest -match "guid:$($spec.assemblyId)") "guid:$($spec.assemblyId) keyword (Grasshopper package restore)"
Check 'manifest-fields' (($manifest -match '(?m)^authors:') -and ($manifest -match '(?m)^description:') -and ($manifest -match '(?m)^icon:\s*icon\.png')) 'authors, description, icon'
Check 'manifest-filled' ($manifest -notmatch '\{\{|\$version') 'no placeholders left'
Check 'manifest-min-rhino' ($manifest -match [regex]::Escape("Rhino $($rec.minimumRhino) or later")) "states Rhino $($rec.minimumRhino)+ (the tag's minimum)"

# ---------------------------------------------------------------- assemblies
function Read-Metadata([byte[]]$bytes) {
    $pe = [Reflection.PortableExecutable.PEReader]::new([Collections.Immutable.ImmutableArray]::Create[byte]($bytes))
    if (-not $pe.HasMetadata) {   # native apphost (DDU.UR10.AgentRelay.exe)
        return [pscustomobject]@{ Name = $null; Version = $null; References = @(); Resources = @(); Machine = $pe.PEHeaders.CoffHeader.Machine; Native = $true }
    }
    $md = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    $refs = foreach ($h in $md.AssemblyReferences) { $r = $md.GetAssemblyReference($h); "$($md.GetString($r.Name)) $($r.Version)" }
    $res = foreach ($h in $md.ManifestResources) { $md.GetString($md.GetManifestResource($h).Name) }
    $def = $md.GetAssemblyDefinition()
    [pscustomobject]@{ Name = $md.GetString($def.Name); Version = $def.Version; References = @($refs); Resources = @($res); Machine = $pe.PEHeaders.CoffHeader.Machine; Native = $false }
}
$gha = Read-Metadata $entries['DDU_UR10.gha']
Check 'gha-identity' ($gha.Name -eq 'DDU_UR10') "assembly $($gha.Name) $($gha.Version)"
Check 'gha-no-robots-reference' (-not ($gha.References | Where-Object { $_ -match '^Robots' })) 'DDU_UR10.gha must load when Robots is missing'
$ghRef = $gha.References | Where-Object { $_ -match '^Grasshopper ' }
Check 'gha-grasshopper-reference' ([bool]$ghRef) "$ghRef"
$adapter = Read-Metadata $entries['DDU.UR10.Robots.dll']
Check 'adapter-references-robots' ([bool]($adapter.References | Where-Object { $_ -match '^Robots ' })) (($adapter.References | Where-Object { $_ -match '^Robots' }) -join ', ')
$vision = Read-Metadata $entries['DDU.UR10.Vision.dll']
$wantRes = @($spec.embeddedResources.'DDU.UR10.Vision.dll')
Check 'vision-embedded-pages' (-not ($wantRes | Where-Object { $vision.Resources -notcontains $_ })) "resources [$($vision.Resources -join ', ')]"
foreach ($n in $names | Where-Object { $_ -match '\.(dll|gha|exe)$' }) {
    $m = Read-Metadata $entries[$n]
    $okArch = if ($m.Native) { $m.Machine -eq 'Amd64' } else { $m.Machine -in @('I386', 'Amd64') }
    Check "arch-$n" $okArch "$($m.Machine)$(if ($m.Native) { ' native apphost (x64 only: Windows on ARM runs it emulated)' } else { ' managed (AnyCPU shows as I386)' })"
}
Check 'assembly-versions' ($gha.Version.ToString(3) -eq ($rec.version -replace '-.*$', '')) "GHA $($gha.Version) vs package $($rec.version)"

# ---------------------------------------------------------------- privacy scan
$words = @('C:\Users\', 'C:\dev\', 'OneDrive', '\AppData\', 'de_li', 'Desktop\') + $PrivateWords
$hits = [Collections.Generic.List[string]]::new()
$ipHits = [Collections.Generic.HashSet[string]]::new()
foreach ($n in $names) {
    $b = $entries[$n]
    # .NET user strings are UTF-16 at any byte offset: decode at both alignments.
    $ascii = [Text.Encoding]::Latin1.GetString($b)
    $utf16a = [Text.Encoding]::Unicode.GetString($b)
    $utf16b = if ($b.Length -gt 1) { [Text.Encoding]::Unicode.GetString($b, 1, $b.Length - 1) } else { '' }
    $texts = @($ascii, $utf16a, $utf16b)
    foreach ($w in $words) { if ($texts | Where-Object { $_.Contains($w, [StringComparison]::OrdinalIgnoreCase) }) { $hits.Add("$n contains '$w'") } }
    foreach ($text in $texts) {
        foreach ($m in [regex]::Matches($text, '(?<![\d.])(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.])')) {
            # skip version numbers (0.x / 1-9.x.y.z), loopback, any, masks
            if ($m.Value -notmatch '^(0\.\d+\.\d+\.\d+|127\.0\.0\.1|255\.\d+\.\d+\.\d+|\d+\.0\.0\.0|[1-9]\.\d+\.\d+\.\d+)$') { [void]$ipHits.Add("$n : $($m.Value)") }
        }
    }
    if ($ascii -match '(?i)(api[_-]?key|secret|password)\s*[:=]\s*\S{8,}') { $hits.Add("$n has secret-like text") }
}
Check 'privacy-paths-and-names' ($hits.Count -eq 0) $(if ($hits.Count) { $hits -join '; ' } else { 'none' })
Check 'privacy-ipv4-review' $true "addresses found (owner review; real station addresses are a release decision): $(@($ipHits) -join '; ')"

# ---------------------------------------------------------------- headless load from the unpacked package
if ($Smoke) {
    $unpacked = Join-Path (Split-Path $Package) ('unpacked-' + [IO.Path]::GetFileNameWithoutExtension($leaf))
    if (Test-Path -LiteralPath $unpacked) { Remove-Item -LiteralPath $unpacked -Recurse -Force }
    [IO.Compression.ZipFile]::ExtractToDirectory($Package, $unpacked)
    $repo = (& git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
    $smokeProject = Join-Path $repo 'tests\DDU.UR10.GH.Smoke'
    foreach ($mode in @(@(), @('--', '--no-robots'))) {
        $label = if ($mode) { 'smoke-unpacked-no-robots' } else { 'smoke-unpacked-robots' }
        $log = Join-Path (Split-Path $Package) "$label.log"
        $env:DDU_UR10_PLUGIN_DIR = $unpacked
        try { & dotnet run --project $smokeProject -c Release @mode *>&1 | Tee-Object -FilePath $log | Out-Null; $code = $LASTEXITCODE }
        finally { Remove-Item Env:\DDU_UR10_PLUGIN_DIR -ErrorAction SilentlyContinue }
        $summary = (Select-String -LiteralPath $log -Pattern '^\d+ passed, \d+ failed' | Select-Object -Last 1).Line
        $folderLine = (Select-String -LiteralPath $log -Pattern '^Plugin folder: ' | Select-Object -First 1).Line
        Check $label (($code -eq 0) -and ($folderLine -like "*$unpacked")) "$summary; $folderLine; log $log"
    }
}

$failed = @($results | Where-Object { -not $_.pass })
$report = [ordered]@{ package = $leaf; sha256 = $pkgHash; testedUtc = (Get-Date).ToUniversalTime().ToString('o'); passed = $results.Count - $failed.Count; failed = $failed.Count; checks = $results }
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path (Split-Path $Package) 'test-report.json') -Encoding utf8
Write-Host "$($report.passed) passed, $($report.failed) failed"
exit $(if ($failed.Count) { 1 } else { 0 })
