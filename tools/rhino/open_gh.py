#! python3
"""Loads Grasshopper in this Rhino, shows it and opens a definition, ready for a hands-on test.

Open-Rhino.ps1 starts Rhino with this script and passes the definition in the environment variable DDU_OPEN_GH.
Grasshopper loads the plugin from its usual folder (Assemblies:Folders, normally main's artifacts\\plugin\\Debug).
"""
import os

import Rhino
import Grasshopper

path = os.environ.get("DDU_OPEN_GH", "")
gh = Grasshopper.Plugin.GH_RhinoScriptInterface()
gh.LoadEditor()
gh.ShowEditor()
if not path:
    Rhino.RhinoApp.WriteLine("DDU: Grasshopper is open; no definition given.")
elif not os.path.isfile(path):
    Rhino.RhinoApp.WriteLine("DDU: definition not found: " + path)
elif gh.OpenDocument(path):
    Rhino.RhinoApp.WriteLine("DDU: opened " + path)
else:
    Rhino.RhinoApp.WriteLine("DDU: Grasshopper could not open " + path)
