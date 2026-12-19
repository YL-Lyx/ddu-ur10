# Clean-machine test kit (independent user acceptance)

For QA13–QA18, QA33–QA36, QA39–QA41 and QA44. One run per Rhino major. Ask the tester's consent first; the tester uses
only `INSTALL.md` during the first attempt, with no help from a developer. Nothing is uploaded; the tester sends the
filled form and the listed files on their own.

## Machine requirements

- Physical Windows 11 x64 PC (Rhino 9 needs Windows 11; Rhino 8 test also on Windows 11), standard (non-admin) account.
- Licensed Rhino 8 (latest SR) or Rhino 9; Grasshopper 1. No Visual Studio, no .NET SDK, no developer checkout.
- For the profile variants: a user name with a space and a non-ASCII letter; Documents redirected to OneDrive; one run
  with decimal comma (e.g. German) and one with decimal point.
- Record before starting: `winver` text, Rhino Help → About (copy), the Package Manager's Installed list (screenshot).

## Operator preparation (not the tester)

1. Pick the exact package file and its SHA-256 from `release-record.json`; put it in a local folder package source
   (or on the test server once Gate B allows it).
2. Never preinstall Robots unless the run is the "Robots already installed" variant.
3. Give the tester: `INSTALL.md`, this script, the feedback form, the example definition (once R04 is cleared).

## Tester script (count every prompt, download, restart and manual step)

1. Open Rhino, run `PackageManager`, search **DDU-UR10**. *Screenshot the search result.* Install it.
2. Do whatever the guide says about Robots. Note every dialog you see (title and buttons).
3. Restart Rhino when asked. Note how many restarts you needed in total.
4. Start Grasshopper. *Screenshot the DDU UR10 tab.* Note any load warning.
5. Open the supplied example. Note any "Unrecognized Objects" window and what you clicked.
6. Manual workflow: drag the Time slider of Program Simulation from 0 to 1. The gripper must open only after the arm has
   arrived at the target (see the expected screenshots). Right-click Create Program → view the code; copy it to a text
   file. Do not send it to a robot.
7. TELEOP workflow without hardware: switch UR Teleop to Sim, press Run, move with the on-screen/recorded fixture,
   record three targets, undo one, save the file, close and reopen it, replay. *Screenshot the replay.*
8. Uninstall DDU-UR10 in the Package Manager, restart, check that Robots and your other plug-ins still load.
9. Reinstall and check that your station settings came back unchanged.

## Mac (about 20 minutes, no robot needed)

What the automatic check on GitHub cannot see, because it does not start Rhino. Any Mac with a licensed Rhino 8.31 or
later; note the processor (Apple or Intel), macOS and Rhino versions. Simulation only.

1. Install DDU-UR10, Robots and DDU-UR10-Vision as in `INSTALL.md`; restart Rhino, start Grasshopper. The tab **DDU UR10**
   is there and every icon is drawn. *Screenshot.*
2. Place UR Teleop with a Robots robot system, switch to **Sim**. Right-click → controller test window. With a DualSense
   on a data cable: every button and stick moves there; report rate about 250 per second. Pull the cable: the window says
   so at once. Plug it in again: it is back within two seconds. Repeat over Bluetooth.
3. Drive the simulated arm, record three targets, replay them in Program Simulation.
4. Place Phone Camera: the QR code appears, the phone connects, the picture runs on the component. Note every question
   macOS asks.
5. Place Detect Objects on that picture, download its model in the model window, wait for the result. Note the time per
   picture.
6. Place Agent Connector, right-click → Connect Claude Desktop. Claude shows its Install dialog; afterwards ask Claude
   what is in the Grasshopper document.
7. Close Rhino and open the saved file again.

## Feedback form

| Question | Answer |
|---|---|
| Found DDU-UR10 by searching? (yes/no, search text used) | |
| Number of prompts / downloads / restarts / manual steps | |
| Every dialog seen (title, button clicked) | |
| Anything you could not do with the guide alone | |
| Messages or errors (exact text) | |
| Time from search to working example | |
| Installed paths (Package Manager → Installed → right-click → Open folder) | |

## Privacy-safe diagnostics to attach

Rhino About text, Package Manager screenshots, component balloon texts, the copied program text. **Never** attach
`%APPDATA%\DDU_UR10`, `%LOCALAPPDATA%\DDU_UR10`, tokens, QR codes, IP addresses of real robots or recordings.

## Variants (one row each in RELEASE_ACCEPTANCE.csv)

Robots not installed · Robots already installed (2.4.6) · Robots 1.x installed · setup cancelled then retried · package
offline from a folder source, then offline restart · update from an older test version · uninstall/reinstall ·
Rhino 8 and Rhino 9 side by side · Smart App Control on · proxy / no network / denied write to Documents.
