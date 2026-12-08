"""Independent fixtures for fetch, open edges, active nodes, depth datum and byte integrity."""
import json
import time

import numpy as np
import pytest
from shapely.geometry import box, mapping
from shapely.ops import unary_union

from ferrydata import geodesy
from ferrydata.environment import pack as env_pack
from ferrydata.harbor_runtime import pack as runtime_pack
from ferrydata.sea.build import build
from ferrydata.sea.pack import verify


def write(path, value):
	path.parent.mkdir(parents=True, exist_ok=True)
	runtime_pack.write_json(path, value)


def fixture(tmp_path, tiles=((0, 0),), polygons=(), ocean=(), inactive=(), bed=None):
	"""Real pack framing and lattice fields, tiny synthetic bed grids; no raw cache."""
	root = tmp_path / 'harbor'
	entries = []
	for i, j in (*tiles, *inactive):
		tile = f'tile_{i}_{j}'
		bounds = [i*4000, j*4000, (i+1)*4000, (j+1)*4000]
		entry = dict(id=tile, i=i, j=j, active=(i,j) in tiles, bounds_local_m=bounds, outputs=[])
		entries.append(entry)
		if not entry['active']:
			continue
		folder = root / 'tiles' / tile
		grown = box(*bounds).buffer(250, cap_style='square', join_style='mitre')
		features = [dict(type='Feature', geometry=mapping(p), local_coordinates=mapping(p)['coordinates'], properties={})
			for p in polygons if p.intersects(grown)]
		write(folder/'land_areas.geojson', dict(type='FeatureCollection',features=features))
		write(folder/'depth_merged_navd88.json', dict(mllw_zero_navd88_m=-1.25))
		entry['outputs'] = [dict(file=p.relative_to(root).as_posix(), sha256=runtime_pack.sha(p)) for p in sorted(folder.iterdir())]
	write(root/'index.json',dict(schema='harbor-tiles-v1', origin_latlon=[40.7,-74.015],tile_size_m=4000,margin_m=250,tiles=entries))
	domain = unary_union([box(*e['bounds_local_m']) for e in entries if e['active']])
	n0,e0,n1,e1=domain.bounds
	rows,cols=int((n1-n0)/250)+1,int((e1-e0)/250)+1
	mask=np.zeros((rows-1,cols-1),dtype=np.uint8)
	depth=root/'env/depth'; depth.mkdir(parents=True)
	grids=[]
	for entry in entries:
		if not entry['active']:
			continue
		a,b,c,d=entry['bounds_local_m']
		mask[int((a-n0)/250):int((c-n0)/250),int((b-e0)/250):int((d-e0)/250)]=1
		name=entry['id']+'.f32'
		# Bed slope in NAVD88, so 7.5 m at north=1000, 6.5 m at north=2000 after MLLW conversion.
		values=np.broadcast_to((-9.75 + (a+np.arange(17)*250)*.001)[:,None],(17,17)) if bed is None else np.full((17,17),bed)
		(depth/name).write_bytes(values.astype('<f4').tobytes())
		grids.append(dict(id=entry['id'],file=name,origin_north_m=a,origin_east_m=b,cell_m=250,rows=17,cols=17,
			nodata='NaN',sha256=runtime_pack.sha(depth/name)))
	write(depth/'manifest.json',dict(format='ferrysim-env-depth/1',region='harbor',datum='NAVD88',
		value='bed elevation, metres, positive up (water is negative)',grids=grids,outside_depth_m=20.,sources=[]))
	env_pack.write_digest(depth,env_pack.depth_digest(depth))
	runtime=root/'runtime'
	write(runtime/'geoid.json',dict(format='ferrysim-harbor-geoid/1',origin_north_m=n0,origin_east_m=e0,cell_m=250,
		rows=rows,cols=cols,values_file='geoid.f64',values_type='little-endian float64',
		layout='row-major south-to-north; columns west-to-east',mask_file='geoid_cells.u8',mask_shape=list(mask.shape)))
	(runtime/'geoid.f64').write_bytes(np.zeros((rows,cols),dtype='<f8').tobytes())
	(runtime/'geoid_cells.u8').write_bytes(mask.tobytes())
	for name,value in [('aids.json',dict(aids=[])),('bridges.json',dict(bridges=[])),('contacts.json',[]),
		('landings.json',dict(stops=[],barges=[])),('footprints.json',dict(coverage_ne_m=mapping(domain),footprints=[]))]:
		write(runtime/name,value)
	write(runtime/'manifest.json',dict(format=runtime_pack.FORMAT,origin_latlon=[40.7,-74.015],
		coordinate_frame='NED horizontal metres; north,east; heights NAVD88 unless explicitly stated',
		files={name:runtime_pack.sha(runtime/name) for name in runtime_pack.FILES},sources=[],
		environment_depth_digest=env_pack.read_digest(depth),counts=dict(stops=0,berths=0,barges=0,aids=0,bridges=0,spans=0,footprints=0)))
	(runtime/'DIGEST').write_text(runtime_pack.digest(runtime)+'\n')
	segments=[]
	for k,(start,end) in enumerate(ocean):
		segments.append(dict(name=str(k),latlon=[list(map(float,geodesy.from_local(*p))) for p in (start,end)]))
	boundary=tmp_path/'boundary.json'
	write(boundary,dict(note='Synthetic estimate',ocean_segments=segments))
	return root,boundary


ALL_EDGES=(((0,0),(0,4000)),((0,4000),(4000,4000)),((4000,4000),(4000,0)),((4000,0),(0,0)))


def products(root):
	p=root/'sea'; m=json.loads((p/'manifest.json').read_text())
	shape=(m['rows'],m['cols'])
	fetch=np.fromfile(p/'fetch.bin',dtype='<u2').reshape(*shape,16)
	exposure=np.fromfile(p/'exposure.bin',dtype=[('value','<f4'),('sectors','<u2')]).reshape(shape)
	depth=np.fromfile(p/'depth_cap.bin',dtype='<f4').reshape(shape)
	return fetch,exposure,depth


def test_island_first_hit_and_depth(tmp_path):
	root,boundary=fixture(tmp_path,polygons=[box(1000,1875,1250,2125)],ocean=ALL_EDGES)
	build(root,boundary=boundary)
	fetch,exposure,depth=products(root)
	node=fetch[8,8] # north 2000, east 2000: 750 m north of island
	assert node[8]==750
	assert np.all(np.delete(node,8)==40000)
	assert exposure[8,8]['sectors']==0xffff ^ (1<<8)
	assert depth[8,8]==pytest.approx(6.5)
	assert (fetch[4,8]==65535).all() # node exactly on land edge
	assert exposure[4,8]['value']==-1
	assert exposure[4,8]['sectors']==0
	assert depth[4,8]==-1


def test_closed_basin(tmp_path):
	ring=box(0,0,4000,4000).difference(box(500,500,3500,3500))
	root,boundary=fixture(tmp_path,polygons=[ring],ocean=ALL_EDGES)
	build(root,boundary=boundary)
	fetch,exposure,_=products(root)
	wet=fetch[...,0]!=65535
	assert wet.any()
	assert np.all(fetch[wet]<40000)
	assert np.all(exposure[wet]['value']==0)
	assert np.all(exposure[wet]['sectors']==0)


def test_boundary_classification_and_weighting(tmp_path):
	root,boundary=fixture(tmp_path,ocean=ALL_EDGES[:1])
	build(root,boundary=boundary)
	fetch,exposure,_=products(root)
	assert fetch[8,8,8]==40000 # south exposed
	assert fetch[8,8,0]==7000 # 2 km to north boundary, then 5 km continuation
	assert exposure[8,8]['sectors'] & (1<<8)
	assert not exposure[8,8]['sectors'] & 1
	# Check a due-south vs due-north ray from a point exactly on the south boundary.
	assert fetch[0,8,8]==40000
	assert fetch[0,8,0]==9000
	assert 0 < exposure[8,8]['value'] < 1
	# Exact weighted share of exposed sectors, not merely a count.
	weights=[1,1,1,1,2,3,4,3,2,1,1,1,1,1,1,1]
	bits=int(exposure[8,8]['sectors'])
	assert exposure[8,8]['value']==pytest.approx(sum(w for i,w in enumerate(weights) if bits & (1<<i))/sum(weights))


def test_mask_hole_no_data_and_first_exit_not_later_land(tmp_path):
	root,boundary=fixture(tmp_path,tiles=((0,0),(0,2),(1,0)),inactive=((0,1),),
		polygons=[box(1500,8500,2500,9000)])
	build(root,boundary=boundary)
	fetch,exposure,depth=products(root)
	assert np.all(fetch[8,24]==65535) # inactive gap
	assert exposure[8,24]['value']==-1 and depth[8,24]==-1
	assert fetch[8,8,4]==7000 # first exit at e=4000, not the island across the gap
	assert fetch[8,16,4]==5000 # shared node is active; immediately leaves toward east


def test_determinism_integrity_and_inputs(tmp_path):
	root,boundary=fixture(tmp_path,ocean=ALL_EDGES)
	one=tmp_path/'one'; two=tmp_path/'two'
	build(root,one,boundary=boundary); build(root,two,boundary=boundary)
	assert {p.name:p.read_bytes() for p in one.iterdir()}=={p.name:p.read_bytes() for p in two.iterdir()}
	assert verify(one,root,boundary=boundary)['runtime_digest']==(root/'runtime/DIGEST').read_text().strip()
	for path in sorted(one.iterdir()):
		body=path.read_bytes()
		b=bytearray(body); b[len(b)//2]^=1; path.write_bytes(b)
		with pytest.raises(ValueError,match=path.name):
			verify(one,root,boundary=boundary)
		path.write_bytes(body)
	p=root/'tiles/tile_0_0/land_areas.geojson'; p.write_bytes(p.read_bytes()+b' ')
	with pytest.raises(ValueError,match='land_areas.geojson'):
		verify(one,root,boundary=boundary)


def test_non_square_index(tmp_path):
	# Realistic node × polygon interaction count: 3000 small synthetic coastal
	# polygons, clustered along the north and west sides, with a large open basin.
	rng=np.random.default_rng(11)
	centres=np.vstack((rng.uniform([-20000,-8000],[16000,-3000],size=(1500,2)),
		rng.uniform([10000,-3000],[16000,20000],size=(1500,2))))
	polygons=[box(n-40,e-40,n+40,e+40) for n,e in centres]
	root,boundary=fixture(tmp_path,tiles=tuple((i,j) for i in range(-5,4) for j in range(-2,5)),polygons=polygons)
	start=time.perf_counter()
	m=build(root,boundary=boundary)
	print(f"sea fixture build: 145 x 113 nodes, 3000 polygons, {time.perf_counter()-start:.3f} s")
	assert (m['rows'],m['cols'])==(145,113)
	assert m['origin_north_m']==-20000 and m['origin_east_m']==-8000
	assert verify(root/'sea',root,boundary=boundary)==m


def test_corner_tangent_and_inward_rays_are_not_ocean_exits(tmp_path):
	# Only southern boundary is an ocean edge. At the SW corner, due west
	# leaves through the sheltered west edge; outgoing southwest crosses south,
	# while northwest is inward relative to south and must not get ocean fetch.
	root,boundary=fixture(tmp_path,ocean=ALL_EDGES[:1])
	build(root,boundary=boundary)
	fetch,exposure,_=products(root)
	assert fetch[0,0,12]==5000
	assert fetch[0,0,14]==5000
	assert fetch[0,0,10]==40000
	assert (int(exposure[0,0]['sectors']) & ((1<<12)|(1<<14)))==0

@pytest.mark.parametrize('bed,expected',[(np.nan,-1.),(-1.,0.)])
def test_unknown_or_dry_depth_does_not_invent_water_column(tmp_path,bed,expected):
	root,boundary=fixture(tmp_path,bed=bed)
	build(root,boundary=boundary)
	fetch,exposure,depth=products(root)
	assert (depth==expected).all()
	assert (fetch!=65535).all()
	assert (exposure['value']==0).all()


def adopted_fixture(tmp_path):
	root, boundary = fixture(tmp_path, bed=-10.)
	candidate = tmp_path/"candidate"
	name = "tiles/tile_0_0/depth_merged_navd88.json"
	# The adoption procedure retains the original tile index/JSON, but the depth
	# manifest now pins the candidate JSON and the adopted sampled grid.
	write(candidate/name, dict(mllw_zero_navd88_m=-1.25, operational_ais={"method":"fixture"}))
	depth = root/"env/depth"
	meta = runtime_pack.read_json(depth/"manifest.json")
	grid = meta["grids"][0]
	values = np.fromfile(depth/grid["file"], dtype="<f4").reshape(17,17)
	values[8,8] = -12.
	(depth/grid["file"]).write_bytes(values.tobytes())
	grid["sha256"] = runtime_pack.sha(depth/grid["file"])
	meta["sources"] = [dict(name=name, sha256=runtime_pack.sha(candidate/name))]
	write(depth/"manifest.json", meta)
	env_pack.write_digest(depth, env_pack.depth_digest(depth))
	m = runtime_pack.read_json(root/"runtime/manifest.json")
	m["environment_depth_digest"] = env_pack.read_digest(depth)
	write(root/"runtime/manifest.json", m)
	(root/"runtime/DIGEST").write_text(runtime_pack.digest(root/"runtime")+"\n")
	return root, candidate, boundary, name


def test_adopted_depth_requires_pinned_candidate_metadata(tmp_path):
	root, candidate, boundary, name = adopted_fixture(tmp_path)
	with pytest.raises(ValueError, match="depth source datum hash mismatch"):
		build(root,boundary=boundary)
	build(root,boundary=boundary,depth_source=candidate)
	fetch, exposure, depth = products(root)
	assert depth[8,8] == pytest.approx(10.75)
	assert depth[7,8] == pytest.approx(8.75)
	m = verify(root/"sea",root,boundary=boundary,depth_source=candidate)
	assert next(s["sha256"] for s in m["sources"] if s["file"]==name) == runtime_pack.sha(candidate/name)
	with pytest.raises(ValueError, match="depth source datum hash mismatch|source hash mismatch"):
		verify(root/"sea",root,boundary=boundary)
	(candidate/name).write_bytes((candidate/name).read_bytes()+b" ")
	with pytest.raises(ValueError, match="datum hash mismatch"):
		build(root,boundary=boundary,depth_source=candidate)
	with pytest.raises(ValueError, match="datum hash mismatch"):
		verify(root/"sea",root,boundary=boundary,depth_source=candidate)


def test_adopted_datum_cannot_change_vertical_conversion(tmp_path):
	root, candidate, boundary, name = adopted_fixture(tmp_path)
	write(candidate/name, dict(mllw_zero_navd88_m=-2.25))
	depth = root/"env/depth"
	meta=runtime_pack.read_json(depth/"manifest.json")
	meta["sources"][0]["sha256"]=runtime_pack.sha(candidate/name)
	write(depth/"manifest.json",meta)
	env_pack.write_digest(depth,env_pack.depth_digest(depth))
	m=runtime_pack.read_json(root/"runtime/manifest.json")
	m["environment_depth_digest"]=env_pack.read_digest(depth)
	write(root/"runtime/manifest.json",m)
	(root/"runtime/DIGEST").write_text(runtime_pack.digest(root/"runtime")+"\n")
	with pytest.raises(ValueError,match="datum conversion"):
		build(root,boundary=boundary,depth_source=candidate)


def test_verify_rejects_rehashed_depth_cap_not_from_named_set(tmp_path):
	root,candidate,boundary,_=adopted_fixture(tmp_path)
	build(root,boundary=boundary,depth_source=candidate)
	out=root/"sea"
	values=np.fromfile(out/"depth_cap.bin",dtype="<f4")
	values[8*17+8] = 99.
	(out/"depth_cap.bin").write_bytes(values.tobytes())
	m=runtime_pack.read_json(out/"manifest.json")
	m["files"]["depth_cap.bin"]=runtime_pack.sha(out/"depth_cap.bin")
	write(out/"manifest.json",m)
	(out/"DIGEST").write_text(runtime_pack.digest(out,("manifest.json","fetch.bin","exposure.bin","depth_cap.bin"))+"\n")
	with pytest.raises(ValueError,match="depth_cap.bin:.*verified depth"):
		verify(out,root,boundary=boundary,depth_source=candidate)
