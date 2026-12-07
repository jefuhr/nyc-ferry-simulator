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


def test_arrival_window_chooses_best_current_only_from_feasible_day_and_minute():
	days = [
		{"date":"a", "lowest_level_m":-2., "currents":[(600, .01)]},
		{"date":"b", "lowest_level_m":-.3, "currents":[(360, .01), (600, .2), (700, .1)]},
		{"date":"c", "lowest_level_m":-.3, "currents":[(700, .1)]},
	]
	# The 360 arrival would require a pre-window departure; the shallow day is refused.
	result = prepare.choose_window(days, travel_minutes=180, minimum_level_m=-.7)
	assert (result["date"],result["minute"],result["arrival_minute"]) == ("b",520,700)
	with pytest.raises(ValueError,match="no feasible"):
		prepare.choose_window(days, travel_minutes=180, minimum_level_m=1.)


def test_corridor_minimum_uses_local_blend_and_every_knot():
	from ferrydata.operational_depth import DayLevels, Gauge
	import numpy as np
	gauges = [
		Gauge("north", 10., 0., list(range(0,86401,1800)), [1. if t!=43200 else -1. for t in range(0,86401,1800)]),
		Gauge("outer", -10., 0., list(range(0,86401,1800)), [.0 if t!=43200 else -.5 for t in range(0,86401,1800)]),
		Gauge("inner", -10., 10., list(range(0,86401,1800)), [.0 if t!=43200 else -.8 for t in range(0,86401,1800)]),
	]
	rule = dict(north_gauges=["north"], outer_gauge="outer", inner_gauge="inner",
		transition_axis_ne=[1.,0.], transition_south_m=-5., transition_north_m=5., inlet_ne_m=[-10.,0.])
	levels = DayLevels(gauges, (0.,86400.), rule)
	samples = np.array([[0.,5.,-3.],[-10.,10.,-3.], [10.,0.,-4.]])
	expected = min(levels.level(n,e,t)-bed-1.9 for n,e,bed in samples for t in (0.,43200.,86400.))
	assert prepare.corridor_minimum(levels,samples,1.9) == pytest.approx(expected)
	gauges[0].times = [0.,43200.,86400.]
	gauges[0].values = [1.,-1.,1.]
	with pytest.raises(ValueError, match="complete interpolated day"):
		prepare.corridor_minimum(levels,samples,1.9)


def test_rockaway_fixture_has_two_benchmark_cases_and_actual_north_berth():
	root = Path(__file__).parents[1]
	routes = json.loads((root/"routes.json").read_text())["routes"]
	route = next(r for r in routes if r["name"]=="rockaway")
	assert route["departure_stop"]=="23" and route["arrival_stop"]=="88"
	assert route["arrival_face"]["segment_ids"] == [603232866]
	assert route["corridor"]["zero_missing"] and route["corridor"]["minimum_day_under_keel_m"] >= .3
	assert route["corridor"]["minimum_contact_separation_m"] >= 15.
	assert [s["id"] for s in route["required_spans"]] == ["enc:0226041138B21C82","enc:022634B9590F1C82"]
	cases = [c for c in json.loads((root/"matrix.json").read_text())["scenarios"] if c["route"]=="rockaway"]
	assert len(cases)==2 and {c["traffic"] for c in cases}=={False,True}
	assert all(c["displays"] and c["render"]=="both" and c["duration"]==6000 for c in cases)


def test_route_contact_clearance_rejects_crossing_and_near_miss():
	contacts = [{"id": 1, "start_ne_m":[0.,-10.], "end_ne_m":[0.,10.]},
		{"id": 2, "start_ne_m":[30.,20.], "end_ne_m":[50.,20.]}]
	with pytest.raises(ValueError,match="contact 1"):
		prepare.contact_clearance([[-20.,0.],[20.,0.]],contacts)
	with pytest.raises(ValueError,match="contact 2"):
		prepare.contact_clearance([[30.,10.],[50.,10.]],contacts)
	assert prepare.contact_clearance([[30.,-10.],[50.,-10.]],contacts) == pytest.approx(30.)
