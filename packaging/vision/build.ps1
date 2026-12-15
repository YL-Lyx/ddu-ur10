# Builds the optional DDU-UR10-Vision Yak package (ONNX Runtime + DirectML for the vision components).
#   pwsh packaging/vision/build.ps1            -> artifacts/packages/ddu-ur10-vision-<version>-rh8-win.yak
# Builds nothing else and publishes nothing: upload with `yak push` only when a release is agreed.
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$nuget = Join-Path $env:USERPROFILE '.nuget/packages'

dotnet build "$repo/src/DDU.UR10.Vision.Onnx/DDU.UR10.Vision.Onnx.csproj" -c Release | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
$out = Join-Path $repo 'artifacts/vision/Release'

$stage = Join-Path $repo 'artifacts/packages/vision-stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force "$stage/licenses" | Out-Null

# Runtime files only: no DirectML.Debug, no .pdb, no .lib.
foreach ($f in 'DDU.UR10.Vision.Onnx.dll', 'Microsoft.ML.OnnxRuntime.dll', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll',
               'DirectML.dll', 'System.Numerics.Tensors.dll') {
    Copy-Item (Join-Path $out $f) $stage
}
Copy-Item "$nuget/microsoft.ml.onnxruntime.directml/1.24.4/LICENSE" "$stage/licenses/onnxruntime-LICENSE.txt"
Copy-Item "$nuget/microsoft.ml.onnxruntime.directml/1.24.4/ThirdPartyNotices.txt" "$stage/licenses/onnxruntime-ThirdPartyNotices.txt"
Copy-Item "$nuget/microsoft.ai.directml/1.15.4/LICENSE.txt" "$stage/licenses/DirectML-LICENSE.txt"
Copy-Item "$nuget/microsoft.ai.directml/1.15.4/ThirdPartyNotices.txt" "$stage/licenses/DirectML-ThirdPartyNotices.txt"
Copy-Item "$nuget/system.numerics.tensors/9.0.0/LICENSE.TXT" "$stage/licenses/System.Numerics.Tensors-LICENSE.txt"
Copy-Item "$PSScriptRoot/THIRD-PARTY-NOTICES.md" $stage
Copy-Item "$repo/LICENSE" "$stage/LICENSE.txt"
Copy-Item "$PSScriptRoot/manifest.yml" $stage

$yak = 'C:/Program Files/Rhino 8/System/Yak.exe'
Push-Location $stage
try {
    & $yak build --platform win | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'yak build failed' }
    Get-ChildItem *.yak | Move-Item -Destination (Join-Path $repo 'artifacts/packages') -Force -PassThru |
        ForEach-Object { "{0}  {1:N1} MB" -f $_.FullName, ($_.Length / 1MB) }
} finally { Pop-Location }
