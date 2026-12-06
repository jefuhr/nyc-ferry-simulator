# Sea

`FerrySim.Unity.World.Sea` draws the waves the core computes (ADR 0006): a near-field displaced water mesh around the camera, fed each frame with the core sea's cosine components. It references the core, Sim, World, HarborWater, Cesium and Unity Mathematics. It never supplies depth, contacts or physics; `IWaterSurface` stays the still water.

## Pieces

- **`ISeaComponentSource` and `SeaComponentTable`.** Each frame the clipmap asks its source to fill a fixed table at an anchor (the clipmap centre): up to 32 cosines `A cos(kN (n - n0) + kE (e - e0) + phase)` with the phase at the anchor computed in doubles and wrapped to [0, 2π), each component's amplitude on a grid of up to 12 by 12 nodes (bilinear, clamped), and an epoch blend weight for components tagged `Older` or `Newer`. Components tagged `Steady` already carry any blend. The grid must reach `RequiredHalfSpan` (584 m) around the anchor.
- **`WindSeaComponentSource`** reads the core's `WindSea.SampleComponents` into the table. The core's wave vectors and phases are the same everywhere in an epoch and its amplitudes are bilinear on its sea lattice, so the grid is laid on that lattice (spacing 250 m, 7 nodes a side): the shader's bilinear read reproduces the core's amplitude field exactly. If the wind varied in space the wave vectors would differ between nodes; `WaveVectorMismatches` counts that.
- **`SeaShaderState`** packs the table, the still water, the coverage mask and the clip square into the shader's fixed-size global arrays and uploads them. `SeaSurfaceEvaluator` evaluates the same arrays on the CPU with the shader's operations in the same order: it is the mirror the tests hold to the reference sum of cosines and to the core.
- **`SeaClipmapLayout`** builds the mesh once: square rings of 1, 2, 4 and 8 m spacing out to 32, 96, 224 and 576 m, 40,689 vertices, each coarse cell along a ring boundary fanned from the fine midpoint so there are no T-junctions. Triangles wind clockwise seen from above. Vertex y is the ellipsoid's curvature drop below the frame's tangent plane.
- **`SeaClipmap`** (under a `CesiumGlobeAnchor`, below the `CesiumGeoreference`) follows the view camera. Its centre snaps to an 8 m world grid; on a snap the anchor moves to the new centre with its axes along the world grid's east and north (`WaterFrame.AlignedAtNorthEast`), so every vertex lands on world lattice points the mesh already had and nothing swims. The coverage mask, the still-water grid and the renderer's world frame are rebuilt on a snap; the table, still-water heights and uploads happen every frame. `UpdateSea(north, east)` is the per-frame entry point; `LateUpdate` calls it with the camera's position unless `FollowsCamera` is off.
- **`SeaWakeHook`** is where the wake renderer hands over its texture.
- **`FerrySimSea.hlsl`** holds the sea globals and maths for `World/Shaders/Water.shader`.

## Still water and coverage

The clipmap's still water is the same datum plus tide the 100 m patches draw: datum heights at the datum lattice's own nodes (so the bilinear read is the datum exactly), plus the run's tide from the same inverse-distance gauge weights (`HarborWaterService.GaugeWeights`) and gauge levels (`SampleGaugeLevels`) as the patches, at the source's render time. Sampled on 8 by 8 nodes every frame on the CPU; nothing allocates.

The clipmap draws only the 100 m common-lattice cells the harbor patches draw (`HarborWaterPatch.CoversCell`, a 16 by 16 mask uploaded on each snap), so water never appears where it did not before. The patches discard their fragments inside the clipmap's square (tested in the clipmap's own object space, so the two edges match to a millimetre); they never overlap, double-blend or z-fight with it. This is a shader clip by distance, not a stencil.

With no source, or a sea with no components (calm), the clipmap hides itself and turns the clip off: the patches then draw exactly as before.

## Shader

`FerrySim/Water` evaluates in shared world coordinates, not object space. Each renderer passes how its object x/z map to world east/north (`_WaterOriginHi`, `_WaterOriginLo`, `_WaterAxes`, set by `WaterRendererFrame` with a property block); patches fit theirs over their baked nodes, the clipmap computes its own on each snap. The origin is split into a multiple of 64 m (exact in a float) and a remainder, and the shader subtracts the sea anchor split the same way, so the offsets it computes stay exact anywhere in the harbor. Ripples use the same world coordinates, so they continue across patch edges and the clipmap edge.

- **Displacement** is vertical only (horizontal Gerstner motion would break the match with the core): still water plus the sum of cosines, faded to zero between 400 m and 560 m Chebyshev distance from the clipmap centre, so the edge sits on the still water and the far patches stay flat with shaded ripples only.
- **Level of detail.** A mesh cannot draw a wave shorter than a few vertex spacings, so each component fades out where its wavelength drops below three times the local spacing (`SeaFilterSpacing`, never finer than the ring's real spacing, and continuous so nothing steps at a ring edge) and is gone at two. The core's 3 m shortest chop is drawn at full height within 16 m of the mesh centre and not beyond 24 m; its 15 m waves to 128 m and none beyond 208 m; its 55 m waves and the swell across the whole near field. The ripple normal map carries the short chop's look farther out. The function itself matches the core to well within 2 cm everywhere in the near field (tests); what the mesh draws of short chop farther out is filtered on purpose to avoid aliasing.
- **Normals** add the components' analytic slope to the ripple normals, per vertex.
- **Foam** comes from crest steepness (the sum of A k cos at the vertex, `_FoamCrestStart` to `_FoamCrestEnd`), a shoreline term from the existing depth-tint thickness scaled by the local wave amplitude, and the wake texture's foam. All are zero with no sea.
- **Time.** `_WaterFlags.x` selects `_FerrySimTime`, simulation render time, set by the clipmap from its source and by each harbor patch from its runner's `RenderTime`; the water stops when the simulation is paused. The slice water (`WaterSurface`) keeps the defaults (flags zero, identity axes) and still animates with engine time, exactly as before.

## Wake hook

`SeaWakeHook.Set(texture, southNorth, westEast, sizeNorth, sizeEast)` gives the water a texture with wake height in metres in red and foam (0..1) in green over a world-fixed rectangle (u east, v north). The clipmap uploads `_FerrySimWakeTexture` and `_FerrySimWakeRect` = (west edge east − anchor east, south edge north − anchor north, 1 / width, 1 / height) each frame. The height adds to the displacement and the foam to the colour, both faded like the waves. With no wake set the rectangle is zero and the shader never samples the texture. `SeaWakeHook.Clear()` removes it.

## Verification

- EditMode `SeaSurfaceEvaluatorTests`: the mirror equals the table's reference sum of cosines within 1 mm; it stays within 2 cm of a synthetic two-epoch sea (spatial amplitude, the epoch blend) and of the core `WindSea` with fetch, exposure and depth varying at every lattice node; phases are moved to the anchor in doubles; the fade is zero at the edge; the level-of-detail filter.
- EditMode `SeaClipmapLayoutTests`: ring vertex counts, clockwise winding, a crack-free tiling of the square, snapping, and object space equal to world north/east across a snap 20 km from the origin.
- PlayMode `SeaClipmapPlayModeTests`: clipmap vertices on the still water within 2 cm through a `HarborOriginShift`, patch and clipmap world coordinates equal at common points, calm behaviour, and zero `GC.Alloc` over 300 frames of clipmap updates, source fills and uploads.
- PlayMode `SeaScreenshotTests` (needs graphics): `artifacts/unity/sea-calm.png`, `sea-windy.png`, `sea-patch-seam.png` and `sea-performance.json`.
