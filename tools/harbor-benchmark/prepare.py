"""Reproducible test-route candidates on the adopted floor A, never navigation advice.
The existing harbor_transit planner proposes deep-water legs only. Berth approach,
contacts, actual driven trajectories and eligibility are independently tested in Unity.
"""
import argparse
import copy
import csv
import hashlib
import json
import math
from pathlib import Path
import numpy as np
from shapely.geometry import LineString, shape
from ferrydata.environment.pack import DepthSet, load_depth
from ferrydata.environment.harbor_transit import plan
from ferrydata.environment.water_blend import smoothstep
from ferrydata.harbor_landings.assessment import load_levels
from ferrydata.operational_depth import AT_STATION_M2, MAXIMUM_INTERPOLATED_GAP_S, series_value


def verify_candidate(depth, candidate):
	"""The adopted pack must be the verified operational-AIS candidate, not arbitrary depth."""
	report = json.loads((candidate / 'candidate.json').read_text())
	pinned = load_depth(candidate / 'env/depth')
	if report.get('method') != 'operational-ais' or report.get('depth_digest') != pinned.digest or pinned.digest != depth.digest:
		raise ValueError('adopted depth does not match the verified operational-AIS candidate')


def refresh_pins(reviewed, generated):
	"""Refresh source identities only, refusing changes to reviewed route geometry or its corridor."""
	result = copy.deepcopy(reviewed)
	by_name = {route['name']: route for route in generated['routes']}
	for route in result['routes']:
		candidate = by_name['astoria' if route['name'] == 'astoria-busy' else route['name']]
		if route['points'] != candidate['points']:
			raise ValueError(route['name'] + ': reviewed waypoints differ from prepared candidate')
		for key in ('required_spans', 'arrival_face', 'corridor', 'length_m'):
			if route.get(key) != candidate.get(key):
				raise ValueError(f"{route['name']}: reviewed {key} differs from prepared candidate")
		for key in ('depth_digest', 'bridges_file_sha256', 'contacts_sha256', 'runtime_digest'):
			route['waypoint_provenance'][key] = candidate['waypoint_provenance'][key]
	return result


def face(contacts, stop):
	segments = [s for s in contacts if s['stop_id'] == stop and s.get('primary_face')]
	if not segments:
		raise ValueError('missing primary face ' + stop)
	a, b = np.array(segments[0]['start_ne_m']), np.array(segments[-1]['end_ne_m'])
	return (a + b) / 2, np.array(segments[0]['water_normal_ne'])


def corridor(depth, points, half_width=15, spacing=2.5, *, samples=False):
	missing, maximum, count = [], -math.inf, 0
	known = []
	for leg, (a, b) in enumerate(zip(points, points[1:])):
		a, b = np.array(a), np.array(b)
		length = np.linalg.norm(b - a)
		if length == 0:
			continue
		normal = np.array([b[1] - a[1], a[0] - b[0]]) / length
		for f in np.linspace(0, 1, max(2, math.ceil(length / spacing) + 1)):
			for offset in np.linspace(-half_width, half_width, int(2 * half_width / spacing) + 1):
				n, e = a + (b - a) * f + normal * offset
				sample = depth.sample(float(n), float(e))
				count += 1
				if sample.kind != 'known':
					if len(missing) < 100: missing.append([leg, float(n), float(e), sample.kind])
				else:
					maximum = max(maximum, sample.bed)
					if samples:
						known.append((float(n), float(e), float(sample.bed)))
	result = {'samples': count, 'missing_examples': missing, 'zero_missing': not missing, 'highest_bed_navd88_m': maximum}
	return (result, np.array(known)) if samples else result


def contact_clearance(points, contacts, half_width=15.):
	"""Depth under a floating structure can be water: independently reject contact geometry."""
	line = LineString(points)
	minimum, segment_id = min(
		(line.distance(LineString([s['start_ne_m'],s['end_ne_m']])), s['id']) for s in contacts)
	if minimum < half_width:
		raise ValueError(f'route corridor intersects contact {segment_id} (centreline separation {minimum:.3f} m)')
	return minimum


def choose_window(days, travel_minutes, minimum_level_m):
	"""Authoring choice: minimize arrival current among complete, tide-feasible daytime cases."""
	options = [(speed, day['date'], minute, day['lowest_level_m'])
		for day in days if day['lowest_level_m'] >= minimum_level_m
		for minute, speed in day['currents'] if 360 <= minute-travel_minutes and minute <= 1200]
	if not options:
		raise ValueError('no feasible daytime test window')
	speed, day, arrival, low = min(options)
	return dict(date=day, minute=arrival-travel_minutes, arrival_minute=arrival,
		estimated_arrival_current_mps=speed, lowest_level_m=low)


def current_windows(folder, point):
	"""Use the shipped current-station blend, evaluating each minute as the existing authoring diagnostic does."""
	meta = json.loads((folder/'manifest.json').read_text())
	stations = meta['current_stations']
	rows = {s['id']: [] for s in stations}
	with (folder/'currents.csv').open(newline='') as stream:
		for row in csv.DictReader(stream):
			rows[row['station_id']].append(tuple(float(row[k]) for k in ('t_s','north_mps','east_mps')))
	minutes = np.arange(360,1201)
	dist2 = np.array([(s['north_m']-point[0])**2+(s['east_m']-point[1])**2 for s in stations])
	near = np.flatnonzero(dist2 <= AT_STATION_M2)
	if len(near):
		weights = np.zeros_like(dist2)
		weights[near[0]] = 1.
	else:
		weights = 1./dist2
	vector = np.zeros((len(minutes),2))
	for station, weight in zip(stations,weights/weights.sum()):
		data = np.array(rows[station['id']])
		for axis in range(2):
			# The scenario series are complete 6-minute samples; retain the same
			# hold/interpolation rule if an input has a gap.
			vector[:,axis] += weight*np.array([series_value(data[:,0],data[:,axis+1],m*60) for m in minutes])
	return [(int(m),float(v)) for m,v in zip(minutes,np.linalg.norm(vector,axis=1))]


def corridor_minimum(levels, samples, draft):
	"""Check every corridor point against every day's water-level knot (linear between knots)."""
	if levels.coverage[0] > 0. or levels.coverage[1] < 86400. or any(
			g.times[0] > 0. or g.times[-1] < 86400. or np.max(np.diff(g.times)) > MAXIMUM_INTERPOLATED_GAP_S
			for g in levels.gauges):
		raise ValueError('corridor tide check requires a complete interpolated day')
	n,e,bed = samples.T
	ids = [g.id for g in levels.gauges]
	positions = np.array([(g.north_m,g.east_m) for g in levels.gauges])
	dist2 = (n[:,None]-positions[:,0])**2+(e[:,None]-positions[:,1])**2
	rule = levels.water_level_blend
	north_ids = ids if rule is None else rule['north_gauges']
	which = [ids.index(s) for s in north_ids]
	legacy = dist2[:,which]
	near = legacy <= AT_STATION_M2
	w = 1./np.where(near,1.,legacy)
	w /= w.sum(axis=1,keepdims=True)
	exact = near.any(axis=1)
	w[exact] = 0.
	w[exact, np.argmax(near[exact],axis=1)] = 1.
	weights = np.zeros_like(dist2)
	if rule is None:
		weights[:,which] = w
	else:
		axis = rule['transition_axis_ne']
		t = smoothstep((n*axis[0]+e*axis[1]-rule['transition_south_m'])/(rule['transition_north_m']-rule['transition_south_m']))
		inner,outer = ids.index(rule['inner_gauge']),ids.index(rule['outer_gauge'])
		inlet = rule['inlet_ne_m']; delta=positions[inner]-inlet
		f = smoothstep(((n-inlet[0])*delta[0]+(e-inlet[1])*delta[1])/(delta@delta))
		weights[:,which] = w*t[:,None]
		weights[:,outer] = (1-t)*(1-f)
		weights[:,inner] = (1-t)*f
	times = sorted({0.,86400.,*(t for g in levels.gauges for t in g.times if 0<=t<=86400)})
	values = np.array([[series_value(g.times,g.values,t) for t in times] for g in levels.gauges])
	minimum = math.inf
	for start in range(0,len(samples),4096):
		slice_ = slice(start,start+4096)
		minimum = min(minimum,float(np.min(np.min(weights[slice_]@values,axis=1)-bed[slice_]-draft)))
	return minimum


def seams(depth, epsilon=.001):
	pairs, corners = [], []
	for i, a in enumerate(depth.grids):
		for b in depth.grids[i + 1:]:
			n0, n1 = max(a['origin_north_m'], b['origin_north_m']), min(a['end_north_m'], b['end_north_m'])
			e0, e1 = max(a['origin_east_m'], b['origin_east_m']), min(a['end_east_m'], b['end_east_m'])
			if n0 > n1 or e0 > e1: continue
			if n0 != n1 and e0 != e1: raise ValueError('unexpected overlap')
			A, B = DepthSet('', {}, [a]), DepthSet('', {}, [b])
			points = [(n0, e0)] if n0 == n1 and e0 == e1 else ([(n0, e) for e in np.arange(e0, e1 + .01, 5)] if n0 == n1 else [(n, e0) for n in np.arange(n0, n1 + .01, 5)])
			mismatch, known, delta = 0, 0, 0.0
			for n, e in points:
				x, y = A.sample(n, e), B.sample(n, e)
				mismatch += int(x.kind != y.kind or (x.kind == 'known' and x.bed != y.bed))
				if x.kind == y.kind == 'known': known += 1
				# The public selector on the seam and all 8 epsilon neighbours, including corner quadrants.
				centre = depth.sample(n, e)
				for dn in (-epsilon, 0, epsilon):
					for de in (-epsilon, 0, epsilon):
						s = depth.sample(n + dn, e + de)
						if centre.kind == s.kind == 'known': delta = max(delta, abs(s.bed - centre.bed))
			row = {'a': a['id'], 'b': b['id'], 'nodes': len(points), 'known_nodes': known, 'mismatches': mismatch, 'max_epsilon_delta_m': delta, 'epsilon_m': epsilon}
			(corners if len(points) == 1 else pairs).append(row)
	return {'depth_digest': depth.digest, 'edge_pairs': pairs, 'corner_pairs': corners,
		'verdict': 'pass' if all(r['mismatches'] == 0 for r in pairs + corners) else 'fail'}


def rockaway_route(harbor, depth, contacts, by_span, provenance, reviewed, audit_path):
	"""Generate the fourth outbound simulator-only journey, using an offered departure."""
	landings = json.loads((harbor/'runtime/landings.json').read_text())
	north = next(b for stop in landings['stops'] if stop['stop_id'] == '88'
		for b in stop['berths'] if b['alias'] == 'North')
	audit = json.loads(audit_path.read_text())
	if audit['depth_digest'] != depth.digest or audit['matrix_provenance']['contacts_sha256'] != provenance['contacts_sha256']:
		raise ValueError('landing audit does not match route inputs')
	rows = {r['stop_id']:r for r in audit['berths'] if r['stop_id'] in ('23','118')}
	north_row = next(r for r in audit['berths'] if r['stop_id']=='88' and r['berth_name']=='North')
	if rows['118']['eligible'] or not rows['23']['eligible'] or not north_row['eligible']:
		raise ValueError('departure/arrival eligibility changed; review Rockaway test conditions')
	middle, normal = face(contacts,'88')
	segment_ids = [s['id'] for s in contacts if s['stop_id']=='88' and s.get('primary_face')]
	if segment_ids != north['berth_face_segment_ids']:
		raise ValueError('primary face is not Rockaway North')
	start, sn = face(contacts,'23')
	# The wider 100–160 m off-face estimates put part of the 30 m
	# sampled corridor onto shallow bed; use the shorter checked approach
	# in the deeper pocket. The drive must independently prove the turn and contact.
	approach = tuple(middle + normal*35.)
	spans = ['enc:0226041138B21C82','enc:022634B9590F1C82']
	centres = [shape(by_span[s]['geometry_ne_m']).centroid.coords[0] for s in spans]
	# Local-grid simulator authoring estimates, independently accepted by the planner.
	# Do not shortcut across the Bay Ridge landing on the first turn,
	# or across the Rockaway barge on the last. In the simulator's
	# water depth, floating and fixed structures can both have deep bed.
	anchors = [tuple(start+sn*400),tuple(start+np.array([300.,-500.])),
		centres[0],(-14500,1000),(-15500,4500),(-15300,6650),(-14300,9500),
		centres[1],tuple(middle+np.array([100.,0.]))]
	vessel = json.loads((Path(__file__).resolve().parents[2]/'vessels/t-class.json').read_text())['particulars']
	draft = vessel['maxDraft']['value']
	desired_ukc = .3
	folders = sorted((harbor/'env/days').iterdir())
	levels = {folder.name:load_levels(folder) for folder in folders if folder.is_dir()}
	if len(levels) != 28:
		raise ValueError('expected 28 scenario days')
	low = {day:min(level.level(*approach,t) for t in
		{0.,86400.,*(t for g in level.gauges for t in g.times if 0<=t<=86400)})
		for day,level in levels.items()}
	threshold = -4.
	points = [anchors[0]]
	for end in anchors[1:]:
		points.extend(plan(depth,points[-1],end,deep=-4.,clear=25.))
	points.extend(plan(depth,points[-1],approach,deep=threshold,clear=25.))
	points = [list(map(float,p)) for p in points]
	line = LineString(points)
	min_contact_m = contact_clearance(points,contacts)
	report, sampled = corridor(depth,points,samples=True)
	if not report['zero_missing']:
		raise ValueError('Rockaway corridor has missing depth')
	day_ukc = {day:corridor_minimum(level,sampled,draft) for day,level in levels.items()}
	print('Rockaway daily minimum corridor UKC:',day_ukc,flush=True)
	estimate_minutes = math.ceil(line.length/8./60.)
	feasible = [dict(date=day,lowest_level_m=low[day],currents=current_windows(harbor/'env/days'/day,approach))
		for day in levels if day_ukc[day]>=desired_ukc]
	window = choose_window(feasible,estimate_minutes,-math.inf)
	report.update(minimum_day_under_keel_m=day_ukc[window['date']],draft_m=draft,day=window['date'],
		minimum_contact_separation_m=min_contact_m)
	crossings = []
	positions = []
	for sid in spans:
		span = by_span[sid]
		g = shape(span['geometry_ne_m'])
		if not line.intersects(g):
			raise ValueError('Rockaway misses required span '+sid)
		positions.append(line.project(g.centroid))
		crossings.append({'id':sid,'clearances':span['clearances'],'geometry_ne_m':span['geometry_ne_m']})
	if positions != sorted(positions):
		raise ValueError('Rockaway span crossing order changed')
	force_limit = next(r['estimated_force_limit_n'] for r in reviewed['routes'] if r['name']=='astoria')
	return dict(name='rockaway',departure_stop='23',arrival_stop='88',arrival_blocked=False,
		date=window['date'],minute=window['minute'],vessel='t-class',points=points,required_spans=crossings,
		rationale='Estimated simulation test journey only, not navigation advice or a published service pattern. The requested Sunset Park/BAT departure is ineligible in the landing audit (0/700 for each hull, also in v0.5); Bay Ridge is the approved substitute (700/700 for each hull). North berth approach at Rockaway.',
		waypoint_provenance=dict(provenance,candidate_bed_below_navd88_m=-4.,approach_bed_below_navd88_m=threshold,
			bends='authoring estimates from adopted depth raster; no GTFS route used',
			start_time='Lowest estimated arrival current among 28 scenario days with at least 0.30 m simulated corridor UKC at every daily water-level knot, daytime departure/arrival, assuming 8 m/s mean progress.',
			window=window,estimated_travel_minutes=estimate_minutes,daily_minimum_corridor_ukc_m=day_ukc),
		corridor=report,length_m=line.length,estimated_force_limit_n=force_limit,
		arrival_face=dict(middle=middle.tolist(),normal=normal.tolist(),segment_ids=segment_ids))


def main():
	p = argparse.ArgumentParser()
	p.add_argument('--harbor', type=Path, default=Path('data/processed/harbor'))
	p.add_argument('--depth-candidate', type=Path, help='Separate verified operational-AIS candidate root (default: sibling harbor-operational-candidate-a)')
	p.add_argument('--reviewed', type=Path, help='Checked route definitions; also emit a source-pins-only refresh after exact geometry parity')
	p.add_argument('--landing-audit', type=Path, default=Path(__file__).resolve().parents[2]/'unity/Assets/FerrySim/Harbor/Data/landing-audit.json')
	p.add_argument('--out', type=Path, default=Path('artifacts/harbor-e2e/prepared'))
	a = p.parse_args()
	a.out.mkdir(parents=True, exist_ok=True)
	depth = load_depth(a.harbor / 'env/depth')
	verify_candidate(depth, a.depth_candidate or a.harbor.parent / 'harbor-operational-candidate-a')
	runtime_digest = (a.harbor / 'runtime/DIGEST').read_text().strip()
	contacts = json.loads((a.harbor / 'unity/contacts.json').read_text())
	bridges = json.loads((a.harbor / 'runtime/bridges.json').read_text())['bridges']
	by_span = {s['id']: s for b in bridges for s in b['spans']}
	ids = ['enc:02263858DA411C82', 'enc:0226250074081C82', 'enc:022631AF1AA81C82', 'enc:02260CA8F7FC1C82']
	centres = {s: list(shape(by_span[s]['geometry_ne_m']).centroid.coords)[0] for s in ids + ['enc:02261F20513B1C82']}
	# Fixed NED authoring estimates: channel bends selected from the adopted depth raster.
	# West Roosevelt Island channel uses the ENC's western Queensboro span; the east lift channel is not used.
	east = [(390, 980), centres[ids[0]], centres[ids[1]], (1050, 3000), centres[ids[2]], (3100, 4250), (4500, 3920), (5400, 4330), centres[ids[3]], (7900, 6000), (8450, 6510)]
	hg = 'enc:02261F20513B1C82'
	requests = [
		('st-george', '137', [(390, 980), (-800, 700), (-2200, -1200), (-4000, -3200), (-5850, -4700)], []),
		('astoria', '89', east + [(8200, 6440)], ids),
		('soundview', '112', east + [(8780, 7240), centres[hg], (10300, 8760), (11400, 9900), (11050, 10800), (10650, 12200), (11150, 13400)], ids + [hg]),
	]
	routes = []
	for name, stop, anchors, required in requests:
		if stop != '137':
			middle, normal = face(contacts, stop)
			# Astoria's checked waypoint predates the survey update in 6364495:
			# that adoption retained its driven approach point while updating face metadata.
			# Preserve this reviewed authoring estimate, rather than silently move it.
			anchors.append((7813.072175775193, 6634.484538339417) if name == 'astoria' else tuple(middle + normal * 160))
		points = [tuple(anchors[0])]
		for end in anchors[1:]:
			points.extend(plan(depth, points[-1], end, deep=-4., clear=25.))
		points = [list(map(float, q)) for q in points]
		line = LineString(points)
		crossings = []
		for sid in required:
			s = by_span[sid]
			g = shape(s['geometry_ne_m'])
			if not line.intersects(g): raise ValueError(name + ': misses required span ' + sid)
			crossings.append({'id': sid, 'clearances': s['clearances'], 'geometry_ne_m': s['geometry_ne_m']})
		r = {'name': name, 'departure_stop': '87', 'arrival_stop': stop, 'arrival_blocked': stop == '137',
			'date': '2025-07-16', 'minute': {'astoria': 513, 'soundview': 864}.get(name, 738), 'vessel': 't-class', 'points': points, 'required_spans': crossings,
			'rationale': 'Estimated simulation test route only, not navigation advice. Deep-water candidate legs from harbor_transit.plan on adopted floor A, independently corridor-checked. West Roosevelt Island channel for East River journeys; St. George holds off the crew-refused face.',
			'waypoint_provenance': {'bridges_file_sha256': hashlib.sha256((a.harbor / 'runtime/bridges.json').read_bytes()).hexdigest(),
			'contacts_sha256': hashlib.sha256((a.harbor / 'unity/contacts.json').read_bytes()).hexdigest(),
			'runtime_digest': runtime_digest,
			'depth_digest': depth.digest, 'candidate_bed_below_navd88_m': -4, 'candidate_clearance_m': 25,
			'bends': 'authoring estimates from adopted depth raster; no GTFS route used', 'start_time': 'Astoria 08:33 and Soundview 14:24 local selected to reach low-current arrival windows from the shipped 2025-07-16 station blend; these are test conditions, not navigation advice'},
			'corridor': corridor(depth, points), 'length_m': line.length}
		if stop != '137':
			r['arrival_face'] = {'middle': list(middle), 'normal': list(normal), 'segment_ids': [s['id'] for s in contacts if s['stop_id'] == stop and s.get('primary_face')]}
		routes.append(r)
		print(name, 'waypoints', len(points), 'length_m', round(line.length), r['corridor'], flush=True)
	outbound = next(r for r in routes if r['name'] == 'astoria')
	middle, normal = face(contacts, '87')
	return_points = list(reversed(outbound['points'])) + [list(middle + normal * 160)]
	return_route = dict(outbound, name='astoria-return', departure_stop='89', arrival_stop='87', minute=864,
		arrival_hold=True, points=return_points, required_spans=list(reversed(outbound['required_spans'])),
		arrival_face={'middle': list(middle), 'normal': list(normal), 'segment_ids': [s['id'] for s in contacts if s['stop_id'] == '87' and s.get('primary_face')]},
		corridor=corridor(depth, return_points), length_m=LineString(return_points).length)
	routes.append(return_route)
	reviewed = json.loads((a.reviewed or Path(__file__).with_name('routes.json')).read_text())
	routes.append(rockaway_route(a.harbor,depth,contacts,by_span,outbound['waypoint_provenance'],reviewed,a.landing_audit))
	generated = {'schema': 'ferrysim-harbor-e2e/1', 'routes': routes}
	(a.out / 'routes.json').write_text(json.dumps(generated, indent=2) + '\n')
	if a.reviewed:
		refreshed = refresh_pins(reviewed, generated)
		(a.out / 'routes.refreshed.json').write_text(json.dumps(refreshed, indent=2) + '\n')
	(a.out / 'seams.json').write_text(json.dumps(seams(depth), indent=2) + '\n')


if __name__ == '__main__':
	main()
