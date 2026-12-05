# Upscaling module (desktop)

Everything about picture upscaling lives in this folder. It replaced the earlier `GUI/GlUpscaler.cs`.

- `UpscaleEngine.cs` runs a frame: planes to RGB, the chosen method, copy into the window. It also watches the cost per frame and steps down to a lighter method.
- `GpuInfo.cs` reads the graphics card (DXGI adapter list and memory, OpenGL vendor/renderer/version) so each method can say whether it can run.
- `UpscaleMethod.cs` is the interface; `Methods/` holds one class per method (Lanczos, FSR 1, SGSR 1, NVIDIA NIS, Anime4K Fast/Balanced/Quality); `Shaders/` and `ThirdParty/` hold the GLSL and licences.
- `Methods/RtxVideoMethod.cs` is NVIDIA RTX Video Super Resolution: a Direct3D 11 video processor with NVIDIA's driver extension, reached from OpenGL through `WGL_NV_DX_interop2`. No NVIDIA file is shipped.
- `MpvHookShader.cs` runs shader files in mpv's user-shader format (what Anime4K is published as).
- `NeuralRunner.cs` and `Methods/NeuralMethod.cs` run the neural networks (ONNX Runtime + DirectML, models in `ThirdParty/models`, conversion script and licences there) on their own thread.
- `UpscaleMenu.cs` is the in-stream menu (a partial of `DesktopView`).
- `Stages/TemporalDenoise.cs` is the optional motion-guided noise reduction that runs before any method.
- `GlApi.cs` is the small OpenGL layer the methods use.

To add a method: add a value to `UpscaleMethodId` (never renumber), a class in `Methods/`, and one entry in `UpscaleEngine.methods`.

## Removing the whole module

1. Delete this folder.
2. `Core/Options.cs`: remove the `UpscaleMethod`, `UpscaleStrength` and `UpscaleDenoise` fields.
2b. `Targets/Player/Player.cs`: remove `TextureUpdates` and its increment in `UpdateSDLTexture` (and the argument in `PlayerCore.cs`, below).
3. `GUI/Components/SDLContext.cs`: remove the three `UpscaleEngine.WantsOpenGlRenderer` uses.
4. `GUI/PlayerCore.cs`: remove the `UpscaleEngine.TryDraw` line in `DrawTexture`.
5. `GUI/DesktopView.cs`: remove the three upscaling rows in Settings > Playback.
6. `Core/SupportReport.cs`: remove the two upscaler lines.
6b. `Targets/Player/Streams.cs`: remove the `UpscaleEngine.LogLine` line in `NoteBacklog`; `GUI/DesktopStreamUi.cs`: `ShownFps` returns `player.DecodedFps` alone.
7. `Client.csproj`: remove the `Upscaling\...` lines (shaders, models, licence files), the `Microsoft.ML.OnnxRuntime.DirectML` package reference and the `DropOnnxExtras` target.
8. `Diagnostics/DesktopUpscaleTest.cs` and its entry in `Program.cs` (`--desktop-upscale-test`).

The pre-module sources are saved in `Output/Builds/0282-pre-upscaling-labs-backup`.
