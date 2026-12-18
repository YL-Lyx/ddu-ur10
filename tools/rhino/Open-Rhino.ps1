<#
.SYNOPSIS
Starts a new Rhino 8, loads Grasshopper and opens a definition on the canvas, for a hands-on test.

.EXAMPLE
.\tools\rhino\Open-Rhino.ps1 -Gh "C:\Users\de_li\OneDrive\Desktop\DDU_UR 10\DDU_UR10_Teleop_Ginger.gh"

.EXAMPLE
.\tools\rhino\Open-Rhino.ps1 -Gh "...\DDU_UR10_ROS2_Sim.gh" -Rhino "C:\Program Files\Rhino 9\System\Rhino.exe" -Plugin "C:\dev\ddu-ur10-ros2\artifacts\plugin\Debug"

Grasshopper loads the plugin from its Assemblies:Folders setting (main's artifacts\plugin\Debug), so build main
first; -Plugin loads it from another build folder for this Rhino only (the saved setting does not change). While
this Rhino runs, it holds those files; close it before the next build.
#>
param(
    [string]$Gh = "",
    [string]$Rhino = "C:\Program Files\Rhino 8\System\Rhino.exe",
    [string]$Plugin = ""
)

$script = Join-Path $PSScriptRoot "open_gh.py"
if ($script -match ' ') { throw "The script path must not contain spaces: $script" }
$env:DDU_OPEN_GH = if ($Gh) { (Resolve-Path -LiteralPath $Gh).Path } else { "" }
$env:DDU_OPEN_GH_PLUGIN = if ($Plugin) { (Resolve-Path -LiteralPath $Plugin).Path.TrimEnd('\') } else { "" }
$p = Start-Process -FilePath $Rhino -ArgumentList "/nosplash /runscript=""_-RunPythonScript $script""" -PassThru
"Rhino started: process $($p.Id)$(if ($Gh) { ", opening $env:DDU_OPEN_GH" })"
