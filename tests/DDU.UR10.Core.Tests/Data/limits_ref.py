# Reference values for TeleopTests: run in WSL (ROS DDU_UR10 checkout), output to limits_ref.json.
# MSYS_NO_PATHCONV=1 wsl.exe -d Ubuntu-24.04 -- python3 <this file> > limits_ref.json
import json, math, sys
sys.path.insert(0, "/home/de_li/DDU_UR10/sim/nodes")
import numpy as np, yaml
from cell_limits import CellLimits, load_cell, points, tcp_jacobian, max_point_speed
cell = load_cell("/home/de_li/DDU_UR10/real/config/ginger_cell.yaml")
with open("/mnt/c/Users/de_li/OneDrive/Desktop/DDU_UR 10/ur_cell/config/safety.yaml") as f:
    safety = yaml.safe_load(f)
real = CellLimits(safety, floor=False, cell=cell)
sim = CellLimits(None, cell=cell)
d = math.radians
qs = {
 "home": [d(x) for x in [78.459, -74.593, 98.024, -113.442, -90.006, -191.535]],
 "low": [d(x) for x in [78.459, -40.0, 120.0, -170.0, -90.0, -191.5]],
 "wall": [d(x) for x in [-90.0, -60.0, 100.0, -130.0, -90.0, 0.0]],
 "tilted": [d(x) for x in [78.459, -74.593, 98.024, -90.0, -70.0, -191.535]],
 "column": [d(x) for x in [78.459, -100.0, 150.0, -140.0, -90.0, -191.535]],
}
cases = [((0.1,0,0),(0,0,0)), ((0,0.1,0),(0,0,0)), ((0,0,-0.1),(0,0,0)), ((0,0,0),(0,0,0.2)), ((0,0,0),(0.2,0,0)), ((0.05,-0.08,0.03),(0.1,-0.1,0.05))]
out = {}
for name, q in qs.items():
    p, R = points(q)
    r = {"q": q, "tcp": list(map(float, p["tcp"])), "body5": list(map(float, p["body5"])), "elbow": list(map(float, p["elbow"])),
         "viol_real": real.violations(q), "viol_sim": sim.violations(q), "twist": []}
    for v, w in cases:
        for lname, lim in (("real", real), ("sim", sim)):
            vb, wb, hit = lim.limit_twist(q, v, w)
            r["twist"].append({"lim": lname, "v": v, "w": w, "vo": list(map(float, vb)), "wo": list(map(float, wb)), "hit": hit})
    qd = [0.1, -0.2, 0.3, -0.1, 0.2, 0.5]
    r["mps"] = max_point_speed(q, qd)
    r["joints"] = []
    for lname, lim in (("real", real), ("sim", sim)):
        for tp in (False, True):
            k, hit = lim.limit_joints(q, qd, to_pose=tp)
            r["joints"].append({"lim": lname, "to_pose": tp, "k": float(k), "hit": hit})
    out[name] = r
print(json.dumps(out))
