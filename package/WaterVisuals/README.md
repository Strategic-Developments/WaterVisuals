# Water Visuals

Version 0.10.1 improves the visibility of hull foam and spray in dim lighting. It supports the published SmartWater renderer bridge and stock Water Mod 3.23 through Pulsar Legacy (.NET Framework) and Interim (.NET 10), on Space Engineers 1.210.014 / Direct3D 11. Version 0.9.0 introduced hull-effect replacement; 0.8.0 replaced the surface only.

## Dim-light visibility (0.10.1)

Foam and spray receive a smooth, bounded lift to their existing diffuse illumination in dim scenes, fading out in normal daylight. This is an artistic visibility adjustment: it preserves the colour of the incident light, leaves effect coverage and wave reflections alone, and adds no emissive floor. Completely unlit effects stay black. The response is monotonic, so reducing scene illumination cannot brighten the foam. The maximum gain approaches 2.4 as incident light approaches zero, while the actual output still approaches zero. Hull effects also respect the engine's ambient diffuse lighting factor.

GPU tests compare ordinary daylight, dusk and ambient-only lighting against the same shading without the lift. They check increased dim-light contrast, unchanged coverage and daylight, bounded output, the engine ambient control, and zero emitted light in a fully dark scene. `bin/hull-wake-dusk-before.png` and `bin/hull-wake-dusk-after.png` show a fixed-exposure synthetic comparison; they are not game screenshots. No configuration change is required.

## Foam and wake refinement (0.10.0)

- The measured waterline contour supplies outward normals and contact spacing. Long flanks no longer behave like bow contacts simply because they are far from the grid centre. Bow and stern contacts launch the main wave trains; their opening varies with speed relative to hull size, and their fronts curve and disperse.
- Foam spreads with curved lateral drift and varied lifetimes. The interaction field carries mass-weighted age, velocity and travel direction into ocean shading. Large foam patches and finer broken filaments follow that flow, with fresh aeration giving way to porous foam and exposed water as it ages.
- Close views resolve rounded cellular bubble films with small lighting variations and wet highlights. Unresolved bubbles blend to average coverage and skip the expensive cellular evaluation. The existing ocean's reflection, sun, shadows, fog, depth and atmosphere still light the effects.
- The second interaction target is covered by GPU readback checks for foam age, drift and direction. Additional checks cover contour normals, flank spray rejection and restoration of the extra texture slot. Spray rendering and user configuration values remain compatible with 0.9.0.

## Hull effects (0.9.0)

- Actual occupied grid cells are sampled along 40 exterior waterline rays, ten times per simulation second. A five-step boundary refinement keeps wash against the hull; rotated and pitched grids use their real cell transforms. The surface sampler uses the same noise, tide and wave timer as the ocean shader. Point velocity includes angular motion, and wave motion relative to an anchored hull contributes to impacts.
- Foam parcels remain in world space after the ship passes. They spread, stretch, break up and fade over several seconds. Flank wave parcels travel outward to form diverging trails, with smooth normal perturbations and sparse aerated crests. Impact rings respond to vertical contact velocity. Their field is composed into the ocean shading, receiving its reflection, lighting, shadows, depth, sealed-compartment clipping, fog and atmosphere.
- Ballistic spray has drag and gravity, short lifetimes, translucent droplet/mist shading, environment and sunlight illumination, shadow reception and soft depth intersections. It is drawn in the engine's weighted transparency pass. Idle hulls do not emit spray. Above-surface spray is omitted when the viewer is more than 0.5 m underwater.
- The plugin scopes visual replacement to the SmartWater grid event replay or the stock mod's parallel grid callback. Original foam registration is disabled; original splash and spray billboards are withdrawn; the grid's `WaterSplashSmall` particle call is skipped. Original splash constructors and their sound logic still run. Physics, bubbles, character effects, explosions and other callers of the splash API retain their behaviour. Existing old effects can finish fading during takeover.
- Replacement is per grid and requires a recent GPU acknowledgement, an owned ocean surface, and successful hull samples. Unsupported, distant or unsampled grids retain default effects. Disabling `HullEffects`, losing the renderer, or unloading the world withdraws ownership. There is no Workshop script deployment or server change.

Runtime controls (missing values in old configurations use these defaults; deployment adds them without replacing existing preferences):

| Setting | Default | Meaning |
|---|---:|---|
| `HullEffects` | true | Enable custom contact visuals and their replacement hooks |
| `HullEffectRange` | 450 | Contact search radius in metres, 50–450 |
| `MaxEffectGrids` | 4 | Nearest hulls sampled per update, 1–8 |
| `WakeStrength` | 1 | Foam and wave-normal contribution, 0.1–2 |
| `SprayStrength` | 1 | Spray opacity, 0.1–2 |

Budgets: 16,384 history parcels total; at most 40 rays per selected grid and roughly 128 search steps plus five refinements per ray. Grids with a bounding-sphere radius over 240 m retain default effects. An active water body uses two 1024 x 1024 RGBA16F interaction targets (16 MiB combined), covering a 1024 m square around the viewer, and the shared instance buffer is 1.25 MiB. Empty histories do not draw or sample the field. Each participating pass adds at most one field draw and one spray draw per body; the early pass may prepare its field separately. These are resource budgets, not measured game frame times.

The hull shape is approximated by exterior occupied cells; concave recesses and openings are not fully traced by the radial sampler. Wave parcels perturb surface normals, not physical buoyancy or geometric displacement. This is a procedural visual model rather than a fluid solver. Synthetic previews use a simple opaque test hull, not a Space Engineers screenshot. In-game visual acceptance and frame-time profiling remain necessary before claiming a final photorealistic result.

Validation includes actual bindings against both installed Workshop variants, CLR and .NET 10 runs, all four new shader entry points, GPU/CPU layouts, finite output, opaque-hull spray occlusion, persistent trail animation and expiry, billion-metre coordinate precision, resource recreation, and identical immediate/deferred-context renders. Existing ocean, atmosphere, sealed-mask, early-pass and stability tests remain part of the suite. Outputs include `bin/hull-wake-overhead.png`, `bin/hull-wake-perspective.png`, `bin/hull-wake-after-1.5s.png`, and `bin/hull-contact-close.png`.

The log reports `grid contact hooks connected` when binding succeeds and `GPU hull effects active` after contacts are sampled. Binding or rendering failures report that original contact effects are retained/restored. Restart the game after installing the new DLL and shader.

## Implemented

- A continuous, camera-centered spherical mesh with exponential radial spacing, camera-relative coordinates, and GPU wave displacement. The macro-wave function matches the mod's existing CPU noise; distant geometric waves fade smoothly when the grid cannot resolve them. Buoyancy, water depth, networking and save data retain their existing behavior.
- Per-pixel macro-wave normals and crest coverage replace interpolated vertex values. Surface coordinates exclude vertical displacement and correct spherical chord error, including the ray/sphere intersection in perspective views. Foam and light no longer inherit coarse moving triangles. Pixel footprint filtering transfers unresolved normal variance into roughness and unresolved crests into sparse average coverage.
- Three moving scales of filtered noise normals, dielectric Fresnel reflection, the game's environment cubemap, a GGX sunlight highlight, and the game's cascaded sunlight shadows. A seamless 3D texture replaces the regular sine bands; fine coordinates stay near the camera to avoid planet-scale precision artifacts. Pixel normal variation and unresolved detail widen the highlight to reduce shimmer.
- Scene-depth-based absorption, restrained scattering with a desaturated linear tint, and scene-color refraction with foreground/depth-edge rejection. Neutral particle extinction softens bright submerged rock; all body-color light return respects the original tint and scattering-strength controls. Refraction composition and the engine's actual transparency resolve floor are handled at thin contact edges.
- Irregular, animated shoreline wash with a dense broken contact rim, spreading porous patches and sparse foam on steep crests. Shallow beaches use water depth; steep rocks also use horizontal distance to the reconstructed terrain plane. The default rock band surges over 1.32–2.4 m. Distant pore detail fades into average density. Sky/depth discontinuity rejection limits false foam.
- Above-water and underwater surface views, including normal orientation and a total-internal-reflection approximation.
- Integration into the game's weighted transparency pass. Original surface billboards are skipped only after the renderer acknowledges readiness.
- Device/session cleanup, bounded water-body snapshots, a half-second ownership lease, explicit withdrawal when a water body is removed or changes material, and fallback on exceptions or unsupported renderer settings.
- Sealed compartments (0.5.0): the mod sends, every frame, the grids near the camera whose enclosed cells the surface crosses (`RegisterSealedMaskSinkV1`: grid id, world-to-grid matrix, bit-volume origin and size, cell size, and the volume's sealed bits shared by reference). The renderer uploads one structured buffer of per-grid headers (camera-relative world-to-cell transform, 80 bytes each) and one raw buffer with all grids' bits, re-uploaded only when the set of volumes changes, and the pixel shader discards a surface pixel whose drawn position lies in a sealed cell: per pixel and per grid, one 3x4 transform, a bounds test and one 32-bit load. Up to 16 grids and 16 MB of bits per frame; masks expire with the same half-second lease as the surface.
- Atmosphere over the water (0.6.0): the water shader evaluates the engine's own atmospheric scattering integral (`Transparent/Atmosphere/AtmosphereCommon.hlsli`, included from the game's shader folder) for every water pixel, bound to the constants and transmittance table the engine's atmosphere pass used this frame for the planet nearest the camera, and adds the result weighted by the water's opacity. Integration steps follow the Atmosphere Shader Quality setting exactly as the engine's pass does (low: none, normal: 2, high and extreme: 4), and like terrain nothing is added inside the first kilometre. `AtmosphereOnWater` turns it off.
- Mod-side limits of 256 event bubbles, 256 simulated splash particles and 64 wake ripples per grid. Existing persistent billboard animation now uses the engine's synchronization API. The public physics-splash API's particle-count forwarding is corrected.

## Build and validate

From the source directory `WaterMod/Plugin/WaterVisuals` (the packaged ZIP contains runtime files only):

```powershell
.\build.ps1 -Test
# Run both the .NET Framework and .NET 10 renderer checks:
.\build.ps1 -TestInterim
# Optional alternate game installation:
.\build.ps1 -GameBin 'D:\SteamLibrary\steamapps\common\SpaceEngineers\Bin64' -Test
```

The build requires the Roslyn compiler installed with Visual Studio 2022 Build Tools, .NET Framework references, the installed game's assemblies, and Pulsar's `Libraries/Legacy/0Harmony.dll` (tested with Harmony 2.4.2). Use `-PulsarDirectory` for a non-default Pulsar installation. `-TestInterim` also needs `dotnet` and the .NET 10 Windows Desktop runtime used by the installed `Interim.runtimeconfig.json`. It does not download dependencies or modify the game installation. `build.ps1` contains the compiler/reference paths.

The assembly keeps its .NET Framework target for Legacy, and its managed code and native D3D11 calls are also exercised under .NET 10. A second copy of the renderer is unnecessary. The distributed package deliberately contains no private `0Harmony.dll`: Pulsar loads the appropriate Framework or .NET 10 implementation before this plugin. CoreCLR tests run in a separate application directory to prevent the Legacy test dependency from being selected first.

Outputs:

- `bin/WaterVisuals.dll`: development assembly.
- `package/WaterVisuals/`: local plugin package; its assembly is named `plugin.dll` for the loader.
- `WaterVisuals-local.zip`: the same package, with a `WaterVisuals` folder at its root.
- `bin/validation.txt`: output of the most recent `-Test` run.
- `bin/validation-interim.txt`: .NET 10 results from the most recent `-TestInterim` run, including runtime and Harmony versions.
- `bin/offscreen-water.png`, `bin/offscreen-shore-0.png` and `bin/offscreen-cliff-0.png`: synthetic optical test images, not game screenshots. The second shoreline frame checks animated detail.
- `bin/foam-mask-shore-*.png` and `bin/foam-mask-cliff-*.png`: diagnostic coverage from the actual shader, with flat macro waves to isolate the terrain-intersection behavior.
- `bin/stability-*.png`: frozen-time high-wave diagnostics and synthetic views at multiple distances, including angled views at 30, 200 and 2,000 m altitude. Crest diagnostic images amplify coverage eight times for inspection.

The matching mod scripts are already updated in this workspace. Their separate compile check is `build-check/build.cmd`, run from the workspace root.

## Stock Water Mod

The stock Water Mod has no renderer bridge and publishes its API only once, at world start. The plugin therefore looks for the mod's session component directly (`MySession.GetComponentByTypeName("Jakaria.Session")`, also accepting the API broadcast when it arrives in time) and tells the two apart by the bridge field on the mod's render session: scripts that carry `SurfaceRenderer` are connected through the bridge as before, everything else is driven directly.

Driving the stock mod (`StockWaterMod.cs`):

- The mod's scripts are compiled into a new assembly on every world load. The plugin resolves the types and members it needs from that assembly once per world and checks all of them before doing anything (`StockModBindings`); per-frame reads go through compiled expression accessors, without boxing. A mod version whose internals differ is reported once in the log and left alone, drawing its own surface.
- A Harmony prefix on `MySession.DrawSync`, the main-thread call from which mod session components draw, runs just before the mod each frame. For every water body it submits the same snapshot the bridge would (radius, wave timer, tide, camera depth from the mod's own `GetDepthGlobal`, waves scaled by the weather at the camera, foam, lighting, fog colour, transparency) and, while the renderer has accepted that body, takes the body's `WaterRenderComponent.Draw` out of the mod's private `_drawAction` list. The mod then does none of its surface work for that body: no level-of-detail update, no per-chunk noise sampling, no billboards. Its fog, sounds, bubbles and physics are untouched. Since 0.9.0, grid contact visuals are handled separately by the hull subsystem described above.
- When the renderer cannot draw a body (lava or another material, volumetric water, more bodies than `MaxWaterBodies`, renderer not ready or failed) its draw is put back the same frame. A draw the mod re-adds is taken out again; a removed water is only forgotten. On world unload or any adapter error every surface is handed back.
- Sealed compartments: the stock mod has none, so the plugin builds them itself (`StockSealedCompartments.cs`) with the SmartWater scripts' own `SealedVolume.cs` and `PressurizationUtils.cs`, which are compiled into the plugin. Grids within `SealedRange` of the camera whose hull crosses the waterline get their enclosed cells flood-filled on a worker (rebuilt when blocks, block integrity or door states change, at most once a second and two at once) and masked out of the GPU surface exactly as with the bridge. `SealedCompartments=false` turns this off. The stock mod's underwater fog inside a submerged hull is the mod's own behaviour and is not changed.

The stock mod's 3D wave noise is identical to the one the shader implements, so the drawn waves follow the stock physics.

## Load in the game

The plugin works with either the SmartWater scripts (renderer bridge) or the unmodified stock Water Mod 3.23 from the Workshop. The DLL cannot be loaded merely by adding it to the mod's `Data` directory.

1. Use the Water Mod in the world as usual: the SmartWater scripts, or the stock Workshop Water Mod. Do not load two copies of the Water Mod together.
2. Choose **Pulsar Interim** for SE1 on .NET 10 or **Legacy** for SE1 on .NET Framework. Pulsar **Modern is for SE2** and is not a target of this SE1 plugin; see [Pulsar's executable documentation](https://github.com/SpaceGT/Pulsar#executables).
3. Copy the complete `package/WaterVisuals` folder into `<Pulsar>/Legacy/Local/WaterVisuals/`, or extract `WaterVisuals-local.zip` into `<Pulsar>/Legacy/Local/`. Interim uses the Legacy data directory when a separate `Interim` data directory does not exist, as on this installation. If you have a separate Interim profile directory, use its `Local` folder instead. Keep `plugin.dll`, `plugin.xml`, the licenses, and `Shaders/` together. When upgrading an older version manually, back up and remove the old plugin-local `0Harmony.dll`; `deploy.ps1` does this automatically.
4. Start through the chosen launcher, enable **Water Visuals (local preview)** in its plugin list, and load the test world. The game log should contain `[WaterVisuals] initialized` with version, runtime and Harmony details, followed by `[WaterVisuals] connected to Water Mod` and `GPU surface active`.
5. The plugin writes `WaterVisuals.cfg` beside its DLL on first initialization. Restart the game after changing that file or the shader files.

The package permits `CLR;CoreCLR` in [Pulsar's environment check](https://github.com/SpaceGT/Pulsar/blob/main/Shared/Tools.cs). Its [local plugin metadata reader](https://github.com/SpaceGT/Pulsar/blob/main/Shared/Data/LocalPlugin.cs) reads the adjacent `plugin.xml`; it does not fetch a remote Water Visuals repository. The included source launch helpers use the existing `%APPDATA%/Pulsar` installation without changing Steam launch settings.

To revert the visual replacement, disable the plugin in the loader, or set `Enabled` to `false` and restart. The updated mod continues to draw its original surface without an active renderer. Clients without the plugin likewise keep the original visuals. This is a client renderer, not a dedicated-server plugin.

### Plugin missing from the list

Check the active data directory's `info.log`: supported pairs are `Flavour: Legacy` / `Runtime: CLR` and `Flavour: Interim` / `Runtime: CoreCLR`. `launch-interim.cmd` and `launch-legacy.cmd` in the source directory open the corresponding executable. A `Host!` status on Interim usually means an older package still has `CLR`-only metadata; update the complete package.

Version 0.1.1 fixed shader discovery when Pulsar loads `Sandbox.Game.dll` from `Legacy/Preloader`; it uses the engine's configured content paths. Version 0.4 checks installed Pulsar 2.4.3 discovery, metadata, runtime compatibility, assembly loading and the game's plugin-interface identity under both CLR and CoreCLR. That loader scans nested folders, so an extra folder alone does not prevent discovery. Interim's existing `dotnet-compat` preloader remains responsible for adapting the game's own assemblies.

To update an existing installation from this source checkout, close the game and run `./deploy.ps1`. It recognizes the standard folder and the extra nesting from ZIP extraction, backs up the installed files, preserves existing configuration values, adds missing optical controls, removes the obsolete private Harmony assembly and verifies the copied files. Use `-PluginDirectory` for another installation path or `-WhatIf` to inspect the destination. Loaded plugin and private Harmony DLLs are checked before any files are changed. Replacing a DLL requires a game restart; reloading only the world retains the already-loaded plugin.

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
| `ShorelineWidth` | 2.4 | Maximum horizontal rock-contact wash reach, 0.25–8 m |
| `ParticleExtinction` | 0.035 | Neutral suspended-particle attenuation per metre, 0–0.25; zero disables this addition |
| `ReceiveShadows` | true | Sample the existing sunlight shadow map |
| `EarlyWaterPass` | true | Draw water beyond `EarlyWaterDistance` before the engine's atmosphere and cloud passes, writing depth |
| `EarlyWaterDistance` | 1000 | View depth (m) from which water goes to the early pass; nearer water stays in the transparent pass; 0 = all water |
| `EarlyWaterDepthBias` | -10000 | Depth bias of the early pass (reversed-depth float units, relative to the depth value); keeps the mod's surface effects on top |
| `EarlyWaterDepthCopy` | false | true: the early pass works on a private copy of the scene depth and copies it back (two full-screen depth copies per frame) instead of writing the engine's depth directly |
| `SealedCompartments` | true | Stock Water Mod only: the plugin computes sealed compartments itself and keeps the GPU surface out of them (the SmartWater scripts send their own) |
| `SealedRange` | 500 | Stock Water Mod only: distance (m) from the camera within which grids are checked, 50-2000 |
| `AtmosphereOnWater` | true | Add the planet's atmospheric scattering in front of transparent-pass water (only matters when the early pass is off or `AtmosphereStart` is below `EarlyWaterDistance`) |
| `AtmosphereStart` | 1000 | Distance (m) from which water receives haze; the engine uses 1000 for ground, 0-5000 |
| `AtmosphereRamp` | 1000 | Distance (m) over which the haze ramps to full strength; the engine uses 1000, 50-10000 |
| `MaxWaterBodies` | 4 | Maximum replaced bodies, clamped to 1–8 |

The default mesh submits **65,536 triangles and one draw per replaced body**, with 33,153 logical vertices and no CPU vertex upload. It allocates an approximately 0.75 MiB immutable index buffer. The shader evaluates displacement per vertex and wave normals, detail and optics per visible pixel. A single full-resolution HDR scene-color copy is shared by all water bodies in a pass. For an RGBA16F source, that texture uses approximately 15.8 MiB at 1080p or 63.3 MiB at 4K, plus copy bandwidth. These are resource counts, not measured performance results.

A 64 × 128 mesh submits 16,384 triangles per body and is a useful lower-cost comparison. Full-screen pixel cost and the scene copy remain. Bodies beyond `MaxWaterBodies` retain the original renderer. No extra scene render, FFT simulation, or planet-wide CPU foam layer is introduced for claimed surfaces.

Version 0.2 adds one immutable 64³ RGBA8 signed-normalized detail texture with seven mip levels (approximately **1.14 MiB GPU memory**), shared by every body. It is generated once and sampled three times for normals; one extra fine sample is used only where foam can appear. A cached CPU copy supports device resets. There are no per-frame texture uploads, extra draw calls or extra scene-color copies. Existing configuration values remain valid; omitted new fields use the defaults above.

Version 0.3 reuses that texture, mesh and the 240-byte constant buffer. Terrain-plane reconstruction uses derivatives of the existing depth sample, with additional pixel-shader arithmetic but no additional depth fetches, texture allocation, scene copy or draw call. This does not establish unchanged GPU frame time. Deployment preserves old settings and adds `ShorelineWidth` and `ParticleExtinction` when absent.

Version 0.4.1 retains those resource counts and adds a bounded analytic macro-wave evaluation per visible pixel, skipped when waves are disabled or unresolved. It corrects surface coordinates arithmetically without allocating a temporal history or running a simulation pass. Optional `WaterVisuals.Tests.exe --benchmark <GameBin> <ShaderDirectory> <OutputRoot>` measures 64 warmed-up draws with D3D11 GPU timestamps on the hardware adapter at 1080p, including scene copy and target clears. This synthetic scene has no game workload or shadow sampling and must not be treated as an in-game frame-time guarantee.

On this machine's RTX 5060, four paired synthetic runs measured 1.087–1.151 ms for 0.4.0 and 0.724–1.079 ms for 0.4.1 (medians about 1.12 and 1.07 ms). The spread includes scheduling/clock variation. This narrow comparison found no added cost in that fixture; in-game frame times and other views remain unmeasured. Raw results are in `bin/benchmark-before.txt` and `bin/benchmark-after.txt` in the development workspace.

## Atmosphere over the water

`MyTransparentRendering.Render` draws the planet atmosphere (`MyAtmosphereRenderer.RenderGBuffer`: additive in-scattering along the ray to the opaque depth, clipped inside 1 km) and then the cloud layers **before** billboards, GPU particles, transparent models and the weighted-transparency resolve, and depth-tests both against the opaque scene. Every transparent surface is then composited over them. Over land nothing is in the way, so haze and clouds show; over the ocean the water surface is composited last and covers both. From orbit this is unmistakable: islands sit under cloud and haze, the sea between them is bare blue with a hard coastline.

Since 0.7.0 the plugin draws the water that is farther than `EarlyWaterDistance` from a Harmony prefix on `RenderGBuffer`, straight into the lit scene, and writes its depth. Since 0.7.1 that water is treated as deep and opaque, so the pass reads neither the scene colour nor the scene depth and needs no copies at all: before binding the engine's depth for writing it releases every cached read of it in the engine's shader-stage state (and clears those cache entries so the engine rebinds them when it next asks), then draws. `EarlyWaterDepthCopy=true` selects the 0.7.0 behaviour instead, a private depth copy that is copied back, which never binds the engine's depth for writing. The engine's atmosphere pass then hazes that water through its usual depth-based integral, the cloud pass draws clouds in front of it, and the remaining transparents depth-test against it. Water nearer than the split stays in the transparent pass as before, where the mod's own surface effects (foam, wakes, splashes), submerged particles and the refraction of nearby terrain behave as they did; the engine adds no haze inside 1 km anyway, so a 1 km split matches its ground rule. A small depth bias pushes the early water slightly farther so the mod's coplanar surface quads beyond the split are not rejected by the water's own depth.

What this changes beyond the haze: clouds now draw over distant water; transparent objects under the water surface beyond the split (bubbles, submerged particles) are hidden by it when seen from above, and transparents above it are hidden when seen from below; the depth of field and other depth-based post effects see the distant water as a surface. `EarlyWaterPass=false` restores the previous behaviour, in which the 0.6.x in-shader scattering (the engine's own integral evaluated per water pixel, `AtmosphereOnWater`, `AtmosphereStart`, `AtmosphereRamp`) remains the only haze on the water and no clouds can appear over it.

Cost, measured with the `--benchmark` fixture at 1080p on this machine's RTX 5060 (16-bit HDR colour, 32-bit depth with stencil, camera 300 m up, water in about half the frame, clears subtracted, no engine passes): transparent pass alone 0.278 ms; early pass for all water 0.392 ms with depth copies, 0.283 ms direct; the 1 km split 0.521 ms with copies (0.7.0), 0.408 ms direct (0.7.1). The split costs the second mesh pass whose pixels are discarded early. These are synthetic numbers, not in-game frame times.

Live comparison: `WaterVisuals.cfg` is re-read within two seconds of being saved while the game runs, for the optical settings, shadows, the atmosphere settings and all `EarlyWater*` settings (mesh density and body count still need a restart). Toggle `EarlyWaterPass` or change `EarlyWaterDistance` in the file and watch the frame rate; the log confirms each reload with the active settings.

Diagnostics: the game log reports the early pass at initialisation (`early water pass from 1000 m`), one line if it ever fails (`early water pass failed; all water drawn in the transparent pass`), and for the transparent pass one `atmosphere applied to the water ...` / `atmosphere not applied ...: <reason>` line whenever that state changes.

## Boundaries and remaining visual work

- Replacement applies to non-volumetric `MaterialId == "Water"`. Lava, other materials and volumetric water retain the original rendering. Stereo, MSAA and disabled weighted transparency also fall back.
- Existing GPU splash effects, wakes, bubble textures and global underwater fog remain, with the bounded CPU effects changes described above. This version does not replace every interaction effect or implement a new underwater volume renderer.
- The sealed-compartment mask tests the drawn surface position against the mod's cell volumes, so it inherits their rules and limits (door cells, heavily heeled hulls, grids beyond 4 million extent cells, see the mod document). With mod scripts older than 2026-10-09 the plugin logs that no masks are offered and draws through hulls as before. The mask is a per-pixel discard: the edge follows the cell lattice exactly, with no transition band.
- Reflection comes from the game's environment probe, not an exact planar or screen-space reflection. Underwater reflection is an approximation. There are no new caustics or volumetric light shafts.
- Refraction samples the opaque scene color at the water pass. Later transparent models, cockpit glass and particles are not in that source. Weighted transparency is an approximation for refractive surfaces; those interactions need in-game review.
- Dense geometry follows the camera. Fast movement, high altitude, extreme wave settings, the mesh cap boundary underwater and waterline crossings need visual acceptance checks. The foam is a procedural surface approximation, not a breaking-wave fluid simulation. Terrain-plane reconstruction only sees opaque geometry present in the depth buffer; hidden terrain, very sharp corners and thin hulls need in-game checks.
- The plugin uses internal renderer hooks and cached state through reflection. A game update can invalidate them. Initialization/render failures log `[WaterVisuals]` diagnostics and return ownership to the original mod renderer; re-run the offline checks after updates.
- This build has not established photorealistic quality or preserved frame time. It is an implemented, testable renderer preview rather than a visually signed-off release.

## Validation evidence and in-game acceptance

The 2026-10-09 offline checks passed:

- The whole mod and the client plugin compile against the installed game assemblies.
- Configuration validation, first-run XML serialization and preservation of previous-version settings; renderer ownership activation, capacity, expiry, withdrawal, invalid inputs and unload.
- Fixed mesh index bounds, the 240-byte C#/HLSL layout and camera-relative precision at a billion-metre world offset.
- Harmony attachment to the installed billboard render entry point and all three device/session lifecycle hooks; pipeline-state restoration against real D3D11 bindings using the engine's cached state.
- Vertex/pixel shader compilation against installed game shader headers.
- 512 WARP GPU noise samples against the original CPU sampler: maximum noise-value error approximately **0.00012937**, analytic derivative error approximately **0.00000633**. Visible height error also depends on configured wave amplitude.
- Actual above-water and underwater draws through both immediate and deferred D3D11 contexts, checking finite output and transparency coverage. These software-GPU tests are not hardware performance benchmarks.
- Seamless detail sampling and analytic normals; restoration of the added texture/sampler slots; a synthetic sloping shoreline with a nonuniform reflection probe and two animation times. The prior shader was rendered in the same fixture for comparison.
- Version 0.3 adds a steep-rock scene, a mipmapped sky probe and lit terrain. Actual-shader diagnostic draws check substantial foam at rock contact and over the outer band, zero shoreline foam in deep water, and respect for disabled foam. With default settings, steep-rock contact coverage averaged about 76%, with 38–41% over the sampled 0.35–1.2 m band at two animation times. These are synthetic coverage measurements, not an in-game quality score.
- Version 0.3.1 adds actual-shader body-color checks at normal and 32x sunlight, plus disabled scattering. The 0.3.0 shader failed the established tint/strength brightness budget before the fix; the corrected shader passes while retaining the same shoreline-foam coverage.
- Version 0.4 runs the full suite on both .NET Framework and .NET 10.0.12 with the appropriate Pulsar Harmony 2.4.2 assembly. The .NET 10 harness resolves game assemblies through the installed Interim preloader cache, then the game directory. Actual Pulsar loader probes run separately for both runtimes.
- Version 0.8.0 compiles the installed stock Water Mod's scripts (and, when installed, the published SmartWater scripts) during `-Test` and checks against them: every binding resolves; accessors read real stock objects; the stock mod's own depth function, executed offline, matches the shader's surface formula within 0.00000005 m; the draw-ownership logic takes surfaces out of the real stock draw list and puts them back; and the dispatch sends stock to the direct path and SmartWater to its bridge. With fake components the ownership logic is also checked for take-over, hand-back, re-added draws, removed waters and release, counting actual draw calls. The `MySession.DrawSync` hook attaches on both runtimes.
- Version 0.7.1 adds the direct-depth variant to the early pass check (its depth coverage must equal the copy path's exactly), a check that cached depth reads are released natively and in the engine's cache before depth is written, and the per-pass GPU benchmark above.
- Version 0.7.0 adds the early pass checks: the early-pass shader variant compiles; an actual early draw into a lit-scene target writes depth for exactly the pixels it colours and covers the same area as the transparent-pass draw of the same view; a 1 km split leaves no overlap and no gap between the two passes; and the pipeline scope now also restores render targets, blend state and viewport from the engine's state cache.
- Version 0.6.0 adds an actual-shader atmosphere draw: the engine's own `AtmospherePrecompute.hlsl` fills a transmittance table from constants built exactly as `MyAtmosphereRenderer.FillAtmosphereConstants` does for a 60 km planet with vanilla EarthLike settings; a 300 m-altitude open view is drawn with and without the binding. 63,204 colour channels of water beyond the 1 km line brighten (mean +0.081 in scene-linear units), none darken, and every pixel inside 1 km is bit-identical. The bound atmosphere resources and the restore of their two pipeline slots are checked on both runtimes.
- Version 0.5.0 adds the sealed mailbox checks (validation, commit, withdrawal, unload) and an actual-shader draw with a 40 x 20 x 60 m sealed box of 2.5 m cells in front of the camera that has a 10 m open well through it: 445 surface pixels disappear over the box, the well keeps its water, and every pixel outside the box's screen footprint is bit-identical to the unmasked draw, on both runtimes. The constant buffer grew to 256 bytes and the 80-byte header layout is checked against the shader.
- Version 0.4.1 adds frozen-time GPU comparisons at the user's wave height 5 and scale 3. Parallel-ray camera translations cross the 256 m detail-origin wrap and revisit the same water columns; separate draws change mesh density. Mean normal differences remain below 0.0002 in the 1 km and 6 km fixtures, versus 0.02525 for the previous shader in the first translation test. Angled views compare distant shading beyond 350 m across mesh budgets; all three altitude cases remain below 0.0008 normal error and 0.000004 foam error. Near geometry deliberately differs across mesh budgets and is excluded from that distant comparison. Existing shoreline, animation, underwater, color-budget, noise-parity and runtime checks remain required.

Before treating this as production-ready, compare plugin-off and plugin-on runs in the same world, camera route, resolution, weather and settings. Capture calm sea, sunset, storms, shorelines, ship intersections, cockpit glass, surface crossings, deep water, high-altitude flight, busy wakes and explosions. Exercise resolution/device changes and world unload/reload. Record GPU frame time and percentile total frame times as well as CPU water work. Inspect the first `[WaterVisuals]` exception in the game log if the original surface remains. The log names the path in use: `connected to Water Mod` (SmartWater bridge) or `connected to the stock Water Mod 3.23 (no renderer bridge)`; a stock mod whose internals differ is reported as such and keeps its own surface.

## Source map

`WaterVisualsPlugin.cs` owns hooks and the mod handshake. `StockWaterMod.cs` drives the stock Water Mod and `StockSealedCompartments.cs` builds its sealed compartments. `SurfaceMailbox.cs` transfers value snapshots between threads; `SealedMailbox.cs` does the same for the sealed-compartment grids. `EngineBindings.cs` resolves game resources. `PipelineScope.cs` restores native bindings without disturbing the engine's state cache. `OceanRenderer.cs` owns mesh/constants/resources and issues both draws (early pass before the atmosphere, transparent pass in the weighted-transparency stage); `EngineBindings.NearestAtmosphere` fetches the engine's atmosphere constants and density table. `Shaders/Ocean.hlsl` implements optics; `Shaders/Noise.hlsli` ports the mod's macro-wave sampler. `Tests/` contains the offline harness.

The Water Mod bridge is in `WaterRenderSessionComponent`, `WaterRenderComponent` and `WaterAPIComponent`. Effect changes are in `WaterEffectsComponent`, `WaterPhysicsComponentGrid`, `Splash`, `SimulatedSplash` and `AnimatedBillboard`.

FastNoiseLite-derived shader code retains its MIT notice in `LICENSE.FastNoiseLite.txt`. Harmony's MIT notice is retained in `LICENSE.Harmony.txt`; its runtime library is supplied by Pulsar. Game assemblies and stock shader source are read from the user's installation and are not redistributed in the package.


## 0.9.0 synthetic performance check

On the local NVIDIA GeForce RTX 5060, the hardware D3D11 fixture at 1920 x 1080 measured 0.841 ms for the ocean with an empty interaction history and 0.973 ms with four moving hull histories (11,796 live surface parcels and 1,121 spray parcels). Each number averages 64 GPU-timestamped draws and includes scene copy and target clears; this fixture prepares the field once per draw. This is approximately 0.132 ms added GPU time in that fixture, not an in-game frame-time claim, CPU sampling measurement, or worst-case benchmark. Reproduce after building with `bin\WaterVisuals.Tests.exe --hull-benchmark <GameBin> <ShadersDirectory> <PluginSourceDirectory>`; results are saved in `bin/hull-benchmark.txt` for this run.
