# Harbor sea exposure pack

Build after the harbor tile, environment depth, and runtime products have been built and verified. No raw download, forecast, or Unity dependency is needed.

From the repository root:

```sh
PYTHONPATH=data-pipeline uv run --project data-pipeline python -m ferrydata.sea build --harbor data/processed/harbor
PYTHONPATH=data-pipeline uv run --project data-pipeline python -m ferrydata.sea verify --harbor data/processed/harbor
```

The default output is `<harbor>/sea`. Both commands accept `--out` to use a separate directory, and `--boundary` to select a different estimated ocean boundary JSON (e.g. synthetic fixtures). Verification checks the binary hashes, digest, lattice and runtime link, and all recorded source hashes. See [the sea pack contract](../../../docs/contracts/harbor-sea-pack.md) for format details.

After explicit [operational-depth adoption](../harbor_landings/README.md#adoption-boundary), the harbor's `env/depth` and day packs pin the accepted candidate, but the original `harbor/tiles` must remain unchanged. Use the candidate **root**, not its `env/depth` folder, for both sea commands:

```sh
PYTHONPATH=data-pipeline uv run --project data-pipeline python -m ferrydata.sea build --harbor data/processed/harbor --depth-source data/processed/harbor-operational-candidate-a
PYTHONPATH=data-pipeline uv run --project data-pipeline python -m ferrydata.sea verify --harbor data/processed/harbor --depth-source data/processed/harbor-operational-candidate-a
```

The explicit root resolves only the per-tile datum JSONs pinned by the adopted depth manifest. Each selected JSON must match that exact pin, and its datum station, epoch, source and MLLW offset must match the original harbor index-pinned JSON. The sea manifest retains logical tile-relative source names and the selected JSON hashes; no machine-specific absolute paths or new schema fields are emitted. All other source records still resolve under the harbor root. The cap samples the verified **adopted environment grid**, never the original or candidate TIFF directly. Verification with a harbor recomputes each emitted cap from that grid and the verified datum conversion. Without an explicit root, mismatching candidate pins fail rather than silently falling back; the unfloored path and its bytes are unchanged.

All exposure, continuation and boundary choices are **estimates**, not observations or navigational information. The actual sea pack is built from the adopted enlarged harbor, not the older v0.5 snapshot.
