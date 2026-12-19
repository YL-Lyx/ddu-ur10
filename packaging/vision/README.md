# DDU-UR10-Vision package (vision session)

The optional Yak package with the runtime for the vision components: ONNX Runtime 1.24.4 with DirectML 1.15.4 (Mac: ONNX
Runtime 1.23.2 on the processor), OpenCV, and the small adapter `DDU.UR10.Vision.Onnx.dll` that the plugin finds by reflection (`OnnxHost`), so the main package
DDU-UR10 stays free of third-party DLLs. Without this package the components that need no model still work, and the
model components say "Install the DDU-UR10-Vision package".

- Build: `pwsh packaging/vision/build.ps1` (Release build of the adapters, then `yak build`), about 41 MB packed;
  `-Platform mac` for the Mac package, about 93 MB, also on Windows.
- Contents: the runtime DLLs (no DirectML.Debug, .pdb or .lib; Mac: the libraries for Apple and Intel processors in
  `osx-arm64/` and `osx-x64/`), `licenses/`, `THIRD-PARTY-NOTICES.md`,
  `LICENSE.txt` (the project's `LICENSE`), `manifest.yml`.
- Installed by Yak to `%APPDATA%\McNeel\Rhinoceros\packages\8.0\DDU-UR10-Vision\<version>\`, where `OnnxHost`
  looks for it (Mac: `~/Library/Application Support/McNeel/Rhinoceros/packages/…`). Development builds are found in `artifacts\vision\<Configuration>` instead.
- The models are not in the package: they are downloaded in the plugin's model window from the GitHub Release
  `models-v1` (`docs/vision/COMPONENTS.md` section 3.4), or imported from a folder.
