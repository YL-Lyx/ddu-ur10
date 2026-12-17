<#
.SYNOPSIS
  Builds the DDU-UR10-ROS2 environment: a WSL distro file (Ubuntu 24.04 + ROS 2 Jazzy + MoveIt 2 + UR driver +
  rosbridge + the DDU packages) that the DDU UR10 Grasshopper plugin downloads and imports.

.DESCRIPTION
  Maintainers only; students never run this. Needs WSL 2 and internet. Steps:
    1. download Ubuntu's official 24.04 WSL image (cached) and check it against Ubuntu's SHA256SUMS
    2. import it as the temporary distro DDU-UR10-ROS2-build
    3. run provision.sh in it as root (apt: ROS 2 Jazzy etc.; colcon: ros/src)
    4. export it as DDU-UR10-ROS2-<version>.tar.gz + a .json with size and SHA-256
    5. unregister the temporary distro
  Nothing else in WSL is touched: no other distro is started, stopped or changed.

.EXAMPLE
  pwsh -File ros\distro\build.ps1 -Version 0.1.0
#>
param(
    [string]$Version = "0.1.0",
    [string]$WorkDir = "C:\dev\ddu-ur10-ros2-build",
    [string]$BaseUrl = "https://releases.ubuntu.com/noble",
    [string]$BaseImage = "ubuntu-24.04.5-wsl-amd64.wsl",
    # Start from the Ubuntu image even if an earlier, unfinished run left the temporary distro (use for releases).
    [switch]$Clean
)
$ErrorActionPreference = "Stop"
$env:WSL_UTF8 = "1"
$BuildDistro = "DDU-UR10-ROS2-build"
$Name = "DDU-UR10-ROS2"
$RosDir = Split-Path $PSScriptRoot -Parent          # the repo's ros\ folder

function Step($text) { Write-Host ""; Write-Host ("=== {0:HH:mm:ss} {1}" -f (Get-Date), $text) }
function Invoke-Wsl {
    & wsl.exe @args
    if ($LASTEXITCODE -ne 0) { throw "wsl.exe $($args -join ' ') failed with exit code $LASTEXITCODE" }
}
function ConvertTo-WslPath([string]$p) {
    $full = [IO.Path]::GetFullPath($p)
    "/mnt/" + $full.Substring(0, 1).ToLowerInvariant() + ($full.Substring(2) -replace '\\', '/')
}
function Test-Distro([string]$n) { (& wsl.exe --list --quiet) -contains $n }

$cache = Join-Path $WorkDir "cache"
$vm = Join-Path $WorkDir "vm"
$outDir = Join-Path $WorkDir "out"
New-Item -ItemType Directory -Force $cache, $outDir | Out-Null
$started = Get-Date

Step "1. Ubuntu WSL image $BaseImage"
$base = Join-Path $cache $BaseImage
$sums = Join-Path $cache "SHA256SUMS"
curl.exe -fsSL -o $sums "$BaseUrl/SHA256SUMS"
if ($LASTEXITCODE -ne 0) { throw "could not download $BaseUrl/SHA256SUMS" }
$expected = (Select-String -LiteralPath $sums -Pattern ([regex]::Escape($BaseImage) + '$')).Line.Split(' ')[0]
if (-not $expected) { throw "$BaseImage is not listed in $BaseUrl/SHA256SUMS" }
if (-not (Test-Path $base) -or (Get-FileHash $base -Algorithm SHA256).Hash -ne $expected.ToUpperInvariant()) {
    # Resumes after a dropped connection (and on a rerun of this script).
    curl.exe -fL -C - --retry 20 --retry-delay 5 --retry-all-errors -o $base "$BaseUrl/$BaseImage"
    if ($LASTEXITCODE -ne 0) { throw "download of $BaseImage failed" }
}
$baseHash = (Get-FileHash $base -Algorithm SHA256).Hash
if ($baseHash -ne $expected.ToUpperInvariant()) { throw "SHA-256 of $BaseImage does not match Ubuntu's SHA256SUMS" }
Write-Host "$BaseImage  $([math]::Round((Get-Item $base).Length / 1MB)) MB  sha256 $baseHash (matches SHA256SUMS)"

Step "2. Temporary distro $BuildDistro"
if ((Test-Distro $BuildDistro) -and -not $Clean) {
    # A run that was cut off (lost connection, WSL shut down) goes on where it stopped: apt keeps what it downloaded.
    Write-Host "$BuildDistro exists: going on with it (use -Clean to start from the Ubuntu image again)"
} else {
    if (Test-Distro $BuildDistro) { Invoke-Wsl --unregister $BuildDistro }
    if (Test-Path $vm) { Remove-Item -Recurse -Force $vm }
    Invoke-Wsl --import $BuildDistro $vm $base --version 2
}
# Ubuntu's image boots with systemd; package scripts (libc6) then fail with "Failed to connect to bus" while it
# starts. Our wsl.conf turns systemd off; the restart applies it.
$wslRos = ConvertTo-WslPath $RosDir
Invoke-Wsl -d $BuildDistro -u root --exec cp "$wslRos/distro/wsl.conf" /etc/wsl.conf
Invoke-Wsl --terminate $BuildDistro

Step "3. Provision (apt + colcon, as root)"
Invoke-Wsl -d $BuildDistro -u root --exec bash "$wslRos/distro/provision.sh" $Version $wslRos
Invoke-Wsl --terminate $BuildDistro

Step "4. Export"
$file = Join-Path $outDir "$Name-$Version.tar.gz"
if (Test-Path $file) { Remove-Item -Force $file }
Invoke-Wsl --export $BuildDistro $file --format tar.gz
$item = Get-Item $file
$hash = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
$manifest = [ordered]@{
    name = $Name
    version = $Version
    file = $item.Name
    size = $item.Length
    sha256 = $hash
    ros = "jazzy"
    base = [ordered]@{ image = $BaseImage; url = "$BaseUrl/$BaseImage"; sha256 = $baseHash.ToLowerInvariant() }
    built = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
}
$manifest | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $outDir "$Name-$Version.json")

Step "5. Remove the temporary distro"
Invoke-Wsl --unregister $BuildDistro
if (Test-Path $vm) { Remove-Item -Recurse -Force $vm }

Step ("Done in {0:N0} min: {1}  {2:N0} MB  sha256 {3}" -f ((Get-Date) - $started).TotalMinutes, $file, ($item.Length / 1MB), $hash)
