# Third-party software in DDU-UR10-Vision for Mac

This package contains third-party software, redistributed under the licences in the `licenses` folder.

| Component | Version | Licence | File(s) |
|---|---|---|---|
| ONNX Runtime (Microsoft) | 1.23.2 | MIT, `licenses/onnxruntime-LICENSE.txt`, notices in `licenses/onnxruntime-ThirdPartyNotices.txt` | osx-arm64/libonnxruntime.dylib, osx-x64/libonnxruntime.dylib, Microsoft.ML.OnnxRuntime.dll |
| System.Numerics.Tensors (.NET Foundation) | 9.0.0 | MIT, `licenses/System.Numerics.Tensors-LICENSE.txt` | System.Numerics.Tensors.dll |
| OpenCvSharp (shimat, https://github.com/shimat/opencvsharp) | 4.14.0.20261127 | Apache-2.0, `licenses/Apache-2.0.txt` | OpenCvSharp.dll, osx-arm64/libOpenCvSharpExtern.dylib, osx-x64/libOpenCvSharpExtern.dylib |
| OpenCV (https://opencv.org), built into libOpenCvSharpExtern.dylib | 4.14 | Apache-2.0, `licenses/Apache-2.0.txt`; the libraries OpenCV builds in (image codecs, zlib, protobuf and others) keep their own licences, listed in OpenCV's `3rdparty` folder | libOpenCvSharpExtern.dylib |

Changed by DDU: in osx-x64/libOpenCvSharpExtern.dylib the link to libavif (AVIF pictures) is optional, so that the
library also loads on a Mac without libavif. The plugin does not open AVIF pictures. Nothing else is changed.

The vision models are not part of this package. Each model is downloaded separately with its own licence file, shown
in the model window before the download.
