# DualSense input for a Rhino/Grasshopper UR10 plugin: what breaks on other people's Windows PCs

Research date: 2026-12-14. Read-only web research; nothing was downloaded except web pages.

Legend for every claim:

- **[V]** verified against the cited source (official docs or source code).
- **[P]** partly verified: community reports, a single test, or inferred from source code that does not say it directly.
- **[U]** unverified: no source found. Treat it as a hypothesis to test on real hardware.

Plan under review: own P/Invoke raw-HID reader (SetupAPI, hid.dll, CreateFile, ReadFile) for USB and Bluetooth, with a winmm `joyGetPosEx` fallback (ids 0..15, `wMid == 0x054C`, X/Y left stick, Z/R right stick, U/V assumed L2/R2, buttons 0..14, POV for the d-pad). Data older than 0.25 s stops the arm. Dead zone 0.12, then a signed square on each axis.

---

## 0. Summary of the most important findings

1. **The winmm fallback cannot tell frozen data from a held stick.** `joyGetPosEx` keeps returning `JOYERR_NOERROR` with the last values in at least two known cases: (a) after Steam or any SDL app switches a Bluetooth DualSense into "enhanced" 0x31 reports, which "break Windows DirectInput for other applications" until the controller is power-cycled [V SDL wiki]; (b) during a Bluetooth link loss, before Windows removes the device [P]. A 0.25 s age check on winmm measures the age of the *API call*, not of the *device data*. Do not drive the robot from winmm.
2. **Three report formats must be parsed:** USB 0x01 (64 bytes), Bluetooth "simple" 0x01 (10 bytes, possibly padded to 78), Bluetooth "full" 0x31 (78 bytes with CRC32). Which one arrives on Bluetooth depends on whether *any* program has already read certain feature reports, including Steam. Reading a feature report from our own code over Bluetooth also switches the mode, one-way until power-off [V].
3. **Steam running is the most likely source of trouble on other people's PCs.** It can switch the Bluetooth report mode, turn the controller into mouse and keyboard input for Rhino through its Desktop Layout, and react to the PS button [P].
4. **A queued HID report is not a fresh report.** Windows buffers 32 input reports per handle by default [V]. A loop that reads one report every 20 ms falls behind a 250 Hz controller. Every report then looks new but is up to 128 ms old. Drain the queue on a dedicated thread and keep only the newest report.
5. **The PC is not a safe watchdog.** Sleep, closing the lid, a Rhino UI hang, or a Windows 11 timer change while Rhino is minimized can all stop or delay the command loop. Windows does not count gamepad input as user activity for sleep [V]. The UR controller must stop by itself when commands stop: use an RTDE watchdog with action "stop" [V] or the driver's command timeout.

---

## 1. DualSense HID facts

### 1.1 IDs, Edge, drivers

| Item | Finding | Source |
|---|---|---|
| VID/PID | DualSense `054C:0CE6`, DualSense Edge `054C:0DF2` [V] | Microsoft GameInput DualSense sample README: https://raw.githubusercontent.com/microsoftconnect/GameInput/main/companion/DualSense/README.md ; SDL `usb_ids.h` (USB_PRODUCT_SONY_DS5 0x0ce6, DS5_EDGE 0x0df2) |
| Other Sony PIDs to *reject* | DS4 `05C4`, DS4 v2 `09CC`, DS4 dongle `0BA0` [V]. `05C4` is also the default ID of the *virtual* DS4 made by ViGEm (see 3.2) [V] | SDL usb_ids.h via https://skia.googlesource.com/third_party/sdl/+/master/src/joystick/usb_ids.h ; ViGEmClient source https://raw.githubusercontent.com/nefarius/ViGEmClient/master/src/ViGEmClient.cpp |
| Edge report | Same input report as DualSense. Extra bits in buttons byte 2: Fn-left 0x10, Fn-right 0x20, left paddle 0x40, right paddle 0x80. SDL gives it 17 buttons [V] | SDL_hidapi_ps5.c: https://raw.githubusercontent.com/libsdl-org/SDL/main/src/joystick/hidapi/SDL_hidapi_ps5.c |
| Edge profiles | Profiles are stored in the controller and work on any PC. They can remap or **disable** buttons, change stick curves and stick dead zones, and change trigger dead zones. Fn + face button switches profile without any app [V] | Sony: https://www.playstation.com/en-gb/support/hardware/set-up-edge-pc/ |
| Driver | Windows 10 (64-bit) and 11 are supported; nothing to install. Bluetooth pairing goes through Windows settings. Haptics need USB [V]. Windows uses the in-box HID class with HidUsb (USB) and Hidbth.sys (Bluetooth) [V] | Sony: https://www.playstation.com/en-us/support/hardware/pair-dualsense-controller-bluetooth/ ; Microsoft HID transports: https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/hid-transports |

**Impact:** the PID filter must be exact. Checking only the vendor ID also accepts DS4s and virtual DS4s, which have a different report layout and possibly remapped content.
**Fix:** accept only `054C:0CE6` and `054C:0DF2`. For an Edge, show a one-line warning: "DualSense Edge detected. On-controller profiles can remap buttons and change dead zones. Use the default profile (Fn + Triangle) and check every button in the test panel before arming."

### 1.2 USB input report 0x01 (64 bytes, byte 0 = report ID)

Sources: Linux `hid-playstation.c` (struct `dualsense_input_report`, 63 bytes after the ID) https://raw.githubusercontent.com/torvalds/linux/master/drivers/hid/hid-playstation.c ; SDL `PS5StatePacketCommon_t` (same offsets, counted without the ID); Chrome team's DualSense explorer https://raw.githubusercontent.com/nondebug/dualsense/main/dualsense-explorer.html . All [V] unless marked.

| Byte | Content |
|---|---|
| 0 | `0x01` |
| 1, 2 | Left stick X, Y. 0..255, **centre 128**, X 0 = left, Y 0 = **up** |
| 3, 4 | Right stick X, Y (same convention) |
| 5, 6 | L2, R2 analog, 0 = released |
| 7 | Counter ("seq_number" in Linux, `ucCounter` in SDL). Neither Linux nor SDL uses it. Whether it increments every report is [U] |
| 8 | Bits 0-3: hat, 0 = N, 1 = NE, ... 7 = NW, **8 or more = centred** (Linux maps any value of 8 or more to centre). Bit 4 Square, 5 Cross, 6 Circle, 7 Triangle |
| 9 | Bit 0 L1, 1 R1, 2 L2 digital, 3 R2 digital, 4 Create, 5 Options, 6 L3, 7 R3 |
| 10 | Bit 0 PS, 1 touchpad click, 2 mic button. Edge: bits 4-7 as in 1.1 |
| 11 | Fourth button byte (unused on DualSense) |
| 12-15 | SDL: 32-bit little-endian "packet sequence"/timestamp. Linux: reserved. SDL uses it to detect a frozen stream from the wireless dongle: "The report timestamp doesn't change when the controller isn't connected" [V] |
| 16-21 / 22-27 | Gyro / accelerometer, int16 LE |
| 28-31 | Sensor timestamp, uint32 LE, **0.33 µs units**, wraps (Linux handles the wrap) [V] |
| 33-40 | Two touch points |
| 53 | Status: low nibble battery (× 10 %), high nibble charging state [V Linux] |
| 54 | SDL: "0x08 = USB, 0x01 = headphone" [V SDL comment] |

USB input reports carry no CRC that anyone checks: Linux and SDL verify a CRC only on Bluetooth 0x31 [V]. The explorer's comment that bytes 59-62 may hold a CRC is [U].

### 1.3 Bluetooth: simple 0x01 and full 0x31

| | Simple 0x01 | Full 0x31 |
|---|---|---|
| Length | 10 bytes with ID. SDL also accepts **78** for report ID 0x01 (`if (size == 10 \|\| size == 78)`), so Windows probably pads it to the collection's maximum input length [P] | 78 bytes [V] |
| Layout | 1-4 sticks, 5 hat + face buttons (like USB byte 8), 6 like USB byte 9, 7 bit 0 PS, bit 1 touchpad, 8 L2, 9 R2 [V SDL, explorer]. SDL calls byte 7 "ButtonsHatAndCounter"; that the counter sits in its upper bits is [U] | Byte 1 is an extra header byte (dsremap saw 0x51); Linux starts the common struct at `data[2]`. So **USB byte n = BT byte n+1** for bytes 1..63 [V] |
| Missing | No mic button, battery, sensors or timestamp. The explorer sets mute and battery to "N/A" [V] | Has everything USB has |
| Integrity | None | CRC32 in bytes 74-77 (LE), computed over the seed byte `0xA1` followed by bytes 0..73. Linux rejects the report if it fails (`-EILSEQ`); SDL checks it too [V] |

**How the controller switches from simple to full (one-way until power-off):**
- Reading a feature report: 0x09 (serial/BT address) or 0x20 (firmware info) per SDL ("This will also enable enhanced reports over Bluetooth"); 0x20 per dsremap (https://dsremap.readthedocs.io/en/latest/reverse.html); 0x05 (calibration) per the Chrome DualSense explorer ("Reading feature report 0x05 causes it to start sending input report 0x31") [V]. Treat **any** feature-report GET over Bluetooth as a switch.
- Sending any Bluetooth 0x31 output report, even an invalid one: SDL "can't even send an invalid effects packet, or it will put the controller in enhanced mode" [V].
- SDL: "enhanced mode is a one-way ticket". SDL wiki: enhanced reports "break Windows DirectInput for other applications that don't use SDL. Once enhanced reports are enabled, they can't be disabled on PlayStation controllers without power cycling the controller." The SDL3 default is "1", enabled [V] https://wiki.libsdl.org/SDL3/SDL_HINT_JOYSTICK_ENHANCED_REPORTS .

**CRC rules** [V Linux defines, SDL]: input 0x31 uses seed 0xA1 (check it); output over Bluetooth uses seed 0xA2 (required); feature reports over Bluetooth use seed 0xA3. USB: no CRC needed.

**Telling USB from Bluetooth:** the DualSense explorer separates them by maximum input report size (504 bits = 63 bytes on USB, 616 bits = 77 bytes on Bluetooth) [V]. On Windows this should be `HIDP_CAPS.InputReportByteLength` 64 vs 78 [P]. A second check: Bluetooth Classic HID device IDs start with `BTHENUM\{service GUID}` [V] https://learn.microsoft.com/en-us/windows-hardware/drivers/bluetooth/installing-a-bluetooth-device . Use both.

### 1.4 Report rates

- USB: 250 Hz (Gamepadla measured 250 Hz on Windows 11, firmware 0630; SDL comment "Standard DualSense sensor update rate is 250 Hz over USB"). Edge over USB: 1000 Hz (SDL) [V]. https://gamepadla.com/sony-dualsense.html
- Bluetooth: Gamepadla measured 798.72 Hz, with lower average latency than standard USB (5.96 ms vs 11.27 ms for buttons). That is one test rig, probably in full mode [P]. The rate in simple mode is [U].
- Whether the controller streams continuously while nothing moves: SDL declares a Bluetooth controller in simple mode *disconnected* after 500 ms without packets (`BLUETOOTH_DISCONNECT_TIMEOUT_MS 500`), which only makes sense if it streams continuously [P]. **Verify on hardware**: log report intervals with the sticks untouched over USB, BT simple and BT full. If simple mode only sends on change, the 0.25 s timeout will stop the arm every time the user holds still.

**Impact on the plan:** the 0.25 s timeout is reasonable for USB and full mode (60+ reports). SDL itself uses 500 ms for Bluetooth, so expect occasional nuisance stops on poor Bluetooth adapters. That is acceptable if recovery requires a re-arm (see 7).

---

## 2. Opening and reading the device

| # | Finding | Source | Impact | Fix |
|---|---|---|---|---|
| 2.1 | Windows opens game-controller collections (usage 0x04/0x05) **shared**, and mouse and keyboard **exclusive** [V] | https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/top-level-collections-opened-by-windows-for-system-use | No admin and no special driver needed to read | `CreateFile(path, GENERIC_READ, FILE_SHARE_READ \| FILE_SHARE_WRITE, OPEN_EXISTING, FILE_FLAG_OVERLAPPED)`. Request GENERIC_WRITE only if you send output reports (not needed) |
| 2.2 | If another process opened the device with share mode 0, `CreateFile` with read access fails with `ERROR_SHARING_VIOLATION`. Access 0 still lets you query attributes [V] | https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew | DS4Windows "exclusive mode" makes the device unreadable for us | Enumerate with access 0 (as hidapi does) to read VID/PID/caps. Then open for read; if error 32: "The controller is locked by another program (DS4Windows, DSX or similar). Close it or turn off its exclusive/hide mode." |
| 2.3 | hidapi (used by SDL and Steam) opens with `FILE_SHARE_READ\|FILE_SHARE_WRITE` and `FILE_FLAG_OVERLAPPED`, sizes reads by `InputReportByteLength` and sets 64 input buffers [V] | https://raw.githubusercontent.com/libusb/hidapi/master/windows/hid.c | Steam and SDL apps coexist with us [P: Steam's own code is closed] | Use the same pattern |
| 2.4 | The HID class ring buffer holds **32 reports by default** (min 2, max 512) [V] | https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_setnuminputbuffers | Reading one report per 20 ms tick at 250 Hz falls behind. You then read reports up to 32 × 4 ms = 128 ms old, and they still look fresh | Dedicated reader thread that loops on ReadFile and stores only the newest valid report with a `Stopwatch` timestamp. Optionally `HidD_SetNumInputBuffers(h, 4..8)` |
| 2.5 | Do not poll with `HidD_GetInputReport`: "reports can be lost" and "some devices ... become unresponsive" [V] | https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/obtaining-hid-reports | | ReadFile only |
| 2.6 | The read buffer must be at least `InputReportByteLength` [V] (stated for kernel IRP reads; hidapi does the same in user mode) | same page; hidapi | Too small a buffer makes ReadFile fail | Allocate `caps.InputReportByteLength` and pin it (GCHandle or native memory) for the whole overlapped read. A GC move during a pending read corrupts memory [U: general .NET interop rule] |
| 2.7 | Unplug: hidapi checks only for `ERROR_IO_PENDING` and treats every other ReadFile/GetOverlappedResult failure as an error [V]. The error code on removal is usually `ERROR_DEVICE_NOT_CONNECTED` (1167) [U] | hidapi hid.c | Don't rely on one error code | Any read failure means stop motion, close the handle and re-enumerate. Wait with a timeout (e.g. 50 ms) and `CancelIoEx` on shutdown so Rhino can exit |
| 2.8 | Arrival/removal: `CM_Register_Notification` (Windows 8+, callback, no window needed). It does **not** report devices already present: register first, then call `CM_Get_Device_Interface_List`. Register a handle notification too, and on `DEVICEQUERYREMOVE` close the handle, "otherwise your open handle prevents the query remove ... from succeeding". Unregister only from a deferred routine. Handle events quickly [V] | https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_register_notification ; https://learn.microsoft.com/en-us/windows-hardware/drivers/install/registering-for-notification-of-device-interface-arrival-and-device-removal | `RegisterDeviceNotification` needs an HWND; CM works from a plugin | Use the HID interface GUID with CM callbacks; marshal work to your own thread |
| 2.9 | A PnP removal event is **not** a safety signal for Bluetooth. The HID device can stay present for seconds after the radio link is gone (link supervision timeout; a Linux maintainer discusses a controller that took about 10 s to disconnect) [P]. SDL uses its own 500 ms "no packets" rule [V] | https://lore.kernel.org/all/CABBYNZ+VfyOeWjfdE64bVQM0eAJE789NRBjy+wgKa_Dka2ZZJg@mail.gmail.com/ ; SDL source | During that time a blocking read just does not complete | The report-age watchdog (0.25 s) is the safety signal; PnP events are only for UI |
| 2.10 | Several DualSenses, or one seen twice: SDL prefers the USB instance of a controller and ignores its Bluetooth instance while USB is present ("Prefer the USB device over the Bluetooth device") [V] | SDL source | Two candidates may be the same physical pad, or a different person's pad | Bind to one device path per session. If more than one DualSense is present, ask the user to pick (show transport and battery). Never switch to another controller automatically; require stop and re-arm |
| 2.11 | Reading feature 0x09 gives the Bluetooth address, but over Bluetooth that read switches the mode (1.3) [V] | SDL | Do not use feature reports for identity over Bluetooth | Over USB, feature reads are harmless. Over Bluetooth, identify by device path/instance ID only |

---

## 3. Interference from other software

### 3.1 Steam (PlayStation Controller Support / Steam Input)

| Effect | Evidence | Impact | Detect from code | Message / fix |
|---|---|---|---|---|
| Steam with PlayStation support enabled switches a Bluetooth DualSense to full 0x31 reports (that Steam shares SDL's HIDAPI code is [U]; the behaviour matches SDL's). Users report that over Bluetooth the controller stops working in other (DirectInput) programs while Steam runs. One reporter cites a Steam settings note: after opting out, a Bluetooth controller must be power-cycled [P] | Steam Client Beta threads 2020-2022: https://steamcommunity.com/groups/SteamClientBeta/discussions/0/2985287984602377529 ; https://steamcommunity.com/groups/SteamClientBeta/discussions/0/3409804429012214734 ; SDL wiki (mechanism) [V] | Raw HID: must parse 0x31. winmm: frozen or dead | Bluetooth device sends 0x31 although we never requested it; `Process.GetProcessesByName("steam")` | "Steam has switched the controller to its extended Bluetooth mode. Raw input still works; the fallback reader does not. To reset: close Steam, hold PS for 10 s to turn the controller off, turn it on again." |
| **Desktop Layout:** while Steam runs and no Steam game is focused, Steam can turn controller input into mouse and keyboard events (right stick moves the cursor, etc.). Fix reported by users: Settings > Controller > Desktop Layout > disable Steam Input, or choose a template without mouse bindings [P] | https://steamcommunity.com/discussions/forum/1/4202490864584443349 (2024-25); Steamworks: "The Desktop Configuration is your input bindings for navigating the Desktop with a controller" [V] https://partner.steamgames.com/doc/features/steam_controller/getting_started_for_players | **Hazard:** while the user drives the robot, Rhino receives synthetic mouse and key events (cursor moves, clicks, Enter/Escape-like keys can start or cancel Rhino commands) | steam.exe running + controller connected. Optional check: `GetLastInputInfo` changing while only the pad is used [U] | Block arming while Steam runs, or require a confirmation: "Steam is running. Its Desktop Layout can send mouse/keyboard input to Rhino while you use the controller. Close Steam, or in Steam > Settings > Controller set the Desktop Layout to 'Disable Steam Input'." |
| PS (Guide) button: Steam guide chords ("the only way you can set bindings for the Guide button") and, per users, opening Steam/Big Picture/overlay [V chords; P focus stealing] | Steamworks page above; Steam forum threads | Focus moves away from Rhino (our raw read is not affected), user confusion | n/a | Do not use PS for any command. Optionally treat it as "stop motion" (harmless if Steam also reacts) |
| Steam writes lightbar/player LEDs [P] | https://steamcommunity.com/discussions/forum/1/601903308219659567 | Lightbar cannot be a reliable "armed" indicator | n/a | Do not use the lightbar for safety state |
| Laggy/missed Bluetooth input with Steam running; in one case the real cause was a bad dongle [P] | https://steamcommunity.com/discussions/forum/1/601905389490979709 (May 2025) | Nuisance stops | report-interval statistics | Recommend USB for robot work |
| Steam can turn off idle Bluetooth controllers [P] | https://steamcommunity.com/groups/SteamClientBeta/discussions/0/5440953210424500963 | Disconnect during pauses | disconnect while idle | Handled by watchdog + re-arm |

### 3.2 DS4Windows, DSX (DualSenseX), HidHide, ViGEm

| Effect | Evidence | Impact | Detect | Message |
|---|---|---|---|---|
| HidHide is a filter driver that denies chosen HID devices to every app not on its allow list. Apps are allow-listed by exe path; Windows' joy.cpl then shows no controller; devices must be reconnected after a change [V] | https://docs.nefarius.at/projects/HidHide/Simple-Setup-Guide/ ; https://github.com/nefarius/HidHide | Rhino.exe is not on the list, so the controller is invisible to us (mechanism: enumeration hidden vs open denied is [U]) | Control device `\\.\HidHide` (CreateFile, access 0) or interface `{0C320FF7-BD9B-42B6-BDAF-49FEB9C91649}` present [V DEVELOPER.md]; DualSense devnode in PnP but no openable HID interface | "HidHide is hiding the controller. Open the HidHide Configuration Client, add C:\Program Files\Rhino 8\System\Rhino.exe under Applications (or untick the controller under Devices), then reconnect the controller." |
| DS4Windows "Hide DS4 Controller" (exclusive mode) must be the first to open the device; it can leave the controller *disabled* in Device Manager after a failed attempt [P] | DS4Windows troubleshooting: https://kanuan.github.io/DS4WSite/troubleshooting/ds4w-controller-detection/ ; DS4Windows wiki via search snippet (page now 404) | Sharing violation (2.2), or a disabled device | Error 32 on open; devnode with a problem code (`CM_Get_DevNode_Status`); process `DS4Windows` | "DS4Windows (or a similar tool) holds the controller exclusively or has disabled it. Close it, re-enable the controller in Device Manager, reconnect." |
| DS4Windows and DSX create **virtual** pads with ViGEmBus: Xbox 360 `045E:028E`, DS4 `054C:05C4` (ViGEmClient defaults) [V]. ViGEmBus "HAS BEEN RETIRED" [V]. DSX needs ViGEmBus; HidHide optional [P] | ViGEmClient source; https://cdn.jsdelivr.net/gh/nefarius/vigembus@master/README.md ; https://github.com/Paliverse/DualSenseX | The virtual DS4 passes the winmm `wMid == 0x054C` test. Its content is the tool's *remapped* output (custom curves, macros, turbo) | Sony VID with PID ≠ 0CE6/0DF2; processes `DS4Windows`, `DSX` | Reject. "A virtual controller from DS4Windows/DSX was found and ignored. Use the real DualSense." |
| Double input: physical pad plus virtual pad both visible [V] | DS4Windows docs (HidHide section) | Two candidates | as above | as above |

### 3.3 Xbox Game Bar, Sony apps, Remote Play

| Item | Evidence | Impact / fix |
|---|---|---|
| Xbox Game Bar's "open with controller button" is described for the Xbox button; no source says the PS button triggers it [U]. Game Bar and NVIDIA services were named as programs that hold controller handles open (which blocks DS4Windows exclusive mode) [P, DS4Windows wiki via search snippet] | https://gizmodo.com/windows-xbox-game-bar-gains-more-utility-controller-su-1848891290 | Shared handles do not hurt us. No action; mention Win+G in docs only |
| Sony "PlayStation Accessories" app (former PC firmware updater): firmware updates over USB **or Bluetooth**, Edge profile editing. Sony: do not disconnect during an update, update one controller at a time [V] | https://www.playstation.com/en-gb/support/hardware/set-up-edge-pc/ ; https://www.windowscentral.com/gaming/pc-gaming/playstations-accessories-app-lets-players-customize-their-dualsense-edge-controllers-on-windows-pc-heres-what-you-need-to-know | Whether it holds the device open, and its process name, are [U]. Rule: never update firmware while connected to the robot. During an update the device re-enumerates, so the watchdog stops the arm |
| PS Remote Play for Windows: no source on exclusive access [U] | — | Detect its process [U name], warn "Close PS Remote Play" |

---

## 4. Windows and OS issues

| # | Finding | Source | Impact | Fix |
|---|---|---|---|---|
| 4.1 | USB selective suspend is **disabled by default for HID** and only enabled by the device's MS OS descriptor or a vendor INF [V] | https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/selective-suspend-for-hid-over-usb-devices | Low risk for USB DualSense (whether Sony's descriptor opts in is [U]) | No action; the watchdog covers it |
| 4.2 | Sleep and display-off: Windows "automatically detects ... local keyboard or mouse input"; gamepad input is not listed. `ES_SYSTEM_REQUIRED \| ES_CONTINUOUS` blocks idle sleep, but the API "cannot be used to prevent the user from putting the computer to sleep" (lid, power button) [V]. A forum post states raw HID/joystick input does not reset the idle timer [P] | https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-setthreadexecutionstate ; https://forums.unrealengine.com/t/solved-epic-games-launcher-blocks-display-sleep-cause-is-a-hid-game-controller-with-a-pegged-axis/2778196 | A long gamepad-only session can hit sleep or lock; the command stream then stops abruptly | Call `SetThreadExecutionState(ES_CONTINUOUS\|ES_SYSTEM_REQUIRED\|ES_DISPLAY_REQUIRED)` while connected to the robot; clear it on disconnect. The robot-side watchdog (7.4) handles lid and power button |
| 4.3 | Bluetooth quality: cheap or integrated adapters, many devices on one adapter, 2.4 GHz Wi-Fi, and USB 3 port noise cause latency; disable the adapter's power saving; a dedicated adapter is better. The controller sends more data once DS4Windows/Steam take over [P] | https://circumspector.github.io/DS4WDocs/troubleshooting/input-delay-bt ; Dell KB on Bluetooth power saving https://www.dell.com/support/kbdoc/en-us/000122996/bluetooth-mouse-losing-connection-or-connectivity-issue | Nuisance stops, jitter | Recommend USB for robot work. Show the measured report rate and the maximum gap in the UI |
| 4.4 | Intel vs Realtek: no authoritative comparison found [U]. One user fixed laggy DualSense input by replacing a specific BT 5.3 dongle with an older 4.0 dongle [P] | Steam thread in 3.1 | — | Same as 4.3 |
| 4.5 | Pairing: player indicator off, hold Create + PS until the light bar blinks, select it in Windows Bluetooth settings; "If a USB cable is connected to the controller, disconnect it" first [V] | Sony page in 1.1 | Users pair while plugged in and fail | Put these three steps in the plugin's help text |
| 4.6 | Remote Desktop: game controllers are not in the list of high-level redirected classes. They can only be redirected by opaque USB redirection (`usbdevicestoredirect`), which makes the device unusable locally, works in one session only, and needs drivers in the remote session. "Redirecting the bluetooth driver stack isn't supported." [V]. `FILE_FLAG_SESSION_AWARE` notes RemoteFX-redirected devices are per-session [V]. Rhino 8 lists "Remote Desktop" and VMware/Parallels as **unsupported configurations** [V] | https://learn.microsoft.com/en-us/azure/virtual-desktop/redirection-remote-desktop-protocol ; CreateFile doc; https://www.rhino3d.com/8/system-requirements | A pad on the user's laptop is not visible to Rhino on a remote robot PC; a USB-redirected pad drops out when the RDP link stalls | Refuse to arm in a remote session (`GetSystemMetrics(SM_REMOTESESSION)`, standard Win32, doc not re-checked [U]): "Robot teleoperation is not supported over Remote Desktop. Plug the controller into the PC that runs Rhino." |
| 4.7 | VMs: unsupported by Rhino 8 (above) [V]. With USB pass-through the device leaves the host [P general] | as above | — | Same refusal if a hypervisor is detected (optional) |
| 4.8 | Windows on ARM: Rhino 8 needs "64-bit Intel or AMD processor (Not ARM)" [V]. Rhino 9 reportedly runs on ARM with Direct3D; its default runtime is .NET 10 [P forum; V runtime] | Rhino requirements; https://developer.rhino3d.com/guides/rhinocommon/moving-to-dotnet-core/ | P/Invoke struct sizes matter if Rhino 9 ARM64 or a 32-bit host appears (e.g. `SP_DEVICE_INTERFACE_DETAIL_DATA.cbSize` = 8 on 64-bit) [U] | Build AnyCPU (McNeel advice [V]), compute cbSize from `IntPtr.Size`, test on x64 at least |
| 4.9 | Runtimes: Rhino 8 shipped on .NET 7, defaults to .NET 8 from 8.20, can fall back to .NET Framework (`/netfx`, `SetDotNetRuntime`); Rhino 9 uses .NET 10, Framework deprecated. McNeel recommends multi-targeting `net48` + `net8.0` for Rhino 8 [V] | same | `Marshal`/`SafeHandle` code must behave identically on both | Multi-target and test both runtimes |
| 4.10 | Windows 10 support ended 14 Oct 2025 [V] | https://support.microsoft.com/en-us/windows/windows-10-support-ends-on-october-14-2025-2ca8b313-1946-43d3-b55c-2b95b107f281 | Many lab PCs still run it; no Windows 11 timer/QoS behaviour there (5.2, 5.3) | Test on both |
| 4.11 | Non-admin users: shared game-controller access (2.1) and hidapi/SDL/Steam all run unelevated [V shared; P ACLs]. The HidHide config client runs without elevation [P, GitHub README]. Re-enabling a device or changing power settings needs admin | — | Plugin needs no admin | Messages must say when an admin is needed |

---

## 5. Background, focus and timing

| # | Finding | Source | Impact | Fix |
|---|---|---|---|---|
| 5.1 | Raw HID ReadFile involves no window, so focus does not matter. No Microsoft page states this; it matches SDL, Steam and DS4Windows reading in the background [U/P] | — | Good: Rhino may be in the background or minimized | Test once: minimize Rhino and drive |
| 5.2 | winmm `joyGetPosEx`: no documented focus rule [U]. A Q&A user traced the Game Controllers panel to DirectInput [P] | https://learn.microsoft.com/en-us/windows/win32/api/joystickapi/nf-joystickapi-joygetposex ; https://learn.microsoft.com/en-us/answers/questions/1688503/ | Unknown | Moot if winmm is not used for motion (8) |
| 5.3 | Windows.Gaming.Input: "A Windows application must have focus to receive input from a controller." [V] GameInput: "By default, GameInput will not provide background input"; v4 replaced the focus policy with `EnableBackgroundInput` [V]. Raw Input `WM_INPUT` follows focus unless `RIDEV_INPUTSINK` + hwnd [V] | https://learn.microsoft.com/en-us/uwp/api/windows.gaming.input ; https://learn.microsoft.com/en-us/gaming/gdk/docs/reference/input/gameinput/deprecated/enums/gameinputfocuspolicy ; https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-rawinputdevice | Do not switch to WGI/GameInput for this plugin | Keep raw HID |
| 5.4 | `timeBeginPeriod` is per-process since Windows 10 2004. On Windows 11, "if a window-owning process becomes fully occluded, minimized, or otherwise invisible or inaudible ... Windows does not guarantee a higher resolution than the default" [V] | https://learn.microsoft.com/en-us/windows/win32/api/timeapi/nf-timeapi-timebeginperiod | Rhino owns windows. If Rhino is minimized or covered, a `Thread.Sleep(20)` / timer-driven 50 Hz loop can fall to the default tick (commonly ~15.6 ms, value [U]) and alternate 15/31 ms | (a) Pace the input side by ReadFile completions (250+ Hz). (b) For the robot command loop use `CreateWaitableTimerExW(..., CREATE_WAITABLE_TIMER_HIGH_RESOLUTION)` ("time-critical situations", Windows 10 1803+) [V]. Whether it is exempt from the Windows 11 rule is [U]. (c) Documented opt-out: `ProcessPowerThrottling` with ControlMask `PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION`, StateMask 0 = "Always honor Timer Resolution Requests" [V] (affects the whole Rhino process; acceptable). (d) Measure every period with `Stopwatch`; if a period exceeds e.g. 40 ms, send zero velocity and log it |
| 5.5 | QoS: a minimized or fully covered window → Low QoS (on battery: efficient cores, lowest frequency). Windows 11 adds EcoQoS. Since 2025 a foreground app can drop to Medium QoS after user inactivity (battery only). A thread can be tagged HighQoS with `SetThreadInformation(ThreadPowerThrottling)` [V] | https://learn.microsoft.com/en-us/windows/win32/procthread/quality-of-service ; https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-setprocessinformation | Gamepad-only use counts as "inactive" to Windows (4.2): laptop on battery + Rhino minimized = slowest scheduling | On the reader and command threads: `SetThreadInformation(ThreadPowerThrottling, ControlMask=EXECUTION_SPEED, StateMask=0)`, priority AboveNormal or Highest (not TimeCritical). Advise mains power |
| 5.6 | Grasshopper solutions can only start on the UI thread; GH Timer timing is not guaranteed [P forum] | https://discourse.mcneel.com/t/more-info-about-timer-component/66114 ; https://developer.rhino3d.com/guides/scripting/advanced-async/ | Modal dialogs, long solves or a file save freeze the UI thread for seconds | The input → safety → robot-command loop runs on its own threads. GH only shows state and changes settings |

---

## 6. Hardware variation

| # | Finding | Source | Impact | Fix |
|---|---|---|---|---|
| 6.1 | Firmware: Linux has version-dependent *output* only ("Feature version 2.21 introduced new vibration method"); no version-dependent input parsing in Linux or SDL [V/P]. Microsoft's DualSense sample warns "Raw HID report behavior is device- and firmware-specific" [V] | Linux source; GameInput README | Input layout looks stable; small risk on future firmware | Validate strictly (7.3) and refuse unknown sizes. Log the firmware (feature 0x20, **USB only**) |
| 6.2 | Stick drift: DualSense drift was the subject of a US class action (2021) [V]. Edge profiles can change stick dead zones and curves [V] | https://www.pcgamer.com/sony-lawsuit-dualsense-drift-playstation-5-controller ; Sony Edge page | A worn stick can rest beyond 0.12; an Edge profile can make the pad's own dead zone large or zero | At connect and before each arm, sample 0.5 s of rest values. Refuse arming if any stick axis rests beyond ±0.2 or a trigger beyond 0.1, with the message "Stick not centred (drift or held). Release all sticks and triggers." Rescale after the dead zone, `(|x|-dz)/(1-dz)`, to avoid a jump |
| 6.3 | Licensed third-party PS5 pads: SDL detects them with capabilities feature report 0x03 and uses an "alternate" report layout (`size == 48 && data[2] == 0x28`) [V]. Suspected counterfeit pads fail feature reports [P] | SDL source; https://bbs.archlinux.org/viewtopic.php?id=262451 | A clone with the Sony VID/PID can send odd data or lack sensors/timestamps | Whitelist exact VID/PID and sizes; if the 0.33 µs timestamp does not advance, refuse: "This controller does not behave like a Sony DualSense and is not supported for robot control." |
| 6.4 | Charge-only USB-C cables: the pad charges but Windows never sees it [P, community]. If the pad is paired, it keeps running over Bluetooth while "plugged in" [P] | https://steamcommunity.com/discussions/forum/1/4334229775340134403 | User believes they are wired and gets Bluetooth behaviour | Always show "USB" or "Bluetooth" next to the live state. Message when nothing is found: "No DualSense found. If the light bar is on while plugged in, the cable may be charge-only; use a data cable." |
| 6.5 | Battery and charging are in USB/0x31 byte status0 (×10 %); not in BT simple [V Linux] | Linux source | Bluetooth pad dying mid-move | Warn below 20 %. Show "unknown" in simple mode |
| 6.6 | Sticks are 8-bit, centre 128, so full scale is not symmetric (−128..+127) [V Linux range 0-255, centre 128] | Linux source | Tiny asymmetry | Normalise `(v-128)/127.0`, clamp to [-1, 1] |

---

## 7. Safety patterns from teleop projects, applied here

| # | Pattern | Source | Apply as |
|---|---|---|---|
| 7.1 | Dead-man: `teleop_twist_joy` has `enable_button` / `require_enable_button`. On release it sends one zero command: "When enable button is released, immediately send a single no-motion command in order to stop the robot." [V] | https://raw.githubusercontent.com/ros2/teleop_twist_joy/rolling/src/teleop_twist_joy.cpp | Motion only while a **digital** button is held (L1 or R1; not an analog trigger that can rest above 0). Release sends zero velocity, and the robot-side timeout covers a lost message |
| 7.2 | **Message freshness is not device freshness.** ROS `joy` re-publishes an unchanged state at `autorepeat_rate` (default 20 Hz) [V]. Default dead zone 0.05 [V] | https://raw.githubusercontent.com/ros-drivers/joystick_drivers/ros2/joy/README.md | This is exactly the winmm trap: a fresh call returning old data. Judge freshness only from a changing device field (sensor timestamp, sequence, or counter) |
| 7.3 | Validate every report: Linux checks report ID **and** exact size per transport, and CRC on Bluetooth, and drops anything else [V]. SDL treats a non-advancing 32-bit sequence as "controller isn't connected" [V] | Linux and SDL sources | Accept a report only if ID and size match the transport, the CRC is good (0x31), and the timestamp/sequence advanced since the last report (USB and 0x31). Never decode a zeroed buffer: **all zeros = both sticks full up-left, both triggers released, hat 0 = d-pad Up**. Treat hat values ≥ 8 as centred |
| 7.4 | Robot-side timeout: MoveIt Servo `incoming_command_timeout` stops servoing on stale commands (sample configs 0.1-0.2 s) [P]. UR `rtde_set_watchdog(variable, min_frequency, action)` with action "ignore", "pause" or "stop" (default "pause"). "All watchdogs are removed on program stop." [V] | https://moveit.picknik.ai/main/api/html/servo__node_8cpp_source.html ; https://www.universal-robots.com/manuals/EN/HTML/SW5_24/Content/prod-scriptmanual/all_scripts/rtde_set_watchdog_variable_name.htm | Set a watchdog with action "stop" on an input register the plugin increments every cycle, and re-arm it after every program start. Use speed commands with a short time limit so motion decays if commands stop |
| 7.5 | Arming at connect: no direct teleop source found [U]. It follows from 6.2 and from the drone convention of arming only at zero throttle | — | After connect, reconnect, a stale event, a source change or a Steam mode change: require all axes neutral and no buttons for ≥ 0.5 s, **then** a fresh dead-man press (edge, not level). A stick stuck at full deflection at connect can then never start motion |
| 7.6 | Enabling devices: UR states ISO 10218-2 requires an external enabling device or the 3-position-enabling Teach Pendant when programming within reach (UR15/20/30) [V]. No source classifies game controllers [U]; they are not safety-rated | https://www.universal-robots.com/manuals/EN/HTML/SW5_24/Content/prod-usr-man/complianceUR20/3petp_UR30/3petp-UR30-description.htm | The DualSense dead-man is a convenience stop, not a safety function. Keep the pendant e-stop within reach, use reduced speed and the UR safety limits, and do a risk assessment |

---

## 8. Verdict on the winmm fallback (critical)

1. **Frozen data looks valid.** In Bluetooth full mode (Steam, SDL, or our own feature read) DirectInput stops seeing the pad [V SDL wiki]. During link loss Windows keeps the device for a while [P]. In both cases `joyGetPosEx` can return success with constant values [P/U]. The 0.25 s rule cannot catch this, because the call itself succeeds.
2. **Wrong device:** `wMid == 0x054C` also matches a virtual DS4 (`054C:05C4`) from DS4Windows/DSX [V IDs], which carries remapped and possibly macro-driven input.
3. **Unverified mapping:** no source confirms which winmm axes (U/V vs R) carry the DualSense triggers [U]. Third-party guides disagree on the DirectInput axis layout [P]. Button 14 (mic) does not exist in Bluetooth simple reports [V SDL simple decode].
4. **Unstable ids:** ids 0..15 can change on reconnect. Scanning all 16 ids each tick caused long refreshes in Wine's winmm [P, Wine only; Windows timing U].
5. **Return codes:** if a failed call's `JOYINFOEX` is used, zeros mean full left/up deflection. Check `MMRESULT` every time.

**Recommendation:** keep winmm only as a *diagnostic display* ("Windows sees a controller but the direct reader cannot open it"), never as a motion source. If a fallback must move the robot, allow only jog steps of fixed length (each press is one bounded move) rather than continuous velocity, and still require the dead-man.

---

## 9. Prioritised list

### Critical (must fix before anyone else uses it)
1. **Remove winmm as a motion source** (section 8). Use it only to diagnose.
2. **Robot-side watchdog independent of the PC:** RTDE watchdog action "stop", or the driver/Servo command timeout; short-duration speed commands (7.4, 4.2).
3. **Strict report validation:** ID + size per transport, CRC32 on 0x31, advancing sensor timestamp/sequence. Never decode zeroed or short buffers. Hat ≥ 8 = centred (1.2, 1.3, 7.3).
4. **Support both Bluetooth formats (0x01 simple and 0x31 full)**, and never GET a feature report or send an output report over Bluetooth (1.3).
5. **Drain the HID queue** on a dedicated reader thread; keep only the newest report with a `Stopwatch` timestamp; judge staleness by report arrival, not by loop ticks (2.4).
6. **Arming logic:** neutral check at connect, after re-connect and after any fault; edge-triggered digital dead-man; any stale, disconnect or source change → zero velocity, then re-arm needed (7.1, 7.5).
7. **Steam check:** if steam.exe runs, warn and block arming until confirmed. The Desktop Layout can inject mouse and keyboard input into Rhino (3.1).

### Important
8. Overlapped ReadFile with timeout, pinned buffer, `CancelIoEx`; any error → disconnect path (2.6, 2.7).
9. `CM_Register_Notification` for arrival/removal; close the handle on query-remove (2.8).
10. Exact VID/PID whitelist (`0CE6`, `0DF2`); reject `05C4` and virtual pads; detect HidHide, DS4Windows and DSX and show the fix (2.2, 3.2).
11. Bind to one controller per session; prefer USB over a Bluetooth duplicate; never fail over automatically (2.10).
12. Timing hardening: HighQoS + AboveNormal threads, high-resolution waitable timer or report-paced loop, measured period with stop on overrun; test with Rhino minimized on Windows 11 (5.4, 5.5).
13. `SetThreadExecutionState` while connected (4.2).
14. Live test panel before arming (all buttons, sticks, transport, battery, report rate, maximum gap); Edge profile warning (1.1, 6.2, 6.4).
15. Recommend USB for robot work; Bluetooth adapter power saving off (4.3).
16. Refuse Remote Desktop sessions and VMs (4.6, 4.7).
17. Hardware test still needed: does BT simple mode stream continuously while the pad is idle? Does byte 7 (USB) / the simple-mode counter increment every report? What `InputReportByteLength` and ReadFile length does Windows report for each mode? (1.3, 1.4)

### Minor
18. Log firmware version over USB only (6.1).
19. Do not use the lightbar or player LEDs as a safety indicator (3.1).
20. Do not map anything to PS; optionally make it "stop" (3.1).
21. Help text: pairing steps, charge-only cables, PlayStation Accessories firmware updates never during robot use, close PS Remote Play (4.5, 6.4, 3.3).
22. Windows on ARM / Rhino 9: AnyCPU, `IntPtr.Size`-based struct sizes, multi-target `net48` + `net8.0` (+ `net10.0` for Rhino 9) (4.8, 4.9).
23. Battery warning below 20 % (6.5).

---

## 10. Items still unverified (test on hardware)

- Error code returned by ReadFile when a USB or BT DualSense disappears (expected 1167).
- Whether BT simple mode streams continuously at rest, and at what rate.
- Whether USB byte 7 (and the BT simple counter bits) increments every report.
- Whether winmm/DirectInput freeze or go neutral after the switch to 0x31.
- winmm axis assignment of L2/R2 for a DualSense.
- Whether `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` timers are exempt from the Windows 11 minimized-window timer rule.
- Whether the PlayStation Accessories app or PS Remote Play hold the device exclusively, and their process names.
- How quickly Windows removes a Bluetooth DualSense after the controller is switched off or goes out of range.
- Whether HidHide hides the device from enumeration or only denies the open.
