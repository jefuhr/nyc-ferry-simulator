// The sea the water draws: globals uploaded by SeaClipmap (SeaShaderState) and the wake hook (SeaWakeHook), and the
// maths that evaluates them. SeaSurfaceEvaluator.cs mirrors SeaHeight, SeaFade, SeaLod, SeaStillHeight and SeaCovered
// on the CPU: change both together.
//
// Coordinates: "rel" is world (east, north) in metres relative to the sea anchor (the clipmap centre). Waves are
// A cos(kE * rel.x + kN * rel.y + phase) with the phase at the anchor computed in doubles on the CPU, so the GPU only
// ever sees small numbers.
#ifndef FERRYSIM_SEA_INCLUDED
#define FERRYSIM_SEA_INCLUDED

#define FERRYSIM_SEA_MAX_COMPONENTS 32
#define FERRYSIM_SEA_GROUPS 8
#define FERRYSIM_SEA_GRID 12
#define FERRYSIM_SEA_STILL 8
#define FERRYSIM_SEA_COVERAGE 16

float4 _FerrySimSeaWaves[FERRYSIM_SEA_MAX_COMPONENTS];                          // (kE, kN, phase at anchor, epoch weight)
float4 _FerrySimSeaAmplitude[FERRYSIM_SEA_GRID * FERRYSIM_SEA_GRID * FERRYSIM_SEA_GROUPS]; // node * 8 + component / 4
float4 _FerrySimSeaGrid;           // (first node east, first node north, 1 / spacing, nodes per side - 1), rel
float4 _FerrySimSeaParams;         // (component count, fade start, fade end, unused)
float4 _FerrySimSeaAnchorHi;       // anchor (east, north): multiple of 64 m
float4 _FerrySimSeaAnchorLo;       // anchor (east, north): remainder
float4 _FerrySimSeaClip;           // (half size, enabled, unused, unused)
float4 _FerrySimSeaClipInverse;    // rel to clipmap local: x = dot(c.xy, rel), z = dot(c.zw, rel)
float4 _FerrySimSeaStill[FERRYSIM_SEA_STILL * FERRYSIM_SEA_STILL / 4];
float4 _FerrySimSeaStillGrid;      // (first node east, first node north, 1 / spacing, nodes per side - 1), rel
float4 _FerrySimSeaCoverage[FERRYSIM_SEA_COVERAGE * FERRYSIM_SEA_COVERAGE / 4];
float4 _FerrySimSeaCoverageGrid;   // (first cell east, first cell north, 1 / cell size, cells per side), rel
float4 _FerrySimWakeRect;          // (west edge, south edge) rel, (1 / width, 1 / height); z == 0: no wake
float _FerrySimTime;               // simulation render time, seconds
float4 _FerrySimSeaDelay[FERRYSIM_SEA_MAX_COMPONENTS];  // per component: (cos, sin) of its phase turn over the two foam delays
float4 _FerrySimSeaWind;           // (down-wind unit east, north, wind speed m/s, detail mean square slope); zero in calm air
float4 _FerrySimSeaFoam;           // (whitecap level, crest deviation at the anchor, sharpening per deviation, level without breakup)
float4 _FerrySimSeaDetail;         // roughness layers 0 and 1: (along, across) texture offsets
float4 _FerrySimSeaDetailStreak;   // streak layer (along, across) texture offsets; z: whitecap cover where not drawn
float4 _FerrySimSeaPatch;          // own-ship patch: xy its centre in clipmap object space, zw the ship (east, north) rel
float4 _FerrySimSeaPatchShape;     // own-ship patch: (filter start, filter, blend, seam radius); all zero: no patch
#define FERRYSIM_SEA_PATCH_SPACING 0.5 // the own-ship patch's vertex spacing, SeaShipPatch.Spacing

// The detail frame's tiles (SeaDetailFrame.AlongTile and AcrossTile): change both together.
#define FERRYSIM_SEA_DETAIL0 float2(4.1, 5.3)
#define FERRYSIM_SEA_DETAIL1 float2(1.55, 2.0)
#define FERRYSIM_SEA_STREAK float2(70.0, 7.0)
TEXTURE2D(_FerrySimWakeTexture);   // r: wake height (m), g: foam (0..1); u east, v north
SAMPLER(sampler_FerrySimWakeTexture);

float SeaSmoothStep(float edge0, float edge1, float x)
{
	float t = saturate((x - edge0) / (edge1 - edge0));
	return t * t * (3.0 - 2.0 * t);
}

// 1 inside the fade start, 0 from the fade end out (Chebyshev distance from the clipmap centre).
float SeaFade(float chebyshev)
{
	return 1.0 - SeaSmoothStep(_FerrySimSeaParams.y, _FerrySimSeaParams.z, chebyshev);
}

// The vertex spacing the level-of-detail filter assumes: never finer than the clipmap ring's real spacing, continuous.
float SeaFilterSpacing(float chebyshev)
{
	return chebyshev <= 32.0 ? clamp(chebyshev / 16.0, 1.0, 2.0) : min(1.0 + chebyshev / 32.0, 8.0);
}

// The clipmap ring at a Chebyshev distance (a boundary belongs to the finer ring): its vertex spacing, the half size of
// the finer square inside it (0 for the innermost ring) and its own half size. SeaClipmapLayout.RingSpacing and
// RingOuterHalf.
void SeaClipmapRing(float chebyshev, out float spacing, out float inner, out float outer)
{
	if (chebyshev <= 32.0)
	{
		spacing = 1.0;
		inner = 0.0;
		outer = 32.0;
	}
	else if (chebyshev <= 96.0)
	{
		spacing = 2.0;
		inner = 32.0;
		outer = 96.0;
	}
	else if (chebyshev <= 224.0)
	{
		spacing = 4.0;
		inner = 96.0;
		outer = 224.0;
	}
	else
	{
		spacing = 8.0;
		inner = 224.0;
		outer = 576.0;
	}
}

// Barycentric weights of p in the triangle (a, b, c); a degenerate triangle gives weights no point lies inside.
float3 SeaBarycentric(float2 p, float2 a, float2 b, float2 c)
{
	float det = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
	if (abs(det) < 1e-6)
	{
		return float3(-1.0, -1.0, 3.0);
	}

	float l1 = ((b.y - c.y) * (p.x - c.x) + (c.x - b.x) * (p.y - c.y)) / det;
	float l2 = ((c.y - a.y) * (p.x - c.x) + (a.x - c.x) * (p.y - c.y)) / det;
	return float3(l1, l2, 1.0 - l1 - l2);
}

float SeaMinimum(float3 v)
{
	return min(v.x, min(v.y, v.z));
}

// The clipmap mesh's triangle under an object-space point, as SeaClipmapLayout.Build triangulates (cells split
// south-west to north-east; a cell along a finer ring fanned from the midpoint of its inner edge), and the point's
// barycentric weights in it. SeaSurfaceEvaluator.ClipmapTriangle mirrors it.
void SeaClipmapTriangle(float2 p, out float2 a, out float2 b, out float2 c, out float3 weights)
{
	float spacing;
	float inner;
	float outer;
	SeaClipmapRing(max(abs(p.x), abs(p.y)), spacing, inner, outer);
	float2 o = clamp(floor(p / spacing) * spacing, -outer, outer - spacing);
	float2 sw = o;
	float2 nw = o + float2(0.0, spacing);
	float2 ne = o + float2(spacing, spacing);
	float2 se = o + float2(spacing, 0.0);
	float halfSpacing = 0.5 * spacing;
	bool fan = false;
	float2 m = float2(0.0, 0.0);
	if (inner > 0.0)
	{
		bool spansZ = sw.y >= -inner - 1e-3 && nw.y <= inner + 1e-3;
		bool spansX = sw.x >= -inner - 1e-3 && se.x <= inner + 1e-3;
		if (abs(sw.x - inner) < 1e-3 && spansZ) { m = float2(inner, o.y + halfSpacing); fan = true; }
		else if (abs(se.x + inner) < 1e-3 && spansZ) { m = float2(-inner, o.y + halfSpacing); fan = true; }
		else if (abs(sw.y - inner) < 1e-3 && spansX) { m = float2(o.x + halfSpacing, inner); fan = true; }
		else if (abs(nw.y + inner) < 1e-3 && spansX) { m = float2(o.x + halfSpacing, -inner); fan = true; }
	}

	if (fan)
	{
		// The fan's three triangles; the fourth candidate, along the edge holding the midpoint, is degenerate.
		a = m;
		b = sw;
		c = nw;
		weights = SeaBarycentric(p, m, sw, nw);
		float3 w = SeaBarycentric(p, m, nw, ne);
		if (SeaMinimum(w) > SeaMinimum(weights)) { b = nw; c = ne; weights = w; }
		w = SeaBarycentric(p, m, ne, se);
		if (SeaMinimum(w) > SeaMinimum(weights)) { b = ne; c = se; weights = w; }
		w = SeaBarycentric(p, m, se, sw);
		if (SeaMinimum(w) > SeaMinimum(weights)) { b = se; c = sw; weights = w; }
		return;
	}

	a = sw;
	if (p.y - o.y >= p.x - o.x)
	{
		b = nw;
		c = ne;
	}
	else
	{
		b = ne;
		c = se;
	}

	weights = SeaBarycentric(p, a, b, c);
}

// Curvature drop of the ellipsoid below the clipmap's tangent plane at an object-space point (SeaClipmapLayout.CurvatureDrop).
float SeaCurvatureDrop(float2 local)
{
	return local.x * local.x / (2.0 * 6387800.0) + local.y * local.y / (2.0 * 6362600.0);
}

// Distance of a point (rel) from the own ship, metres.
float SeaPatchDistance(float2 rel)
{
	return length(rel - _FerrySimSeaPatch.zw);
}

// Whether the own-ship patch draws a point (rel): inside its seam. Where it does, the clipmap does not.
bool SeaPatchDraws(float2 rel)
{
	return _FerrySimSeaPatchShape.w > 0.0 && SeaPatchDistance(rel) < _FerrySimSeaPatchShape.w;
}

// The own-ship patch's turn toward the clipmap's filter: 0 inside the filter start (beyond the exact region by a
// triangle), 1 from the filter radius out.
float SeaPatchFilter(float distance)
{
	return SeaSmoothStep(_FerrySimSeaPatchShape.x, _FerrySimSeaPatchShape.y, distance);
}

// The own-ship patch's blend into the clipmap's drawn surface: 0 inside the filter radius, 1 from the blend radius out.
float SeaPatchBlend(float distance)
{
	return SeaSmoothStep(_FerrySimSeaPatchShape.y, _FerrySimSeaPatchShape.z, distance);
}

// Components shorter than four footprints fade out; two or fewer are gone. Footprint 0: no filter. The mesh uses
// its vertex spacing (SeaFilterSpacing); the fragment shader uses the pixel's size on the water (SeaPixelFootprint).
float SeaLod(float4 wave, float footprint)
{
	if (footprint <= 0.0)
	{
		return 1.0;
	}

	float k = sqrt(wave.x * wave.x + wave.y * wave.y);
	float wavelength = 6.2831853 / k;
	return SeaSmoothStep(2.0, 4.0, wavelength / footprint);
}

// How much of a wave's variance survives linear interpolation between vertices this far apart (the transfer of a
// triangle filter, sinc squared): crest peaks drawn through the mesh are flattened by it.
float SeaInterpolation(float wavelength, float spacing)
{
	float x = 3.14159265 * spacing / wavelength;
	float s = x > 1e-4 ? sin(x) / x : 1.0;
	return s * s;
}

// Height, its world gradient (d/dEast, d/dNorth), a crest measure (sum of A k cos: positive and large on steep crests)
// and the summed amplitude, all faded toward the clipmap edge. Also, for the wind's shading: the crest measure the two
// foam delays ago (faded), and the slope variance (sum of (A k)^2 / 2) of what is drawn here (as interpolated between
// vertices) and of all components, both unfaded.
void SeaEvaluateWind(float2 rel, float chebyshev, float footprint, out float height, out float2 gradient, out float crest, out float energy,
	out float4 wind)
{
	height = 0.0;
	gradient = float2(0.0, 0.0);
	crest = 0.0;
	energy = 0.0;
	wind = float4(0.0, 0.0, 0.0, 0.0);
	int count = (int)_FerrySimSeaParams.x;
	if (count <= 0)
	{
		return;
	}

	float2 g = clamp((rel - _FerrySimSeaGrid.xy) * _FerrySimSeaGrid.z, 0.0, _FerrySimSeaGrid.w);
	float2 cell = min(floor(g), _FerrySimSeaGrid.w - 1.0);
	float2 f = g - cell;
	int n00 = ((int)cell.y * FERRYSIM_SEA_GRID + (int)cell.x) * FERRYSIM_SEA_GROUPS;
	int n01 = n00 + FERRYSIM_SEA_GROUPS;
	int n10 = n00 + FERRYSIM_SEA_GRID * FERRYSIM_SEA_GROUPS;
	int n11 = n10 + FERRYSIM_SEA_GROUPS;
	int groups = (count + 3) / 4;
	[loop]
	for (int group = 0; group < groups; group++)
	{
		float4 a = lerp(lerp(_FerrySimSeaAmplitude[n00 + group], _FerrySimSeaAmplitude[n01 + group], f.x),
			lerp(_FerrySimSeaAmplitude[n10 + group], _FerrySimSeaAmplitude[n11 + group], f.x), f.y);
		[unroll]
		for (int j = 0; j < 4; j++)
		{
			int c = group * 4 + j;
			if (c < count)
			{
				float4 w = _FerrySimSeaWaves[c];
				float full = w.w * a[j];
				float amplitude = full * SeaLod(w, footprint);
				float phase = dot(w.xy, rel) + w.z;
				float s;
				float co;
				sincos(phase, s, co);
				float k = sqrt(w.x * w.x + w.y * w.y);
				float4 turn = _FerrySimSeaDelay[c];
				height += amplitude * co;
				gradient -= amplitude * s * w.xy;
				crest += amplitude * k * co;
				energy += abs(amplitude);
				// cos(phase + w d) = cos cos(w d) - sin sin(w d): the crest the delays ago, from the same sincos.
				wind.x += amplitude * k * (co * turn.x - s * turn.y);
				wind.y += amplitude * k * (co * turn.z - s * turn.w);
				float interpolated = amplitude * SeaInterpolation(6.2831853 / k, footprint);
				wind.z += 0.5 * interpolated * interpolated * k * k;
				wind.w += 0.5 * full * full * k * k;
			}
		}
	}

	float fade = SeaFade(chebyshev);
	height *= fade;
	gradient *= fade;
	crest *= fade;
	energy *= fade;
	wind.xy *= fade;
}

// SeaEvaluateWind with each component's level-of-detail weight moved a fraction t of the way from the footprint's toward
// another's (the own-ship patch turning from full height toward the clipmap's filter). The same loop: keep them in step.
void SeaEvaluateWindToward(float2 rel, float chebyshev, float footprint, float toward, float t, out float height, out float2 gradient, out float crest, out float energy,
	out float4 wind)
{
	height = 0.0;
	gradient = float2(0.0, 0.0);
	crest = 0.0;
	energy = 0.0;
	wind = float4(0.0, 0.0, 0.0, 0.0);
	int count = (int)_FerrySimSeaParams.x;
	if (count <= 0)
	{
		return;
	}

	float2 g = clamp((rel - _FerrySimSeaGrid.xy) * _FerrySimSeaGrid.z, 0.0, _FerrySimSeaGrid.w);
	float2 cell = min(floor(g), _FerrySimSeaGrid.w - 1.0);
	float2 f = g - cell;
	int n00 = ((int)cell.y * FERRYSIM_SEA_GRID + (int)cell.x) * FERRYSIM_SEA_GROUPS;
	int n01 = n00 + FERRYSIM_SEA_GROUPS;
	int n10 = n00 + FERRYSIM_SEA_GRID * FERRYSIM_SEA_GROUPS;
	int n11 = n10 + FERRYSIM_SEA_GROUPS;
	int groups = (count + 3) / 4;
	[loop]
	for (int group = 0; group < groups; group++)
	{
		float4 a = lerp(lerp(_FerrySimSeaAmplitude[n00 + group], _FerrySimSeaAmplitude[n01 + group], f.x),
			lerp(_FerrySimSeaAmplitude[n10 + group], _FerrySimSeaAmplitude[n11 + group], f.x), f.y);
		[unroll]
		for (int j = 0; j < 4; j++)
		{
			int c = group * 4 + j;
			if (c < count)
			{
				float4 w = _FerrySimSeaWaves[c];
				float full = w.w * a[j];
				float amplitude = full * lerp(SeaLod(w, footprint), SeaLod(w, toward), t);
				float phase = dot(w.xy, rel) + w.z;
				float s;
				float co;
				sincos(phase, s, co);
				float k = sqrt(w.x * w.x + w.y * w.y);
				float4 turn = _FerrySimSeaDelay[c];
				height += amplitude * co;
				gradient -= amplitude * s * w.xy;
				crest += amplitude * k * co;
				energy += abs(amplitude);
				// cos(phase + w d) = cos cos(w d) - sin sin(w d): the crest the delays ago, from the same sincos.
				wind.x += amplitude * k * (co * turn.x - s * turn.y);
				wind.y += amplitude * k * (co * turn.z - s * turn.w);
				float interpolated = amplitude * SeaInterpolation(6.2831853 / k, lerp(footprint, toward, t));
				wind.z += 0.5 * interpolated * interpolated * k * k;
				wind.w += 0.5 * full * full * k * k;
			}
		}
	}

	float fade = SeaFade(chebyshev);
	height *= fade;
	gradient *= fade;
	crest *= fade;
	energy *= fade;
	wind.xy *= fade;
}

void SeaEvaluate(float2 rel, float chebyshev, float footprint, out float height, out float2 gradient, out float crest, out float energy)
{
	float4 wind;
	SeaEvaluateWind(rel, chebyshev, footprint, height, gradient, crest, energy, wind);
}

// Slope, crest and summed amplitude of the short components the mesh filtered out at this point (mesh footprint) but the
// pixel still resolves (pixel footprint), for per-pixel shading on top of the vertex values. Components are packed
// shortest first, so the loop stops at the first one the mesh draws fully.
void SeaEvaluateShortWind(float2 rel, float chebyshev, float meshFootprint, float pixelFootprint, out float2 gradient, out float crest, out float energy,
	out float3 wind)
{
	gradient = float2(0.0, 0.0);
	crest = 0.0;
	energy = 0.0;
	wind = float3(0.0, 0.0, 0.0);
	int count = (int)_FerrySimSeaParams.x;
	float fade = SeaFade(chebyshev);
	if (count <= 0 || fade <= 0.0)
	{
		return;
	}

	float2 g = clamp((rel - _FerrySimSeaGrid.xy) * _FerrySimSeaGrid.z, 0.0, _FerrySimSeaGrid.w);
	float2 cell = min(floor(g), _FerrySimSeaGrid.w - 1.0);
	float2 f = g - cell;
	int n00 = ((int)cell.y * FERRYSIM_SEA_GRID + (int)cell.x) * FERRYSIM_SEA_GROUPS;
	int n01 = n00 + FERRYSIM_SEA_GROUPS;
	int n10 = n00 + FERRYSIM_SEA_GRID * FERRYSIM_SEA_GROUPS;
	int n11 = n10 + FERRYSIM_SEA_GROUPS;
	float meshLimit = 4.0 * meshFootprint;
	float pixelLimit = 2.0 * pixelFootprint;
	if (pixelLimit >= meshLimit)
	{
		return;
	}

	int groups = (count + 3) / 4;
	bool done = false;
	[loop]
	for (int group = 0; group < groups && !done; group++)
	{
		// Skip a group the pixel cannot resolve at all: its longest component is still too short.
		float4 last = _FerrySimSeaWaves[min(group * 4 + 3, count - 1)];
		if (6.2831853 / sqrt(last.x * last.x + last.y * last.y) <= pixelLimit)
		{
			continue;
		}

		float4 a = lerp(lerp(_FerrySimSeaAmplitude[n00 + group], _FerrySimSeaAmplitude[n01 + group], f.x),
			lerp(_FerrySimSeaAmplitude[n10 + group], _FerrySimSeaAmplitude[n11 + group], f.x), f.y);
		[unroll]
		for (int j = 0; j < 4; j++)
		{
			int c = group * 4 + j;
			float4 w = _FerrySimSeaWaves[c];
			float k = sqrt(w.x * w.x + w.y * w.y);
			float wavelength = 6.2831853 / k;
			if (c >= count || wavelength >= meshLimit)
			{
				done = true;
			}
			else if (wavelength > pixelLimit)
			{
				float meshWeight = SeaLod(w, meshFootprint);
				float weight = max(SeaLod(w, pixelFootprint) - meshWeight, 0.0);
				float amplitude = w.w * a[j] * weight;
				float s;
				float co;
				sincos(dot(w.xy, rel) + w.z, s, co);
				float4 turn = _FerrySimSeaDelay[c];
				gradient -= amplitude * s * w.xy;
				crest += amplitude * k * co;
				energy += abs(amplitude);
				wind.x += amplitude * k * (co * turn.x - s * turn.y);
				wind.y += amplitude * k * (co * turn.z - s * turn.w);
				// What this adds to the drawn slope variance on top of the mesh's share (unfaded).
				float meshAmplitude = w.w * a[j] * meshWeight * SeaInterpolation(wavelength, meshFootprint);
				wind.z += 0.5 * k * k * ((amplitude + meshAmplitude) * (amplitude + meshAmplitude) - meshAmplitude * meshAmplitude);
			}
		}
	}

	gradient *= fade;
	crest *= fade;
	energy *= fade;
	wind.xy *= fade;
}

void SeaEvaluateShort(float2 rel, float chebyshev, float meshFootprint, float pixelFootprint, out float2 gradient, out float crest, out float energy)
{
	float3 wind;
	SeaEvaluateShortWind(rel, chebyshev, meshFootprint, pixelFootprint, gradient, crest, energy, wind);
}

// The waves' height alone (what SeaSurfaceEvaluator.Height mirrors).
float SeaHeight(float2 rel, float chebyshev, float footprint)
{
	float height;
	float2 gradient;
	float crest;
	float energy;
	SeaEvaluate(rel, chebyshev, footprint, height, gradient, crest, energy);
	return height;
}

float SeaStillNode(int index)
{
	return _FerrySimSeaStill[index >> 2][index & 3];
}

// Still-water ellipsoidal height (datum plus tide), bilinear on the datum's lattice nodes, clamped to the grid.
float SeaStillHeight(float2 rel)
{
	float2 g = clamp((rel - _FerrySimSeaStillGrid.xy) * _FerrySimSeaStillGrid.z, 0.0, _FerrySimSeaStillGrid.w);
	float2 cell = min(floor(g), _FerrySimSeaStillGrid.w - 1.0);
	float2 f = g - cell;
	int i = (int)cell.y * FERRYSIM_SEA_STILL + (int)cell.x;
	float south = lerp(SeaStillNode(i), SeaStillNode(i + 1), f.x);
	float north = lerp(SeaStillNode(i + FERRYSIM_SEA_STILL), SeaStillNode(i + FERRYSIM_SEA_STILL + 1), f.x);
	return lerp(south, north, f.y);
}

// Whether the clipmap draws the 100 m cell under a point: the cells the harbor water patches draw.
bool SeaCovered(float2 rel)
{
	float2 cell = floor((rel - _FerrySimSeaCoverageGrid.xy) * _FerrySimSeaCoverageGrid.z);
	if (cell.x < 0.0 || cell.y < 0.0 || cell.x >= _FerrySimSeaCoverageGrid.w || cell.y >= _FerrySimSeaCoverageGrid.w)
	{
		return false;
	}

	int i = (int)cell.y * FERRYSIM_SEA_COVERAGE + (int)cell.x;
	return _FerrySimSeaCoverage[i >> 2][i & 3] > 0.5;
}

// Chebyshev distance of a point from the clipmap centre, in the clipmap's own axes (what the mesh uses per vertex).
float SeaChebyshev(float2 rel)
{
	float2 local = float2(dot(_FerrySimSeaClipInverse.xy, rel), dot(_FerrySimSeaClipInverse.zw, rel));
	return max(abs(local.x), abs(local.y));
}

// Size of one pixel on the water, metres, from the screen-space derivatives of rel. Take it before any discard.
float SeaPixelFootprint(float2 rel)
{
	return max(length(ddx(rel)), length(ddy(rel)));
}

// True inside the square the clipmap draws, where far-field patches must not draw.
bool SeaInsideClip(float2 rel)
{
	if (_FerrySimSeaClip.y < 0.5)
	{
		return false;
	}

	float2 local = float2(dot(_FerrySimSeaClipInverse.xy, rel), dot(_FerrySimSeaClipInverse.zw, rel));
	return max(abs(local.x), abs(local.y)) < _FerrySimSeaClip.x;
}

// Wake height (m) and foam (0..1) at a point; zero with no wake set, without sampling the texture.
float2 SeaWake(float2 rel)
{
	if (_FerrySimWakeRect.z <= 0.0)
	{
		return float2(0.0, 0.0);
	}

	float2 uv = (rel - _FerrySimWakeRect.xy) * _FerrySimWakeRect.zw;
	if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0)
	{
		return float2(0.0, 0.0);
	}

	return SAMPLE_TEXTURE2D_LOD(_FerrySimWakeTexture, sampler_FerrySimWakeTexture, uv, 0).rg;
}

#endif
