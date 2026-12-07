import importlib.util
import json
from pathlib import Path
from types import SimpleNamespace

import pytest

SPEC = importlib.util.spec_from_file_location("prepare", Path(__file__).parents[1] / "prepare.py")
prepare = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(prepare)


def test_adopted_candidate_digest_is_verified_not_hardcoded(tmp_path, monkeypatch):
	candidate = tmp_path/"candidate"
	candidate.mkdir()
	(candidate/"candidate.json").write_text(json.dumps({"method":"operational-ais","depth_digest":"a"*64}))
	monkeypatch.setattr(prepare,"load_depth",lambda _: SimpleNamespace(digest="a"*64))
	prepare.verify_candidate(SimpleNamespace(digest="a"*64),candidate)
	with pytest.raises(ValueError,match="adopted depth"):
		prepare.verify_candidate(SimpleNamespace(digest="b"*64),candidate)


def test_refresh_pins_preserves_reviewed_geometry_times_and_limits():
	reviewed = {"routes":[{"name":"astoria","points":[[1,2],[3,4]],"date":"old","minute":513,
		"estimated_force_limit_n":99,"waypoint_provenance":{"depth_digest":"old","bends":"reviewed"}},
		{"name":"astoria-busy","points":[[1,2],[3,4]],"date":"busy","minute":1015,
		"estimated_force_limit_n":99,"waypoint_provenance":{"depth_digest":"old","bends":"reviewed"}}]}
	generated = {"routes":[{"name":"astoria","points":[[1,2],[3,4]],
		"waypoint_provenance":{"depth_digest":"new","bridges_file_sha256":"bridge","contacts_sha256":"contacts","runtime_digest":"runtime"}}]}
	result = prepare.refresh_pins(reviewed, generated)
	for before,after in zip(reviewed["routes"],result["routes"]):
		assert {k:v for k,v in before.items() if k!="waypoint_provenance"} == {k:v for k,v in after.items() if k!="waypoint_provenance"}
		assert after["waypoint_provenance"] == {"depth_digest":"new","bridges_file_sha256":"bridge","contacts_sha256":"contacts","runtime_digest":"runtime","bends":"reviewed"}
	assert reviewed["routes"][0]["waypoint_provenance"]["depth_digest"]=="old"
	generated["routes"][0]["points"][1]=[9,9]
	with pytest.raises(ValueError,match="waypoints differ"):
		prepare.refresh_pins(reviewed, generated)
