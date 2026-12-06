// Draws wakes into the camera-centred wake target (WakeRenderer): pieces hugging each source's wedge (WakeSources.Pieces),
// additive, red = wake height (m), green = foam (0..1). Each source draws at its own depth with ZTest NotEqual and ZWrite On,
// so where its pieces overlap a texel is shaded and added once, whichever way the platform's depth runs. Each fragment blends
// the core's Kelvin pattern (KelvinWake) from the segments of its source's track near it, as TrafficWakeField does.
// WakeShaderMirror is this shader on the CPU, operation for operation, up to the foam's breakup by the ripple noise (the last
// step, GPU only); change both together. The constants come from the core through _WakeKelvin* and _WakeFoam*, set by
// WakeRenderer.
Shader "Hidden/FerrySim/WakeRibbon"
{
	SubShader
	{
		Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }

		Pass
		{
			Name "Wake"
			ZTest NotEqual
			ZWrite On
			Cull Off
			Blend One One

			HLSLPROGRAM
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma target 3.5

			#define WAKE_SOURCES 24
			#define WAKE_POINTS 17
			#define WAKE_TWO_PI 6.28318530718

			float4 _WakePoints[WAKE_SOURCES * WAKE_POINTS];   // north, east relative to the target centre (m), age (s), speed (m/s)
			float4 _WakeAlong[WAKE_SOURCES * WAKE_POINTS];    // x: distance astern along the track (m)
			float4 _WakeSource[WAKE_SOURCES];                 // point count, length (m), size scale (m), beam (m)
			float4 _WakeTransform;                            // x: 1 / half size (1/m), y: clip-space y sign, z: seam width (m)
			float4 _WakeKelvin0;                              // half angle, edge width (rad), tan of the outer edge, transverse share
			float4 _WakeKelvin1;                              // amplitude coefficient, high Froude, near field, gravity
			float4 _WakeKelvin2;                              // speed cut-off, full speed (m/s), age limit, age fade start (s)
			float4 _WakeKelvin3;                              // shortest wave, short wave full (m), tan of the half angle, narrowest edge (m)
			float4 _WakeFoam0;                                // foam life (s), spread, full-foam speed (m/s), cusp foam width (rad)
			float4 _WakeFoam1;                                // cusp crest height (m), cusp foam share
			float4 _WakeNoiseOrigin;                          // target centre east, north modulo the noise period (m); 1 / large tile, 1 / small tile (1/m)
			Texture2D _WakeNoise;                             // the water's ripple normal map: tangent x, y in r, g
			SamplerState sampler_linear_repeat;

			struct Attributes
			{
				float3 positionOS : POSITION;   // x east, y north, relative to the target centre (m)
				float2 uv : TEXCOORD0;          // x: source slot
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				float2 rel : TEXCOORD0;         // north, east
				nointerpolation float slot : TEXCOORD1;
			};

			Varyings Vert(Attributes input)
			{
				Varyings output;
				// Each source at its own depth, exact in float and in a 16- or 24-bit depth buffer, never the cleared value.
				output.positionCS = float4(input.positionOS.x * _WakeTransform.x, input.positionOS.y * _WakeTransform.x * _WakeTransform.y,
					(floor(input.uv.x + 0.5) + 4.0) / 64.0, 1.0);
				output.rel = float2(input.positionOS.y, input.positionOS.x);
				output.slot = input.uv.x;
				return output;
			}

			float WakeSmooth(float u)
			{
				u = saturate(u);
				return u * u * (3.0 - 2.0 * u);
			}

			float WakeSpeedFade(float speed)
			{
				return speed <= _WakeKelvin2.x ? 0.0 : speed >= _WakeKelvin2.y ? 1.0 : WakeSmooth((speed - _WakeKelvin2.x) / (_WakeKelvin2.y - _WakeKelvin2.x));
			}

			float WakeAgeFade(float age)
			{
				return age <= _WakeKelvin2.w ? 1.0 : age >= _WakeKelvin2.z ? 0.0 : 1.0 - WakeSmooth((age - _WakeKelvin2.w) / (_WakeKelvin2.z - _WakeKelvin2.w));
			}

			float WakeShortWave(float wavelength)
			{
				return wavelength <= _WakeKelvin3.x ? 0.0 : wavelength >= _WakeKelvin3.y ? 1.0 : WakeSmooth((wavelength - _WakeKelvin3.x) / (_WakeKelvin3.y - _WakeKelvin3.x));
			}

			float WakeCos(float phase)
			{
				return cos(phase - WAKE_TWO_PI * floor(phase * (1.0 / WAKE_TWO_PI)));
			}

			float WakeCuspAmplitude(float speed, float length, float size)
			{
				float froude = speed / sqrt(_WakeKelvin1.w * length);
				float high = froude / _WakeKelvin1.y;
				return _WakeKelvin1.x * size * froude * sqrt(froude) / (1.0 + high * high);
			}

			float WakeHeight(float along, float offset, float age, float speed, float length, float size)
			{
				if (!(speed >= _WakeKelvin2.x) || !(age < _WakeKelvin2.z) || !(along > 0.0) || !(offset >= 0.0) || !(length > 0.0) || !(size > 0.0))
				{
					return 0.0;
				}

				float inner = along * _WakeKelvin3.z;
				float width = max(along * (_WakeKelvin0.z - _WakeKelvin3.z), _WakeKelvin3.w);
				if (!(offset < inner + width))
				{
					return 0.0;
				}

				float edge = offset <= inner ? 1.0 : 1.0 - WakeSmooth((offset - inner) / width);
				float tanPhi = offset / along;
				float c = tanPhi < _WakeKelvin3.z ? atan(tanPhi) / _WakeKelvin0.x : 1.0;
				float tanCusp = min(tanPhi, _WakeKelvin3.z);
				float k0 = _WakeKelvin1.w / (speed * speed);
				float discriminant = 1.0 - 8.0 * tanCusp * tanCusp;
				float root = discriminant > 0.0 ? sqrt(discriminant) : 0.0;

				float tT = 2.0 * tanCusp / (1.0 + root);
				float sumT = 1.0 + tT * tT;
				float phaseT = k0 * along * sqrt(sumT) * (1.0 - tT * tanPhi);
				float weightT = _WakeKelvin0.w * (1.0 - 0.5 * c * c) * WakeShortWave(WAKE_TWO_PI / (k0 * sumT));
				float sum = weightT * WakeCos(phaseT);

				float c2 = c * c;
				float weightD = (1.0 - 0.5 * _WakeKelvin0.w) * c2 * c2;
				if (weightD > 1e-6)
				{
					float tD = (1.0 + root) / (4.0 * tanCusp);
					float sumD = 1.0 + tD * tD;
					float waveD = WAKE_TWO_PI / (k0 * sumD);
					if (waveD > _WakeKelvin3.x)
					{
						float phaseD = k0 * along * sqrt(sumD) * (1.0 - tD * tanPhi);
						sum += weightD * WakeShortWave(waveD) * WakeCos(phaseD);
					}
				}

				float distance = max(along, _WakeKelvin1.z * length) / length;
				float amplitude = WakeCuspAmplitude(speed, length, size) / pow(distance, 1.0 / 3.0) * WakeSmooth(along / length) *
					WakeSpeedFade(speed) * WakeAgeFade(age) * edge;
				return amplitude * sum;
			}

			// The turbulent band behind the stern, widening and thinning astern, and foam on the wave crests along the cusp lines;
			// all fading with age.
			float WakeFoam(float along, float offset, float age, float speed, float length, float beam, float height)
			{
				if (!(speed >= _WakeKelvin2.x) || !(age < _WakeKelvin2.z) || !(along > 0.0) || !(length > 0.0))
				{
					return 0.0;
				}

				float life = WakeSpeedFade(speed) * (1.0 - WakeSmooth(age / _WakeFoam0.x));
				float width = 0.5 * beam + _WakeFoam0.y * along;
				float band = (1.0 - WakeSmooth(offset / width)) * sqrt(0.5 * beam / width) * saturate(speed / _WakeFoam0.z);
				float angle = atan(offset / along);
				float cusp = saturate(1.0 - abs(angle - _WakeKelvin0.x) / _WakeFoam0.w);
				float crest = saturate(height / _WakeFoam1.x);
				return life * max(band, _WakeFoam1.y * cusp * crest);
			}

			// The foam broken into patches: strong foam stays whole, weaker foam keeps only where the ripple noise is high.
			float WakeBreakup(float foam, float north, float east)
			{
				float2 world = float2(east, north) + _WakeNoiseOrigin.xy;
				float a = _WakeNoise.SampleLevel(sampler_linear_repeat, world * _WakeNoiseOrigin.z, 0.0).r;
				float b = _WakeNoise.SampleLevel(sampler_linear_repeat, world.yx * _WakeNoiseOrigin.w, 0.0).g;
				float noise = saturate(0.5 + 1.6 * ((a - 0.5) + (b - 0.5)));
				return foam * saturate((noise + foam - 0.6) / 0.3);
			}

			// Squared distance to segment i, its line's foot (fraction, unclamped) and how far past the segment's ends the foot lies, m.
			float WakeSegment(int i, float north, float east, out float foot, out float past)
			{
				float4 a = _WakePoints[i];
				float4 b = _WakePoints[i + 1];
				float dn = b.x - a.x;
				float de = b.y - a.y;
				float rn = north - a.x;
				float re = east - a.y;
				float length2 = dn * dn + de * de;
				foot = length2 > 0.0 ? (rn * dn + re * de) / length2 : 0.0;
				float s = saturate(foot);
				past = (foot < 0.0 ? -foot : foot > 1.0 ? foot - 1.0 : 0.0) * (_WakeAlong[i + 1].x - _WakeAlong[i].x);
				float qn = rn - s * dn;
				float qe = re - s * de;
				return qn * qn + qe * qe;
			}

			// Height and foam from the point a fraction s along segment i's line.
			float2 WakeAt(float4 source, int i, float s, float north, float east)
			{
				float4 p = _WakePoints[i];
				float4 q = _WakePoints[i + 1];
				float fn = p.x + s * (q.x - p.x);
				float fe = p.y + s * (q.y - p.y);
				float offset = sqrt((north - fn) * (north - fn) + (east - fe) * (east - fe));
				float age = p.z + s * (q.z - p.z);
				float speed = p.w + s * (q.w - p.w);
				float along = _WakeAlong[i].x + s * (_WakeAlong[i + 1].x - _WakeAlong[i].x);
				float height = WakeHeight(along, offset, age, speed, source.y, source.z);
				return float2(height, WakeFoam(along, offset, age, speed, source.y, source.w, height));
			}

			float WakeFade(float u)
			{
				return u <= 0.0 ? 1.0 : u >= 1.0 ? 0.0 : 1.0 - u * u * (3.0 - 2.0 * u);
			}

			// Keeps a segment that may share in the blend: up to four, in segment order.
			void WakeKeep(inout int kept, inout int4 index, inout float4 d2s, inout float4 feet, int i, float d2, float foot)
			{
				if (kept == 0) { index.x = i; d2s.x = d2; feet.x = foot; }
				else if (kept == 1) { index.y = i; d2s.y = d2; feet.y = foot; }
				else if (kept == 2) { index.z = i; d2s.z = d2; feet.z = foot; }
				else if (kept == 3) { index.w = i; d2s.w = d2; feet.w = foot; }
				kept++;
			}

			// How far past segment i's ends its line's foot lies, m (WakeSegment's past).
			float WakePast(int i, float foot)
			{
				return (foot < 0.0 ? -foot : foot > 1.0 ? foot - 1.0 : 0.0) * (_WakeAlong[i + 1].x - _WakeAlong[i].x);
			}

			// Adds segment i's share of the blend.
			void WakeShare(float4 source, int i, float d2, float foot, float north, float east, float nearestDistance, float reach2, float seam,
				inout float2 sum, inout float weights, inout float most)
			{
				float past = WakePast(i, foot);
				if (!(d2 < reach2) || !(past < seam))
				{
					return;
				}

				float weight = WakeFade((sqrt(d2) - nearestDistance) / seam) * WakeFade(past / seam);
				if (!(weight > 0.0))
				{
					return;
				}

				weights += weight;
				most = max(most, weight);
				sum += weight * WakeAt(source, i, foot, north, east);
			}

			// The segments near the fragment, blended as TrafficWakeField.At blends them. The first pass finds the nearest segment
			// and keeps, in order, every segment that could still be within the seam width of it (never fewer than the blend
			// takes: the nearest only shrinks); the blend then visits only those, or all segments again if more than four were kept.
			float4 Frag(Varyings input) : SV_Target
			{
				int slot = (int)(input.slot + 0.5);
				float4 source = _WakeSource[slot];
				int count = (int)(source.x + 0.5);
				if (count < 2)
				{
					return float4(0.0, 0.0, 0.0, 0.0);
				}

				int first = slot * WAKE_POINTS;
				float north = input.rel.x;
				float east = input.rel.y;
				float seam = _WakeTransform.z;
				float nearest2 = 3.402823e38;
				float keep2 = 3.402823e38;
				int nearest = 0;
				float nearestFoot = 0.0;
				int kept = 0;
				int4 keptIndex = int4(0, 0, 0, 0);
				float4 keptD2 = float4(0.0, 0.0, 0.0, 0.0);
				float4 keptFoot = float4(0.0, 0.0, 0.0, 0.0);
				float4 a = _WakePoints[first];
				// Unrolled, so the point loads issue together; short, with no wake evaluation inside.
				[unroll]
				for (int j = 0; j < WAKE_POINTS - 1; j++)
				{
					if (j + 1 >= count)
					{
						break;
					}

					float4 b = _WakePoints[first + j + 1];
					float dn = b.x - a.x;
					float de = b.y - a.y;
					float rn = north - a.x;
					float re = east - a.y;
					float length2 = dn * dn + de * de;
					float foot = length2 > 0.0 ? (rn * dn + re * de) / length2 : 0.0;
					float s = saturate(foot);
					float qn = rn - s * dn;
					float qe = re - s * de;
					float d2 = qn * qn + qe * qe;
					if (d2 < nearest2)
					{
						nearest2 = d2;
						nearest = j;
						nearestFoot = s;
						float keep = sqrt(d2) + seam;
						keep2 = keep * keep;
					}

					if (d2 < keep2)
					{
						WakeKeep(kept, keptIndex, keptD2, keptFoot, j, d2, foot);
					}

					a = b;
				}

				// Exactly zero far off the track: every candidate's foot is at least sqrt(nearest² − seam²) off its line, beyond the
				// widest the wedge (from up to a seam width past the oldest point), its narrowest edge and the stern foam reach.
				float outer = (_WakeAlong[first + count - 1].x + seam) * _WakeKelvin0.z + _WakeKelvin3.w + 0.5 * source.w;
				if (nearest2 >= outer * outer + seam * seam)
				{
					return float4(0.0, 0.0, 0.0, 0.0);
				}

				float nearestDistance = sqrt(nearest2);
				float reach = nearestDistance + seam;
				float reach2 = reach * reach;
				float2 sum = float2(0.0, 0.0);
				float weights = 0.0;
				float most = 0.0;
				if (kept <= 4)
				{
					if (kept > 0) WakeShare(source, first + keptIndex.x, keptD2.x, keptFoot.x, north, east, nearestDistance, reach2, seam, sum, weights, most);
					if (kept > 1) WakeShare(source, first + keptIndex.y, keptD2.y, keptFoot.y, north, east, nearestDistance, reach2, seam, sum, weights, most);
					if (kept > 2) WakeShare(source, first + keptIndex.z, keptD2.z, keptFoot.z, north, east, nearestDistance, reach2, seam, sum, weights, most);
					if (kept > 3) WakeShare(source, first + keptIndex.w, keptD2.w, keptFoot.w, north, east, nearestDistance, reach2, seam, sum, weights, most);
				}
				else
				{
					float foot;
					float past;
					[loop]
					for (int k = 0; k < WAKE_POINTS - 1; k++)
					{
						if (k + 1 >= count)
						{
							break;
						}

						float d2 = WakeSegment(first + k, north, east, foot, past);
						WakeShare(source, first + k, d2, foot, north, east, nearestDistance, reach2, seam, sum, weights, most);
					}
				}

				float rest = 1.0 - most;
				if (rest > 0.0)
				{
					weights += rest;
					sum += rest * WakeAt(source, first + nearest, nearestFoot, north, east);
				}

				sum /= weights;
				return float4(sum.x, WakeBreakup(sum.y, north, east), 0.0, 0.0);
			}
			ENDHLSL
		}
	}

	Fallback Off
}
