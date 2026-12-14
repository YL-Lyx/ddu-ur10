"""A fake phone for tests: pairs with the PIN from the local API and streams JPEG frames like phone.html,
answering snapshot requests with two 1600 px frames.

    python fake_phone.py <home folder whose .phone_vision holds local_token and ca.crt> <seconds>
"""
import sys, time, pathlib, httpx, numpy as np, cv2

home, seconds = pathlib.Path(sys.argv[1]), float(sys.argv[2])
state = home / ".phone_vision"
local = httpx.Client(base_url="http://127.0.0.1:8791", headers={"X-Local-Token": (state / "local_token").read_text().strip()},
                     trust_env=False, timeout=20)
url = local.get("/api/status").json()["phone_urls"][0]["url"]
phone = httpx.Client(base_url=url, verify=str(state / "ca.crt"), trust_env=False, timeout=20)
assert phone.post("/pair", json={"key": local.get("/api/pairing").json()["pin"]}).status_code == 200


def picture(w, h, t, q):
    img = np.full((h, w, 3), 40, np.uint8)
    x = int((0.5 + 0.4 * np.sin(t)) * w)
    cv2.circle(img, (x, h // 2), h // 6, (0, 160, 255), -1)
    cv2.putText(img, f"{t:6.2f}", (20, h - 30), cv2.FONT_HERSHEY_SIMPLEX, h / 300, (255, 255, 255), 3)
    return cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, q])[1].tobytes()


n, last_hi, hi_left, end, sent = 0, None, 0, time.time() + seconds, 0
while time.time() < end:
    n += 1
    hi = hi_left > 0
    hi_left -= hi
    t0 = time.time()
    h = {"Content-Type": "image/jpeg", "X-Frame": f"fake-{n}", "X-Lag": "80"}
    if hi:
        h["X-Hi"] = str(last_hi)
    j = phone.post("/frame", content=picture(1600, 900, t0, 85) if hi else picture(960, 540, t0, 60), headers=h).json()
    sent += 1
    if last_hi is not None and j["hi"] != last_hi:
        hi_left = 2
    last_hi = j["hi"]
    time.sleep(max(0, (0.06 if j["fast"] else 0.2) - (time.time() - t0)))
print("frames sent:", sent)
