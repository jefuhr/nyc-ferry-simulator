"""Regenerate the independent C# reader fixture from the pipeline test geometry.

Run from repo root:
  UV_OFFLINE=1 uv run --project data-pipeline --locked python core/dotnet/FerrySim.Core.Tests/Sea/make_fixture.py
"""
from pathlib import Path
import os
import subprocess
import sys
import tempfile

from shapely.geometry import box

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "data-pipeline"))
sys.path.insert(0, str(ROOT / "data-pipeline/tests"))
from test_sea_pack import ALL_EDGES, fixture

with tempfile.TemporaryDirectory() as temporary:
	harbor, boundary = fixture(Path(temporary), polygons=[box(1000, 1875, 1250, 2125)], ocean=ALL_EDGES)
	out = Path(__file__).with_name("PythonFixture")
	subprocess.run([sys.executable, "-m", "ferrydata.sea", "build", "--harbor", str(harbor),
		"--boundary", str(boundary), "--out", str(out)], check=True,
		env={**os.environ, "PYTHONPATH": str(ROOT / "data-pipeline")})
