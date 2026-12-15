"""Runs DDU EGH programs in URSim 3.15.8 against simulated grippers and checks what the controller did.
Test equipment only: URSim on 127.0.0.1, the TURCK/EGH mock on this PC (reached from the container as
host.docker.internal), the URCap 1.0.2 daemon mock inside the container.

  python run_ursim.py [--only text] [--keep]     # --keep: reuse a running URSim instead of a fresh one
  python run_ursim.py --generated <dir> [--keep]  # programs Grasshopper + Robots wrote (GH smoke --egh-example)

The Core tests write the programs (tests/DDU.UR10.Core.Tests/EghPlanTests.cs, WriteUrsimPrograms).
Results: artifacts/egh-ursim/results.json, gripper logs in artifacts/egh-ursim/logs.
"""
from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import time
from pathlib import Path

import ursim

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
OUT = REPO / "artifacts" / "egh-ursim"

# (name, program, mock arguments, expected "done" or a piece of the failure text, rising edges or None, runs)
MODBUS = [
    ("grip part", "open_grip32_open", ["--object", "32"], "done", [4, 3], 1),
    ("grip part, gripper starts at the rising edge", "open_grip32_open", ["--object", "32", "--start-on", "rise"], "done", [4, 3], 1),
    ("grip part, stale flags 0.5 s", "open_grip32_open", ["--object", "32", "--stale", "0.5"], "done", [4, 3], 1),
    ("grip part, echo after 400 ms", "open_grip32_open", ["--object", "32", "--echo-ms", "400"], "done", [4, 3], 1),
    ("close on nothing", "open_close_open", [], "done", [4, 3], 1),
    ("close on nothing, rising-edge model", "open_close_open", ["--start-on", "rise"], "done", [4, 3], 1),
    ("start closed", "closed_open_closed", ["--start", "closed"], "done", [3, 4], 1),
    ("no start check", "no_start_open_close", [], "done", [4], 1),
    ("leftover execute bit", "open_close_open", ["--leftover-exec"], "done", [4, 3], 1),
    ("repeat run", "open_close_open", [], "done", [4, 3, 4, 3], 2),
    ("no part to grip", "open_grip32_open", [], "closed on nothing", [4], 1),
    ("unexpected part", "open_close_open", ["--object", "32"], "part is between the jaws", [4], 1),
    ("wrong part width", "open_grip32_open", ["--object", "50"], "wrong width", [4], 1),
    ("start state differs", "closed_open_closed", [], "does not start as the path expects", [], 1),
    ("no IO-Link data", "start_open", ["--dvs-off"], "no valid IO-Link data", [], 1),
    ("not referenced", "start_open", ["--unreferenced"], "not referenced", [], 1),
    ("gripper error", "start_open", ["--error"], "in ERROR", [], 1),
    ("echo too slow", "open_close_open", ["--echo-ms", "1500"], "did not answer", [4], 1),
    ("too slow to finish", "open_close_open", ["--speed", "5"], "not confirmed in time", [4, 8], 1),
    ("another writer", "open_grip32_open", ["--object", "32", "--intruder", "33536", "--intruder-after", "1.0"],
     "DDU EGH:", None, 1),   # a controlled halt; the program cannot always name the other writer
]
URCAP = [
    ("URCap 1.0.2: grip part", "urcap_open_grip32_open", ["--object", "32"], "done", ["cmdGrip", "cmdRelease"], 1),
    ("URCap 1.0.2: close on nothing", "urcap_open_close_open", [], "done", ["cmdGrip", "cmdRelease"], 1),
    ("URCap 1.0.2: no part to grip", "urcap_open_grip32_open", [], "closed on nothing", ["cmdGrip"], 1),
    ("URCap 1.0.2: disconnected", "urcap_open_close_open", ["--disconnected"], "not connected", [], 1),
    ("URCap 1.0.2: not referenced", "urcap_open_close_open", ["--unreferenced"], "not referenced", [], 1),
]


# Programs written by the GH smoke (--egh-example) from the real EGH Action and Record Targets. Only the TURCK
# address is replaced by the mock's. (file suffix, mock, mock arguments, rising edges or URCap calls)
GENERATED = [
    ("modbusManual", "modbus", ["--start", "closed"], [3, 4]),
    ("modbusRecorded", "modbus", ["--start", "closed"], [3]),
    ("manual", "urcap", ["--start", "closed"], ["cmdRelease", "cmdGrip"]),
    ("recording", "urcap", ["--start", "closed"], ["cmdRelease"]),
]


def listening(port: int) -> bool:
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=0.3):
            return True
    except OSError:
        return False


def write_programs(target: Path, ip: str) -> None:
    env = dict(os.environ, DDU_EGH_URSIM_DIR=str(target), DDU_EGH_URSIM_IP=ip)
    r = subprocess.run(["dotnet", "run", "--project", str(REPO / "tests" / "DDU.UR10.Core.Tests"), "-c", "Debug",
                        "--no-build", "--", "WriteUrsimPrograms"], env=env, capture_output=True, text=True)
    if r.returncode != 0:
        raise RuntimeError("writing the test programs failed:\n" + r.stdout[-2000:] + r.stderr[-1000:])


def run_program(folder: Path, program: str, runs: int) -> list[dict]:
    return [ursim.run(str(folder / (program + ".script")), timeout=60) for _ in range(runs)]


def judge(reports: list[dict], expected: str) -> tuple[bool, str]:
    texts = " || ".join(m.get("text", "") for r in reports for m in r["messages"])
    exception = any(m["kind"] == "runtime_exception" for r in reports for m in r["messages"])
    if expected == "ended":
        ok = all(r["started"] and r["ended"] for r in reports) and "DDU EGH:" not in texts
    elif expected == "done":
        ok = all(r["ended"] for r in reports) and texts.count("DDU EGH TEST DONE") == len(reports) and "DDU EGH:" not in texts
    else:
        ok = expected in texts
    return ok and not exception, texts


def modbus_case(folder: Path, logs: Path, name, program, args, expected, edges, runs) -> dict:
    log = logs / (name.replace(" ", "_").replace(",", "").replace(":", "") + ".jsonl")
    log.unlink(missing_ok=True)
    if listening(502):
        raise RuntimeError("something already listens on 127.0.0.1:502")
    mock = subprocess.Popen([sys.executable, str(HERE / "egh_mock.py"), "--host", "127.0.0.1", "--quiet",
                             "--log", str(log), *args])
    try:
        for _ in range(50):
            if listening(502):
                break
            time.sleep(0.1)
        reports = run_program(folder, program, runs)
    finally:
        mock.terminate()
        mock.wait()
    events = [json.loads(line) for line in log.read_text().splitlines() if line.strip()] if log.exists() else []
    got = [e["command"] for e in events if e["event"] == "edge" and e["value"] == 1]
    violations = [e for e in events if e["event"] == "violation"]
    # The TURCK keeps its outputs after the program (Ginger: watchdog 0), so the program must not leave the
    # execute bit set. Not checked when another master writes last.
    words = [e["word"] for e in events if e["event"] == "control"]
    if "--intruder" not in args and words and words[-1] & 0x8000:
        violations.append({"event": "violation", "reason": "execute bit left set", "value": words[-1]})
    ok, texts = judge(reports, expected)
    ok = ok and (edges is None or got == edges) and not violations
    return {"scenario": name, "ok": ok, "expected": expected, "commands": got, "want": edges,
            "violations": violations, "seconds": [r["seconds"] for r in reports], "controller": texts[:500]}


def urcap_case(folder: Path, name, program, args, expected, calls, runs) -> dict:
    c = ursim.NAME
    ursim.sh("docker", "exec", c, "sh", "-c",
             "[ -f /tmp/urcap.pid ] && kill $(cat /tmp/urcap.pid) 2>/dev/null; rm -f /tmp/urcap.jsonl /tmp/urcap.pid; true", check=False)
    ursim.sh("docker", "exec", "-d", c, "sh", "-c",
             "echo $$ > /tmp/urcap.pid; exec python3 /tmp/egh_urcap_mock.py --log /tmp/urcap.jsonl " + " ".join(args))
    time.sleep(1.5)
    try:
        reports = run_program(folder, program, runs)
    finally:
        ursim.sh("docker", "exec", c, "sh", "-c", "kill $(cat /tmp/urcap.pid) 2>/dev/null; true", check=False)
    raw = ursim.sh("docker", "exec", c, "sh", "-c", "cat /tmp/urcap.jsonl 2>/dev/null; true", check=False)
    events = [json.loads(line) for line in raw.splitlines() if line.strip()]
    got = [e["name"] for e in events if e["event"] == "call" and e["name"] in ("cmdGrip", "cmdRelease", "cmdStop")]
    ok, texts = judge(reports, expected)
    ok = ok and (calls is None or got == calls)
    return {"scenario": name, "ok": ok, "expected": expected, "commands": got, "want": calls,
            "seconds": [r["seconds"] for r in reports], "controller": texts[:500]}


def generated_cases(source: Path, folder: Path, ip: str) -> list[tuple]:
    cases = []
    for suffix, kind, args, want in GENERATED:
        found = sorted(source.glob(f"*.{suffix}.txt"))
        if not found:
            continue
        text = found[0].read_text(encoding="utf-8")
        turck = None
        for line in text.splitlines():
            if "modbus_add_signal(\"" in line:
                turck = line.split('"')[1]
                break
        if turck:
            text = text.replace(f'"{turck}"', f'"{ip}"')
        name = "generated_" + suffix
        (folder / (name + ".script")).write_text(text if text.endswith("\n") else text + "\n", encoding="utf-8")
        cases.append((f"Grasshopper {suffix}", name, args, "ended", want, 1, kind))
    return cases


def main() -> int:
    only = sys.argv[sys.argv.index("--only") + 1] if "--only" in sys.argv else None
    source = Path(sys.argv[sys.argv.index("--generated") + 1]) if "--generated" in sys.argv else None
    if "--keep" not in sys.argv:
        ursim.stop()            # a fresh controller: no Modbus signals left from earlier programs
    ursim.start()
    ip = ursim.sh("docker", "exec", ursim.NAME, "getent", "ahostsv4", "host.docker.internal").split()[0]
    folder = OUT / "programs"
    folder.mkdir(parents=True, exist_ok=True)
    write_programs(folder, ip)
    ursim.sh("docker", "cp", str(HERE / "egh_urcap_mock.py"), f"{ursim.NAME}:/tmp/egh_urcap_mock.py")
    logs = OUT / "logs"
    logs.mkdir(parents=True, exist_ok=True)
    results = []
    cases = [c + ("modbus",) for c in MODBUS] + [c + ("urcap",) for c in URCAP]
    if source is not None:
        cases = generated_cases(source, folder, ip)
    for *case, kind in cases:
        if only and only not in case[0]:
            continue
        r = modbus_case(folder, logs, *case) if kind == "modbus" else urcap_case(folder, *case)
        results.append(r)
        detail = "" if r["ok"] else f"  commands {r['commands']} (want {r['want']}), controller: {r['controller'][:300]}"
        print(("PASS " if r["ok"] else "FAIL ") + r["scenario"] + detail, flush=True)
    (OUT / ("results-generated.json" if source else "results.json")).write_text(json.dumps(results, indent=1))
    failed = sum(not r["ok"] for r in results)
    print(f"{len(results) - failed}/{len(results)} scenarios passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
