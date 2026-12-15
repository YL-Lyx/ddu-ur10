"""Simulated SCHUNK "EGH-SCHUNK" URCap 1.0.2 daemon: the XML-RPC methods DDU programs call, with a simulated EGH.
Test equipment only. Runs inside the URSim container on 127.0.0.1:40408, as the real daemon does on the controller.

Method names, argument counts and meanings follow the 1.0.2 daemon (egh_main.py in the URCap):
isCmdActive = not Success and not Blocked and not PrgBreak; cmdGrip(wp, dir, force) and cmdRelease(dir) return
after the handshake (echo, then Success cleared); get_CurrentPosition is the jaw position in mm (0 open, 40 closed).

  python3 egh_urcap_mock.py [--object 32] [--start open|closed] [--unreferenced] [--error] [--disconnected]
                            [--speed 80] [--log file]
"""
from __future__ import annotations

import argparse
import json
import threading
import time
from xmlrpc.server import SimpleXMLRPCServer

STROKE = 40.0
OPEN_GAP = 78.0


class Daemon:
    def __init__(self, a: argparse.Namespace):
        self.a = a
        self.lock = threading.Lock()
        self.position = 0.0 if a.start == "open" else STROKE
        self.success, self.blocked, self.end_stop = (True, True, True) if a.start == "open" else (False, True, True)
        self.prg_break = False
        self.motion: tuple[float, float, float, int] | None = None
        self.force = None
        self.calls: list[str] = []
        self.t0 = time.monotonic()

    def log(self, event: str, **kw) -> None:
        if self.a.log:
            with open(self.a.log, "a", encoding="utf-8") as f:
                f.write(json.dumps({"t": round(time.monotonic() - self.t0, 4), "event": event, **kw}) + "\n")

    def tick(self) -> None:
        if not self.motion:
            return
        start, src, dst, cmd = self.motion
        now = time.monotonic()
        travel = abs(dst - src)
        done = travel <= 1e-9 or (now - start) * self.a.speed >= travel
        pos = dst if done else src + (dst - src) * (now - start) * self.a.speed / travel
        if cmd == 4 and self.a.object is not None and pos >= (OPEN_GAP - self.a.object) / 2:
            self.position = (OPEN_GAP - self.a.object) / 2
            self.motion = None
            self.success, self.blocked, self.end_stop = True, True, False
            self.log("done", command=cmd, outcome="gripped")
            return
        self.position = pos
        if done:
            self.motion = None
            if cmd == 4:
                self.success, self.blocked, self.end_stop = False, True, True
                self.log("done", command=cmd, outcome="no part")
            else:
                self.success, self.blocked, self.end_stop = True, True, True
                self.log("done", command=cmd, outcome="released")

    # ---- XML-RPC methods (1.0.2 names) ----
    def is_connected(self) -> bool:
        return not self.a.disconnected

    def getActStatus(self) -> int:
        return 0 if self.a.error else 3

    def get_Referenced(self) -> bool:
        return not self.a.unreferenced

    def isCmdActive(self) -> bool:
        with self.lock:
            self.tick()
            return not self.success and not self.blocked and not self.prg_break

    def isSuccess(self) -> bool:
        with self.lock:
            self.tick()
            return self.success

    def isBlocked(self) -> bool:
        with self.lock:
            self.tick()
            return self.blocked

    def isEndStop(self) -> bool:
        with self.lock:
            self.tick()
            return self.end_stop

    def get_CurrentPosition(self) -> float:
        with self.lock:
            self.tick()
            return self.position

    def resetPrgBreak(self) -> bool:
        self.prg_break = False
        self.log("call", name="resetPrgBreak")
        return True

    def set_DesiredPosition(self, value: float) -> bool:
        self.log("call", name="set_DesiredPosition", value=value)
        return True

    def _start(self, cmd: int, target: float) -> bool:
        time.sleep(0.06)                     # handshake: echo, then Success cleared
        with self.lock:
            self.tick()
            self.success = self.blocked = self.end_stop = False
            self.motion = (time.monotonic(), self.position, target, cmd)
        return True

    def cmdGrip(self, wp: int, direction: int, force: int) -> bool:
        self.log("call", name="cmdGrip", wp=wp, dir=direction, force=force)
        self.force = force
        return self._start(4, STROKE)

    def cmdRelease(self, direction: int) -> bool:
        self.log("call", name="cmdRelease", dir=direction)
        return self._start(3, 0.0)

    def cmdStop(self) -> bool:
        self.log("call", name="cmdStop")
        with self.lock:
            self.tick()
            self.motion = None
            self.success = True
        return True


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--port", type=int, default=40408)
    p.add_argument("--start", choices=["open", "closed"], default="open")
    p.add_argument("--object", type=float, default=None)
    p.add_argument("--speed", type=float, default=80.0, help="mm/s per jaw")
    p.add_argument("--unreferenced", action="store_true")
    p.add_argument("--error", action="store_true")
    p.add_argument("--disconnected", action="store_true")
    p.add_argument("--log", default=None)
    a = p.parse_args()
    server = SimpleXMLRPCServer(("127.0.0.1", a.port), logRequests=False, allow_none=True)
    server.register_instance(Daemon(a))
    server.serve_forever()


if __name__ == "__main__":
    main()
