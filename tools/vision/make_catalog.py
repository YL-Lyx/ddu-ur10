"""Builds the plugin's model list (src/DDU.UR10.Vision/Models/catalog.json) from prepared model folders.

Usage:  python tools/vision/make_catalog.py <models folder> [--stage <assets folder>]

<models folder> holds <id>/<version>/<files> (as the model preparation leaves them). For every model in MODELS whose
files are all there, the size and SHA-256 of each file are written to catalog.json. With --stage, the files are also
copied to <assets folder> under their release asset names (<id>-<version>-<file>), ready for:
    gh release upload models-v1 <assets folder>/*
Models whose files are missing are left out and listed.
"""
import hashlib
import json
import shutil
import sys
from pathlib import Path

BASE_URL = "https://github.com/YL-Lyx/ddu-ur10/releases/download/models-v1/"
APACHE = "https://www.apache.org/licenses/LICENSE-2.0"

MODELS = [
    dict(id="aliked-n16", version="1", title="ALIKED (n16)", usedBy=["Match Features", "Calibrate Camera", "Reconstruct Scene"],
         licence="BSD-3-Clause", licenceUrl="https://github.com/Shiaoming/ALIKED/blob/main/LICENSE",
         origin="ALIKED by Zhao Xiaoming et al., exported to ONNX by this project", stage="V1", device="cpu",
         files=["aliked-n16.onnx", "LICENSE"]),
    dict(id="lightglue-aliked", version="1", title="LightGlue for ALIKED", usedBy=["Match Features", "Calibrate Camera", "Reconstruct Scene"],
         licence="Apache-2.0", licenceUrl=APACHE,
         origin="LightGlue by cvg (ETH Zurich), exported to ONNX by this project", stage="V1", device="cpu",
         files=["lightglue-aliked.onnx", "LICENSE"]),
    dict(id="rfdetr-seg-small", version="1", title="RF-DETR Seg Small", usedBy=["Detect Objects", "Segment Objects"],
         licence="Apache-2.0", licenceUrl=APACHE,
         origin="RF-DETR by Roboflow (COCO weights), exported to ONNX by this project with rfdetr 1.13.2", stage="V2",
         files=["rfdetr-seg-small.onnx", "classes.json", "LICENSE"]),
    dict(id="owlv2-base", version="2", title="OWLv2 base", usedBy=["Detect Objects (with a prompt)"],
         licence="Apache-2.0", licenceUrl=APACHE,
         origin="google/owlv2-base-patch16, ONNX fp16 by Xenova (Hugging Face); patch grid follows the picture "
                "(tools/vision/owl_grid.py)", stage="V2",
         files=["model_fp16.onnx", "vocab.json", "merges.txt", "LICENSE"]),
    dict(id="sam21-small", version="1", title="SAM 2.1 small", usedBy=["Segment Objects"],
         licence="Apache-2.0", licenceUrl=APACHE,
         origin="facebook/sam2.1-hiera-small, ONNX fp16 by onnx-community (Hugging Face)", stage="V2",
         files=["vision_encoder_fp16.onnx", "vision_encoder_fp16.onnx_data",
                "prompt_encoder_mask_decoder_fp16.onnx", "prompt_encoder_mask_decoder_fp16.onnx_data", "LICENSE"]),
    dict(id="da3-metric-large", version="1", title="Depth Anything 3 Metric-Large", usedBy=["Estimate Depth"],
         licence="Apache-2.0", licenceUrl=APACHE,
         origin="depth-anything/DA3METRIC-LARGE, ONNX fp16 by Heliosoph (Hugging Face)", stage="V3",
         files=["model_fp16.onnx", "LICENSE"]),
    dict(id="da3-base", version="1", title="Depth Anything 3 Base", usedBy=["Reconstruct Scene"],
         licence="Apache-2.0", licenceUrl=APACHE,
         origin="depth-anything/DA3-BASE, ONNX fp16 by Heliosoph (Hugging Face)", stage="V3",
         files=["model_fp16.onnx", "LICENSE"]),
    dict(id="rtmpose-body-m", version="1", title="RTMPose-m body", usedBy=["Estimate Human Pose"],
         licence="Apache-2.0", licenceUrl="https://github.com/open-mmlab/mmpose/blob/main/LICENSE",
         origin="OpenMMLab RTMPose-m body7 256x192, ONNX by OpenMMLab (mmdeploy)", stage="V4",
         files=["end2end.onnx", "LICENSE"]),
    dict(id="rtmpose-hand-m", version="1", title="RTMPose-m hand", usedBy=["Estimate Human Pose (Hands)"],
         licence="Apache-2.0", licenceUrl="https://github.com/open-mmlab/mmpose/blob/main/LICENSE",
         origin="OpenMMLab RTMPose-m hand5 256x256, ONNX by OpenMMLab (mmdeploy)", stage="V4",
         files=["end2end.onnx", "LICENSE"]),
]


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    root = Path(sys.argv[1])
    stage = Path(sys.argv[sys.argv.index("--stage") + 1]) if "--stage" in sys.argv else None
    out = Path(__file__).resolve().parents[2] / "src" / "DDU.UR10.Vision" / "Models" / "catalog.json"
    models, missing = [], []
    for m in MODELS:
        folder = root / m["id"] / m["version"]
        paths = [folder / f for f in m["files"]]
        absent = [p.name for p in paths if not p.is_file()]
        if absent:
            missing.append(f"{m['id']}: {', '.join(absent)}")
            continue
        files = []
        for p in paths:
            files.append({"name": p.name, "size": p.stat().st_size, "sha256": sha256(p)})
            if stage:
                stage.mkdir(parents=True, exist_ok=True)
                dest = stage / f"{m['id']}-{m['version']}-{p.name}"
                if not dest.exists() or dest.stat().st_size != p.stat().st_size:
                    shutil.copyfile(p, dest)
        entry = {k: v for k, v in m.items() if k != "files"}
        entry["files"] = files
        models.append(entry)
        print(f"{m['id']}: {sum(f['size'] for f in files) / 1e6:.0f} MB")
    out.write_text(json.dumps({"baseUrl": BASE_URL, "models": models}, indent=2) + "\n", encoding="utf-8")
    print(f"wrote {out} with {len(models)} models")
    for line in missing:
        print("missing", line)
    return 0


if __name__ == "__main__":
    sys.exit(main())
