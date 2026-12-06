# Harbor sea pack — ferrysim-harbor-sea/1

Offline, estimated wind fetch, ocean exposure and a depth cap for the harbor's sea surface (ADR 0006). Not for navigation. The runtime and environment schemas are unchanged.

## Coordinate frame and indexing

The pack at `data/processed/harbor/sea/` belongs to exactly one harbor runtime pack and uses its geoid lattice, including its active-cell mask. The runtime's `geoid_cells.u8` is **not** duplicated. Match the runtime's digest, origin, spacing and shape before using the sea. A node is active if at least one of its incident cells is active; nodes on ENC land (including polygon boundaries) are no-data even if active. A consumer must not interpolate across an inactive cell or treat no-data as a numeric measurement; absent depth cannot justify a positive depth-limited height.

All positions are on the world horizontal NED plane through WGS84 (40.7000°, −74.0150°), in north/east metres. The row index increases northward, the column index eastward. For `r,c`, the world position is `(origin_north_m + r * cell_m, origin_east_m + c * cell_m)`; the linear node index is `k = r * cols + c`. Cell size is 250 m. No padding, headers or trailing bytes occur in binary files.

| File | Layout and byte offset | Valid values | No-data |
|---|---|---|---|
| `fetch.bin` | Little-endian uint16, metres, node-major then sector; offset `2*(16*k+s)` | 0–40000, nearest integer metre (ties to even) | All 16 values = 65535 |
| `exposure.bin` | Packed 6-byte record per node: little-endian IEEE 754 float32 share at offset `6*k`, little-endian uint16 sector mask at `6*k+4` | Share in [0,1], mask bit `s` set iff sector `s` is ocean-exposed | Share = -1.0, mask = 0 |
| `depth_cap.bin` | Little-endian IEEE 754 float32 metres at offset `4*k` | Nonnegative depth below MLLW | -1.0 |

The three byte lengths are respectively `32*rows*cols`, `6*rows*cols`, and `4*rows*cols`. For inactive or land nodes, all three fields are no-data. A water node with unknown bed may still have valid fetch/exposure, but its depth alone is no-data. A known bed at or above MLLW has a valid depth of zero (not no-data). All stored floating-point values are finite.

## Computation

- Land comes from the indexed active tiles' `land_areas.geojson` polygon `local_coordinates`. N/E axes match the runtime, no flat lat/lon projection. Holes remain open. Grown tile polygons can overlap; the closest hit is independent of duplicate pieces. The spatial index finds the intersecting polygons, and exact ray/polygon intersections determine the nearest hit.
- Sixteen rays point **toward the wind's source**: sector 0 points north, sector 4 east, sector 8 south, sector 12 west; centres are clockwise every 22.5°. Cap at 40 km. The ray is clipped to the first contiguous interval of the union of indexed active tile squares: even if the ray later re-enters coverage, that would be beyond the first unmodelled gap. A land hit at or before the exit wins. No-data nodes have no rays.
- `ocean_boundary.json` beside the module declares the estimated Atlantic boundary segments as WGS84 `[latitude, longitude]` endpoint pairs, oriented with the covered side on the right in N/E coordinates. They approximate the southern opening seaward of the Sandy Hook–Rockaway Point divide and the eastern opening south of the Rockaway peninsula. Project endpoints to the N/E plane; an outward exit within 0.5 m of a segment counts as open ocean (tangent or inward rays at corners do not cross that edge). This tolerance only absorbs boundary coordinate rounding. Other exits, including inactive gaps and exits north, west or into Long Island Sound, get an **estimated 5000 m beyond the exit**, limited by the 40 km cap, not ocean exposure. Five kilometres is slightly more than one tile width: a finite allowance for unmodelled continuation, not an observed channel length. If a ray reaches the cap without exiting or hitting land, it is capped but not ocean-exposed.
- An ocean exit has fetch 40000 and sets its sector bit. A hit within the cap is not exposed. Ocean exposure is the sum of weights of exposed sectors divided by the sum of all weights (25): `[1,1,1,1,2,3,4,3,2,1,1,1,1,1,1,1]`. The emphasis around southeast is an estimate for Atlantic swell reaching the harbor, not a measured directional spectrum.
- Depth is the adopted environment depth set's NAVD88 bed sampled with its strict bilinear/first-grid semantics, converted to MLLW by `max(0, tile_mllw_zero_navd88_m - bed_navd88_m)`. Use the same tile owner as the harbor depth builder (half-open square; if its owner is not active, first active closed square in row/column order). The offset comes from the tile's pinned `depth_merged_navd88.json`; the current harbor uses The Battery datum as a disclosed spatial approximation, not a VDatum surface. Unknown bed remains no-data; the depth set's outside-depth fallback is never used.

## Manifest and integrity

`manifest.json` is UTF-8 compact, sorted-key JSON with LF, as for the runtime/chart packs. Its required fields are:

- `format`: `ferrysim-harbor-sea/1`; `schema_version`: 1; `region`: `harbor`; `notice`: `Estimated sea exposure; not for navigation`.
- `origin_latlon`, `coordinate_frame`: identical to runtime manifest. `origin_north_m`, `origin_east_m`, `cell_m`, `rows`, `cols`: identical to runtime `geoid.json`. `layout`: `row-major south-to-north; columns west-to-east`.
- `sector_count`: 16; `sector_order`: `clockwise from north, 22.5 degree sector centres`; `fetch_cap_m`: 40000; `continuation_m`: 5000; `exposure_weights`: the sixteen integers listed above.
- `fetch_type`: `little-endian uint16 metres`; `fetch_nodata`: 65535; `exposure_type`: `little-endian float32 share followed by uint16 sector mask`; `exposure_nodata`: -1; `depth_cap_type`: `little-endian float32 metres`; `depth_cap_nodata`: -1; `depth_datum`: `MLLW`.
- `runtime_digest`: the runtime pack's DIGEST (64 lowercase hex, without LF); `environment_depth_digest`: the runtime-linked depth set's DIGEST; `boundary_sha256`: SHA-256 of the exact boundary JSON bytes.
- `sources`: array of objects `{"file":"harbor-relative/path","sha256":"..."}`, sorted lexically by file. Pins the harbor index, used land and datum records, the runtime manifest, geoid metadata/cell mask and DIGEST, environment depth manifest, DIGEST and every grid read. `files`: mapping exactly the three binary filenames to the SHA-256 of their raw bytes.

The directory contains precisely the manifest, three binaries and `DIGEST`. The digest convention is the chart/runtime's **manifest-first** framing, ordered exactly:

```text
manifest.json NUL <raw bytes> NUL
fetch.bin     NUL <raw bytes> NUL
exposure.bin  NUL <raw bytes> NUL
depth_cap.bin NUL <raw bytes> NUL
```

Spaces/newlines shown for readability are not included in the framing: filename UTF-8 bytes, one NUL byte, file bytes, one NUL byte, repeated in order. `DIGEST` is lowercase SHA-256 hex followed by a single LF. Verify inventory, per-file hashes and aggregate digest before interpreting binary payloads. A binary hash mismatch identifies the file; an otherwise valid but mismatching combined digest identifies `manifest.json` or `DIGEST` (neither has a separate trusted checksum in the pack). Validate exact lengths, no-data consistency, bounds and mask/exposure agreement. The offline verifier can additionally check input hashes and the exact runtime linkage.

There are no timestamps or nondeterministic order-dependent reductions in the pack. Identical inputs produce byte-identical outputs.
