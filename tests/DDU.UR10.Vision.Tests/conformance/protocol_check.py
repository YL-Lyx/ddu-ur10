"""Protocol check: a fake phone and a fake panel against a running hub (Python phone_vision or the C# hub).

    python protocol_check.py <home folder whose .phone_vision holds local_token and ca.crt>

Prints one line per check (name: result) and writes the results as JSON next to this file, so the runs
against the two hubs can be compared line by line.
"""
import json, sys, threading, time, pathlib, base64, re
import httpx, numpy as np, cv2
from cryptography import x509

home = pathlib.Path(sys.argv[1])
tag = sys.argv[2] if len(sys.argv) > 2 else "run"
state = home / ".phone_vision"
TOKEN = (state / "local_token").read_text().strip()
LOCAL = "http://127.0.0.1:8791"
local = httpx.Client(base_url=LOCAL, headers={"X-Local-Token": TOKEN}, timeout=20, trust_env=False)
out = {}


def rec(name, value):
    out[name] = value
    print(f"{name}: {value}", flush=True)


def jpeg(w, h, seed, quality=60):
    rng = np.random.default_rng(seed)
    img = np.zeros((h, w, 3), np.uint8)
    for _ in range(25):
        x, y = rng.integers(0, w), rng.integers(0, h)
        cv2.rectangle(img, (int(x), int(y)), (int(x + w / 8), int(y + h / 8)), [int(c) for c in rng.integers(0, 255, 3)], -1)
    ok, buf = cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, quality])
    return buf.tobytes()


status = local.get("/api/status").json()
url = status["phone_urls"][0]["url"]
rec("status_keys", sorted(status.keys()))
phone_ip = re.search(r"//([\d.]+):", url).group(1)
ca = str(state / "ca.crt")


def phone_client():
    return httpx.Client(base_url=url, verify=ca, timeout=20, trust_env=False)


p1 = phone_client()

# --- certificate
r = p1.get("/")
rec("index_status", r.status_code)
rec("index_type", r.headers.get("content-type", "").split(";")[0])
rec("security_headers", sorted(h for h in ["cache-control", "x-content-type-options", "x-frame-options", "referrer-policy",
                                            "cross-origin-resource-policy", "content-security-policy"] if h in r.headers))
rec("index_version_filled", "{{V}}" not in r.text)
cacert = x509.load_pem_x509_certificate((state / "ca.crt").read_bytes())
nc = cacert.extensions.get_extension_for_class(x509.NameConstraints)
rec("ca_name_constraints_critical", nc.critical)
rec("ca_permitted", sorted(str(g.value) for g in nc.value.permitted_subtrees))
srv = x509.load_pem_x509_certificates((state / "server.crt").read_bytes())
rec("server_chain_len", len(srv))
san = srv[0].extensions.get_extension_for_class(x509.SubjectAlternativeName).value
rec("server_san_has_ip", any(str(i) == phone_ip for i in san.get_values_for_type(x509.IPAddress)))
rec("server_days", (srv[0].not_valid_after_utc - srv[0].not_valid_before_utc).days)
rec("server_eku", [o.dotted_string for o in srv[0].extensions.get_extension_for_class(x509.ExtendedKeyUsage).value])

# --- before pairing
rec("me_unpaired", p1.get("/me").json())
rec("frame_unpaired", p1.post("/frame", content=jpeg(960, 540, 1), headers={"Content-Type": "image/jpeg"}).status_code)
rec("unknown_path", p1.get("/nothing").status_code)
rec("wrong_method", p1.get("/frame").status_code)
r = p1.get("/ca.crt")
rec("ca_download", (r.status_code, r.headers.get("content-type"), "attachment" in r.headers.get("content-disposition", "")))

# --- pairing with the PIN
pairing = local.get("/api/pairing").json()
rec("pairing_keys", sorted(pairing.keys()))
rec("pairing_item_keys", sorted(pairing["items"][0].keys()))
rec("pairing_qr_is_svg", pairing["items"][0]["qr"].lstrip().startswith("<svg") or pairing["items"][0]["qr"].lstrip().startswith("<?xml"))
pin = pairing["pin"]
r = p1.post("/pair", json={"key": pin})
rec("pair_ok", (r.status_code, r.json()))
sc = r.headers.get("set-cookie", "")
rec("cookie_attrs", sorted(a.strip().split("=")[0].lower() for a in sc.split(";")[1:]))
rec("cookie_max_age", re.search(r"Max-Age=(\d+)", sc, re.I).group(1))
r2 = phone_client().post("/pair", json={"key": pin})
rec("pin_reuse", r2.status_code)
rec("me_paired", p1.get("/me").json())
rec("pin_rotated", local.get("/api/pairing").json()["pin"] != pin)

# --- frames
rec("frame_wrong_type", p1.post("/frame", content=b"x", headers={"Content-Type": "text/plain"}).status_code)
r = p1.post("/frame", content=jpeg(960, 540, 2), headers={"Content-Type": "image/jpeg", "X-Frame": "pageA-1", "X-Lag": "120"})
rec("frame_ok", r.status_code)
rec("frame_reply_keys", sorted(r.json().keys()))
s = local.get("/api/status").json()
rec("status_live", (s["live"], s["size"], s["lag_ms"], s["paired_phones"]))
r = local.get("/api/preview.jpg", params={"after": 0})
seq1 = int(r.headers["x-seq"])
rec("preview_first", (r.status_code, r.headers.get("content-type"), "x-lag" in r.headers))
p1.post("/frame", content=jpeg(960, 540, 3), headers={"Content-Type": "image/jpeg", "X-Frame": "pageA-1", "X-Lag": "100"})
r = local.get("/api/preview.jpg", params={"after": seq1})
rec("late_frame_dropped", r.status_code)
p1.post("/frame", content=jpeg(960, 540, 4), headers={"Content-Type": "image/jpeg", "X-Frame": "pageA-2", "X-Lag": "100"})
r = local.get("/api/preview.jpg", params={"after": seq1})
rec("next_frame_kept", (r.status_code, int(r.headers.get("x-seq", 0)) - seq1))
rec("bad_jpeg", p1.post("/frame", content=b"\xff\xd8garbage" * 10, headers={"Content-Type": "image/jpeg", "X-Frame": "pageA-3"}).status_code)
big = b"\xff\xd8" + b"0" * (3 * 1024 * 1024)
try:
    rec("too_big", p1.post("/frame", content=big, headers={"Content-Type": "image/jpeg", "X-Frame": "pageA-4"}).status_code)
except httpx.HTTPError as e:
    rec("too_big", type(e).__name__)
p1 = phone_client()   # the connection may be closed after 413
p1.cookies.update(dict(re.findall(r"(pv_device)=([^;]+)", sc)))

# --- second phone while the first one is live
p1.post("/frame", content=jpeg(960, 540, 5), headers={"Content-Type": "image/jpeg", "X-Frame": "pageA-5"})
p2 = phone_client()
pin2 = local.get("/api/pairing").json()["pin"]
rec("pair_second", p2.post("/pair", json={"key": pin2}).status_code)
rec("second_phone_conflict", p2.post("/frame", content=jpeg(960, 540, 6), headers={"Content-Type": "image/jpeg", "X-Frame": "pageB-1"}).status_code)

# --- a phone that keeps streaming and answers snapshot requests, like phone.html
stop = threading.Event()
scene = {"seed": 10}


def stream():
    n, last_hi, hi_left = 10, None, 0
    while not stop.is_set():
        n += 1
        hi = hi_left > 0
        if hi:
            hi_left -= 1
        body = jpeg(1600, 900, scene["seed"], 85) if hi else jpeg(960, 540, scene["seed"])
        h = {"Content-Type": "image/jpeg", "X-Frame": f"pageA-{n}", "X-Lag": "90"}
        if hi:
            h["X-Hi"] = str(last_hi)
        try:
            j = p1.post("/frame", content=body, headers=h).json()
        except Exception:
            continue
        if last_hi is not None and j["hi"] != last_hi:
            hi_left = 2
        last_hi = j["hi"]
        for viewer in j.get("rtc", []):
            threading.Thread(target=phone_rtc, args=(viewer,), daemon=True).start()
        time.sleep(0.06 if j.get("fast") else 0.2)


rtc_result = {}


def phone_rtc(viewer):
    if viewer in rtc_result:
        return
    rtc_result[viewer] = "started"
    r = p1.post("/rtc", json={"viewer": viewer, "sdp": "v=0\r\na=candidate:1 1 udp 1 abcd-1234.local 5000 typ host\r\n"})
    rtc_result[viewer] = (r.status_code, r.json().get("sdp", "") if r.status_code == 200 else "")


t = threading.Thread(target=stream, daemon=True)
t.start()
time.sleep(1.0)
r = local.get("/api/look", params={"max": 1024}).json()
rec("look", (r["ok"], r["result"], r["width"], r["height"], sorted(r.keys())))
img = cv2.imdecode(np.frombuffer(base64.b64decode(r["jpeg_b64"]), np.uint8), cv2.IMREAD_COLOR)
rec("look_jpeg_decodes", img is not None and img.shape[1] == r["width"])
rec("wait_no_change", local.get("/api/wait", params={"timeout": 2}, timeout=30).json())


def change_later():
    time.sleep(1.0)
    scene["seed"] = 99


threading.Thread(target=change_later, daemon=True).start()
r = local.get("/api/wait", params={"timeout": 10}, timeout=40).json()
rec("wait_change", (r["ok"], r["result"]))
s = local.get("/api/status").json()
rec("look_count", (s["look_count"], [l["kind"] for l in s["looks"]]))

# --- WebRTC signalling through the hub
viewer = "viewer-test-1"
offer = local.get("/api/rtc/offer", params={"viewer": viewer}, timeout=20)
rec("rtc_offer", (offer.status_code, phone_ip in offer.json().get("sdp", ""), ".local" in offer.json().get("sdp", "")))
r = local.post("/api/rtc/answer", json={"viewer": viewer, "sdp": "v=0\r\na=candidate:1 1 udp 1 ffff-0000.local 6000 typ host\r\n"})
rec("rtc_answer", r.json())
time.sleep(0.5)
st = rtc_result.get(viewer)
rec("rtc_phone_got_answer", (st[0], phone_ip in st[1], ".local" in st[1]) if isinstance(st, tuple) else st)
rec("rtc_answer_again", local.post("/api/rtc/answer", json={"viewer": viewer, "sdp": "x"}).status_code)
stop.set()
t.join(3)

# --- local API guard
bare = httpx.Client(base_url=LOCAL, timeout=10, trust_env=False)
rec("local_no_token", bare.get("/api/status").status_code)
rec("local_bad_host", bare.get("/api/status", headers={"X-Local-Token": TOKEN, "Host": "evil.example:8791"}).status_code)
rec("local_cross_site", bare.get("/api/status", headers={"X-Local-Token": TOKEN, "Sec-Fetch-Site": "cross-site"}).status_code)
r = bare.get("/")
rec("panel", (r.status_code, TOKEN in r.text, "{{TOKEN}}" not in r.text))

# --- forget phones, then the lockout
rec("unpair", local.post("/api/unpair").json())
rec("me_after_unpair", p1.get("/me").json())
p3 = phone_client()
codes = [p3.post("/pair", json={"key": "00000000"}).status_code for _ in range(6)]
rec("lockout", codes)
rec("lockout_message_is_json", "error" in p3.post("/pair", json={"key": "1"}).json())

(home / f"protocol_{tag}.json").write_text(json.dumps(out, indent=1, default=str), "utf-8")
