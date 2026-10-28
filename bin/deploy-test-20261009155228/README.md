# Water Visuals

Version 0.2.0: a client plugin and matching Water Mod bridge that replace the ordinary ocean surface with a dedicated Direct3D 11 mesh and shader. Built against the installed Space Engineers **1.210.014** renderer on Windows/.NET Framework. Version 0.1.1 was confirmed running in the user's game. This revision addresses its bright cyan body color, striped foam and rigid surface detail. **The revision passes offscreen checks; its final in-game appearance and GPU frame time still need validation.**

## Implemented

- A continuous, camera-centered spherical mesh with exponential radial spacing, camera-relative coordinates, and GPU wave displacement. The macro-wave function matches the mod's existing CPU noise; buoyancy, water depth, networking and save data retain their existing behavior.
- Three moving scales of filtered noise normals, Fresnel reflection, the game's environment cubemap, a GGX sunlight highlight, and the game's cascaded sunlight shadows. A seamless 3D texture replaces the regular sine bands; fine coordinates stay near the camera to avoid planet-scale precision artifacts.
- Scene-depth-based absorption, restrained scattering with a desaturated linear tint, and scene-color refraction with foreground rejection. Reflections retain more detail and unresolved ripples widen the highlight instead of aliasing.
- Irregular, animated shoreline wash with fine porous foam, a soft terrain intersection and sparse foam on steep crests. Shore detection measures depth along the water's normal, so low viewing angles do not collapse it into a thin line. Calm open water no longer receives the old white stripe pattern.
- Above-water and underwater surface views, including normal orientation and a total-internal-reflection approximation.
- Integration into the game's weighted transparency pass. Original surface billboards are skipped only after the renderer acknowledges readiness.
- Device/session cleanup, bounded water-body snapshots, a half-second ownership lease, explicit withdrawal when a water body is removed or changes material, and fallback on exceptions or unsupported renderer settings.
- Mod-side limits of 256 event bubbles, 256 simulated splash particles and 64 wake ripples per grid. Existing persistent billboard animation now uses the engine's synchronization API. The public physics-splash API's particle-count forwarding is corrected.

## Build and validate

From the source directory `WaterMod/Plugin/WaterVisuals` (the packaged ZIP contains runtime files only):

```powershell
.\build.cmd -Test
# Optional alternate game installation:
.\build.ps1 -GameBin 'D:\SteamLibrary\steamapps\common\SpaceEngineers\Bin64' -Test
```

The build requires the Roslyn compiler installed with Visual Studio 2022 Build Tools, .NET Framework references, the installed game's assemblies, and the existing `../SimBoost/0Harmony.dll`. It does not download dependencies or modify the game installation. `build.ps1` contains the compiler/reference paths.

Outputs:

- `bin/WaterVisuals.dll`: development assembly.
- `package/WaterVisuals/`: local plugin package; its assembly is named `plugin.dll` for the loader.
- `WaterVisuals-local.zip`: the same package, with a `WaterVisuals` folder at its root.
- `bin/validation.txt`: output of the most recent `-Test` run.
- `bin/offscreen-water.png` and `bin/offscreen-shore-0.png`: synthetic optical test images, not game screenshots. The second shoreline frame checks animated detail.

The matching mod scripts are already updated in this workspace. Their separate compile check is `Data/Scripts/Water/Water/build-check/build.cmd`, run from the workspace root.

## Load in the game

Both the updated mod scripts and this client plugin are needed. An unmodified Workshop copy does not expose the new bridge. The DLL cannot be loaded merely by adding it to the mod's `Data` directory.

1. Make the updated Water Mod workspace available as a local mod and select that copy in a test world's mod list. Avoid loading an older Water Mod alongside it.
2. Use a client plugin loader compatible with the game's .NET Framework runtime. This package targets **Pulsar Legacy on Windows**. Pulsar's [installation and executable documentation](https://github.com/SpaceGT/Pulsar#installation) explains its separate portable installation and the Legacy runtime.
3. Copy the complete `package/WaterVisuals` folder into `<Pulsar>/Legacy/Local/WaterVisuals/`, or extract `WaterVisuals-local.zip` into `<Pulsar>/Legacy/Local/`. Keep `plugin.dll`, `0Harmony.dll`, `plugin.xml`, the licenses, and `Shaders/` together. This follows the [client plugin template's local DLL deployment layout](https://github.com/CometWorks/client-plugin-template#deployment).
4. Start through Pulsar Legacy, enable **Water Visuals (local preview)** in its plugin list, and load the test world. The game log should contain `[WaterVisuals] initialized` followed by `[WaterVisuals] connected to Water Mod`.
5. The plugin writes `WaterVisuals.cfg` beside its DLL on first initialization. Restart the game after changing that file or the shader files.

No launcher has been installed, Steam launch options changed, or client plugin enabled by this implementation. The package uses `CLR` in its metadata because that is the .NET Framework runtime identifier in [Pulsar's environment check](https://github.com/SpaceGT/Pulsar/blob/main/Shared/Tools.cs). Its [local plugin metadata reader](https://github.com/SpaceGT/Pulsar/blob/main/Shared/Data/LocalPlugin.cs) reads the adjacent `plugin.xml`; it does not fetch a remote Water Visuals repository.

To revert the visual replacement, disable the plugin in the loader, or set `Enabled` to `false` and restart. The updated mod continues to draw its original surface without an active renderer. Clients without the plugin likewise keep the original visuals. This is a client renderer, not a dedicated-server plugin.

### Plugin missing from the list

Check `<Pulsar>/Legacy/info.log`: this build needs `Flavour: Legacy` and `Runtime: CLR`. `Flavour: Interim` / `Runtime: CoreCLR` is incompatible, even when Interim stores its data in the `Legacy` folder. Start `<Pulsar>/Legacy.exe` and enable **Water Visuals (local preview)**. `launch-legacy.cmd` in the source directory opens the default `%APPDATA%/Pulsar/Legacy.exe` installation without changing Steam launch settings.

Version 0.1.1 fixes shader discovery when Pulsar loads `Sandbox.Game.dll` from `Legacy/Preloader`; it now uses the engine's configured content paths. Installed Pulsar 2.4.3 discovery, metadata parsing, Legacy runtime compatibility and assembly loading have been checked with the read-only `Tests/LoaderProbe.cs` harness. That loader scans nested folders, so an extra folder alone does not prevent discovery. It does not establish compatibility with Interim.

To update an existing installation from this source checkout, close the game and run `./deploy.ps1`. It recognizes the standard folder and the extra nesting from ZIP extraction, backs up the installed files, preserves existing configuration values, adds missing optical controls, and verifies the copied files. Use `-PluginDirectory` for another installation path or `-WhatIf` to inspect the destination. A loaded DLL is checked before any files are changed. Replacing a DLL requires a game restart; reloading only the world retains the already-loaded plugin.

## Quality and cost controls

| XML setting | Default | Effect |
|---|---:|---|
| `Enabled` | true | Enable the replacement bridge and renderer |
| `RadialSegments` | 128 | Radial mesh cells, clamped to 32–256 |
| `AngularSegments` | 256 | Circumference mesh cells, clamped to 64–512 |
| `DetailStrength` | 0.16 | Fine normal variation, 0–0.6 |
| `Roughness` | 0.13 | Highlight width and reflection mip, 0.045–0.6 |
| `RefractionPixels` | 10 | Maximum nominal screen offset, 0–32 |
| `AbsorptionRed` | 0.16 | Red attenuation per metre |
| `AbsorptionGreen` | 0.045 | Green attenuation per metre |
| `AbsorptionBlue` | 0.022 | Blue attenuation per metre |
| `FoamStrength` | 0.65 | Shoreline and crest foam coverage, 0–2 |
| `ScatteringStrength` | 0.12 | Water body color contribution, 0–1 |
| `TintSaturation` | 0.45 | Saturation of the mod's tint after linearization, 0–1 |
| `ShorelineDepth` | 1.25 | Vertical water depth covered by the shoreline wash, 0.1–5 m |
| `ReceiveShadows` | true | Sample the existing sunlight shadow map |
| `MaxWaterBodies` | 4 | Maximum replaced bodies, clamped to 1–8 |

The default mesh submits **65,536 triangles and one draw per replaced body**, with 33,153 logical vertices and no CPU vertex upload. It allocates an approximately 0.75 MiB immutable index buffer. The shader evaluates displacement per vertex and detail/optics per visible pixel. A single full-resolution HDR scene-color copy is shared by all water bodies in a pass. For an RGBA16F source, that texture uses approximately 15.8 MiB at 1080p or 63.3 MiB at 4K, plus copy bandwidth. These are resource counts, not measured performance results.

A 64 × 128 mesh submits 16,384 triangles per body and is a useful lower-cost comparison. Full-screen pixel cost and the scene copy remain. Bodies beyond `MaxWaterBodies` retain the original renderer. No extra scene render, FFT simulation, or planet-wide CPU foam layer is introduced for claimed surfaces.

Version 0.2 adds one immutable 64³ RGBA8 signed-normalized detail texture with seven mip levels (approximately **1.14 MiB GPU memory**), shared by every body. It is generated once and sampled three times for normals; one extra fine sample is used only where foam can appear. A cached CPU copy supports device resets. There are no per-frame texture uploads, extra draw calls or extra scene-color copies. Existing configuration values remain valid; omitted new fields use the defaults above.

## Boundaries and remaining visual work

- Replacement applies to non-volumetric `MaterialId == "Water"`. Lava, other materials and volumetric water retain the original rendering. Stereo, MSAA and disabled weighted transparency also fall back.
- Existing GPU splash effects, wakes, bubble textures and global underwater fog remain, with the bounded CPU effects changes described above. This version does not replace every interaction effect or implement a new underwater volume renderer.
- Reflection comes from the game's environment probe, not an exact planar or screen-space reflection. Underwater reflection is an approximation. There are no new caustics or volumetric light shafts.
- Refraction samples the opaque scene color at the water pass. Later transparent models, cockpit glass and particles are not in that source. Weighted transparency is an approximation for refractive surfaces; those interactions need in-game review.
- Dense geometry follows the camera. Fast movement, high altitude, extreme wave settings, the mesh cap boundary underwater and waterline crossings need visual acceptance checks. Procedural foam and detail still need an art pass in real lighting.
- The plugin uses internal renderer hooks and cached state through reflection. A game update can invalidate them. Initialization/render failures log `[WaterVisuals]` diagnostics and return ownership to the original mod renderer; re-run the offline checks after updates.
- This build has not established photorealistic quality or preserved frame time. It is an implemented, testable renderer preview rather than a visually signed-off release.

## Validation evidence and in-game acceptance

The 2026-10-09 offline checks passed:

- The whole mod and the client plugin compile against the installed game assemblies.
- Configuration validation; renderer ownership activation, capacity, expiry, withdrawal, invalid inputs and unload.
- Fixed mesh index bounds, the 240-byte C#/HLSL layout and camera-relative precision at a billion-metre world offset.
- Harmony attachment to the installed billboard render entry point and pipeline-state restoration against real D3D11 bindings using the engine's cached state.
- Vertex/pixel shader compilation against installed game shader headers.
- 512 WARP GPU noise samples against the original CPU sampler: maximum noise-value error approximately **0.00012937**, analytic derivative error approximately **0.00000633**. Visible height error also depends on configured wave amplitude.
- Actual above-water and underwater draws through both immediate and deferred D3D11 contexts, checking finite output and transparency coverage. These software-GPU tests are not hardware performance benchmarks.
- Seamless detail sampling and analytic normals; restoration of the added texture/sampler slots; a synthetic sloping shoreline with a nonuniform reflection probe and two animation times. The prior shader was rendered in the same fixture for comparison.

Before treating this as production-ready, compare plugin-off and plugin-on runs in the same world, camera route, resolution, weather and settings. Capture calm sea, sunset, storms, shorelines, ship intersections, cockpit glass, surface crossings, deep water, high-altitude flight, busy wakes and explosions. Exercise resolution/device changes and world unload/reload. Record GPU frame time and percentile total frame times as well as CPU water work. Inspect the first `[WaterVisuals]` exception in the game log if the original surface remains; also verify that the selected local mod contains `RegisterSurfaceRendererV1`.

## Source map

`WaterVisualsPlugin.cs` owns hooks and the mod handshake. `SurfaceMailbox.cs` transfers value snapshots between threads. `EngineBindings.cs` resolves game resources. `PipelineScope.cs` restores native bindings without disturbing the engine's state cache. `OceanRenderer.cs` owns mesh/constants/resources and issues the draw. `Shaders/Ocean.hlsl` implements optics; `Shaders/Noise.hlsli` ports the mod's macro-wave sampler. `Tests/` contains the offline harness.

The Water Mod bridge is in `WaterRenderSessionComponent`, `WaterRenderComponent` and `WaterAPIComponent`. Effect changes are in `WaterEffectsComponent`, `WaterPhysicsComponentGrid`, `Splash`, `SimulatedSplash` and `AnimatedBillboard`.

FastNoiseLite-derived shader code retains its MIT notice in `LICENSE.FastNoiseLite.txt`. The bundled Harmony library is covered by `LICENSE.Harmony.txt`. Game assemblies and stock shader source are read from the user's installation and are not redistributed in the package.
