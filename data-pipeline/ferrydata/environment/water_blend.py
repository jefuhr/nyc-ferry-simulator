"""Optional spatial tide domain; C# DataEnvironment implements this exact rule."""
import math
import numpy as np


def validate(rule, stations):
	axis, inlet = rule["transition_axis_ne"], rule["inlet_ne_m"]
	if len(axis) != 2 or len(inlet) != 2 or abs(sum(x*x for x in axis) - 1) > 1e-9 or not rule["transition_south_m"] < rule["transition_north_m"]:
		raise ValueError("invalid water-level blend domain")
	lookup = {s["id"]: s for s in stations}
	outer, inner = rule["outer_gauge"], rule["inner_gauge"]
	north = rule["north_gauges"]
	all_ids = [outer, inner, *north]
	if not north or len(set(all_ids)) != len(all_ids) or set(all_ids) != set(lookup):
		raise ValueError("water-level blend gauge domains must cover the pack exactly")
	s = lookup[inner]
	dn, de = s["north_m"] - inlet[0], s["east_m"] - inlet[1]
	if not math.isfinite(dn*dn+de*de) or dn*dn+de*de <= 1e-12:
		raise ValueError("water-level blend inlet and inner gauge must be distinct")


def harbor_rule(current_stations, water_stations):
	"""Geometry from published station coordinates, not fitted tide timing.

	The northwestern normal of the Narrows–North Channel line partitions Lower/Jamaica Bay.
	Bay Ridge west-of station sets the northern transition edge, the inlet entrance station is the
	outer water boundary proxy. The inner tide is North Channel; the outer tide is Sandy Hook.
	"""
	from ferrydata import geodesy
	current = {s["id"]: s for s in current_stations}
	water = {s["id"]: s for s in water_stations}
	def point(s):
		return np.array(geodesy.to_local(float(s["lat"]), float(s.get("lon", s.get("lng")))))
	narrows, bay_ridge, inlet = (point(current[sid]) for sid in ("n03020", "ACT3621", "NYH1905"))
	inner = point(water["8517201"])
	delta = inner - narrows
	axis = np.array([delta[1], -delta[0]])
	axis /= np.linalg.norm(axis)
	return dict(transition_axis_ne=axis.tolist(), transition_south_m=float(axis @ narrows),
		transition_north_m=float(axis @ bay_ridge), inlet_ne_m=inlet.tolist(), outer_gauge="8531680", inner_gauge="8517201",
		north_gauges=["8518750", "8516945", "8516990"])


def smoothstep(x):
	if np.isscalar(x):
		if x <= 0: return 0.
		if x >= 1: return 1.
	else:
		x = np.clip(x, 0., 1.)
	return x*x*(3.-2.*x)


def combine(rule, ids, north, east, gn, ge, values, legacy):
	outer, inner = ids.index(rule["outer_gauge"]), ids.index(rule["inner_gauge"])
	axis_n, axis_e = rule["transition_axis_ne"]
	projected = north*axis_n + east*axis_e
	inlet_n, inlet_e = rule["inlet_ne_m"]
	dn, de = gn[inner]-inlet_n, ge[inner]-inlet_e
	progress = ((north-inlet_n)*dn + (east-inlet_e)*de)/(dn*dn+de*de)
	fraction = smoothstep(progress)
	southern = values[outer] + fraction*(values[inner]-values[outer])
	if np.isscalar(fraction):
		if fraction <= 0.: southern = values[outer]
		elif fraction >= 1.: southern = values[inner]
	else:
		southern = np.where(fraction <= 0., values[outer], np.where(fraction >= 1., values[inner], southern))
	transition = smoothstep((projected-rule["transition_south_m"])/(rule["transition_north_m"]-rule["transition_south_m"]))
	if np.isscalar(projected):
		if projected >= rule["transition_north_m"]: return legacy
		if projected <= rule["transition_south_m"]: return southern
		return southern + transition*(legacy-southern)
	return np.where(projected>=rule["transition_north_m"], legacy,
		np.where(projected<=rule["transition_south_m"], southern, southern+transition*(legacy-southern)))


def level(rule, ids, north, east, gn, ge, values):
	from ferrydata.operational_depth import blend
	if rule is None:
		return blend(north, east, gn, ge, values)
	northern = [ids.index(sid) for sid in rule["north_gauges"]]
	legacy = blend(north, east, [gn[i] for i in northern], [ge[i] for i in northern], [values[i] for i in northern])
	return combine(rule, ids, north, east, gn, ge, values, legacy)
