"""Run URScript programs in UR's official CB3 simulator (Docker image universalrobots/ursim_cb3) and report
what the controller said: compile and runtime errors, popups, text messages and whether the program ended.

Test equipment only. Talks to 127.0.0.1 (the local container), never to a real robot.

  python ursim.py start                 # start the container and power the simulated arm on
  python ursim.py run program.script    # send one program, wait for it to end, print a JSON report
  python ursim.py stop
"""
from __future__ import annotations

import json
import re
import socket
import struct
import subprocess
import sys
import threading
import time

IMAGE = "universalrobots/ursim_cb3:3.15.8"
NAME = "ddu-egh-ursim"
HOST = "127.0.0.1"   # the container's published ports; never a robot address


def sh(*args: str, check: bool = True) -> str:
    r = subprocess.run(args, capture_output=True, text=True)
    if check and r.returncode != 0:
        raise RuntimeError(f"{' '.join(args)}: {r.stderr.strip()}")
    return r.stdout.strip()


def dashboard(command: str, timeout: float = 5.0) -> str:
    with socket.create_connection((HOST, 29999), timeout=timeout) as s:
        s.recv(4096)                                  # banner
        s.sendall((command + "\n").encode())
        return s.recv(4096).decode(errors="replace").strip()


def start() -> None:
    if NAME not in sh("docker", "ps", "--format", "{{.Names}}"):
        sh("docker", "rm", "-f", NAME, check=False)
        sh("docker", "run", "-d", "--name", NAME,
           "-p", "127.0.0.1:29999:29999", "-p", "127.0.0.1:30001:30001", "-p", "127.0.0.1:30002:30002",
           "-p", "127.0.0.1:30003:30003", "-p", "127.0.0.1:6080:6080", IMAGE)
    deadline = time.monotonic() + 240
    while True:
        try:
            if dashboard("robotmode").startswith("Robotmode"):
                break
        except OSError:
            pass
        if time.monotonic() > deadline:
            raise TimeoutError("URSim dashboard did not come up")
        time.sleep(2)
    for cmd in ("close popup", "power on"):
        dashboard(cmd)
    deadline = time.monotonic() + 60
    while "IDLE" not in dashboard("robotmode") and "RUNNING" not in dashboard("robotmode"):
        if time.monotonic() > deadline:
            raise TimeoutError("URSim did not power on: " + dashboard("robotmode"))
        time.sleep(1)
    dashboard("brake release")
    deadline = time.monotonic() + 60
    while "RUNNING" not in dashboard("robotmode"):
        if time.monotonic() > deadline:
            raise TimeoutError("URSim brakes not released: " + dashboard("robotmode"))
        time.sleep(1)
    print(json.dumps({"ursim": "ready", "robotmode": dashboard("robotmode")}))


def stop() -> None:
    sh("docker", "rm", "-f", NAME, check=False)


class Primary(threading.Thread):
    """Reads the primary interface (30001): robot mode data and robot messages."""

    def __init__(self) -> None:
        super().__init__(daemon=True)
        self.sock = socket.create_connection((HOST, 30001), timeout=5)
        self.sock.settimeout(1.0)
        self.running: bool | None = None
        self.messages: list[dict] = []
        self.seen_running = False
        self.alive = True

    def run(self) -> None:
        buf = b""
        while self.alive:
            try:
                data = self.sock.recv(65536)
            except socket.timeout:
                continue
            except OSError:
                break
            if not data:
                break
            buf += data
            while len(buf) >= 5:
                length, kind = struct.unpack(">iB", buf[:5])
                if length < 5 or len(buf) < length:
                    break
                body, buf = buf[5:length], buf[length:]
                try:
                    self.package(kind, body)
                except (struct.error, IndexError):
                    pass

    def package(self, kind: int, body: bytes) -> None:
        if kind == 16:                                   # robot state: walk the sub-packages
            i = 0
            while i + 5 <= len(body):
                sub_len, sub = struct.unpack(">iB", body[i:i + 5])
                if sub_len <= 0:
                    break
                if sub == 0:                             # robot mode data
                    running = bool(body[i + 5 + 8 + 5])
                    self.running = running
                    self.seen_running |= running
                i += sub_len
        elif kind == 20:                                 # robot message
            source, mtype = struct.unpack(">bB", body[8:10])
            rest = body[10:]
            entry: dict = {"type": mtype, "source": source}
            if mtype == 10 and len(rest) >= 8:          # runtime exception: line, column, text
                line, col = struct.unpack(">ii", rest[:8])
                entry.update(kind="runtime_exception", line=line, column=col, text=rest[8:].decode(errors="replace"))
            else:
                texts = re.findall(rb"[\x20-\x7e]{3,}", rest)
                entry.update(kind={0: "text", 1: "label", 2: "popup", 6: "error_code", 7: "key", 9: "popup"}.get(mtype, "other"),
                             text=" | ".join(t.decode() for t in texts))
            self.messages.append(entry)


def run(path: str, timeout: float = 120.0) -> dict:
    program = open(path, encoding="utf-8").read()
    if not program.endswith("\n"):
        program += "\n"
    reader = Primary()
    reader.start()
    time.sleep(1.0)
    dashboard("close popup")
    reader.messages.clear()
    t0 = time.monotonic()
    with socket.create_connection((HOST, 30002), timeout=5) as s:
        s.sendall(program.encode())
    started = ended = False
    while time.monotonic() - t0 < timeout:
        time.sleep(0.2)
        if reader.seen_running:
            started = True
        if started and reader.running is False:
            ended = True
            break
        if not started and time.monotonic() - t0 > 10:
            break
        if any(m["kind"] in ("popup", "runtime_exception") for m in reader.messages):
            time.sleep(0.5)
            break
    elapsed = time.monotonic() - t0
    if reader.running:
        dashboard("stop")
    dashboard("close popup")
    reader.alive = False
    return {"program": path, "started": started, "ended": ended, "still_running": bool(reader.running),
            "seconds": round(elapsed, 2), "messages": reader.messages}


def main() -> None:
    if len(sys.argv) < 2:
        print(__doc__)
        return
    if sys.argv[1] == "start":
        start()
    elif sys.argv[1] == "stop":
        stop()
    elif sys.argv[1] == "run":
        print(json.dumps(run(sys.argv[2], float(sys.argv[3]) if len(sys.argv) > 3 else 120.0), indent=1))
    else:
        print(__doc__)


if __name__ == "__main__":
    main()
