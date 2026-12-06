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

// Height, its world gradient (d/dEast, d/dNorth), a crest measure (sum of A k cos: positive and large on steep crests)
// and the summed amplitude, all faded toward the clipmap edge.
void SeaEvaluate(float2 rel, float chebyshev, float footprint, out float height, out float2 gradient, out float crest, out float energy)
{
	height = 0.0;
	gradient = float2(0.0, 0.0);
	crest = 0.0;
	energy = 0.0;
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
				float amplitude = w.w * a[j] * SeaLod(w, footprint);
				float phase = dot(w.xy, rel) + w.z;
				float s;
				float co;
				sincos(phase, s, co);
				height += amplitude * co;
				gradient -= amplitude * s * w.xy;
				crest += amplitude * sqrt(w.x * w.x + w.y * w.y) * co;
				energy += abs(amplitude);
			}
		}
	}

	float fade = SeaFade(chebyshev);
	height *= fade;
	gradient *= fade;
	crest *= fade;
	energy *= fade;
}

// Slope, crest and summed amplitude of the short components the mesh filtered out at this point (mesh footprint) but the
// pixel still resolves (pixel footprint), for per-pixel shading on top of the vertex values. Components are packed
// shortest first, so the loop stops at the first one the mesh draws fully.
void SeaEvaluateShort(float2 rel, float chebyshev, float meshFootprint, float pixelFootprint, out float2 gradient, out float crest, out float energy)
{
	gradient = float2(0.0, 0.0);
	crest = 0.0;
	energy = 0.0;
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
				float weight = max(SeaLod(w, pixelFootprint) - SeaLod(w, meshFootprint), 0.0);
				float amplitude = w.w * a[j] * weight;
				float s;
				float co;
				sincos(dot(w.xy, rel) + w.z, s, co);
				gradient -= amplitude * s * w.xy;
				crest += amplitude * k * co;
				energy += abs(amplitude);
			}
		}
	}

	gradient *= fade;
	crest *= fade;
	energy *= fade;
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
