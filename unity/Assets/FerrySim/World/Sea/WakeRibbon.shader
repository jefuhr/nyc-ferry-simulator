// Draws wakes into the camera-centred wake target (WakeRenderer): one quad per source, additive, red = wake height (m),
// green = foam (0..1). Each fragment blends the core's Kelvin pattern (KelvinWake) from the segments of its source's track
// near it, as TrafficWakeField does. WakeShaderMirror is this shader on the CPU, operation for operation; change both together.
// The constants come from the core through _WakeKelvin* and _WakeFoam*, set by WakeRenderer.
Shader "Hidden/FerrySim/WakeRibbon"
{
	SubShader
	{
		Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }

		Pass
		{
			Name "Wake"
			ZTest Always
			ZWrite Off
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
			float4 _WakeFoam1;                                // cusp foam height (m), cusp foam share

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
				output.positionCS = float4(input.positionOS.x * _WakeTransform.x, input.positionOS.y * _WakeTransform.x * _WakeTransform.y, 0.5, 1.0);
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

			float WakeFoam(float along, float offset, float age, float speed, float length, float size, float beam)
			{
				if (!(speed >= _WakeKelvin2.x) || !(age < _WakeKelvin2.z) || !(along > 0.0) || !(length > 0.0))
				{
					return 0.0;
				}

				float life = WakeSpeedFade(speed) * (1.0 - WakeSmooth(age / _WakeFoam0.x));
				float stern = saturate(1.0 - offset / (0.5 * beam + _WakeFoam0.y * along)) * saturate(speed / _WakeFoam0.z);
				float angle = atan(offset / along);
				float cusp = saturate(1.0 - abs(angle - _WakeKelvin0.x) / _WakeFoam0.w);
				float distance = max(along, _WakeKelvin1.z * length) / length;
				float strength = saturate(WakeCuspAmplitude(speed, length, size) / pow(distance, 1.0 / 3.0) / _WakeFoam1.x);
				return life * max(stern, _WakeFoam1.y * cusp * strength);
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
				return float2(WakeHeight(along, offset, age, speed, source.y, source.z), WakeFoam(along, offset, age, speed, source.y, source.z, source.w));
			}

			float WakeFade(float u)
			{
				return u <= 0.0 ? 1.0 : u >= 1.0 ? 0.0 : 1.0 - u * u * (3.0 - 2.0 * u);
			}

			// The segments near the fragment, blended as TrafficWakeField.At blends them.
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
				int nearest = 0;
				float nearestFoot = 0.0;
				float foot;
				float past;
				[loop]
				for (int j = 0; j < WAKE_POINTS - 1; j++)
				{
					if (j + 1 >= count)
					{
						break;
					}

					float d2 = WakeSegment(first + j, north, east, foot, past);
					if (d2 < nearest2)
					{
						nearest2 = d2;
						nearest = j;
						nearestFoot = saturate(foot);
					}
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
				[loop]
				for (int k = 0; k < WAKE_POINTS - 1; k++)
				{
					if (k + 1 >= count)
					{
						break;
					}

					float d2 = WakeSegment(first + k, north, east, foot, past);
					if (!(d2 < reach2) || !(past < seam))
					{
						continue;
					}

					float weight = WakeFade((sqrt(d2) - nearestDistance) / seam) * WakeFade(past / seam);
					if (!(weight > 0.0))
					{
						continue;
					}

					weights += weight;
					most = max(most, weight);
					sum += weight * WakeAt(source, first + k, foot, north, east);
				}

				float rest = 1.0 - most;
				if (rest > 0.0)
				{
					weights += rest;
					sum += rest * WakeAt(source, first + nearest, nearestFoot, north, east);
				}

				sum /= weights;
				return float4(sum.x, sum.y, 0.0, 0.0);
			}
			ENDHLSL
		}
	}

	Fallback Off
}
