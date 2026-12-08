"""Raw-byte sea pack framing and content checks; the runtime owns the active-cell mask."""
from pathlib import Path
import re

import numpy as np

from ferrydata.harbor_runtime import pack as runtime_pack

FORMAT = 'ferrysim-harbor-sea/1'
ORIGIN = [40.7,-74.015]
FRAME = 'NED horizontal metres; north,east; heights NAVD88 unless explicitly stated'
FILES = ('fetch.bin', 'exposure.bin', 'depth_cap.bin')
CAP_M = 40000
CONTINUATION_M = 5000
SECTOR_COUNT = 16
WEIGHTS = [1,1,1,1,2,3,4,3,2,1,1,1,1,1,1,1]
FETCH_NODATA = 65535
FLOAT_NODATA = -1.
EXPOSURE_DTYPE = np.dtype([('value','<f4'),('sectors','<u2')])
BOUNDARY = Path(__file__).with_name('ocean_boundary.json')
LATTICE_KEYS = ('origin_north_m','origin_east_m','cell_m','rows','cols')
CONSTANT_FIELDS = dict(format=FORMAT, schema_version=1, region='harbor', sector_count=SECTOR_COUNT,
	sector_order='clockwise from north, 22.5 degree sector centres', layout='row-major south-to-north; columns west-to-east',
	fetch_type='little-endian uint16 metres', fetch_nodata=FETCH_NODATA,
	exposure_type='little-endian float32 share followed by uint16 sector mask', exposure_nodata=FLOAT_NODATA,
	depth_cap_type='little-endian float32 metres', depth_cap_nodata=FLOAT_NODATA, depth_datum='MLLW',
	fetch_cap_m=CAP_M, continuation_m=CONTINUATION_M, exposure_weights=WEIGHTS,
	origin_latlon=ORIGIN, coordinate_frame=FRAME, notice='Estimated sea exposure; not for navigation')


def active_nodes(mask):
	rows,cols=mask.shape
	active=np.zeros((rows+1,cols+1),dtype=bool)
	for dr,dc in ((0,0),(0,1),(1,0),(1,1)):
		active[dr:dr+rows,dc:dc+cols] |= mask.astype(bool)
	return active


def weighted_exposure(bits):
	return sum(((bits >> i) & 1).astype(float)*w for i,w in enumerate(WEIGHTS))/sum(WEIGHTS)


def datum_sources(harbor, index, depth_manifest, depth_source=None):
	"""Resolve the datum sidecars of the verified depth set, without replacing harbor tiles.

	An adopted depth manifest retains the candidate's logical tile-relative pins. An explicit
	source root resolves those pins; the original harbor index still authenticates the original
	datum chain, which adoption must not change. The logical names in the sea manifest stay
	unchanged so the unfloored product is byte-identical.
	"""
	harbor = Path(harbor)
	root = Path(depth_source) if depth_source is not None else harbor
	pins = {}
	for source in depth_manifest['sources']:
		name = source['name']
		if name.endswith('/depth_merged_navd88.json'):
			if name in pins:
				raise ValueError(f'{name}: duplicate depth source datum pin')
			pins[name] = source['sha256']
	entries = [entry for entry in index['tiles'] if entry['active']]
	names = {f"tiles/{entry['id']}/depth_merged_navd88.json" for entry in entries}
	# Legacy synthetic unfloored fixtures have no source list. A populated source inventory,
	# or an explicit adopted source root, must account for every active tile exactly.
	if (depth_source is not None or depth_manifest['sources']) and set(pins) != names:
		raise ValueError('depth source datum pin inventory differs from active tiles')
	datum, hashes = {}, {}
	for entry in entries:
		name = f"tiles/{entry['id']}/depth_merged_navd88.json"
		index_pins = {p['file']: p['sha256'] for p in entry['outputs']}
		original = runtime_pack.safe_file(harbor, name)
		original_hash = runtime_pack.sha(original)
		if index_pins.get(name) != original_hash:
			raise ValueError(f'{name}: source hash mismatch in harbor tile index')
		selected = runtime_pack.safe_file(root, name)
		actual = runtime_pack.sha(selected)
		if name in pins and actual != pins[name]:
			raise ValueError(f'{name}: depth source datum hash mismatch')
		metadata = runtime_pack.read_json(selected)
		if root.resolve() != harbor.resolve():
			before = runtime_pack.read_json(original)
			for key in ('mllw_zero_navd88_m', 'datum_station', 'datum_epoch', 'datum_source'):
				if metadata.get(key) != before.get(key):
					raise ValueError(f'{name}: adopted datum conversion differs from original harbor ({key})')
		offset = metadata.get('mllw_zero_navd88_m')
		if type(offset) not in (int, float) or not np.isfinite(offset):
			raise ValueError(f'{name}: invalid MLLW datum')
		datum[(entry['i'], entry['j'])] = offset
		hashes[name] = actual
	return datum, hashes


def depth_at(depth, datum, n, e):
	sample = depth.sample(n, e)
	if sample.kind != 'known':
		return FLOAT_NODATA
	# Same closed-square/half-open owner rule as the harbor depth builder.
	owner = (int(np.floor(n/4000)), int(np.floor(e/4000)))
	if owner not in datum:
		owner = next(key for key in sorted(datum) if key[0]*4000 <= n <= (key[0]+1)*4000
			and key[1]*4000 <= e <= (key[1]+1)*4000)
	return max(0., datum[owner]-sample.bed)


def verify(directory, harbor=None, *, boundary=BOUNDARY, depth_source=None):
	"""Verify the pack; with harbor supplied also verify source bytes and exact runtime linkage."""
	if depth_source is not None and harbor is None:
		raise ValueError('depth source root requires a harbor for verification')
	folder=Path(directory)
	expected={'manifest.json','DIGEST',*FILES}
	actual={p.name for p in folder.iterdir()}
	if actual!=expected:
		raise ValueError(f'sea file inventory mismatch: missing {sorted(expected-actual)}, extra {sorted(actual-expected)}')
	try:
		manifest=runtime_pack.read_json(runtime_pack.safe_file(folder,'manifest.json'))
		if not isinstance(manifest,dict) or any(manifest.get(k)!=v for k,v in CONSTANT_FIELDS.items()):
			raise ValueError('schema mismatch')
		if not isinstance(manifest.get('files'),dict) or set(manifest['files'])!=set(FILES):
			raise ValueError('file inventory mismatch')
		for key in ('rows','cols'):
			if type(manifest.get(key)) is not int or manifest[key]<2:
				raise ValueError(f'invalid {key}')
		if manifest.get('cell_m')!=250 or any(type(manifest.get(k)) not in (int,float) or not np.isfinite(manifest[k]) or manifest[k]%250 for k in LATTICE_KEYS[:2]):
			raise ValueError('invalid lattice')
		for value in (manifest['runtime_digest'],manifest['boundary_sha256'],manifest['environment_depth_digest'],*manifest['files'].values()):
			if not isinstance(value,str) or re.fullmatch('[0-9a-f]{64}',value) is None:
				raise ValueError('invalid hash')
		sources=manifest['sources']
		names=[source['file'] for source in sources]
		if names!=sorted(set(names)) or any(re.fullmatch('[0-9a-f]{64}',s['sha256']) is None for s in sources):
			raise ValueError('invalid source inventory')
	except (ValueError,TypeError,KeyError,UnicodeError,OverflowError) as error:
		raise ValueError(f'manifest.json: {error}') from error
	# Per-file hashes first: identify a corrupted binary, rather than only reporting the aggregate mismatch.
	for name in FILES:
		if runtime_pack.sha(runtime_pack.safe_file(folder,name))!=manifest['files'][name]:
			raise ValueError(f'{name}: hash mismatch (or manifest.json file hash)')
	body=runtime_pack.safe_file(folder,'DIGEST').read_bytes()
	if re.fullmatch(b'[0-9a-f]{64}\n',body) is None:
		raise ValueError('DIGEST: expected 64 lowercase hex characters and LF')
	if runtime_pack.digest(folder,('manifest.json',*FILES))!=body[:64].decode('ascii'):
		raise ValueError('manifest.json or DIGEST: aggregate digest mismatch')
	rows,cols=manifest['rows'],manifest['cols']
	count=rows*cols
	for name,stride in zip(FILES,(SECTOR_COUNT*2,EXPOSURE_DTYPE.itemsize,4)):
		if (folder/name).stat().st_size!=count*stride:
			raise ValueError(f'{name}: length differs from lattice')
	fetch=np.fromfile(folder/'fetch.bin',dtype='<u2').reshape(count,SECTOR_COUNT)
	exposure=np.fromfile(folder/'exposure.bin',dtype=EXPOSURE_DTYPE)
	depth=np.fromfile(folder/'depth_cap.bin',dtype='<f4')
	unused=(fetch==FETCH_NODATA).all(axis=1)
	if ((fetch>CAP_M)&(fetch!=FETCH_NODATA)).any() or ((fetch==FETCH_NODATA).any(axis=1)!=unused).any():
		raise ValueError('fetch.bin: invalid fetch or partial no-data node')
	bits=exposure['sectors']; values=exposure['value']
	if (values[unused]!=FLOAT_NODATA).any() or (bits[unused]!=0).any() or not np.array_equal(values[~unused],weighted_exposure(bits[~unused]).astype('<f4')):
		raise ValueError('exposure.bin: invalid exposure or mask')
	for i in range(SECTOR_COUNT):
		if (((bits & (1<<i))!=0)&(fetch[:,i]!=CAP_M)).any():
			raise ValueError('exposure.bin: ocean-exposed fetch must equal cap')
	if not np.isfinite(depth).all() or (depth[unused]!=FLOAT_NODATA).any() or ((depth<0)&(depth!=FLOAT_NODATA)).any():
		raise ValueError('depth_cap.bin: invalid depth')
	if harbor is not None:
		from ferrydata.environment import pack as env_pack
		harbor=Path(harbor)
		index=runtime_pack.read_json(harbor/'index.json')
		depth_set=env_pack.load_depth(harbor/'env/depth')
		depth_manifest=depth_set.manifest
		if (depth_set.digest != manifest['environment_depth_digest'] or depth_manifest['region'] != 'harbor'
			or {g['id'] for g in depth_set.grids} != {e['id'] for e in index['tiles'] if e['active']}):
			raise ValueError('environment depth digest or grid inventory differs from sea pack and active harbor tiles')
		datum, datum_hashes=datum_sources(harbor,index,depth_manifest,depth_source)
		required={'index.json','runtime/manifest.json','runtime/DIGEST','runtime/geoid.json','runtime/geoid_cells.u8',
			'env/depth/manifest.json','env/depth/DIGEST'}
		for entry in index['tiles']:
			if entry['active']:
				required.update(f"tiles/{entry['id']}/{name}" for name in ('land_areas.geojson','depth_merged_navd88.json'))
		required.update('env/depth/'+g['file'] for g in depth_manifest['grids'])
		if set(names)!=required:
			raise ValueError('manifest.json: source inventory differs from active tiles and depth set')
		for source in sources:
			name=source['file']
			actual=datum_hashes[name] if name in datum_hashes else runtime_pack.sha(runtime_pack.safe_file(harbor,name))
			if actual!=source['sha256']:
				raise ValueError(f'{name}: source hash mismatch')
		runtime=runtime_pack.verify(harbor/'runtime',harbor)
		geoid=runtime_pack.read_json(harbor/'runtime/geoid.json')
		if (manifest['runtime_digest']!=(harbor/'runtime/DIGEST').read_text().strip()
			or manifest['environment_depth_digest']!=runtime['environment_depth_digest']
			or any(manifest[k]!=geoid[k] for k in LATTICE_KEYS)
			or any(manifest.get(k)!=runtime[k] for k in ('origin_latlon','coordinate_frame'))):
			raise ValueError('manifest.json: runtime digest, frame or lattice mismatch')
		mask=np.fromfile(harbor/'runtime/geoid_cells.u8',dtype=np.uint8).reshape(rows-1,cols-1)
		if (~active_nodes(mask).ravel() & ~unused).any():
			raise ValueError('fetch.bin: data outside active cells')
		# The digest authenticates the bytes but cannot alone establish their relationship
		# to the named adopted bed. Recheck every emitted cap against that verified grid.
		wet=np.flatnonzero(~unused)
		expected_depth=np.asarray([depth_at(depth_set,datum,
			manifest['origin_north_m']+(k//cols)*250,manifest['origin_east_m']+(k%cols)*250)
			for k in wet],dtype='<f4')
		if not np.array_equal(depth[wet],expected_depth):
			raise ValueError('depth_cap.bin: cap differs from verified depth set and MLLW conversion')
		if runtime_pack.sha(boundary)!=manifest['boundary_sha256']:
			raise ValueError(f'{boundary}: boundary hash mismatch')
	return manifest
