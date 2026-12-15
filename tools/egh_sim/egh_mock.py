"""Simulated TURCK FEN20-4IOL with a SCHUNK EGH 80 (IO-Link) on one port, as a Modbus TCP server.

Test equipment only. It lets URSim (or the PC driver) run real EGH programs without the real gripper.
Standard library only. It never connects anywhere; it only listens.

Register map (TURCK direct mapping, see src/DDU.UR10.Core/Gripper/EghProtocol.cs):
  input register 0              basic status, bit 8 + n - 1 = data valid (DVS) of port n
  input registers 1 + 16(n-1)   PDin of port n: status word, sensors, position float hi, lo (mm per jaw)
  holding registers 2049 + 16(n-1)  PDout of port n: control word, force code << 8, target float hi, lo

EGH behaviour (the strict reading of the hardware-tested PC driver, ur_cell/urcell/egh/driver.py):
  * Rising edge of the execute bit (control bit 15): the process-command echo (status bit 15) turns 1.
  * Falling edge of the execute bit: the echo turns 0 and the command starts.
  * Success / blocked / end-stop flags of the previous command stay set for --stale seconds after the
    falling edge ("flags of the previous command may still be set"), then clear while the jaws move.
    --start-on rise models the other reading (the C# test simulator): latch and start at the rising edge.
  * Command code 0 is FastStop. It acts without an edge, so writing it at any time is recorded as a violation.

Every Modbus request and every state change is appended to --log as one JSON object per line.
"""
from __future__ import annotations

import argparse
import json
import socket
import socketserver
import struct
import threading
import time

OPEN_GAP = 78.0       # mm between the AUB inserts when open
STROKE = 40.0         # mm per jaw; a close on nothing ends at 78 - 2 * 40 = -2 mm (as on Ginger)


def f32_regs(value: float) -> tuple[int, int]:
    bits = struct.unpack(">I", struct.pack(">f", value))[0]
    return bits >> 16, bits & 0xFFFF


def regs_f32(hi: int, lo: int) -> float:
    return struct.unpack(">f", struct.pack(">I", ((hi & 0xFFFF) << 16) | (lo & 0xFFFF)))[0]


class Egh:
    def __init__(self, a: argparse.Namespace):
        self.a = a
        self.lock = threading.RLock()
        self.port = a.io_port
        self.pdin = 1 + 16 * (self.port - 1)
        self.pdout = 2049 + 16 * (self.port - 1)
        self.holding: dict[int, int] = {}
        self.position = 0.0 if a.start == "open" else STROKE   # mm per jaw from the open end
        self.referenced = not a.unreferenced
        self.status = 0 if a.error else 3
        self.echo = False
        self.execute = False
        # Flags as the hardware-informed C# simulator leaves them (tests/DDU.UR10.Core.Tests/EghSimulator.cs):
        # open at the end stop = success + blocked + end stop; closed on nothing = blocked + end stop.
        self.success, self.blocked, self.end_stop = (True, True, True) if a.start == "open" else (False, True, True)
        self.motion: tuple[float, float, float, int] | None = None  # start time, from, to, command
        self.pending: list[tuple[float, str]] = []                   # (due time, action)
        self.log_file = open(a.log, "a", encoding="utf-8") if a.log else None
        self.t0 = time.monotonic()
        self.log("start", port=self.port, position=self.position, object=a.object)

    def log(self, event: str, **kw) -> None:
        entry = {"t": round(time.monotonic() - self.t0, 4), "event": event, **kw}
        if self.log_file:
            self.log_file.write(json.dumps(entry) + "\n")
            self.log_file.flush()
        if not self.a.quiet:
            print(json.dumps(entry), flush=True)

    # ------------------------------------------------------------------ model
    def tick(self) -> None:
        now = time.monotonic()
        with self.lock:
            for due, action in [p for p in self.pending if p[0] <= now]:
                self.pending.remove((due, action))
                if action == "echo1":
                    self.echo = True
                    self.log("echo", value=1)
                elif action == "echo0":
                    self.echo = False
                    self.log("echo", value=0)
                elif action == "start":
                    self.begin_motion(now)
            if self.motion:
                start, src, dst, cmd = self.motion
                speed = self.a.speed
                travel = abs(dst - src)
                done = travel <= 1e-9 or (now - start) * speed >= travel
                pos = dst if done else src + (dst - src) * (now - start) * speed / travel
                if cmd == 4 and self.a.object is not None:
                    contact = (OPEN_GAP - self.a.object) / 2
                    if pos >= contact:
                        self.position = contact
                        self.motion = None
                        self.success, self.blocked, self.end_stop = True, True, False
                        self.log("done", command=cmd, outcome="gripped", gap=round(self.gap(), 3))
                        return
                self.position = pos
                if done:
                    self.motion = None
                    if cmd == 4:
                        self.success, self.blocked, self.end_stop = False, True, True
                        self.log("done", command=cmd, outcome="no part", gap=round(self.gap(), 3))
                    elif cmd == 3:
                        self.success, self.blocked, self.end_stop = True, True, True
                        self.log("done", command=cmd, outcome="released", gap=round(self.gap(), 3))
                    else:
                        self.success, self.blocked, self.end_stop = True, False, False
                        self.log("done", command=cmd, outcome="positioned", gap=round(self.gap(), 3))

    def gap(self) -> float:
        return OPEN_GAP - 2 * self.position

    def begin_motion(self, now: float) -> None:
        cmd = (self.holding.get(self.pdout, 0) >> 8) & 0x7F
        self.success = self.blocked = self.end_stop = False
        if self.status != 3 or not self.referenced:
            self.log("refused", command=cmd, reason="not ready")
            self.blocked = True
            return
        if cmd == 3:
            self.motion = (now, self.position, 0.0, cmd)
        elif cmd == 4:
            self.motion = (now, self.position, STROKE, cmd)
        elif cmd == 5:
            target = regs_f32(self.holding.get(self.pdout + 2, 0), self.holding.get(self.pdout + 3, 0))
            self.motion = (now, self.position, min(max(target, 0.0), STROKE), cmd)
        elif cmd == 1:
            self.status = 3
            self.success = True
        elif cmd == 8:
            self.success = True
        else:
            self.log("unsupported", command=cmd)
            self.blocked = True
            return
        self.log("motion", command=cmd, frm=round(self.position, 3))

    def write(self, address: int, value: int) -> None:
        value &= 0xFFFF
        with self.lock:
            changed = self.holding.get(address) != value
            self.holding[address] = value
            if address != self.pdout:
                return
            if changed:
                self.log("control", word=value)
            code = (value >> 8) & 0x7F
            if code == 0:
                self.log("violation", reason="FastStop (command code 0) written", value=value)
                self.motion = None
                self.status = 0
            execute = bool(value & 0x8000)
            now = time.monotonic()
            echo_delay = self.a.echo_ms / 1000
            if execute and not self.execute:
                self.log("edge", value=1, command=code, word=value)
                self.pending.append((now + echo_delay, "echo1"))
                if self.a.start_on == "rise":           # the C# simulator's model: latch and start at once
                    self.pending.append((now, "start"))
            elif not execute and self.execute:
                self.log("edge", value=0, command=code, word=value)
                self.pending.append((now + echo_delay, "echo0"))
                if self.a.start_on == "fall":
                    self.pending.append((now + echo_delay + self.a.stale, "start"))
            self.execute = execute

    def input_register(self, address: int) -> int:
        self.tick()
        with self.lock:
            if address == 0:
                return (1 << (8 + self.port - 1)) if not self.a.dvs_off else 0
            off = address - self.pdin
            if off == 0:
                return ((self.echo << 15) | (self.blocked << 14) | (self.end_stop << 13) | (self.success << 12)
                        | (self.referenced << 11) | ((self.status & 7) << 8) | (1 if self.blocked and self.success else 0))
            if off == 1:
                return 0
            hi, lo = f32_regs(self.position)
            if off == 2:
                return hi
            if off == 3:
                return lo
            return 0


class Handler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        egh: Egh = self.server.egh  # type: ignore[attr-defined]
        sock: socket.socket = self.request
        egh.log("client", peer=str(self.client_address))
        buf = b""
        while True:
            try:
                data = sock.recv(4096)
            except OSError:
                break
            if not data:
                break
            buf += data
            while len(buf) >= 7:
                tid, pid, length, unit = struct.unpack(">HHHB", buf[:7])
                if len(buf) < 6 + length:
                    break
                pdu, buf = buf[7:6 + length], buf[6 + length:]
                reply = self.pdu(egh, pdu)
                sock.sendall(struct.pack(">HHHB", tid, pid, len(reply) + 1, unit) + reply)
        egh.log("client closed", peer=str(self.client_address))

    @staticmethod
    def pdu(egh: Egh, pdu: bytes) -> bytes:
        fc = pdu[0]
        if fc in (3, 4):
            start, count = struct.unpack(">HH", pdu[1:5])
            if fc == 4:
                values = [egh.input_register(start + i) for i in range(count)]
            else:
                egh.tick()
                values = [egh.holding.get(start + i, 0) for i in range(count)]
            return bytes([fc, 2 * count]) + b"".join(struct.pack(">H", v & 0xFFFF) for v in values)
        if fc == 6:
            address, value = struct.unpack(">HH", pdu[1:5])
            egh.log("write", fc=6, address=address, value=value)
            egh.write(address, value)
            return pdu[:5]
        if fc == 16:
            start, count, _ = struct.unpack(">HHB", pdu[1:6])
            values = struct.unpack(">" + "H" * count, pdu[6:6 + 2 * count])
            egh.log("write", fc=16, address=start, values=list(values))
            for i, v in enumerate(values):
                egh.write(start + i, v)
            return pdu[:5]
        if fc in (1, 2):
            start, count = struct.unpack(">HH", pdu[1:5])
            return bytes([fc, (count + 7) // 8]) + bytes((count + 7) // 8)
        if fc in (5, 15):
            return pdu[:5]
        return bytes([fc | 0x80, 1])


class Server(socketserver.ThreadingTCPServer):
    # Exclusive: a second mock on the same port must fail loudly, not share connections with the first.
    allow_reuse_address = False
    daemon_threads = True

    def server_bind(self) -> None:
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        super().server_bind()


def intrude(egh: "Egh", word: int, after: float) -> None:
    """Another Modbus master (e.g. the SCHUNK URCap daemon) writing the command word every 50 ms."""
    time.sleep(after)
    egh.log("intruder", word=word)
    while True:
        egh.write(egh.pdout, word)
        time.sleep(0.05)


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=502)
    p.add_argument("--io-port", type=int, default=1, choices=[1, 2, 3, 4])
    p.add_argument("--start", choices=["open", "closed"], default="open")
    p.add_argument("--object", type=float, default=None, help="width of the part between the inserts, mm")
    p.add_argument("--speed", type=float, default=80.0, help="jaw speed, mm/s per jaw")
    p.add_argument("--echo-ms", type=float, default=30.0, help="delay of the process-command echo")
    p.add_argument("--stale", type=float, default=0.12, help="s the previous flags stay after the handshake")
    p.add_argument("--start-on", choices=["fall", "rise"], default="fall",
                   help="fall: start after the handshake, stale flags meanwhile (strict); rise: start at the edge")
    p.add_argument("--unreferenced", action="store_true")
    p.add_argument("--error", action="store_true")
    p.add_argument("--dvs-off", action="store_true")
    p.add_argument("--log", default=None)
    p.add_argument("--quiet", action="store_true")
    p.add_argument("--intruder", type=int, default=None, help="another master writes this command word every 50 ms")
    p.add_argument("--intruder-after", type=float, default=2.0, help="s after start before the intruder writes")
    p.add_argument("--leftover-exec", action="store_true",
                   help="start with execute set (release command) and the echo high, as a stopped program leaves it")
    a = p.parse_args()
    server = Server((a.host, a.port), Handler)
    egh = Egh(a)
    server.egh = egh  # type: ignore[attr-defined]
    if a.leftover_exec:
        egh.holding[egh.pdout] = 0x8000 | (3 << 8)
        egh.execute = egh.echo = True
    if a.intruder is not None:
        threading.Thread(target=intrude, args=(egh, a.intruder, a.intruder_after), daemon=True).start()
    server.serve_forever()


if __name__ == "__main__":
    main()
