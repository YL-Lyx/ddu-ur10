# Installing DDU UR10 (Rhino 8, Windows)

DDU UR10 is a Grasshopper plug-in for DDU's UR10 robot cells. It needs **Rhino 8.31 or later** on Windows and the free
**Robots** plug-in (2.x). Robots is a separate package: the Package Manager installs it for you in one of the two ways
below, but it asks you first.

## 1. Install

1. Start Rhino. Type `PackageManager` and press Enter.
2. Search for **DDU-UR10**. Select it and click **Install**.
3. Search for **Robots**. If it is not installed, select it and click **Install**.
   (If you skip this, Grasshopper offers Robots the first time you open a definition that uses it: in the
   "Unrecognized Objects" window click **Download and install**.)
4. Close Rhino completely and start it again.
5. Start Grasshopper (`Grasshopper`). The tab **DDU UR10** appears.

What to expect: one restart. Nothing else is downloaded. DDU UR10 does not connect to any robot, gripper or phone until you
switch a component to Real/Rehearse or turn the camera on.

## 2. Check that it works

- In Grasshopper, the **DDU UR10** tab lists the components. Place **UR Teleop**: its balloon names what to connect
  (a Robots Robot System) and states the Robots version it found.
- If a component says *"Robots is not installed; outputs are plain Grasshopper data"*, install Robots (step 3) and restart.
- If it says *"Robots 1.x is installed; DDU UR10 needs Robots 2.x"*, update Robots in the Package Manager and restart.

## 3. Without internet (lab PCs)

1. On a PC with internet, download both packages from the Yak website (or take them from the DDU shared drive):
   the DDU-UR10 `.yak` file and `Robots-2.4.6-rh8_21-any.yak`.
2. Copy them into one folder, e.g. `D:\rhino-packages`.
3. In Rhino: **Options → Advanced**, search `PackageManager.Sources`, append `;D:\rhino-packages` to the value.
4. Open `PackageManager`, search and install as in section 1. The folder works without internet.

## 4. Update, uninstall

- Updates appear in the Package Manager. Your station profiles (`%APPDATA%\DDU_UR10\cells`) and camera pairings
  (`%LOCALAPPDATA%\DDU_UR10`) are kept.
- Uninstall: `PackageManager` → Installed → DDU-UR10 → **Uninstall**, then restart Rhino. Robots and your own files stay.
  To remove your DDU UR10 data too, delete `%APPDATA%\DDU_UR10` and `%LOCALAPPDATA%\DDU_UR10` yourself.

## 5. Troubleshooting

| Symptom | Cause and fix |
|---|---|
| DDU-UR10 is not found in the Package Manager | Rhino older than 8.31 (Help → About), or the PC cannot reach yak.rhino3d.com (use section 3). |
| Grasshopper reports a load error for `DDU_UR10.gha` mentioning .NET Framework | Rhino runs in .NET Framework mode. Run `SetDotNetRuntime`, choose NETCore, restart Rhino. |
| The command line says *"more than one copy of DDU_UR10.gha is installed"* | A manual copy (or a developer folder) and the package are both present. Keep one: uninstall the package or remove the folder in Grasshopper → File → Special Folders → Developer Settings, then restart. |
| Windows blocks the plug-in (Smart App Control, company policy) | The files are not code-signed. Ask IT to allow `%APPDATA%\McNeel\Rhinoceros\packages\8.0\DDU-UR10`. |
| The phone cannot open the camera page | The PC's firewall blocks inbound TCP 8443. The camera component offers a rule limited to private networks (needs administrator approval). |
| Real mode says the firewall blocks the robot address | Windows Firewall blocks Rhino's outgoing connection to the robot subnet; ask IT to allow it. |

Diagnostics to send when asking for help: Rhino version (Help → About → copy), the Package Manager's installed list, the
text of the component's message balloon. Do not send station profiles, camera folders or tokens.
