# DDU-UR10-Vision package (vision session)

The optional Yak package with the runtime for the vision components: ONNX Runtime 1.24.4 with DirectML 1.15.4, and
the small adapter `DDU.UR10.Vision.Onnx.dll` that the plugin finds by reflection (`OnnxHost`), so the main package
DDU-UR10 stays free of third-party DLLs. Without this package the components that need no model still work, and the
model components say "Install the DDU-UR10-Vision package".

- Build: `pwsh packaging/vision/build.ps1` (Release build of the adapter, then `yak build`). About 20 MB packed.
- Contents: the six runtime DLLs (no DirectML.Debug, .pdb or .lib), `licenses/`, `THIRD-PARTY-NOTICES.md`,
  `LICENSE.txt` (the project's `LICENSE`), `manifest.yml`.
- Installed by Yak to `%APPDATA%\McNeel\Rhinoceros\packages\8.0\DDU-UR10-Vision\<version>\`, where `OnnxHost`
  looks for it. Development builds are found in `artifacts\vision\<Configuration>` instead.
- The models are not in the package: they are downloaded in the plugin's model window from the GitHub Release
  `models-v1` (`docs/vision/COMPONENTS.md` section 3.4), or imported from a folder.
