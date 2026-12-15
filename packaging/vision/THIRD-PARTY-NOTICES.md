# Third-party software in DDU-UR10-Vision

This package contains third-party software, redistributed under the licences in the `licenses` folder.

| Component | Version | Licence | File(s) |
|---|---|---|---|
| ONNX Runtime with DirectML (Microsoft) | 1.24.4 | MIT, `licenses/onnxruntime-LICENSE.txt`, notices in `licenses/onnxruntime-ThirdPartyNotices.txt` | onnxruntime.dll, onnxruntime_providers_shared.dll, Microsoft.ML.OnnxRuntime.dll |
| DirectML (Microsoft) | 1.15.4 | Microsoft Software License Terms (distribution allowed within applications that use it), `licenses/DirectML-LICENSE.txt`, notices in `licenses/DirectML-ThirdPartyNotices.txt` | DirectML.dll |
| System.Numerics.Tensors (.NET Foundation) | 9.0.0 | MIT, `licenses/System.Numerics.Tensors-LICENSE.txt` | System.Numerics.Tensors.dll |

The vision models are not part of this package. Each model is downloaded separately with its own licence file, shown
in the model window before the download.
