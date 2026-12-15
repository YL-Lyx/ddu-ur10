#! python3
"""Opens Grasshopper with the vision worktree's build and a definition, for a hands-on look (nothing runs by itself).

Start a Rhino 8 with this script, e.g. Rhino.exe /nosplash /runscript="_-RunPythonScript <this file>", and give the
definition in DDU_OPEN_GH. Grasshopper loads the plugin from DDU_GHA_FOLDER (default: the vision worktree's build), set
in this Rhino's memory only: the shared settings file keeps its value, and the old value is put back right after loading.
"""
import os

import System
import Rhino
import Grasshopper

GHA = os.environ.get("DDU_GHA_FOLDER", r"C:\dev\ddu-ur10-vision\artifacts\plugin\Debug")
PATH = os.environ.get("DDU_OPEN_GH", "")

settings = Grasshopper.Instances.Settings
key = "Assemblies:Folders"
before = settings.GetValue(key, "")
settings.SetValue(key, GHA)
try:
    gh = Grasshopper.Plugin.GH_RhinoScriptInterface()
    gh.LoadEditor()
    gh.ShowEditor()
finally:
    settings.SetValue(key, before)
asm = Grasshopper.Instances.ComponentServer.FindAssemblyByObject(System.Guid("ab4f76a2-d950-402e-b99c-05c6fd961e1f"))
Rhino.RhinoApp.WriteLine("DDU: vision components from " + (asm.Location if asm is not None else "nowhere"))
if PATH and os.path.isfile(PATH):
    Rhino.RhinoDoc.ActiveDoc.ModelUnitSystem = Rhino.UnitSystem.Millimeters
    Rhino.RhinoApp.WriteLine("DDU: opened " + PATH if gh.OpenDocument(PATH) else "DDU: could not open " + PATH)
