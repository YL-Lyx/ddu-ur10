# Conformance checks

These scripts compare the C# camera hub with the Python `phone_vision` hub it replaces and with Python's
`qrcode` library. They need a Python with `httpx`, `numpy`, `opencv-python`, `cryptography` and `qrcode`.
Nothing here runs in CI; run them by hand after changing the hub.

| Script | What it checks |
|---|---|
| `qr_check.py <tests exe>` | QR matrices are bit-identical to `qrcode` for 7 texts, 4 levels and 9 mask settings; OpenCV decodes them |
| `protocol_check.py <home> <tag>` | 53 protocol facts: pairing, cookie, lockout, frames, late frames, 409/413/415, look, wait, WebRTC signalling, local API guard, certificates |
| `fake_phone.py <home> <seconds>` | Streams frames like `phone.html` and answers snapshot requests, for running `look.py` or Grasshopper against the hub |

`<home>` is a folder whose `.phone_vision` subfolder is the hub's state folder: start the hub with
`dotnet run --project tests/DDU.UR10.Vision.Tests -- hub --state <home>\.phone_vision --local-api`.

The only expected difference from the Python hub is the DNS name in the CA's name constraints
(`ddu-ur10-camera.invalid` instead of `phone-vision.invalid`).
