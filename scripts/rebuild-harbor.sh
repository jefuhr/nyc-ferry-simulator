#!/usr/bin/env bash
# Offline harbor rebuild. Never enclose this script in heavy.lock: tiles lock per worker.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
OUT="$ROOT/data/processed/harbor/runtime"
DEPTH_SOURCE=""
usage() { echo 'usage: scripts/rebuild-harbor.sh [--out runtime-directory] [--depth-source adopted-candidate-root]' >&2; exit 2; }
while [[ $# -gt 0 ]]; do
	case "$1" in
		--out) [[ $# -ge 2 ]] || usage; OUT="$2"; shift 2 ;;
		--depth-source) [[ $# -ge 2 && -n "$2" ]] || usage; DEPTH_SOURCE="$2"; shift 2 ;;
		*) usage ;;
	esac
done
case "$OUT" in /*) ;; *) OUT="$ROOT/$OUT" ;; esac
if [[ -n "${FERRYDATA_PYTHON:-}" ]]; then
	PYTHON=("$FERRYDATA_PYTHON")
else
	# Use the existing locked environment without installing or fetching anything.
	PYTHON=(uv run --cache-dir "$ROOT/.cache/uv" --no-sync --project "$ROOT/data-pipeline" python)
fi
export PYTHONPATH="$ROOT/data-pipeline${PYTHONPATH:+:$PYTHONPATH}"
export PYTHONDONTWRITEBYTECODE=1
HARBOR="$ROOT/data/processed/harbor"
LOCK="$HOME/FerrySim-cache/heavy.lock"
"${PYTHON[@]}" -m ferrydata build --harbor
"${PYTHON[@]}" -m ferrydata export-unity --harbor
lockf -k "$LOCK" "${PYTHON[@]}" -m ferrydata.world3d refresh --harbor "$HARBOR"
lockf -k "$LOCK" "${PYTHON[@]}" -m ferrydata.harbor_runtime build --harbor "$HARBOR" --out "$OUT"
"${PYTHON[@]}" -m ferrydata.harbor_runtime verify --harbor "$HARBOR" --out "$OUT"
# A separate runtime candidate remains runtime-only: the sea builder consumes
# HARBOR/runtime, so publishing sea against a different runtime would be stale.
if [[ "$OUT" == "$HARBOR/runtime" ]]; then
	SEA_ARGS=(--harbor "$HARBOR" --out "$HARBOR/sea")
	if [[ -n "$DEPTH_SOURCE" ]]; then
		SEA_ARGS+=(--depth-source "$DEPTH_SOURCE")
	else
		# Adopted depth pins point at candidate tile bytes, not the original
		# harbor index. Require an explicit root rather than guessing where
		# those exact inputs live; the sea verifier checks the actual pins.
		"${PYTHON[@]}" -c '
import json, sys
from pathlib import Path
harbor = Path(sys.argv[1])
index = json.loads((harbor / "index.json").read_text())
depth = json.loads((harbor / "env/depth/manifest.json").read_text())
original = {p["file"]: p["sha256"] for tile in index["tiles"] if tile["active"] for p in tile["outputs"]}
for pin in depth["sources"]:
    name = pin["name"]
    if name.startswith("tiles/") and original.get(name) != pin["sha256"]:
        print(f"Depth source pin differs from original harbor: {name}; supply --depth-source <adopted-candidate-root>.", file=sys.stderr)
        sys.exit(2)
' "$HARBOR"
	fi
	lockf -k "$LOCK" "${PYTHON[@]}" -m ferrydata.sea build "${SEA_ARGS[@]}"
	"${PYTHON[@]}" -m ferrydata.sea verify "${SEA_ARGS[@]}"
	printf 'SEA DIGEST %s\n' "$(cat "$HARBOR/sea/DIGEST")"
fi
printf 'DIGEST %s\n' "$(cat "$OUT/DIGEST")"
