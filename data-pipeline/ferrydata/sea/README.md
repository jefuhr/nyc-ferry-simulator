# Harbor sea exposure pack

Build after the harbor tile, environment depth, and runtime products have been built and verified. No raw download, forecast, or Unity dependency is needed.

From the repository root:

```sh
PYTHONPATH=data-pipeline uv run --project data-pipeline python -m ferrydata.sea build --harbor data/processed/harbor
PYTHONPATH=data-pipeline uv run --project data-pipeline python -m ferrydata.sea verify --harbor data/processed/harbor
```

The default output is `<harbor>/sea`. Both commands accept `--out` to use a separate directory, and `--boundary` to select a different estimated ocean boundary JSON (e.g. synthetic fixtures). Verification checks the binary hashes, digest, lattice and runtime link, and all recorded source hashes. See [the sea pack contract](../../../docs/contracts/harbor-sea-pack.md) for format details.

All exposure, continuation and boundary choices are **estimates**, not observations or navigational information. The actual sea pack is built from the adopted enlarged harbor, not the older v0.5 snapshot.
