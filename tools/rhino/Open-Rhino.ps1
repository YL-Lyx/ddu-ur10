<#
.SYNOPSIS
Starts a new Rhino 8, loads Grasshopper and opens a definition on the canvas, for a hands-on test.

.EXAMPLE
.\tools\rhino\Open-Rhino.ps1 -Gh "C:\Users\de_li\OneDrive\Desktop\DDU_UR 10\DDU_UR10_Teleop_Ginger.gh"

Grasshopper loads the plugin from its Assemblies:Folders setting (main's artifacts\plugin\Debug), so build main
first. While this Rhino runs, it holds those files; close it before the next build of main.
#>
param(
    [string]$Gh = "",
    [string]$Rhino = "C:\Program Files\Rhino 8\System\Rhino.exe"
)

$script = Join-Path $PSScriptRoot "open_gh.py"
if ($script -match ' ') { throw "The script path must not contain spaces: $script" }
$env:DDU_OPEN_GH = if ($Gh) { (Resolve-Path -LiteralPath $Gh).Path } else { "" }
$p = Start-Process -FilePath $Rhino -ArgumentList "/nosplash /runscript=""_-RunPythonScript $script""" -PassThru
"Rhino started: process $($p.Id)$(if ($Gh) { ", opening $env:DDU_OPEN_GH" })"
