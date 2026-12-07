"""Mixed-edition exceptions must identify exactly the approved source pair and feature hashes."""
import hashlib
import json
from pathlib import Path

import pytest
from ferrydata import manifest
from ferrydata.buildings import build
from ferrydata.world3d.build import write_json


def feature_digest(row):
	feature = {"id":f"nyc:{row['doitt_id']}", "source":"nyc", "geometry":row["the_geom"],
		"properties":{k:v for k,v in row.items() if k not in ("the_geom","name","base_bbl","mappluto_bbl","bin")}}
	return hashlib.sha256(json.dumps(feature,sort_keys=True,separators=(",",":")).encode()).hexdigest()


@pytest.fixture
def mixed(tmp_path, monkeypatch):
	cache = tmp_path/"cache"
	cache.mkdir()
	old, new = "nyc_3_3_0003.json", "nyc_3_4_0001.json"
	row = {"doitt_id":"1306329", "heightroof":"12", "the_geom":{"type":"MultiPolygon","coordinates":[]}}
	changed = {**row,"heightroof":"13"}
	approved = {"source_id":"nyc:1306329", "old_file":old,"old_feature_sha256":feature_digest(row),
		"new_file":new,"new_feature_sha256":feature_digest(changed),"chosen_file":old,"reason":"Keep the previous edition at a tile seam."}
	conflicts = tmp_path/"conflicts.json"
	write_json(conflicts,{"schema":"harbor-building-edition-exceptions/1","entries":[approved]})
	monkeypatch.setattr(build,"MIXED_EDITION_MANIFEST",conflicts,raising=False)

	def write(rows_by_file):
		m = manifest.Manifest.load("buildings",directory=cache)
		for name, rows in rows_by_file.items():
			write_json(cache/name, rows)
			m.record(name,"https://fixture/"+name,manifest.sha256_file(cache/name),(cache/name).stat().st_size)
		m.save()
		write_json(cache/"inventory.json",{"schema":"harbor-building-raw-v1","active":[[3,3],[3,4]],
			"files":[{"file":name,"source":"nyc","rows":len(rows)} for name,rows in rows_by_file.items()]})
	return cache,old,new,row,changed,approved,write


def test_exact_two_source_hashes_choose_october_independent_of_order(mixed):
	cache,old,new,row,changed,approved,write = mixed
	write({new:[changed],old:[row]})
	features,inventory,_ = build.read_features(cache)
	assert len(features)==1 and features[0]["properties"]["heightroof"]=="12"
	assert inventory["mixed_edition_resolution"]["entries"]==[approved]


@pytest.mark.parametrize("side", ["old","new"])
def test_changed_feature_hash_is_refused_even_with_new_valid_raw_pin(mixed,side):
	cache,old,new,row,changed,_,write = mixed
	if side=="old":
		row={**row,"heightroof":"14"}
	else:
		changed={**changed,"heightroof":"15"}
	write({old:[row],new:[changed]})
	with pytest.raises(ValueError,match="conflicting duplicate building nyc:1306329"):
		build.read_features(cache)


def test_unlisted_conflict_still_fails(mixed):
	cache,old,new,row,changed,_,write = mixed
	write({old:[{**row,"doitt_id":"unlisted"}],new:[{**changed,"doitt_id":"unlisted"}]})
	with pytest.raises(ValueError,match="conflicting duplicate building nyc:unlisted"):
		build.read_features(cache)


def test_unapproved_pair_or_third_occurrence_is_refused(mixed):
	cache,old,new,row,changed,_,write = mixed
	for sources in ({old:[row],"nyc_2_4_0001.json":[changed]},
		{old:[row],new:[changed],"nyc_2_4_0001.json":[changed]}):
		write(sources)
		with pytest.raises(ValueError,match="conflicting duplicate building nyc:1306329"):
			build.read_features(cache)
