# Builds the optional DDU-UR10-Vision Yak package for one system (ONNX Runtime and OpenCV for the vision components).
#   pwsh packaging/vision/build.ps1                  -> artifacts/packages/ddu-ur10-vision-<version>-any-win.yak
#   pwsh packaging/vision/build.ps1 -Platform mac    -> artifacts/packages/ddu-ur10-vision-<version>-any-mac.yak, also built on Windows
# Builds nothing else and publishes nothing: upload with `yak push` only when a release is agreed.
param(
    [ValidateSet('win', 'mac')][string]$Platform = 'win',
    [string]$Yak = 'C:/Program Files/Rhino 8/System/Yak.exe'
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$nuget = $(if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' })

foreach ($p in 'DDU.UR10.Vision.Onnx', 'DDU.UR10.Vision.OpenCv') {
    dotnet build "$repo/src/$p/$p.csproj" -c Release "-p:VisionPlatform=$Platform" '-p:RestoreSources=https://api.nuget.org/v3/index.json' | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "build of $p failed" }
}
$out = Join-Path $repo $(if ($Platform -eq 'mac') { 'artifacts/vision-mac/Release' } else { 'artifacts/vision/Release' })

$stage = Join-Path $repo "artifacts/packages/vision-stage-$Platform"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force "$stage/licenses" | Out-Null

<#
OpenCvSharp's library for Intel Macs was linked against Homebrew's libavif (AVIF pictures). macOS refuses to load it where
that library is missing, which is nearly every Mac. The plugin never opens AVIF pictures, so the link is made optional
("weak"): the load command becomes LC_LOAD_WEAK_DYLIB, and the 21 functions are marked as allowed to be missing.
#>
function Set-AvifOptional([string]$file) {
    $b = [IO.File]::ReadAllBytes($file)
    $u32 = { param($at) [BitConverter]::ToUInt32($b, $at) }
    if ((& $u32 0) -ne 4277009103) { throw "$file is not a 64-bit macOS library" }   # 0xFEEDFACF
    $at = 32; $links = 0; $lazyAt = 0; $lazySize = 0
    for ($i = 0; $i -lt (& $u32 16); $i++) {
        $command = & $u32 $at
        if ($command -eq 0xC) {
            $name = $at + (& $u32 ($at + 8)); $end = [Array]::IndexOf($b, [byte]0, [int]$name)
            if ([Text.Encoding]::ASCII.GetString($b, $name, $end - $name) -like '*/libavif.*') {
                [BitConverter]::GetBytes([uint32]2147483672).CopyTo($b, $at)   # LC_LOAD_WEAK_DYLIB, 0x80000018
                $links++
            }
        }
        elseif ($command -eq 2147483682) { $lazyAt = & $u32 ($at + 32); $lazySize = & $u32 ($at + 36) }   # LC_DYLD_INFO_ONLY, 0x80000022
        elseif ($command -eq 0x1D) { throw "$file is signed: changing it would break the signature" }
        $at += & $u32 ($at + 4)
    }
    $functions = 0
    foreach ($m in [regex]::Matches([Text.Encoding]::Latin1.GetString($b, $lazyAt, $lazySize), '\x40_avif')) {
        $b[$lazyAt + $m.Index] = 0x41   # BIND_OPCODE_SET_SYMBOL_TRAILING_FLAGS_IMM with BIND_SYMBOL_FLAGS_WEAK_IMPORT
        $functions++
    }
    if ($links -ne 1 -or $functions -ne 21) { throw "$file has changed ($links libavif links, $functions functions): check it again" }
    [IO.File]::WriteAllBytes($file, $b)
}

# Runtime files only: no DirectML.Debug, no .pdb, no .lib.
# Windows: OpenCV without its video module (opencv_videoio_ffmpeg is left out by the adapter's project).
$files = @('DDU.UR10.Vision.Onnx.dll', 'Microsoft.ML.OnnxRuntime.dll', 'System.Numerics.Tensors.dll', 'DDU.UR10.Vision.OpenCv.dll', 'OpenCvSharp.dll')
if ($Platform -eq 'win') { $files += 'onnxruntime.dll', 'onnxruntime_providers_shared.dll', 'DirectML.dll', 'OpenCvSharpExtern.dll' }
else { $files += foreach ($cpu in 'osx-arm64', 'osx-x64') { "$cpu/libonnxruntime.dylib", "$cpu/libOpenCvSharpExtern.dylib" } }
foreach ($f in $files) {
    New-Item -ItemType Directory -Force (Split-Path "$stage/$f") | Out-Null
    Copy-Item "$out/$f" "$stage/$f"
}
if ($Platform -eq 'mac') { Set-AvifOptional "$stage/osx-x64/libOpenCvSharpExtern.dylib" }

$onnx = $(if ($Platform -eq 'mac') { "$nuget/microsoft.ml.onnxruntime/1.23.2" } else { "$nuget/microsoft.ml.onnxruntime.directml/1.24.4" })
Copy-Item "$onnx/LICENSE" "$stage/licenses/onnxruntime-LICENSE.txt"
Copy-Item "$onnx/ThirdPartyNotices.txt" "$stage/licenses/onnxruntime-ThirdPartyNotices.txt"
if ($Platform -eq 'win') {
    Copy-Item "$nuget/microsoft.ai.directml/1.15.4/LICENSE.txt" "$stage/licenses/DirectML-LICENSE.txt"
    Copy-Item "$nuget/microsoft.ai.directml/1.15.4/ThirdPartyNotices.txt" "$stage/licenses/DirectML-ThirdPartyNotices.txt"
}
Copy-Item "$nuget/system.numerics.tensors/9.0.0/LICENSE.TXT" "$stage/licenses/System.Numerics.Tensors-LICENSE.txt"
# OpenCvSharp and OpenCV are Apache-2.0; the NuGet packages carry no licence file, so the text is kept here.
Copy-Item "$PSScriptRoot/Apache-2.0.txt" "$stage/licenses/Apache-2.0.txt"
Copy-Item "$PSScriptRoot/THIRD-PARTY-NOTICES$(if ($Platform -eq 'mac') { '-mac' }).md" "$stage/THIRD-PARTY-NOTICES.md"
Copy-Item "$repo/LICENSE" "$stage/LICENSE.txt"
Copy-Item "$PSScriptRoot/manifest.yml" $stage

Push-Location $stage
try {
    & $Yak build --platform $Platform | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'yak build failed' }
    $package = @(Get-ChildItem *.yak)
    if ($package.Count -ne 1 -or $package[0].Name -notlike "*-$Platform.yak") { throw "unexpected package: $($package.Name)" }
    $package | Move-Item -Destination (Join-Path $repo 'artifacts/packages') -Force -PassThru |
        ForEach-Object { "{0}  {1:N1} MB  sha256 {2}" -f $_.FullName, ($_.Length / 1MB), (Get-FileHash $_.FullName).Hash.ToLowerInvariant() }
} finally { Pop-Location }
