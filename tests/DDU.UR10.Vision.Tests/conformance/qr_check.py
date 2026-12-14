"""Compares the C# QR encoder with the Python qrcode library (same mask) and decodes the C# output with OpenCV."""
import subprocess, sys
import numpy as np, cv2, qrcode
from qrcode.util import QRData, MODE_8BIT_BYTE

exe = sys.argv[1]
LEVELS = {"L": qrcode.constants.ERROR_CORRECT_L, "M": qrcode.constants.ERROR_CORRECT_M,
          "Q": qrcode.constants.ERROR_CORRECT_Q, "H": qrcode.constants.ERROR_CORRECT_H}
texts = ["https://172.16.16.41:8443/#k=Qx3_9aZk2LmN0pRsTuVwXy",
         "https://192.168.137.1:8444/#k=abcdefghijklmnopqrstuv",
         "a", "hello world", "x" * 100, "https://10.0.0.5:8443/" + "q" * 150,
         "中文 test é"]
fails = 0
for text in texts:
    for lvl in "LMQH":
        for mask in [-1] + list(range(8)):
            try:
                out = subprocess.run([exe, "qr", lvl, str(mask), text], capture_output=True, text=True, encoding="utf-8")
            except Exception as e:
                print("run failed", e); fails += 1; continue
            if out.returncode != 0:
                if "do not fit" in out.stderr + out.stdout:
                    continue
                print("C# error", lvl, mask, out.stderr[:200]); fails += 1; continue
            head, *rows = out.stdout.strip().split("\n")
            ver, used = map(int, head.split())
            m = np.array([[c == "1" for c in r] for r in rows])
            q = qrcode.QRCode(error_correction=LEVELS[lvl], border=0, mask_pattern=used)
            q.add_data(QRData(text.encode("utf-8"), mode=MODE_8BIT_BYTE))
            q.make(fit=True)
            ref = np.array(q.get_matrix())
            if q.version != ver or ref.shape != m.shape or not (ref == m).all():
                print(f"MISMATCH text={text[:20]!r} level={lvl} mask={used} ver={ver} ref_ver={q.version} diff={(ref != m).sum() if ref.shape == m.shape else 'shape'}")
                fails += 1
            if mask == -1:
                img = np.pad((~m).astype(np.uint8) * 255, 4, constant_values=255)
                img = cv2.resize(img, None, fx=8, fy=8, interpolation=cv2.INTER_NEAREST)
                got, _, _ = cv2.QRCodeDetector().detectAndDecode(img)
                if got != text:
                    print(f"DECODE FAIL text={text[:20]!r} level={lvl} ver={ver} got={got[:30]!r}")
                    fails += 1
print("qr fails:", fails)
