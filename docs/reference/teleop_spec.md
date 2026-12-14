# DualSense teleoperation of Ginger (UR10 CB3 + SCHUNK EGH 80): behavioural specification for a C# / Grasshopper re-implementation

Status: read from the code on 2026-12-14. Nothing was run, nothing was changed.
Every statement carries `file:line`. Items marked **UNCLEAR** could not be settled from the files.
Items marked **UPSTREAM** come from MoveIt 2.12.4 source behaviour (installed binary package, source not in the repo); verify against moveit2 tag 2.12.4 before relying on them.

## 0. File legend

| Tag | File |
|---|---|
| GT | `\\wsl.localhost\Ubuntu-24.04\home\de_li\DDU_UR10\sim\nodes\gamepad_teleop.py` |
| CL | `...\DDU_UR10\sim\nodes\cell_limits.py` |
| SP | `...\DDU_UR10\sim\nodes\status_panel.py` |
| ED | `...\DDU_UR10\real\nodes\egh_driver.py` |
| CS | `...\DDU_UR10\real\nodes\cell_scene.py` |
| GC | `...\DDU_UR10\real\config\ginger_cell.yaml` |
| GU | `...\DDU_UR10\real\config\ginger.urdf.xacro` |
| GE | `...\DDU_UR10\real\config\ginger_egh.urdf.xacro` |
| SR | `...\DDU_UR10\real\scripts\start_gamepad_real.sh` |
| SS | `...\DDU_UR10\sim\scripts\start_gamepad_sim.sh` |
| SY | `...\DDU_UR10\ws\src\ddu_ur10_moveit_config\config\ur10_servo.yaml` |
| SL | `...\DDU_UR10\ws\src\ddu_ur10_moveit_config\launch\servo.launch.py` |
| JL | `...\DDU_UR10\ws\src\ddu_ur10_moveit_config\config\joint_limits.yaml` |
| SRDF | `...\DDU_UR10\ws\src\ddu_ur10_moveit_config\srdf\ur10_egh.srdf.xacro` |
| EX | `...\DDU_UR10\ws\src\ddu_ur10_description\urdf\schunk_egh.xacro` |
| RM | `...\DDU_UR10\README.md` |
| BR | `D:\Physical AI & Robots\linux-desktop\DualSense-Bridge.ps1` |
| SGR | `D:\Physical AI & Robots\linux-desktop\Start-UR10-Gamepad-Real.ps1` |
| SAF | `C:\Users\de_li\OneDrive\Desktop\DDU_UR 10\ur_cell\config\safety.yaml` |
| RP | `...\ur_cell\config\robot_profile.yaml` |
| TP | `...\ur_cell\data\taught_poses_real.yaml` |
| EP | `...\ur_cell\urcell\egh\protocol.py` |
| EM | `...\ur_cell\urcell\egh\modbus.py` |
| EDR | `...\ur_cell\urcell\egh\driver.py` |
| GA | `...\ur_cell\urcell\safety\gate.py` |
| KI | `...\ur_cell\urcell\kinematics.py` |
| UB | `...\ur_cell\urcell\robot\ur_backend.py` |
| RB | `...\ur_cell\urcell\robot\base.py` |
| CC | `...\ur_cell\urcell\cell\cell.py` |
| UCM | `...\ur_cell\CLAUDE.md` |
| MS | `/opt/ros/jazzy/share/moveit_servo/config/servo_parameters.yaml` (installed moveit_servo 2.12.4) |
| URJL | `/opt/ros/jazzy/share/ur_description/config/ur10/joint_limits.yaml` (installed ur_description 3.6.1) |

Installed versions (dpkg): moveit_servo / moveit_core 2.12.4, ur_robot_driver 3.10.0, ur_description 3.6.1 (ROS 2 Jazzy).

---

## 1. Input: DualSense on Windows

### 1.1 Reading the pad (BR)
- API: `winmm.dll` `joyGetDevCapsW` + `joyGetPosEx` (BR:24-25), `timeBeginPeriod(1)` for a 1 ms timer (BR:26, BR:47).
- Device selection `Find()`: joystick ids 0..15; the first whose `JOYCAPSW.wMid == 0x054C` (Sony) and whose `joyGetPosEx` succeeds (BR:29-36). USB or Bluetooth (BR:1).
- Read: `JOYINFOEX.dwSize = sizeof`, `dwFlags = 0xFF` (JOY_RETURNALL) (BR:38). Fields sent: `dwXpos dwYpos dwZpos dwRpos dwUpos dwVpos dwButtons dwPOV` (BR:41-42).
- Value ranges (as decoded in GT): axes 0..65535 (centre 32767.5) (GT:143-144); `dwPOV` in hundredths of a degree, 0 = up, 9000 = right, 18000 = down, 27000 = left; centred = 65535, anything outside 0..36000 counts as centred (GT:155-159).
- Axis meaning assumed by the node (GT:152-153, GT:160): X = left stick x, Y = left stick y (down positive in raw), Z = right stick x, R = right stick y (down positive in raw), U = L2, V = R2. **UNCLEAR:** U = L2 / V = R2 is only the node's assumption; L2/R2 are never used for motion, so it does not matter for behaviour.
- Buttons: bit i of `dwButtons` (0-based) (GT:161), Windows order 1-based (GT:134-135):

| bit | button | used for |
|---|---|---|
| 0 | Square | nothing |
| 1 | Cross (X) | close gripper |
| 2 | Circle (O) | open gripper |
| 3 | Triangle | hold: drive to home |
| 4 | L1 | dead-man (and edge for gripper) |
| 5 | R1 | nothing |
| 6 | L2 (digital) | nothing |
| 7 | R2 (digital) | nothing |
| 8 | Create | one speed step slower |
| 9 | Options | one speed step faster |
| 10 | L3 | nothing |
| 11 | R3 | nothing |
| 12 | PS | unlock / resend program |
| 13 | Touchpad press | toggle status panel |
| 14 | Mic | nothing |

### 1.2 Sample rate
- Bridge loop: read, write, `Start-Sleep -Milliseconds 20` (BR:87-93): about 50 samples/s (BR:3), minus read/write time. Not synchronised with the node.
- Node control loop `tick` at RATE = 50 Hz (GT:121, GT:458). Each tick takes only the **latest** sample (GT:549, GT:200-204); samples between ticks are dropped, a sample can be used twice. Button edges are computed between consecutive ticks, not consecutive samples (GT:569-570).

### 1.3 Line protocol (bridge -> node)
- Transport: TCP, bridge connects to `127.0.0.1:9870` (BR:5, BR:76-77), `NoDelay = true` (BR:83). The node listens on `127.0.0.1:<port>` (default 9870, `--port N`) (GT:90, GT:172-175, GT:840); WSL2 localhost forwarding makes it reachable from Windows (BR:2).
- One ASCII line per sample: `"{X} {Y} {Z} {R} {U} {V} {buttons} {pov}\n"`, decimal integers, single spaces, LF (BR:41-42, BR:90-91).
- Parsing (GT:190-198): buffer split on `\n`; each line split on whitespace and parsed as ints; a line that does not parse is skipped; a line with != 8 values is skipped; a good line replaces the sample and its time stamp (`time.monotonic()`).

### 1.4 Connection handling and timeouts
- Node side (`PadLink`, GT:164-204): `SO_REUSEADDR`, `listen(1)`, one connection at a time; after it closes the next `accept()` (GT:178-179). Receive timeout 2.0 s: no bytes for 2 s ends the connection (GT:182-187). The socket is bound at construction; the accept thread starts only after `node.start()` succeeded (GT:847-855).
- Stale rule: `latest()` returns nothing when no sample exists or the newest is older than STALE = 0.25 s (GT:120, GT:200-204). The node then sets dead-man false, ends a back-out, halts, logs "no controller data" once (GT:549-558). Docstring: "the arm stops within a quarter of a second" (GT:42).
- Bridge side (BR:69-99): no Sony pad -> "waiting for the DualSense", retry every 1 s (BR:71-75). TCP connect fails -> "waiting for the gamepad node", retry every 1 s (BR:76-82). `Read` fails -> "DualSense disconnected", close, wait 1 s, start over (BR:89, BR:96-98). Write throws -> "connection to Ubuntu lost", same (BR:95-98). Closing the window stops the stream; the arm stops (BR:3, RM:54).
- **UNCLEAR / observation:** the bridge port is hard-coded 9870 (BR:5); the dry run's node listens on 9871 (SR:44), so the bridge as written cannot drive the dry run.

### 1.5 Stick conditioning (GT:142-148)
```
a = clamp((raw - 32767.5) / 32767.5, -1, 1)
if |a| < DEADZONE (0.12): a = 0
else a = sign(a) * (|a| - 0.12) / (1 - 0.12)
return a * |a|                         # signed square: finer near centre
```
- Each axis independently (no radial dead zone, no norm limit).
- Joy axes (GT:160): `[stick(X), -stick(Y), stick(Z), -stick(R), U/65535, V/65535, dpad_x, dpad_y]` -> left x (right +), left y (up +), right x (right +), right y (up +), L2 0..1, R2 0..1.
- D-pad (GT:155-159): `a = radians(pov/100)`, `dpad_x = round(sin a)`, `dpad_y = round(cos a)` (diagonals give both = +-1); centred -> 0, 0.
- The node republishes every tick as `sensor_msgs/Joy` on `/joy` (8 axes, 15 buttons) (GT:563-567); nothing in the system consumes it for control.

---

## 2. Control mapping and node behaviour (GT)

### 2.1 Modes (GT:8-15, GT:280-293, GT:835-842, RM:74-80)
| | sim (default) | --rehearse | --real |
|---|---|---|---|
| dead-man L1 needed | no (GT:291) | yes | yes |
| start speed | `normal.linear_mps` 0.15 (GT:285) | `slow.linear_mps` 0.05 | 0.05 |
| home pose | HOME `[0,-1.57,1.57,-1.57,-1.57,0]` rad (GT:96, GT:261-262) | taught "home" (TP:17-26) | taught "home" |
| home / back-out joint speed | HOME_SPEED 0.6 rad/s home, ESCAPE_SPEED 0.8 rad/s back-out (GT:118, GT:131, GT:283-284, GT:289) | `slow.joint_rps` 0.25 rad/s for both (GT:216, GT:289; SAF:82) | 0.25 rad/s |
| limits | cell objects only (GT:247-248) | cell objects + safety.yaml, no floor (GT:249-251) | same |
| robot status lock | never | checks only the status topics that report (GT:370-383) | all three reports required (GT:373-376) |
| auto move at start | yes, to home (GT:449-450) | yes, to taught home (GT:449-450) | never (GT:436-448) |
| panel shown at start | no | no | yes (GT:293) |
| missing config | falls back, warns | falls back, warns | refuses to run (GT:218-219, GT:243-244, GT:253-254, GT:270-271) |
- **UNCLEAR / stale text:** the docstring says --rehearse has "no Triangle-home" (GT:10-11) and SS:8 says "no home"; the code allows L1 + Triangle to the taught home in --rehearse (GT:616-625) and RM:79 agrees with the code. Also --rehearse auto-drives to the taught home at start-up (GT:449-450).

### 2.2 Frames and sign conventions
- `base_link` (ROS): frame of every twist sent (GT:91, GT:800) and of the radial direction (GT:723).
- `base` (pendant base = Rhino world): frame of the limits, ginger_cell.yaml, safety.yaml and the status panel. `base` = `base_link` turned 180 deg about z: `(x, y, z)_base = (-x, -y, z)_base_link` (GC:6-8, GT:529-532, CS:94-96 [file lines], SP:43).
- `tool0` = flange = DH frame 6 (CL:31, CL:83). `egh_tcp` = tool0 + 187.5 mm along tool0 z, same axes (EX:17, EX:26, EX:145-150; RP:22-27; CL:31; UCM:30). Jaw axis = TCP x; rotation of the jaw axis about the flange z is NOT measured (EX:20, GE:15).
- "As seen standing behind the robot, looking where the arm points" (GT:17).
- Because the stick mapping below is built from the radial vector, computing it directly in the pendant/Rhino base frame gives the same physical motion (it is equivariant under the 180 deg z rotation). Derived, not in the code.

### 2.3 Stick / d-pad -> twist (GT:631-636, GT:721-729)
```
lin = speed                 # m/s, current speed step
rot = min(ROT_MAX 0.3, ROT_PER_LIN 2.0 * speed)          # rad/s  (GT:505-506)
u = (ux, uy)  # horizontal unit vector base_link -> tool0; updated only when |xy| > 0.15 m, else the last value;
              # initial (1, 0); unchanged if the TF lookup fails     (GT:333, GT:721-729)
s = (uy, -ux) # "to the right of" u  (= u x z)
v = ( lin*(ly*ux + lx*sx),  lin*(ly*uy + lx*sy),  lin*ry )     # TCP linear velocity, base_link
w = ( rot*(dy*sx + dx*ux),  rot*(dy*sy + dx*uy), -rot*rx )     # angular velocity, base_link axes
```
| input | positive direction | effect |
|---|---|---|
| left stick up (ly>0) | +u | reach out (horizontally away from the base) |
| left stick right (lx>0) | +s | move right (swing) |
| right stick up (ry>0) | +z | tool up |
| right stick right (rx>0) | w_z < 0 | tool turns clockwise seen from above, about the TCP |
| d-pad up (dy=+1) | w along +s | tilt; derived: tool z-axis top goes back toward the robot, the jaws swing outward |
| d-pad right (dx=+1) | w along +u | roll; derived: clockwise as seen from behind the robot, jaws swing to the left |
(The "derived" physical descriptions are computed from the formulas, not stated in the code.)
- No norm limiting: axes add, e.g. left-up + right-up gives sqrt(2)*lin; d-pad diagonals give sqrt(2)*rot (up to 0.42 rad/s, above ROT_MAX). Physical stick gate keeps one stick's vector near unit length.

### 2.4 Speed steps and turning speed (GT:105-109, GT:207-221, GT:498-506, GT:572-576)
- `SPEED_STEPS = (0.02, 0.05, 0.10, 0.15, 0.20, 0.25, 0.30, 0.35)` m/s (GT:105).
- From SAF: `cap = tcp_speed_cap_mps` 0.25 (SAF:84), slow 0.05, normal 0.15 (SAF:82-83). `steps = sorted({s in SPEED_STEPS, s <= cap + 1e-9} U {slow, normal})` = **[0.02, 0.05, 0.10, 0.15, 0.20, 0.25]** (GT:214-216; RM:70-71).
- Fallback when SAF unreadable (sim/rehearse only): all 8 steps, cap 0.35, slow 0.05, normal 0.15, back-out 0.25 (GT:221).
- Options edge: one step up if not at the top; Create edge: one step down if not at the bottom; both use the index taken before either change (GT:572-576), so pressing both in one tick ends one step down.
- `/teleop/set_speed` (Float64, m/s): snap to the nearest step (GT:312, GT:498-503).
- Turning: `rot = min(0.3, 2.0 * speed)` rad/s (GT:106-109, GT:505-506): 0.02 -> 0.04 (2.3 deg/s), 0.05 -> 0.10 (5.7), 0.10 -> 0.20 (11.5), >= 0.15 -> 0.30 (17.2 deg/s).
- ROT_MAX reason (GT:106-108, RM:90): Servo did not turn faster than ~0.32 rad/s whatever was asked, and above that it slowed only the wrist so the turning point left the TCP. **Probable cause (not stated in the repo):** `scale.rotational: 0.3` in SY:12. The installed parameter description says scale.linear / scale.rotational are the "Max linear/angular velocity ... if using speed units" (MS:89, MS:94), while SY:11-12 comments "only for unitless input". With speed_units Servo very likely clamps |w| to 0.3 rad/s and |v| to 0.6 m/s. **UNCLEAR** how exactly (per part or whole twist); the observed "only the wrist slowed" fits a per-part clamp of the angular part.

### 2.5 Turning about the TCP (GT:731-757, GT:39-41)
Servo turns about tool0 (SY:7, SY:29; see 4.2). The node converts the wanted TCP twist into a tool0 twist:
```
if w == 0: hold = None; return v
a = TF(base_link -> tool0).translation ; b = TF(base_link -> egh_tcp).translation   # on TF failure return v (turn about tool0)
r = a - b                                   # tool0 - tcp
out = v + w x r                             # out_x = v_x + w_y r_z - w_z r_y ; etc. (GT:745-747)
if v != 0: hold = None; return out
# pure turning: pull the TCP back to where the turn started
if hold is None: hold = b
c = HOLD_GAIN 3.0 * (hold - b)              # 1/s * m
if |c| > HOLD_MAX 0.05: c *= 0.05/|c|       # m/s
return out + c
```
- Sent twist: linear = `about_tcp(v, w)`, angular = `w` (GT:648).
- `hold` is also cleared by every `halt()` (GT:807).
- Tested on Ginger: tilting about the TCP moved the TCP 0.1 mm (RM:110); RM:89: < 1 mm in 2 s.
- C# note: if the re-implementation computes joint speeds with a Jacobian whose reference point is the TCP (or uses URScript speedl with the pendant TCP 187.5 mm), the w x r term is built in; the HOLD pull-back then only compensates drift.

### 2.6 Dead-man L1, locking, PS (GT:579-602)
Order inside each tick after decode (GT:569-602):
1. `edge[i] = btn[i] and not prev_btn[i]`; `prev_btn = btn` (GT:569-570).
2. Speed steps (2.4), touchpad toggles `panel` (GT:577-578). These work even while locked or without L1 ("buttons that never move anything", GT:571).
3. `deadman = btn[L1]` (GT:579).
4. `problem = robot_problem()` in rehearse/real, else "" (GT:580). `robot_problem` (GT:369-383), first match wins:
   - real only: missing `robot_mode`, `safety_mode` or `program_running` report -> "no ... report from the robot";
   - `robot_mode != 7 (RUNNING)` -> "robot is <name>, not running";
   - `safety_mode != 1 (NORMAL)` -> "safety: <name>";
   - `program_running == false` -> "the External Control program is not running on the robot".
   (Sources: latched topics `/io_and_status_controller/robot_mode`, `/safety_mode`, `/robot_program_running`, QoS depth 1, TRANSIENT_LOCAL, RELIABLE, GT:304-311. Mode tables GT:111-115.)
5. If `problem` and not locked: `locked = problem`, log "STOPPED: ...", hint "press PS to send it again" (program case, real) or "reset the robot on the pendant, then press PS" (GT:581-587).
6. If locked and PS edge (GT:588-598):
   - no problem -> unlock (`locked = ""`);
   - real and problem is the program -> call `/io_and_status_controller/resend_robot_program` (std_srvs/Trigger, async, GT:302, GT:595) and set `unlock_when_ok`;
   - else warn "still locked". The node never resets the robot itself (GT:14-15; UCM:22).
7. If locked and `unlock_when_ok` and no problem -> unlock automatically (GT:599-601).
8. `allowed = not locked and (deadman or not need_deadman)` (GT:602).
- Locking is latched: a problem that clears by itself does not unlock without PS (except after a PS-triggered resend).
- In sim mode `problem` is always "", so PS does nothing.
- **UNCLEAR:** whether the dry run's mock hardware publishes robot/safety/program topics (rehearse only checks what is reported, GT:370-371).

### 2.7 Gripper buttons with L1 in either order (GT:224-234, GT:604-608)
For Cross (target 0.0 = close, word "close") and Circle (target GRIP_OPEN 0.039 m = open, "open") (GT:229):
- accepted if `allowed and btn[b] and (edge[b] or edge[L1])`: button pressed while L1 held, or L1 pressed while the button is held, or both in one sample (GT:225-231).
- rejected (logged "gripper <word> ignored: <lock reason or 'hold L1'>") if `edge[b] and not allowed` (GT:232-233, GT:608).
- Both buttons can fire in one tick (close then open) (GT:229-233). In sim (no dead-man needed) pressing L1 while holding Cross/Circle fires again.
- Gripper buttons are processed before the motion part, so they also act while Triangle is held (GT:604-616).
- Execution: see 5.4.

### 2.8 When not allowed (GT:610-614)
End a back-out if one runs, `halt()`, return (no motion command of any kind).

### 2.9 Triangle: drive home (GT:616-625, GT:812-825, GT:534-545)
While Triangle held (and allowed):
- on its edge log "driving to the home pose ... at most <home_speed> rad/s per joint; let go to stop" (GT:617-619);
- `escape_goal = None` (cancels a back-out without the cool-down, GT:620); switch Servo to JOINT_JOG if needed and clear `at_home` (GT:621-623).
- `go_home()` (GT:812-825):
```
if any joint unknown: return
err_i = home_i - q_i                                  # no angle wrapping
if max|err| < 0.005 rad: vel = 0 ; log "at the home pose" once
else:
    vel = 2.0 * err                                   # P gain 2 /s -> all joints finish together (straight line in joint space),
    k = min(1, home_speed / max|vel|)                 #   slows down near the end
    vel = limit_jog(vel * k, to_pose=True)
send JointJog(vel)                                     # rad/s, every tick (50 Hz)
```
- `limit_jog(vel, to_pose)` (GT:534-545): skipped (vel unchanged) if no limits object, joints unknown or vel all zero. Else `k, hit = limits.limit_joints(q, vel, to_pose)` (3.8); `fastest = max_point_speed(q, vel) * k` (3.6); if `fastest > speed` then `k *= speed / fastest`; return `vel * k`. So no checked point or gripper corner moves faster than the current speed step (50 mm/s at real start-up).
- home_speed: 0.25 rad/s rehearse/real, 0.6 rad/s sim (GT:289).
- Real home (TP:17-26): joints_deg `[78.459, -74.593, 98.024, -113.442, -90.006, -191.535]`, TCP base frame x -0.1, y -820.0, z 272.7 mm, roll 180, pitch 0, yaw 0.
- Releasing Triangle: next tick goes on with the sticks (mode back to TWIST at GT:628-629).
- Measured on Ginger: upright zero pose -> taught home in 37.5 s (RM:110).
- Observation: the code applies the point-speed cap whenever a limits object exists, i.e. also in sim with ginger_cell.yaml loaded, although the comment says "--rehearse / --real" (GT:535-536 vs GT:247-248).

### 2.10 Escape (getting unstuck) (GT:123-132, GT:640-642, GT:656-718)
Servo halts for good at a singularity (status 2), a collision (5) or a joint limit (6) (HALTS GT:126; status texts GT:137-139). Rule: pushing the same way keeps it stopped (a wall); pushing another way backs the arm out in joint space (GT:43-44, GT:123-125).
- `stuck(sticks)` with `sticks = (lx, ly, rx, ry, dx, dy)` (GT:640, GT:656-666), evaluated before the limits:
  - false if Servo status not in {2,5,6}, or now < cooldown, or joints unknown;
  - `d = sticks / |sticks|`;
  - if no stored halt pose or `max|q - halt_q| > 0.02 rad`: store `halt_q = q`, `halt_dir = d`, return false ("first contact", the command is still sent);
  - else return `d . halt_dir < SAME_WAY (0.7)`.
- `start_escape()` (GT:677-683): `escape_goal = escape_targets(q)`, `t0 = now`, Servo -> JOINT_JOG.
- `escape_targets(q)` (GT:668-675), LIMITS = [2pi, 2pi, pi, 2pi, 2pi, 2pi] (GT:129, equal to URJL), LIMIT_MARGIN 0.35 rad (GT:130), SING_CLEAR 0.25 (GT:128):
  - every joint with `|q_i| > LIMITS_i - 0.35`: goal_i = home_i;
  - if `|sin q_elbow| < 0.25`: goal_elbow = `copysign(pi/2, q_elbow)` (pi/2 if |q_elbow| <= 1e-3);
  - if `|sin q_wrist2| < 0.25`: goal_wrist2 = nearest odd multiple of pi/2: `round((q5 - pi/2)/pi)*pi + pi/2`.
- `escape_step()` each tick (GT:685-710):
  - known cause (goal not empty): active = goal joints still flagged by `escape_targets(q)`; done if none active or elapsed > 4.0 s;
  - unknown cause (empty goal, e.g. collision): active = all joints toward home; done after 1.0 s;
  - `vel_i = copysign(min(escape_speed, 3.0*|err_i|), err_i)`;
  - if the elbow is active (known cause): `vel_shoulder_lift -= vel_elbow/2; vel_wrist1 -= vel_elbow/2` (pulls the tool straight in, keeps orientation, GT:703-708);
  - send `limit_jog(vel)` (to_pose False).
- `end_escape()` (GT:712-718): clear goal, halt pose and Servo status, `cooldown = now + 0.3 s`, Servo -> TWIST.
- A back-out runs only while allowed and Triangle is not held; it ends when the pad goes stale or the dead-man is released (GT:555-556, GT:611-612).
- **UNCLEAR:** for joint limits, upstream Servo halts only joints moving toward a bound (see 4.3), whereas the node's comment says it stops "whichever way the stick is pushed" (GT:123-124). Singularity halts above the hard threshold do not depend on direction (4.3), which matches the comment.

### 2.11 Twist path after the buttons (GT:626-648)
1. If a back-out is running and `escape_step()` sent a command: return.
2. Servo -> TWIST if needed.
3. Compute v, w (2.3). If all zero: `halt()`, return.
4. If `stuck(...)`: `start_escape()`, return.
5. `v, w = limit_twist(v, w)` (GT:524-532): convert to the pendant base `(-x, -y, z)` for both v and w, call `CellLimits.limit_twist(q, v, w)` (3.7), record hit labels, convert back. Skipped if no limits or unknown joints.
6. If every component < 1e-5: `halt()`, return ("all of it goes past a limit").
7. `idle = 0`; send TwistStamped(frame base_link, linear = about_tcp(v, w), angular = w) on `/servo_node/delta_twist_cmds` (GT:297, GT:647-648, GT:797-803).

### 2.12 Halting (GT:805-810)
`halt()`: clear `hold`; if `idle < 5` send a zero twist and `idle += 1`. So after the sticks are released 5 zero twists go out (100 ms at 50 Hz), then nothing; Servo then holds still (its own command timeout 0.1 s, SY:30). `idle` is reset only when a real twist is sent (GT:647). Joint-jog motion (home, back-out) is stopped by Servo's command timeout because halt() only sends twists.

### 2.13 Start-up (GT:429-470, GT:835-857)
1. `require_hardware()` (GT:351-367), via `/controller_manager/list_hardware_components` (30 s): real -> `ROS_DOMAIN_ID == "11"` and at least one plugin and none containing "mock", else exit; sim/rehearse -> all plugins mock, else exit.
2. List controllers; `has_gripper = egh_gripper_controller active` (GT:431-432). Wait for the gripper action server 3 s (rehearse/real) or 1 s (sim) (GT:433).
3. real: up to 5 s for `robot_problem() == ""` (GT:437-439). If the only problem is the program -> start locked ("Press PS to send it again"); any other problem -> refuse to start (GT:440-446). Activate `scaled_joint_trajectory_controller`, deactivate `forward_position_controller` (GT:447-448, GT:385-395).
4. sim/rehearse: `move_home()` (GT:406-427): FollowJointTrajectory, point 1 = home with wrist 3 + 0.1 rad at t = 3 s, point 2 = home at t = 4 s (Servo starts only after the arm moved once; also away from the upright singular pose).
5. Unpause Servo (`/servo_node/pause_servo` false, 30 s) and set command type TWIST, waiting for the answer (GT:451-452). Wait up to 15 s for a Servo status (GT:453-457).
6. Timers: tick 50 Hz, state 10 Hz (GT:458-459). Log limits; if the arm is already past limits, warn and say "hold L1 + Triangle" / "press Triangle" (GT:462-469).
7. Shutdown `stop()` (GT:472-482): stop the tick, one zero twist, pause Servo (3 s), make the trajectory controller active again.
- Start scripts (SR, SS) add the dashboard checks and the order of start-up (section 7).

### 2.14 Loop rates
| what | rate | ref |
|---|---|---|
| bridge samples | ~50 Hz (20 ms sleep) | BR:92 |
| node tick | 50 Hz | GT:121, GT:458 |
| /teleop/state | 10 Hz | GT:459 |
| ROS spin | spin_once timeout 0.05 s | GT:856-857 |
| Servo loop | 100 Hz (publish_period 0.01) | SY:14 |
| Servo collision check | 10 Hz | SY:40 |
| EGH status / jaw joint | 20 Hz | ED:64, ED:143 |
| EGH keeper thread | every 0.02 s | ED:65 |
| status panel refresh | 10 Hz (100 ms) | SP:164-166 |

### 2.15 State published: `/teleop/state` (std_msgs/String, JSON, 10 Hz) (GT:508-517, RM:93)
| key | type | value |
|---|---|---|
| mode | string | "sim" / "rehearse" / "real" |
| pad | bool | controller data fresh (false before the first sample) |
| speed | float m/s | current step |
| turn_deg_s | float | degrees(rot) |
| cap | float m/s | tcp_speed_cap_mps |
| steps | list of float | offered steps |
| deadman_required | bool | rehearse / real |
| deadman | bool | L1 held (false when stale) |
| locked | string | lock reason, "" = not locked |
| servo | string | STATUS text (GT:137-139), "starting" before the first status, else the number |
| gripper | string | "driver" (action server ready) / "simulated controller" / "none" |
| gripper_busy | bool | a driver goal is running |
| panel | bool | panel wanted |
| robot | object | the received keys among robot_mode (int), safety_mode (int), program_running (bool) |
| limits | null or list of string | null if no limits object; else labels that cut the last command |
Inputs: `/teleop/set_speed` (Float64) and `/teleop/set_panel` (Bool) (GT:312-313).
Labels in `limits`: "workspace", "table" (not used by the gamepad), the cell object names, "base_column", "tilt", "joint N limit" (CL:172-177, CL:188-193, CL:218, CL:242).

---

## 3. Limits (`cell_limits.py`)

### 3.1 Which limits in which mode (GT:237-256, CL:1-21)
- Always: the cell objects from GC (load failure is fatal only in real, GT:240-246).
- sim: `CellLimits(None, cell)`; none at all if GC did not load (GT:247-248).
- rehearse / real: `CellLimits(safety.yaml, floor=False, cell)` (GT:251). `floor=False`: no table_z, no TCP/links clearance above the table, no jaw-tip rule, and the workspace box has no bottom (CL:15-17, CL:118, CL:141-142). safety.yaml's table height is a placeholder (SAF:4-5, SAF:32-35).
- **Observation:** SGR:27 still tells the user the arm keeps to the "table" in safety.yaml; with floor=False it does not. SY:42's comment (jaw tips 10 mm from the table box) is stale for the same reason.

### 3.2 Kinematics (CL:28-31, CL:66-89)
- Nominal UR10 DH (same as KI:14-18), metres, pendant base frame:
  `d = (0.1273, 0, 0, 0.163941, 0.1157, 0.0922)`, `a = (0, -0.612, -0.5723, 0, 0, 0)`, `alpha = (pi/2, 0, 0, pi/2, -pi/2, 0)`.
- Standard DH: `T_i = [[ct, -st ca, st sa, a ct], [st, ct ca, -ct sa, a st], [0, sa, ca, d], [0,0,0,1]]` (CL:66-69), `chain = T1, T1T2, ...` (CL:72-77).
- `TCP = chain[5] * Tz(0.1875)` (CL:31, CL:83).
- **Observation:** uses nominal DH, while ROS TF on the real robot uses Ginger's calibration (SR:118, real/config/ur10_calibration.yaml). Differences are of the order of mm.

### 3.3 Points (CL:32-43, CL:80-89)
| name | position | rigid with the tool? |
|---|---|---|
| elbow | origin of chain[1] | no |
| wrist1 | origin of chain[2] | no |
| wrist2 | origin of chain[3] | no |
| wrist3 | origin of chain[4] | yes (lies on the tool axis, CL:42) |
| flange | origin of chain[5] | yes |
| tcp | chain[5] * Tz(0.1875) | yes |
| jaw0..jaw3 | TCP frame `(+-0.060, +-0.015, +0.010)` m: tips of the top jaws, fully open (widest case) | yes |
| body0..body7 | TCP frame `(+-0.057, +-0.0435, z)`, z in {-0.1875 (flange plane), -0.0775 (110 mm below flange)}: EGH housing corners 114 x 87 mm | yes |
Jaw / body order: jaw i: `sx in (-1, 1)` outer loop, `sy in (-1, 1)` inner (CL:32); body: `z` outer, then sx, then sy (CL:35).
`rigid(k) = k in {tcp, flange, wrist3, jaws} or k starts with "jaw" or "body"` (CL:46-48).

### 3.4 Jacobians (CL:92-112)
- Numerical, forward differences, `eps = 1e-6` rad (CL:92-104):
  - point Jacobians `Jp[k][:, i] = (p_k(q + eps e_i) - p_k(q)) / eps` for every point (3x6);
  - angular: `dR = R1 R0^T`, `J[3:, i] = (dR21 - dR12, dR02 - dR20, dR10 - dR01) / (2 eps)` (0-based indices) (CL:103-104);
  - `J[:3] = Jp["tcp"]` (CL:105).
- `max_point_speed(q, qd) = max_k |Jp[k] qd|` over all points of 3.3 (CL:109-112).

### 3.5 Objects and clearances (CL:36, CL:51-63, CL:116-148)
- GC objects in mm, pendant base frame; box `[x0, y0, z0, x1, y1, z1]`; vertical cylinder `[x, y, z0, z1, r]` taken as its bounding box `[x-r, y-r, z0, x+r, y+r, z1]` (CL:51-63).
- For every cell object three grown boxes (CL:122-125):
  - TOOL_CLEAR_MM 15: points tcp, jaw0-3, body0-7;
  - WRIST_CLEAR_MM 60: flange, wrist3;
  - LINK_CLEAR_MM 90: wrist2, wrist1, elbow.
- From SAF (rehearse/real) (CL:131-148):
  - `m = margin_mm` 30 (SAF:58);
  - workspace `[x, y, z]_mm` from SAF:37-40 = x [-1100, 1100], y [-1100, 1100], z [-50, 1300], shrunk by 30 mm -> lo (-1.070, -1.070, -inf with floor=False), hi (1.070, 1.070, 1.270) m; applies to elbow, wrist1, wrist2, wrist3, flange, tcp (not jaws, not body) (CL:166-179);
  - keep_out boxes grown by margin: `base_column` x [-260, 260], y [-260, 260], z [-100, 1400] mm -> [-0.29, 0.29] x [-0.29, 0.29] x [-0.13, 1.43] m, points `[tcp, flange, wrist2, wrist3]` (SAF:46-51, CL:143-146; default points ["tcp"]);
  - `max_tilt = 30 deg` (SAF:65-66, CL:147);
  - joint limits deg `[[-350,350] x5, [-270,270]]` (SAF:68-69, CL:148).
  - Table fields (used only with floor=True, not by the gamepad): `table_z_mm` 0 (SAF:35), `min_clearance.tcp_mm` 15, `links_mm` 80 (SAF:42-44), jaw tips JAW_CLEAR_MM 5 above the table (CL:33, CL:132-137).
- sim (`safety=None`): only cell boxes; workspace +-inf; joint limits +-inf; no tilt (CL:126-130).

### 3.6 ginger_cell.yaml objects (GC:16-41), mm, pendant base = Rhino world (GC:6-9)
| name | geometry | note |
|---|---|---|
| floor | box [-3000, -3000, -730, 5000, 600, -710] | ground, bottom of the stand's feet z -710 (GC:16, GC:20) |
| column | box [-60, -60, -610, 60, 60, 0] | Ginger's 120 x 120 column; MoveIt scene top -15 (`scene_top`) so Servo does not see the base touching it (GC:23-25) |
| plate | box [-720, -660, -616, 720, 660, -608] | 2 x 8 mm plates (GC:26) |
| frame | box [-500, -500, -666, 500, 500, -616] | (GC:27) |
| foot_1..4 | cylinder [+-475, +-475, -710, -671.4, r 48] | (GC:28-31) |
| mdf_box | box [610, -600, -710, 1110, 400, -310] | 500 x 1000 x 400 on the ground (GC:34) |
| fred_column | box [1650, -60, -610, 1770, 60, 0] | Fred's stand at +1710 x (GC:37) |
| fred_plate | box [990, -660, -616, 2430, 660, -608] | (GC:38) |
| wall | box [-2060, 600, -711, 4590, 800, 1819] | 200 mm thick (GC:41) |
Not modelled: Fred's arm, whatever the block stands on (GC:14). Source: Rhino file `DDU_Robotic Environment.3dm`, read 2026-12-14; zero-pose flange matches the DH model within 0.6 mm (GC:1-7, RM:117-123). `color` fields are for MoveIt only (CS lines 102-104 of the file).

### 3.7 `constraints(p, far=FAR)` (CL:163-194)
Returns tuples `(label, point, n, d)`: `n` unit vector pointing toward the violation, `d` distance left (m, negative when past it). Only limits with `d < FAR = 0.5 m` (CL:40).
- For every point except body*: group = "jaws" for jaw*, else the point name (CL:167-170).
  - floor (only if use_floor): `("table", k, (0,0,-1), z_k - floor[group])` (CL:171-172).
  - jaws stop here (CL:173-174).
  - workspace, per axis i: if `hi_i - p_i < far`: `("workspace", k, +e_i, hi_i - p_i)`; if `p_i - lo_i < far`: `("workspace", k, -e_i, p_i - lo_i)` (CL:175-179).
- For every box `(name, lo, hi, pts)` and its points present (CL:180-193):
  - `diff = p - clamp(p, lo, hi)`, `dist = |diff|`; if `dist < far`:
  - outside (`dist > 1e-9`): `(name, k, -diff/dist, dist)` (n points from the point to the box);
  - inside: `depth = [p - lo, hi - p]` (6 values), `i = argmin`; way out `n_out = -e_(i mod 3)` if i < 3 else `+e_(i mod 3)`; append `(name, k, -n_out, -depth_i)`.
- `allow(d) = max(d, 0) / TAU`, TAU = 0.4 s (CL:41, CL:196-198): the speed toward a limit may be at most distance/0.4 s, so the approach is exponential (time constant 0.4 s) and stops at the limit; inside a limit the speed toward it is 0, moving out is free. At 0.25 m/s braking starts 0.1 m before the limit.
- `tilt(R) = acos(clamp(-R[2,2], -1, 1))` = angle between tool z and straight down (CL:200-202; same as ur_cell geometry.tilt_from_down_deg).

### 3.8 `limit_twist(q, v, w)` (stick motion) (CL:204-243)
Input: TCP linear velocity v and angular velocity w, pendant base frame. Steps:
1. `J, Jp, p, R = tcp_jacobian(q)`.
2. Tilt (only with max_tilt): `a = R[:,2]`, `m = a x (0,0,-1)`, `sm = |m|`; if `sm > 1e-6`: `rate = -(w . m)/sm` (= d tilt / dt); `ok = allow(max_tilt - tilt(R))`; if `rate > ok`: `w += (rate - ok) * m / sm`, hit "tilt" (CL:209-218). This removes only the part of w that tilts further than allowed.
3. Rigid points (tcp, flange, wrist3, jaw*, body*), projection on v only, 3 passes in list order (CL:220-227):
   `u = n . (v + w x (p_k - p_tcp))`; if `u > allow(d) + 1e-9`: `v -= (u - allow(d)) * n`, hit label.
4. Non-rigid points (elbow, wrist1, wrist2) and joints: uniform slow-down (CL:228-242):
   `qd = J^T (J J^T + 1e-4 I)^-1 [v; w]` (damped least squares, lambda^2 = 1e-4);
   `s = 1`; for each non-rigid constraint: `u = n . (Jp_k qd)`; if `u > allow(d) + 1e-9`: `s = min(s, allow(d)/u)`;
   for each joint i: `(u, d) in ((qd_i, hi_i - q_i), (-qd_i, q_i - lo_i))`: same rule, label "joint i+1 limit".
5. Return `s*v, s*w, sorted(hits)`.
- Outside a limit already (e.g. upright zero pose), the arm may only move back (CL:13-14, RM:128).

### 3.9 `limit_joints(q, qd, to_pose)` (home and back-out) (CL:245-275)
Returns a scale `s in [0, 1]` and hits:
- every constraint (rigid or not, body included): skip if `to_pose and d < 0`; `u = n . (Jp_k qd)`; `s = min(s, allow(d)/u)` when `u > allow(d) + 1e-9` (CL:253-259);
- joints: same rule, skipped for `to_pose and d < 0` (CL:260-264);
- tilt only when not `to_pose`: `rate = -((J[3:] qd) . m)/sm`; `ok = allow(max_tilt - tilt)`; if `rate > ok + 1e-9`: `s = min(s, ok/rate)` (CL:265-274);
- `return max(0, s)`.
- to_pose = True (Triangle home): limits the arm is already past do not hold it back, the tool may tilt on the way, every other limit still applies (CL:247-249, RM:128).

### 3.10 `violations(q)` (start-up message) (CL:277-284)
Constraints with `d < 0` as "label (point)", "tilt N deg" if past max_tilt, "joint i" outside its limits.

### 3.11 Relation to ur_cell's gate (GA)
Same points (GA:60, CL:43), DH (KI:14-18), workspace / keep-out / tilt / joint rules (GA:88-117). Differences: the gate refuses a whole path (GA:129-216); the gamepad keeps the allowed part of each command (CL:12-14); the gate's table / singularity / max_step / path checks (GA:100-108, GA:118-125, SAF:70-79) are not used by the gamepad; ur_cell's `min_wrist_radius_mm 180` shoulder-singularity check (SAF:75) has no gamepad counterpart (Servo's condition number covers singularities, 4.3).

### 3.12 MoveIt scene (Servo's last line of defence) (CS)
`cell_scene.py` adds the same GC objects to MoveIt in base_link (x, y negated; column top at `scene_top` -15 mm) and removes an old "table" object (file lines 82-105, 119-134). `--no-gripper` is used (SR:139, SR:162, SS:66): the gripper collision comes from the URDF (EX:52-59, EX:76-92). Run again after Servo starts because Servo only learns of scene changes made after it started (SR:161-162, SS:64). Gamepad clearances (15/60/90 mm) are larger than Servo's 10 mm (SY:42), so Servo does not get stuck at objects (RM:129-131).

---

## 4. Motion execution: MoveIt Servo

### 4.1 Settings (SY, loaded by SL:32-36 under `moveit_servo`, plus top-level `update_period` and `planning_group_name` needed by the smoothing plugin, SL:34-36)
| key | value | meaning | ref |
|---|---|---|---|
| command_in_type | speed_units | m/s and rad/s | SY:9 |
| scale.linear / rotational / joint | 0.6 / 0.3 / 0.01 | yaml says "only for unitless"; installed description says max velocity for speed units (see 2.4) **UNCLEAR** | SY:10-13, MS:85-100 |
| publish_period | 0.01 s (100 Hz) | servo loop | SY:14 |
| max_expected_latency | 0.1 s | length of the trajectory window sent each cycle | SY:15 |
| command_out_type / topic | trajectory_msgs/JointTrajectory -> /scaled_joint_trajectory_controller/joint_trajectory | | SY:16-17 |
| publish_joint_positions / velocities / accelerations | true / false / false | controller rejects a last point with non-zero velocity | SY:18-20 |
| smoothing_filter_plugin_name | online_signal_smoothing::AccelerationLimitedPlugin | Butterworth cut steady speed | SY:21-24 |
| is_primary_planning_scene_monitor | false | | SY:25 |
| monitored_planning_scene_topic | /monitored_planning_scene | | SY:26-27 |
| move_group_name | ur_manipulator (base_link -> tool0) | | SY:28, SRDF:3 |
| ee_frame | tool0 | **not a parameter in 2.12.4** (absent from MS), ignored; the end-effector is the IK tip of ur_manipulator = tool0 | SY:29 |
| use_gazebo, num_outgoing_halt_msgs_to_publish (4) | | **not parameters in 2.12.4**, ignored | SY:8, SY:31 |
| incoming_command_timeout | 0.1 s | stop if no command for this long | SY:30 |
| lower_singularity_threshold | 100 | condition number where slowing starts | SY:32 |
| hard_stop_singularity_threshold | 200 | condition number where it halts | SY:33 |
| leaving_singularity_threshold_multiplier | 2.0 (default) | | MS:292-301 |
| singularity_step_scale | 0.01 (default) | | MS:303-310 |
| joint_limit_margins | 0.1 rad each | | SY:34 |
| halt_all_joints_in_cartesian_mode / joint_mode | true / true (defaults) | | MS:314-324 |
| override_velocity_scaling_factor | 0.0 (default) | 0 = use joint-velocity-limit scaling | MS:335-341 |
| apply_twist_commands_about_ee_frame | true (default, not set) | | MS:111-117 |
| topics | ~/delta_twist_cmds, ~/delta_joint_cmds, /joint_states, ~/status | node name servo_node | SY:35-38 |
| check_collisions | true | | SY:39 |
| collision_check_rate | 10 Hz | | SY:40 |
| self / scene_collision_proximity_threshold | 0.01 / 0.01 m | | SY:41-42 |
Robot model limits Servo uses: URDF velocity limits pan / lift 120 deg/s, elbow and wrists 180 deg/s; position limits +-360 deg except elbow +-180 deg (URJL); acceleration limits 5.0 rad/s^2 per arm joint (JL:3-21). IK solver: KDL (ur_moveit_config kinematics.yaml).

### 4.2 What Servo does with a command (UPSTREAM unless a file is cited)
Per 10 ms cycle:
1. Command older than 0.1 s -> smooth halt to the current state (SY:30; MS:102-107).
2. Twist in frame base_link = planning frame -> no transform. With `apply_twist_commands_about_ee_frame = true` the linear part is the velocity of the tool0 origin and the angular part is about tool0's origin with base_link-fixed axes. Matches the node's assumption (SY:7, GT:39-41, GT:731-735).
3. `dx = twist * 0.01`; target pose = current tool0 pose translated by dx[0:3], then rotated about the tool0 point by `AngleAxis(dx3, X) * AngleAxis(dx4, Y) * AngleAxis(dx5, Z)` in base axes; KDL IK seeded with the current joints, timeout 5 ms, approximate solutions allowed; `dq = solution - current`. No IK solution -> status INVALID, no motion.
4. Singularity scaling of dq: 6x6 Jacobian of tool0 (mixed m / rad), SVD; `kappa = sigma_max / sigma_min`; test vector = last column of U scaled by 0.01, mapped through the pseudo-inverse; if kappa does not grow along it, flip its sign; moving toward = `vector . dx > 0`. Upper threshold = 200 when moving toward, `100 + (200-100)*2 = 300` when moving away. If `100 < kappa < 200`: scale = `1 - (kappa - 100)/(upper - 100)`, status 1 (toward) or 3 (away). If `kappa >= 200`: scale 0, status 2 (HALT), whatever the direction.
5. Collision scaling: a separate 10 Hz thread checks the current state (self, unpadded; scene); if the distance is below 0.01 m the scale is 0 (status 5), else 1 (binary in 2.12). Multiplied into dq.
6. Smoothing: AccelerationLimitedPlugin limits the change of joint velocity per cycle to the robot model's acceleration limits (5.0 rad/s^2). **UNCLEAR** in detail (how it keeps direction when a limit binds).
7. Joint velocity limits: `scale = min_i clamp(v_i, -vmax_i, vmax_i)/v_i` applied to all joints.
8. Joint position bounds: a joint within 0.1 rad of a bound and moving toward it -> status 6; with halt_all_joints true all joints hold the current position.
9. Output: positions only, a rolling window of points covering 0.1 s ahead; trajectory mode continues from its own last command, not from the ~20 ms late measured state (SY:2-6, SY:15).
- Status codes and texts: GT:137-139; published on `/servo_node/status` (moveit_msgs/ServoStatus).
- Command types: `/servo_node/switch_command_type` (JOINT_JOG, TWIST) (GT:136, GT:397-404); `/servo_node/pause_servo` (SetBool) (GT:325).

### 4.3 What a C# re-implementation must reproduce
1. Twist -> joint speeds at 100 Hz (or the robot's 125 Hz): solve the TCP twist with the Jacobian of the point you command (tool0 + the w x r correction of 2.5, or directly the TCP). A damped least-squares / pseudo-inverse step is the equivalent of Servo's per-cycle IK.
2. Singularity slow-down with the same condition-number rule (thresholds 100 / 200, leaving multiplier 2, direction test as in 4.2 step 4), using the 6x6 Jacobian at tool0 in the same units (m and rad), or the stop behaviour will differ. Report status 1/2/3.
3. Joint position bounds: margin 0.1 rad to URDF bounds (+-2pi, elbow +-pi); halt all joints when one moving joint enters the margin toward its bound. Report status 6.
4. Joint velocity limits 120/120/180/180/180/180 deg/s, uniform scaling.
5. Acceleration limit 5 rad/s^2 per joint on the commanded joint velocity, including stops (Servo's smooth halt).
6. Collision stop: binary stop when any robot link (with EGH collision boxes EX:52-59, EX:76-92) is within 10 mm of a GC object (column top lowered 15 mm, GC:24-25) or of another link. Report status 5. This only matters as a backstop; the gamepad limits keep 15/60/90 mm.
7. Angular / linear clamp probably 0.3 rad/s / 0.6 m/s (2.4); with the node's own caps these never bind except d-pad diagonals (up to 0.42 rad/s).
8. Command watchdog: stop when no command for 0.1 s; joint moves (home, back-out) rely on this.
9. The escape logic (2.10) depends on statuses 2/5/6; keep them.

---

## 5. Gripper

### 5.1 Node side (GT:759-795, GT:52)
- If the action server `/egh_gripper/gripper_cmd` (control_msgs/GripperCommand) is ready: ignore while a goal is running ("the last command is still running"); else send `position = target` (0.0 close, 0.039 open), `max_effort = 0.0` (-> 50 % force); `grip_busy = true` until the result (GT:760-769).
- Else, real -> log "no gripper driver" and do nothing; sim with `egh_gripper_controller` active -> publish JointTrajectory `egh_finger_left_joint` to target in GRIP_TIME 0.8 s (GT:770-776, GT:92-93).
- Result text (GT:786-795), `mm = result.position * 2000` (opening between inserts):
  - close: `mm < 1.0` -> "closed, nothing between the inserts"; else `stalled` -> "holding something X mm wide"; else "stopped at X mm";
  - open: `reached_goal` -> "open, X mm" (X = 78.0 when fully open); else "not fully open: X mm".
  - What "closed, nothing between the inserts" means: grip without a part ends as outcome `no_part` (blocked + endstop, no success) (EDR:271-272); width = 78 - 2 * position; at full stroke 40 mm per jaw this is -2 mm, clamped to 0 by `q_of` (ED:148-149), so mm < 1. What "open 78 mm": release ended with success + endstop (EDR:283-284), width = 78 - 2*0 = 78 mm -> q 0.039 m (ED:63, RP:39).

### 5.2 ROS driver interface (ED)
- Topics: `/joint_states` (or `--joint-topic`) `egh_finger_left_joint` = each insert's distance from the middle, m, `clamp(width_mm/2000, 0, 0.039)`, 20 Hz (ED:12-13, ED:148-149, ED:299-303); `/egh_gripper/status` diagnostic_msgs/DiagnosticStatus 20 Hz (ED:290-311).
- Action `/egh_gripper/gripper_cmd` (ED:15-21, ED:235-258):
  - `position <= 0.0005` -> grip; force = 50 if `max_effort <= 0`, else nearest of (50, 75, 100) %;
  - `position >= 0.039 - 0.0005 = 0.0385` -> release (open to the end stop);
  - between -> move the EMPTY jaws to `position * 2000` mm opening (always full speed: never to grip);
  - goal rejected while another command runs (ED:228-229); cancel -> abort event -> controlled stop, force kept (ED:231-233);
  - result: `position = q_of(width)` (0 if unknown), `effort = force`, `stalled = outcome in {gripped, gripped_wrong_width, no_part, blocked}`, `reached_goal = outcome in {gripped, released, positioned, ok}`; goal canceled / succeeded / aborted accordingly (ED:247-258, EDR:42-44).
- Services: `/egh_gripper/enable` SetBool, data must be true = "jaws are EMPTY" -> acknowledge (up to 2x) + reference (drives the jaws to the end stop) (ED:22-23, ED:261-267, EDR:230-251); `/egh_gripper/acknowledge` Trigger (also re-takes the gripper after another master was detected) (ED:269-278); `/egh_gripper/stop` Trigger (abort a running command or send STOP) (ED:280-287).
- Status message (ED:290-311): name "egh_gripper", hardware_id "TURCK FEN20-4IOL" or "sim". Not connected: ERROR, "another controller drives the gripper" / "not connected", values [last_result]. Connected: level OK if status == 3 (ready) and referenced, ERROR if status == 0, else WARN; message = status name ("error", "out_of_spec", "maintenance", "ready") + ", not referenced" when not referenced and not error; values: status, referenced, success, blocked, endstop, process_cmd, position_mm, data_valid, width_mm (1 decimal), busy, last_result.
- Statuses of commands (EDR:34-35): gripped, gripped_wrong_width, no_part, released, blocked, positioned, ok, timeout, aborted, error, unknown.
- Domain guard: the real TURCK only in ROS domain 11 (ED:353-355).

### 5.3 TURCK FEN20-4IOL / Modbus details (EP, EM, EDR, RP:32-43)
- Address: TURCK 192.168.1.252, Modbus TCP port 502, unit id 1, IO-Link port 1 (RP:34-37). Socket timeout 0.5 s, TCP_NODELAY, MBAP framing, functions 3 (read holding), 4 (read input), 6, 16 (write multiple) (EM:23-37, EM:60-102).
- Registers (EP:6-8, EP:33-47):
  - PDin (input registers) `0x0001 + 0x10*(port-1)`, 4 words -> port 1: 0x0001..0x0004;
  - PDout (holding registers) `0x0801 + 0x10*(port-1)`, 4 words -> 0x0801..0x0804;
  - basic input register 0x0000, bit `8 + port - 1` = DVS (port data valid);
  - read-only diagnostics: 0x1000 ident, 0x1017 mapping revision (expect 2), 0x1120 output watchdog ms (never written), 0x1130 connection mode, 0x1131 connection timeout s (EP:34-39, EDR:80-97).
- PDout words (EP:59-60): w0 = `execute(bit15) | (cmd & 0x7F) << 8 | (workpiece & 0xF) << 4 | direction & 1`; w1 = `(force_code & 7) << 8`; w2, w3 = target position float32 big-endian (high word first), mm per jaw from the referenced zero (EP:50-56).
- Command codes (EP:16-25): 0 FastStop (never written except fast_stop), 1 ACK, 2 REFERENCE, 3 RELEASE, 4 GRIP, 5 POSITION, 6 RELATIVE, 7 STROKE, 8 STOP, 9 CALIBRATE. Force codes (EP:29): 100 % -> 0, 75 % -> 1, 50 % -> 2 (25 % not offered).
- PDin words (EP:63-90): w0 bit15 process_cmd echo, bit14 blocked, bit13 endstop, bit12 success, bit11 referenced, bits10..8 status (0 error, 1 out of spec, 2 maintenance, 3 ready), bits7..0 workpieces; w1 sensors; w2, w3 position float32 mm per jaw.
- Width <-> position (EDR:74-78): `width = open_width - 2 * position` (open_width 78 mm, RP:39); `position = (78 - width)/2`; stroke 40 mm per jaw (RP:38).
- Four-phase handshake (EDR:150-166): read status (DVS required); if process_cmd still 1 from an interrupted handshake, write last word0 without execute and wait for echo 0; write params with execute 0; write with execute 1 (rising edge); wait echo = 1 (<= 0.3 s); write execute 0 (cmd kept); wait echo = 0 (<= 0.3 s).
- Then ignore flags for SETTLE_MIN_S 0.15 s (0.3 s for reference) and wait for the completion predicate on 2 consecutive reads, polling every 10 ms (EDR:58-60, EDR:135-148, EDR:168-179).
  - grip: done when blocked or success or status 0; timeout 3.0 s; `success & blocked & !endstop` -> gripped; `blocked & endstop & !success` -> no_part (EDR:253-274);
  - release: done when success or blocked or status 0; 3.0 s; `success & endstop` -> released; `blocked & !success` -> blocked (EDR:276-288);
  - position: done when success or blocked or status 0; 3.0 s (EDR:290-305);
  - acknowledge: handshake then 0.1 s (EDR:220-228); enable: up to 2 ACKs 0.2 s apart, then REFERENCE with 15 s timeout (EDR:230-251);
  - abort or timeout -> controlled STOP handshake (EDR:181-209); grip/release/position require status != 0 and referenced (EDR:211-217).
- Keep-alive (ED:26-34, ED:71-119): the TURCK drops an output not refreshed for 500 ms (output watchdog) and the EGH then sees code 0 = FastStop. `read_status()` re-writes the last output when it is older than REPEAT_S 0.12 s; a keeper thread reads status every 0.02 s and every 0.5 s checks that the PDout registers still hold its own last write (else another master writes: let go and refuse until acknowledge) (ED:180-204).
- Take-over on connect (ED:104-115, ED:156-178): connect (reads only), write STOP `[0x0800, 0, 0, 0]`, watch 0.6 s; ERROR state is acknowledged (no motion). Reconnect attempts at most every 2 s (ED:159). On exit: write STOP, stop refreshing; 0.5 s later the TURCK watchdog puts the EGH into FastStop (ED:33, ED:371-377).
- **UNCLEAR:** RP:40 says the expected value of TURCK 0x1120 is 0 ms (= keep outputs), but ED:26-27, ED:33 and RM:153 say Ginger's TURCK drops outputs after 500 ms. The driver is written for 500 ms; the actual register value is not in the files.
- Measured on the real gripper: open to 78 mm in 0.94 s (RM:154); data sheet 0.8 s (EX:11).

### 5.4 EGH geometry (EX)
- Joint `egh_finger_left_joint`: prismatic, 0 = inserts touch, 0.039 m = fully open (78 mm); right jaw mimics it; limit 0..0.039 m, velocity 0.05 m/s (EX:13-15, EX:100-110). Initial 0.039 in sim (EX:27, EX:162).
- `egh_tcp`: 124.8 (flange -> M8 finger screw) + 62.7 (screw -> insert centre) = 187.5 mm, axes as the flange (EX:17-18, EX:145-150; RP:22-27).
- Meshes `ddu_ur10_description/meshes/schunk_egh/`: egh_housing, egh_adapter, egh_badge, egh_jaw_left, egh_jaw_right, aub_egh_top_jaw, aub_egh_insert (.stl, mm) (EX:5-10, EX:41-49, EX:73, EX:124, EX:136).
- Collision boxes: housing lower block 89 x 87 x 60 mm at (1.3, 0, 30); upper 114 x 79 x 50 at (0, 0, 85.1) (EX:52-59); per jaw: slide 39 x 15 x 7.8 at (+-28, +-2.5, 112.1), block 10 x 20 x 23.8 at (+-45, 0, 120.9), top jaw 29 x 34 x 40 at (+-(39+14.5), 0, 137.5), 20.5 x 26.4 x 40 at (+-(39+10.3), 0, 177.5) mm, in the jaw frame which equals the gripper frame when fully open (EX:76-92).

---

## 6. Status panel (SP)

- Window "UR10 + EGH live status", 900 x 500, refresh every 100 ms (SP:136, SP:163-166). Two columns: Gamepad, Robot, Gripper (left); TCP, Joints (right) (SP:144-162).
- Show / hide (SP:233-247, SP:222-226): `live = teleop state received < 2.0 s ago` (STALE SP:45); `want = --show or (live and state.panel)`; if live and not panel: clear `user_hidden`; show when wanted and not user-hidden; hide when not wanted. Closing the window publishes `/teleop/set_panel false`, sets user_hidden, hides (never quits). Touchpad shows it again (GT:577-578). Real mode starts with panel = true (GT:293).
- Colours (SP:52): GREEN #2e7d32, ORANGE #e65100, RED #c62828, GREY #757575; none = default text colour.
| Group / row | Source | Text | Colour | ref |
|---|---|---|---|---|
| Gamepad / Mode | /teleop/state mode | "simulation", "simulation, real-robot rules", "REAL ROBOT (Ginger)"; "gamepad node not running" if not live | red for real; grey if not live | SP:46, SP:250, SP:272-273 |
| Controller | pad | "connected" / "not connected (start DualSense-Bridge)" | green / orange | SP:251-252 |
| Speed | speed, turn_deg_s | "{speed*1000:.0f} mm/s, turning {turn:.0f} deg/s" + Slower / Faster buttons + slider | | SP:253, SP:184-209 |
| Speed cap | cap | "{cap*1000:.0f} mm/s (ur_cell safety.yaml)" | | SP:254 |
| Dead-man (L1) | deadman_required, deadman | "held" / "released: the arm does not move"; "not needed (simulation)" | green / orange; grey | SP:255-259 |
| Lock | locked | "LOCKED: {reason} (PS unlocks)" / "not locked" | red / green | SP:260-261 |
| Servo | servo | status text | green if "ok", else orange | SP:262 |
| Cell limits | limits | "off (simulation)" (null) / "clear" ([]) / "at: a, b" | grey / green / orange | SP:263-265 |
| Robot / Robot mode | /io_and_status_controller/robot_mode (latched) | name (SP:47-48) | green if 7, red otherwise, grey if none | SP:84-85, SP:277-279 |
| Safety | .../safety_mode | name (SP:49-51) | green if 1, red, grey | SP:86-87, SP:280-281 |
| External Control | .../robot_program_running | "running" / "NOT running" | green / red / grey | SP:88-89, SP:282-283 |
| Speed scaling | /speed_scaling_state_broadcaster/speed_scaling (Float64 %, latched) | "{x:.0f} %" (pendant slider x controller slow-down; 0 with no program) | none if >= 99.5, orange below, grey if none | SP:82-83, SP:284-287 |
| Gripper / Opening (inserts) | /egh_gripper/status width_mm if < 2 s old, else egh_finger_left_joint * 2000 | "{mm:.1f} mm" | grey "-" if neither | SP:321-328 |
| State | status message | message; "simulated gripper (no driver)" / "gripper driver not running" without a driver | level 0 green, 1 orange, else red; grey without driver | SP:329-336 |
| Last result | status value last_result | text | | SP:337 |
| Enable gripper button | `/egh_gripper/enable` | "Enable gripper (jaws must be empty)"; enabled only when the driver status is fresh; info box if the service is not ready; Yes/No question (default No) "Are the jaws empty? Enabling acknowledges the alarm and runs the reference move: the jaws open to the mechanical stop." -> SetBool(true) | | SP:142-143, SP:211-220, SP:334, SP:338 |
| TCP / X Y Z | TF `base` -> first of egh_tcp, tool0_controller, tool0 | "{x:8.1f} {y:8.1f} {z:8.1f} mm" (pendant base frame) | | SP:43-44, SP:123-129, SP:304 |
| RX RY RZ | same | rotation vector in degrees from the quaternion (w < 0 flipped) | | SP:55-64, SP:305-306 |
| Actual speed | TF differences, at most every 50 ms, filtered `0.6*old + 0.4*new` (linear, and angle `2 acos|q0.q|`) | "{mm/s:.0f} mm/s, {deg/s:.0f} deg/s" | orange if > 2 mm/s or > 0.01 rad/s | SP:296-309 |
| TCP frame | which frame was found | name | grey | SP:310 |
| Joints / Base, Shoulder, Elbow, Wrist 1-3 | /joint_states (sensor QoS); velocity from the message if present and non-zero, else differenced over >= 50 ms, filtered 0.5/0.5 | "{deg:8.2f} deg {deg/s:7.1f} deg/s"; speeds < 0.05 deg/s shown as 0 | orange if > 0.5 deg/s; grey "-" if unknown | SP:100-116, SP:311-320 |
- Buttons: Slower / Faster: nearest step index to the current speed +-1, clamped, published on `/teleop/set_speed` (SP:200-209). Slider 0..len(steps)-1, page step 1, enabled only when live, sends on release (SP:189-195, SP:266-274).

---

## 7. Real robot interface

### 7.1 Start sequence (SGR, SR)
- SGR asks for Enter after a warning (area clear, hand on e-stop, no other program on Ginger, no Grasshopper Remote UR because connecting takes over the robot) (SGR:20-31), runs SR (SGR:33), then the bridge (SGR:37).
- SR (domain 11; dry run domain 12, mock hardware, EGH simulator, rehearse on port 9871) (SR:43-50):
  1. Stops the simulation (SR:82-101).
  2. Dashboard checks, read-only, TCP 192.168.1.101:29999: read the greeting, send `robotmode`, `safetymode`, `programState`, one line each, 2 s timeouts (SR:76-81). Requires "Robotmode: RUNNING", "Safetymode: NORMAL", and an answer starting with "STOPPED" (no program running; it would be replaced) (SR:109-112).
  3. `ur_robot_driver ur_control.launch.py ur_type:=ur10 robot_ip:=192.168.1.101 headless_mode:=true reverse_ip:=192.168.1.233 kinematics_params_file:=ur10_calibration.yaml description_file:=ginger_egh.urdf.xacro launch_dashboard_client:=false launch_rviz:=false` (SR:39, SR:48, SR:117-119). Headless: the driver sends the External Control program to Ginger, which holds still until ROS sends motion (SR:4-6, SR:124). Waits for "Robot connected to reverse interface" (40 s) (SR:123). Needs Windows portproxy 192.168.1.233:50001-50004 -> WSL and a firewall rule (SR:27-28).
  4. MoveIt + RViz (velocity scaling 0.02, acceleration 0.05) (SR:134-135), cell_scene (SR:139), EGH driver (SR:146), panel (SR:149), Servo + cell_scene again (SR:159-162), gamepad node `--real --port 9870` (SR:164).
- Receive timeout: GU sets `robot_receive_timeout="1.0"` (GU:115); for realtime commands (Servo, trajectories) the driver caps it at 0.2 s ("above the maximum allowed timeout for realtime commands 200") (GU:2). 0.04 s dropped after ~25 s, 0.2 s after 4 min over WSL + portproxy; a 2.3 s WSL stall ended the program (GU:2, RM:111). GE:4-5, SR:6 and RM:106 say 0.2 s, which is the effective value.
- Program loss -> node locks; PS calls `/io_and_status_controller/resend_robot_program` (headless only) and unlocks once RUNNING, NORMAL and program running are reported again (GT:583-601, RM:111).
- Stop: `stop_real_control.sh` (arm stays where it is, program ends with the driver) (RM:112).
- Pipeline: Servo -> JointTrajectory at 100 Hz -> scaled_joint_trajectory_controller (which scales execution by the pendant speed slider, SP:285) -> driver -> External Control program over the reverse interface (SY:16-17, SY:3).

### 7.2 What ur_cell already does with ur_rtde (Python, same robot)
- `RTDEControlInterface(ip, -1.0, FLAG_UPLOAD_SCRIPT | FLAG_UPPER_RANGE_REGISTERS)` + `RTDEReceiveInterface(ip)`; `setWatchdog(watchdog_hz = 10)` right after connect (UB:31-40, RP:18). Connecting stops any program running on the controller (UB:9, UCM:36).
- State: `getActualQ`, `getActualTCPPose`, `getTargetQ`, `getSafetyMode`, `getRobotMode`, `isProgramRunning`, `getActualTCPSpeed` (UB:52-70).
- Motion: asynchronous `moveL` / `moveJ` (UB:72-80); stop with finite deceleration `stopL(decel)` (UB:82-85, SAF:93-96).
- Supervisor at 50 Hz: kicks the watchdog, halts on health problems (safety not NORMAL/REDUCED, not RUNNING, script not running), joint tracking error > 0.08 rad (CC:751-782, RB:14, RB:48-60, SAF:100-103).
- Recover only after the operator cleared the stop: `reuploadScript()` + `setWatchdog` (UB:104-109); no dashboard power / brake / unlock calls anywhere (UB:8).
- Controller cross-check `isPoseWithinSafetyLimits`, `isJointsWithinSafetyLimits` (UB:111-117).
- Pendant TCP check: scripts compare the pendant TCP with RP and refuse to move when they differ (UCM:30-33; ur_cell urcell/tool.py:65-76).

### 7.3 What an equivalent without ROS needs (design notes, not existing code)
1. State at 125 Hz over RTDE (port 30004): actual_q, actual_qd, actual_TCP_pose, robot_mode, safety_mode, runtime_state / a "program running" flag, speed scaling. Lock rules as 2.6 (RUNNING = 7, NORMAL = 1, program running), latched until PS.
2. A control program on the robot that follows streamed joint velocities (URScript `speedj`) or positions (`servoj`), with its own watchdog equal to the effective 0.2 s receive timeout and a stop with finite deceleration when the stream stops (Servo stops after 0.1 s without commands). Options: ur_rtde's control script (as ur_cell; C# would need a wrapper around the C++ library or an own RTDE client), or an own URScript loop reading RTDE input registers. Using `speedl` with the pendant TCP (187.5 mm, RP:22-27) would turn about the TCP natively (base frame = pendant base, so no x/y sign flip).
3. Equivalent of "resend program" after a program loss (reupload / restart the script) only on PS and only when RUNNING and NORMAL.
4. Read-only start checks: dashboard 29999 `robotmode`, `safetymode`, `programState` as in SR:109-112.
5. One controller at a time: connecting replaces the running program; the same applies to the TURCK (one writer, ED:34).
6. Singularity, joint-limit, velocity, acceleration and collision behaviour of Servo (4.3) and all node logic of section 2 must be ported, since ur_cell's gate checks whole moves only.

---

## 8. Constants

### 8.1 gamepad_teleop.py
| name | value | ref |
|---|---|---|
| PORT | 9870 | GT:90 |
| FRAME, TIP, TCP | base_link, tool0, egh_tcp | GT:91 |
| GRIP_CTRL, GRIP_JOINT | egh_gripper_controller, egh_finger_left_joint | GT:92 |
| GRIP_OPEN | 0.039 m per insert (78 mm gap) | GT:93 |
| GRIP_TIME | 0.8 s (sim gripper) | GT:93 |
| JOINTS | shoulder_pan, shoulder_lift, elbow, wrist_1, wrist_2, wrist_3 | GT:94-95 |
| HOME | [0.0, -1.57, 1.57, -1.57, -1.57, 0.0] rad | GT:96 |
| SERVO_CTRL, TRAJ_CTRL | forward_position_controller, scaled_joint_trajectory_controller | GT:97 |
| REAL_DOMAIN | "11" | GT:104 |
| SPEED_STEPS | 0.02, 0.05, 0.10, 0.15, 0.20, 0.25, 0.30, 0.35 m/s | GT:105 |
| ROT_MAX | 0.3 rad/s | GT:106 |
| ROT_PER_LIN | 2.0 (rad/s per m/s) | GT:109 |
| HOLD_GAIN | 3.0 1/s | GT:116 |
| HOLD_MAX | 0.05 m/s | GT:117 |
| HOME_SPEED | 0.6 rad/s (sim) | GT:118 |
| DEADZONE | 0.12 | GT:119 |
| STALE | 0.25 s | GT:120 |
| RATE | 50 Hz | GT:121 |
| HALTS | {2, 5, 6} | GT:126 |
| SING_CLEAR | 0.25 (abs sin, ~15 deg) | GT:128 |
| LIMITS | [2pi, 2pi, pi, 2pi, 2pi, 2pi] rad | GT:129 |
| LIMIT_MARGIN | 0.35 rad | GT:130 |
| ESCAPE_SPEED | 0.8 rad/s (sim) | GT:131 |
| SAME_WAY | 0.7 | GT:132 |
| radial update threshold | 0.15 m | GT:725 |
| halt-pose tolerance | 0.02 rad | GT:663 |
| escape timeouts | 4.0 s known cause, 1.0 s unknown | GT:692, GT:695 |
| escape gain | 3.0 1/s | GT:702 |
| escape cool-down | 0.3 s | GT:716 |
| home gain / at-home tolerance | 2.0 1/s / 0.005 rad | GT:822, GT:816 |
| zero twists on halt | 5 | GT:808 |
| all-cut threshold | 1e-5 | GT:644 |
| startup waits | hardware 30 s, gripper 3 s / 1 s, robot status 5 s, unpause 30 s, servo status 15 s | GT:353, GT:433, GT:437, GT:451, GT:453 |
| sim home trajectory | wrist 3 +0.1 rad at 3 s, home at 4 s | GT:414-419 |
| PadLink recv timeout | 2.0 s | GT:182 |
| state rate | 10 Hz | GT:459 |

### 8.2 cell_limits.py
| name | value | ref |
|---|---|---|
| D, A, ALPHA | see 3.2 | CL:28-30 |
| TCP_Z | 0.1875 m | CL:31 |
| JAW_TIPS | (+-0.060, +-0.015, 0.010) m, TCP frame | CL:32 |
| JAW_CLEAR_MM | 5 (floor only, unused by gamepad) | CL:33 |
| BODY | (+-0.057, +-0.0435, {-0.1875, -0.0775}) m | CL:35 |
| TOOL / WRIST / LINK_CLEAR_MM | 15 / 60 / 90 | CL:36 |
| FAR | 0.5 m | CL:40 |
| TAU | 0.4 s | CL:41 |
| RIGID | tcp, flange, wrist3, jaws (+ jaw*, body*) | CL:42, CL:46-48 |
| LINKS | elbow, wrist1, wrist2, wrist3, flange, tcp | CL:43 |
| Jacobian eps | 1e-6 | CL:92 |
| DLS damping | 1e-4 (lambda^2) | CL:229 |
| rigid projection passes | 3 | CL:222 |
| tolerances | 1e-9 (speed), 1e-6 (tilt axis) | CL:213, CL:225 |

### 8.3 safety.yaml values used (SAF)
margin_mm 30 (58); workspace x/y [-1100, 1100], z [-50, 1300] mm (37-40, bottom unused); keep_out base_column [-260,260] x [-260,260] x [-100,1400] mm, points tcp/flange/wrist2/wrist3 (46-51); max_tilt_deg 30 (65-66); joints limits_deg [-350,350] x5, [-270,270] (68-69); speed_profiles slow linear 0.05 m/s, joint_rps 0.25; normal linear 0.15 (81-83); tcp_speed_cap_mps 0.25 (84). Read but not used by the gamepad: table_z_mm 0 (35), min_clearance tcp 15 / links 80 mm (42-44). Note: SAF:7 `verified: false`, values partly placeholders (SAF:4-5, SAF:32-34).

### 8.4 Servo (SY) and robot model
publish_period 0.01 s; max_expected_latency 0.1 s; incoming_command_timeout 0.1 s; scale linear 0.6, rotational 0.3, joint 0.01; singularity 100 / 200, leaving multiplier 2.0 (default), step scale 0.01 (default); joint_limit_margins 0.1 rad; collision 10 Hz, 0.01 m self, 0.01 m scene; acceleration limit 5.0 rad/s^2 (JL:3-21); velocity limits 120, 120, 180, 180, 180, 180 deg/s; position limits +-360 deg, elbow +-180 deg (URJL).

### 8.5 Gripper (ED, EDR, EP, RP)
Q_MAX 0.039 m (ED:63); RATE 20 Hz (ED:64); KEEP_S 0.02 s (ED:65); OTHER_CHECK_S 0.5 s (ED:66); TAKE_OVER_S 0.6 s (ED:67); FORCES (50, 75, 100) % (ED:68); REPEAT_S 0.12 s (ED:75); reconnect interval 2.0 s (ED:159); grip threshold 0.0005 m, release threshold 0.0385 m (ED:237, ED:240); POLL_S 0.01 s, ECHO_TIMEOUT_S 0.3 s, SETTLE_MIN_S 0.15 s (reference 0.3 s), stable reads 2 (EDR:58-60, EDR:179, EDR:247); grip / release / position timeouts 3.0 s, reference 15 s (EDR:230, EDR:253-254, EDR:276, EDR:290); Modbus timeout 0.5 s (EM:23); TURCK 192.168.1.252:502, unit 1, IO-Link port 1, open width 78 mm, stroke 40 mm per jaw, sim port 15020 (RP:34-41); TURCK output watchdog 500 ms (ED:26, **UNCLEAR**, see 5.3).

### 8.6 Robot / network
Ginger 192.168.1.101 (SR:39, RP:16); PC reverse_ip 192.168.1.233 (SR:39); reverse ports 50001-50004 (SR:27); dashboard 29999 (SR:77); ROS domain 11 real, 12 dry run, 0 sim (GT:104, SR:44-47); robot_receive_timeout 1.0 s set, 0.2 s effective (GU:2, GU:115); pendant TCP 187.5 mm, rpy 0 (RP:22-27); payload 1.35 kg, CoG (0, 0, 70) mm (RP:28-29, estimated); ur_cell watchdog 10 Hz (RP:18).

### 8.7 Status panel (SP)
STALE 2.0 s (SP:45); refresh 100 ms (SP:166); TCP speed filter 0.6/0.4, sample >= 50 ms (SP:296-302); joint speed filter 0.5/0.5 over >= 50 ms (SP:113-115); moving thresholds 2 mm/s, 0.01 rad/s (SP:307); joint orange > 0.5 deg/s, zeroed < 0.05 deg/s (SP:315-318); speed scaling orange < 99.5 % (SP:287).

---

## 9. Open points (summary of UNCLEAR items)
1. Whether `scale.rotational 0.3` / `scale.linear 0.6` cap speed_units commands in Servo 2.12.4, and how (2.4, 4.1). Most likely explanation of the measured ~0.32 rad/s turning limit.
2. SY keys `ee_frame`, `use_gazebo`, `num_outgoing_halt_msgs_to_publish` are not Servo 2.12.4 parameters (ignored).
3. Exact AccelerationLimitedPlugin algorithm (4.2 step 6).
4. Joint-limit halting: upstream halts only when moving toward the bound; the node comment says it stops whichever way (2.10).
5. TURCK output watchdog: 500 ms (driver) vs expected 0 ms (RP:40).
6. Jaw axis rotation about the flange z not measured (EX:20): JAW_TIPS / BODY x-y orientation assumed.
7. Limits use nominal DH, TF uses Ginger's calibration (3.2).
8. Bridge port fixed at 9870; dry run uses 9871 (1.4).
9. Stale texts: rehearse "no Triangle-home" (GT:10-11, SS:8); "table" in SGR:27; SY:1 "SIMULATED" (also used for the real robot, SR:159); SY:42 jaw-tip / table comment; GE:4-5 "0.2 s" vs GU:115 1.0 s.
10. Whether mock hardware in the dry run reports robot / safety / program status (2.6).
11. winmm U / V = L2 / R2 (unused).
