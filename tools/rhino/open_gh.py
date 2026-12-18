#! python3
"""Loads Grasshopper in this Rhino, shows it and opens a definition, ready for a hands-on test.

Open-Rhino.ps1 starts Rhino with this script and passes the definition in the environment variable DDU_OPEN_GH.
Grasshopper loads the plugin from its usual folder (Assemblies:Folders, normally main's artifacts\\plugin\\Debug), or,
when DDU_OPEN_GH_PLUGIN names a folder, from that folder for this Rhino only: the setting is changed in memory before
Grasshopper loads its libraries and put back right after, so the saved setting stays as it was.
"""
import os

import Rhino
import Grasshopper

path = os.environ.get("DDU_OPEN_GH", "")
plugin = os.environ.get("DDU_OPEN_GH_PLUGIN", "")
saved = None
if plugin:
    saved = Grasshopper.Instances.Settings.GetValue("Assemblies:Folders", "")
    Grasshopper.Instances.Settings.SetValue("Assemblies:Folders", plugin)
gh = Grasshopper.Plugin.GH_RhinoScriptInterface()
gh.LoadEditor()
if saved is not None:
    Grasshopper.Instances.Settings.SetValue("Assemblies:Folders", saved)
    Rhino.RhinoApp.WriteLine("DDU: plugin loaded from " + plugin + " (this Rhino only)")
gh.ShowEditor()
if not path:
    Rhino.RhinoApp.WriteLine("DDU: Grasshopper is open; no definition given.")
elif not os.path.isfile(path):
    Rhino.RhinoApp.WriteLine("DDU: definition not found: " + path)
elif gh.OpenDocument(path):
    Rhino.RhinoApp.WriteLine("DDU: opened " + path)
else:
    Rhino.RhinoApp.WriteLine("DDU: Grasshopper could not open " + path)
