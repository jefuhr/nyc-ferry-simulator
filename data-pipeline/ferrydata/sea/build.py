"""Offline fetch-ray export on the verified harbor runtime lattice."""
from pathlib import Path
import shutil
import tempfile

import numpy as np
import shapely
from shapely.geometry import LineString

from ferrydata import geodesy, paths
from ferrydata.environment import pack as env_pack
from ferrydata.harbor_runtime import geometry as runtime_geo, pack as runtime_pack
from ferrydata.sea import pack


class Inputs:
	def __init__(self, harbor):
		self.root=harbor
		self.sources={}
		self.runtime=runtime_pack.verify(harbor/'runtime',harbor)
		self.geoid=self.read('runtime/geoid.json')
		self.record('runtime/manifest.json')
		self.record('runtime/DIGEST')
		self.record('runtime/geoid_cells.u8')
		self.mask=np.fromfile(harbor/'runtime/geoid_cells.u8',dtype=np.uint8).reshape(self.geoid['mask_shape'])
		index=self.read('index.json')
		if (index['schema']!='harbor-tiles-v1' or index['origin_latlon']!=[geodesy.ORIGIN_LAT,geodesy.ORIGIN_LON]
			or index['tile_size_m']!=4000 or index['margin_m']!=250 or self.runtime['origin_latlon']!=index['origin_latlon']
			or self.geoid['cell_m']!=250):
			raise ValueError('unsupported harbor frame or tile schema')
		self.entries=sorted((e for e in index['tiles'] if e['active']),key=lambda e:(e['i'],e['j']))
		if not self.entries or len({e['id'] for e in self.entries})!=len(self.entries):
			raise ValueError('missing or duplicate active tiles')
		self.land=[]
		self.datum={}
		observed=np.zeros_like(self.mask)
		n0,e0=self.geoid['origin_north_m'],self.geoid['origin_east_m']
		for entry in self.entries:
			i,j=entry['i'],entry['j']
			a,b,c,d=entry['bounds_local_m']
			if entry['id']!=f'tile_{i}_{j}' or [a,b,c,d]!=[i*4000,j*4000,(i+1)*4000,(j+1)*4000] or entry.get('build_error'):
				raise ValueError(f"{entry['id']}: invalid tile or build error")
			r0,c0,r1,c1=[int(x/250) for x in (a-n0,b-e0,c-n0,d-e0)]
			if not (0<=r0<r1<=observed.shape[0] and 0<=c0<c1<=observed.shape[1]):
				raise ValueError(f"{entry['id']}: bounds outside geoid lattice")
			observed[r0:r1,c0:c1]=1
			pins={p['file']:p['sha256'] for p in entry['outputs']}
			def tile_read(name):
				rel=f"tiles/{entry['id']}/{name}"
				if rel not in pins:
					raise ValueError(f'{rel}: missing source hash in tile index')
				return self.read(rel,pins[rel])
			for feature in tile_read('land_areas.geojson')['features']:
				geometry=shapely.make_valid(runtime_geo.local_geometry(feature))
				self.land.extend(p for p in runtime_geo.parts(geometry) if p.geom_type=='Polygon')
			offset=tile_read('depth_merged_navd88.json')['mllw_zero_navd88_m']
			if type(offset) not in (int,float) or not np.isfinite(offset):
				raise ValueError(f"{entry['id']}: invalid MLLW datum")
			self.datum[(i,j)]=offset
		if not np.array_equal(observed,self.mask):
			raise ValueError('tile index differs from runtime active-cell mask')
		self.coverage=runtime_geo.domain(self.entries)
		if self.coverage.bounds!=(n0,e0,n0+self.mask.shape[0]*250,e0+self.mask.shape[1]*250):
			raise ValueError('tile index differs from runtime lattice bounds')
		self.depth=env_pack.load_depth(harbor/'env/depth')
		if self.depth.digest!=self.runtime['environment_depth_digest'] or self.depth.manifest['region']!='harbor':
			raise ValueError('runtime and environment depth digest mismatch')
		self.record('env/depth/manifest.json'); self.record('env/depth/DIGEST')
		if {g['id'] for g in self.depth.grids}!={entry['id'] for entry in self.entries}:
			raise ValueError('environment depth grid inventory differs from active tile index')
		for grid in self.depth.grids:
			self.record('env/depth/'+grid['file'],grid['sha256'])
		# The depth set's source pins identify the datum conversion applied to its bed.
		for source in self.depth.manifest['sources']:
			name=source['name']
			if name.endswith('/depth_merged_navd88.json') and self.sources.get(name)!=source['sha256']:
				raise ValueError(f'{name}: depth source datum hash mismatch')

	def record(self,name,expected=None):
		path=runtime_pack.safe_file(self.root,name)
		actual=runtime_pack.sha(path)
		if expected is not None and actual!=expected:
			raise ValueError(f'{name}: source hash mismatch')
		self.sources[name]=actual
		return path

	def read(self,name,expected=None):
		return runtime_pack.read_json(self.record(name,expected))

	def depth_at(self,n,e):
		sample=self.depth.sample(n,e)
		if sample.kind!='known':
			return pack.FLOAT_NODATA
		# Same closed-square/half-open owner rule as the harbor depth builder.
		owner=(int(np.floor(n/4000)),int(np.floor(e/4000)))
		if owner not in self.datum:
			owner=next(key for key in self.datum if key[0]*4000<=n<=(key[0]+1)*4000 and key[1]*4000<=e<=(key[1]+1)*4000)
		return max(0.,self.datum[owner]-sample.bed)


def ocean_lines(boundary):
	"""Project ocean edges, ordered with the covered side on the right, to N/E and attach outward normals."""
	data=runtime_pack.read_json(boundary)
	lines=[]
	for segment in data['ocean_segments']:
		coords=np.asarray(segment['latlon'],dtype=float)
		if coords.shape!=(2,2) or not np.isfinite(coords).all() or (abs(coords[:,0])>90).any() or (abs(coords[:,1])>180).any():
			raise ValueError(f'{boundary}: invalid ocean segment {segment["name"]}')
		n,e=geodesy.to_local(coords[:,0],coords[:,1])
		line=LineString(np.column_stack((n,e)))
		if line.length==0:
			raise ValueError(f'{boundary}: zero-length ocean segment')
		direction=np.array([n[1]-n[0],e[1]-e[0]])/line.length
		lines.append((line,np.array([-direction[1],direction[0]])))
	return lines


def ray_fetch(coords, coverage, tree, ocean):
	"""Compute all wet-node rays, one sector at a time, with indexed exact polygon intersections."""
	points=shapely.points(coords)
	fetch=np.empty((len(coords),pack.SECTOR_COUNT),dtype='<u2')
	bits=np.zeros(len(coords),dtype='<u2')
	for sector in range(pack.SECTOR_COUNT):
		angle=sector*2*np.pi/pack.SECTOR_COUNT
		direction=np.array([np.cos(angle),np.sin(angle)])
		direction[abs(direction)<1e-15]=0.
		ends=coords+direction*pack.CAP_M
		rays=shapely.linestrings(np.stack((coords,ends),axis=1))
		# Clip to the contiguous covered piece at the origin. Never look through an inactive
		# tile/hole to a later land hit; line_merge also joins collinear boundary fragments.
		pieces,indices=shapely.get_parts(shapely.line_merge(shapely.intersection(rays,coverage)),return_index=True)
		starts_here=shapely.dwithin(pieces,points[indices],1e-7)
		distance=np.zeros(len(coords))
		np.maximum.at(distance,indices[starts_here],shapely.length(pieces[starts_here]))
		distance=np.minimum(distance,pack.CAP_M)
		exit_points=shapely.points(coords+distance[:,None]*direction)
		exits=distance<pack.CAP_M-1e-7
		# The WGS84 endpoints are projected into N/E; allow sub-metre coordinate rounding.
		exposed=np.zeros(len(coords),dtype=bool)
		for ocean_edge,outward in ocean:
			# A tangent or inward ray at a corner leaves by a different edge.
			if direction @ outward > 1e-9:
				exposed |= exits & shapely.dwithin(exit_points,ocean_edge,0.5)
		result=np.where(exposed,pack.CAP_M,np.where(exits,np.minimum(pack.CAP_M,distance+pack.CONTINUATION_M),pack.CAP_M))
		clipped=shapely.linestrings(np.stack((coords,coords+distance[:,None]*direction),axis=1))
		# Only tested candidates intersect the clipped ray; overlapping/duplicate land pieces
		# from grown tiles cannot change the minimum distance.
		ri,pi=tree.query(clipped,predicate='intersects')
		if len(ri):
			intersection=shapely.intersection(clipped[ri],tree.geometries[pi])
			hits=shapely.distance(points[ri],intersection)
			np.minimum.at(result,ri,hits)
			exposed[ri]=False
		fetch[:,sector]=np.rint(np.clip(result,0,pack.CAP_M)).astype('<u2')
		bits |= exposed.astype('<u2') << sector
	return fetch,bits


def build(harbor=None,out=None,*,boundary=pack.BOUNDARY):
	harbor=Path(harbor or paths.processed_dir('harbor')).resolve()
	out=Path(out or harbor/'sea').absolute()
	resolved=out.resolve()
	if resolved==harbor or resolved in harbor.parents or (resolved.is_relative_to(harbor) and resolved!=harbor/'sea'):
		raise ValueError('output must be harbor/sea or a separate directory outside inputs')
	if out.is_symlink() or (out.exists() and (not out.is_dir() or {p.name for p in out.iterdir()}-{'manifest.json','DIGEST',*pack.FILES}
		or any(p.is_symlink() for p in out.iterdir()))):
		raise ValueError('output contains files not owned by sea exporter')
	inputs=Inputs(harbor)
	lattice={k:inputs.geoid[k] for k in pack.LATTICE_KEYS}
	rows,cols=lattice['rows'],lattice['cols']
	active=pack.active_nodes(inputs.mask)
	r,c=np.nonzero(active)
	coords=np.column_stack((lattice['origin_north_m']+r*250,lattice['origin_east_m']+c*250))
	tree=shapely.STRtree(inputs.land)
	land_indices=tree.query(shapely.points(coords),predicate='intersects')[0]
	wet=np.ones(len(coords),dtype=bool)
	wet[land_indices]=False
	r,c,coords=r[wet],c[wet],coords[wet]
	fetch=np.full((rows,cols,pack.SECTOR_COUNT),pack.FETCH_NODATA,dtype='<u2')
	exposure=np.zeros((rows,cols),dtype=pack.EXPOSURE_DTYPE)
	exposure['value']=pack.FLOAT_NODATA
	depth=np.full((rows,cols),pack.FLOAT_NODATA,dtype='<f4')
	if len(coords):
		actual,bits=ray_fetch(coords,inputs.coverage,tree,ocean_lines(boundary))
		fetch[r,c]=actual
		exposure['sectors'][r,c]=bits
		exposure['value'][r,c]=pack.weighted_exposure(bits)
		depth[r,c]=[inputs.depth_at(n,e) for n,e in coords]
	else:
		ocean_lines(boundary)
	out.parent.mkdir(parents=True,exist_ok=True)
	with tempfile.TemporaryDirectory(prefix='.harbor-sea-',dir=out.parent) as temp:
		stage=Path(temp)
		for name,array in zip(pack.FILES,(fetch,exposure,depth)):
			(stage/name).write_bytes(array.tobytes(order='C'))
		manifest=dict(pack.CONSTANT_FIELDS,**lattice,runtime_digest=(harbor/'runtime/DIGEST').read_text().strip(),
			environment_depth_digest=inputs.depth.digest,boundary_sha256=runtime_pack.sha(boundary),
			sources=[dict(file=name,sha256=checksum) for name,checksum in sorted(inputs.sources.items())],
			files={name:runtime_pack.sha(stage/name) for name in pack.FILES})
		runtime_pack.write_json(stage/'manifest.json',manifest)
		(stage/'DIGEST').write_text(runtime_pack.digest(stage,('manifest.json',*pack.FILES))+'\n',encoding='ascii')
		pack.verify(stage,harbor,boundary=boundary)
		out.mkdir(parents=True,exist_ok=True)
		for name in (*pack.FILES,'manifest.json','DIGEST'):
			shutil.copyfile(stage/name,out/name)
	return manifest
