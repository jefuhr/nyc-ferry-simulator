// Draws wakes into the camera-centred wake target (WakeRenderer): pieces hugging each source's wedge (WakeSources.Pieces),
// additive, red = wake height (m), green = foam (0..1). Each source draws at its own depth with ZTest NotEqual and ZWrite On,
// so where its pieces overlap a texel is shaded and added once, whichever way the platform's depth runs. Each fragment blends
// the core's Kelvin pattern (KelvinWake) from the segments of its source's track near it, as TrafficWakeField does, faded to
// zero just inside the target's edge (WakeRenderer.EdgeFadeStart to EdgeFadeEnd).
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
			float4 _WakeAlong[WAKE_SOURCES * WAKE_POINTS];    // x: distance astern along the track (m), y: path, the phase built up along it (rad), z: 1 if the segment to the next point is still
			float4 _WakeSource[WAKE_SOURCES];                 // point count, length (m), size scale (m), beam (m)
			float4 _WakeTransform;                            // x: 1 / half size (1/m), y: clip-space y sign, z: seam width (m)
			float4 _WakeWindow;                               // rectangle pieces' reach past their segment's ends, window limit (m)
			float4 _WakeEdge;                                 // edge fade: start (m), 1 / width (1/m), end (m), Chebyshev from the centre
			float4 _WakeKelvin0;                              // half angle, edge width (rad), tan of the outer edge, transverse share
			float4 _WakeKelvin1;                              // amplitude coefficient, high Froude, near field, gravity
			float4 _WakeKelvin2;                              // speed cut-off, full speed (m/s), age limit, age fade start (s)
			float4 _WakeKelvin3;                              // shortest wave, short wave full (m), tan of the half angle, narrowest edge (m)
			float4 _WakeFoam0;                                // foam life (s), spread, full-foam speed (m/s), cusp foam width (rad)
			float4 _WakeFoam1;                                // cusp crest height (m), cusp foam share, cusp rounding (share of the half angle), tan where the rounding ends
			float4 _WakeNoiseOrigin;                          // target centre east, north modulo the noise period (m); 1 / large tile, 1 / small tile (1/m)
			Texture2D _WakeNoise;                             // the water's ripple normal map: tangent x, y in r, g
			SamplerState sampler_linear_repeat;

			struct Attributes
			{
				float3 positionOS : POSITION;   // x east, y north, relative to the target centre (m)
				float2 uv : TEXCOORD0;          // x: source slot, y: piece
				float2 window : TEXCOORD1;      // first and last segment, or (-1, half width) to work out here (WakeSources.Pieces)
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				float2 rel : TEXCOORD0;         // north, east
				nointerpolation float slot : TEXCOORD1;
				nointerpolation float2 window : TEXCOORD2;
			};

			// Whether segment j may be within the seam width of the nearest segment somewhere in the rectangle around the segment
			// from a (direction u) reaching s0..s1 along it and half across (WakeShaderMirror.SegmentNeeded).
			bool WakeSegmentNeeded(int j, float2 a, float2 u, float s0, float s1, float halfWidth, float limit)
			{
				float2 r = _WakePoints[j].xy - a;
				float2 q = _WakePoints[j + 1].xy - a;
				float sa = r.x * u.x + r.y * u.y;
				float sb = q.x * u.x + q.y * u.y;
				float gs = max(0.0, max(min(sa, sb) - s1, s0 - max(sa, sb)));
				float ha = -r.x * u.y + r.y * u.x;
				float hb = -q.x * u.y + q.y * u.x;
				float low = min(ha, hb);
				float high = max(ha, hb);
				float g0 = max(0.0, max(low + halfWidth, -halfWidth - high));
				float g1 = max(0.0, max(low - halfWidth, halfWidth - high));
				float least = min(sqrt(gs * gs + g0 * g0), sqrt(gs * gs + g1 * g1)) - halfWidth;
				return least <= limit;
			}

			// The segment window of rectangle piece k of the source in slot, halfWidth to a side (WakeShaderMirror.SegmentWindow).
			float2 WakeWindow(int slot, int k, float halfWidth)
			{
				int first = slot * WAKE_POINTS;
				int last = (int)(_WakeSource[slot].x + 0.5) - 2;
				float2 a = _WakePoints[first + k].xy;
				float2 d = _WakePoints[first + k + 1].xy - a;
				float segmentLength = sqrt(d.x * d.x + d.y * d.y);
				float2 u = segmentLength > 0.0 ? d / segmentLength : float2(1.0, 0.0);
				float s0 = -_WakeWindow.x;
				float s1 = segmentLength + _WakeWindow.x;
				int lo = 0;
				[loop]
				while (lo < last && !WakeSegmentNeeded(first + lo, a, u, s0, s1, halfWidth, _WakeWindow.y))
				{
					lo++;
				}

				int hi = last;
				[loop]
				while (hi > lo && !WakeSegmentNeeded(first + hi, a, u, s0, s1, halfWidth, _WakeWindow.y))
				{
					hi--;
				}

				return float2(lo, hi);
			}

			Varyings Vert(Attributes input)
			{
				Varyings output;
				// Each source at its own depth, exact in float and in a 16- or 24-bit depth buffer, never the cleared value.
				output.positionCS = float4(input.positionOS.x * _WakeTransform.x, input.positionOS.y * _WakeTransform.x * _WakeTransform.y,
					(floor(input.uv.x + 0.5) + 4.0) / 64.0, 1.0);
				output.rel = float2(input.positionOS.y, input.positionOS.x);
				output.slot = input.uv.x;
				output.window = input.window.x < -0.5 ? WakeWindow((int)(input.uv.x + 0.5), (int)(input.uv.y + 0.5), input.window.y) : input.window;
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

			// The phase built up from a segment's start to the fraction s of it, the speed running linearly from speed0 to speed1 and
			// held at no less than the cut-off (KelvinWake.Path).
			float WakePathPiece(float a, float b, float low, float high)
			{
				float w0 = a + b * low;
				float w1 = a + b * high;
				return w0 + w1 >= 2.0 * _WakeKelvin2.x ? (high - low) / (w0 * w1) : (high - low) / (_WakeKelvin2.x * _WakeKelvin2.x);
			}

			float WakePath(float speed0, float speed1, float length, float s)
			{
				if (s == 0.0 || !(length > 0.0))
				{
					return 0.0;
				}

				float low = s < 0.0 ? s : 0.0;
				float high = s < 0.0 ? 0.0 : s;
				float slope = speed1 - speed0;
				float crossing = slope != 0.0 ? (_WakeKelvin2.x - speed0) / slope : -1.0e30;
				float integral = crossing > low && crossing < high
					? WakePathPiece(speed0, slope, low, crossing) + WakePathPiece(speed0, slope, crossing, high)
					: WakePathPiece(speed0, slope, low, high);
				return (s < 0.0 ? -integral : integral) * _WakeKelvin1.w * length;
			}

			float WakeCuspShare(float u)
			{
				float r = _WakeFoam1.z;
				float d = u - (1.0 - r);
				return u <= 1.0 - r ? u : u >= 1.0 + r ? 1.0 : u - d * d / (4.0 * r);
			}

			// angle: atan(offset / along) where that is below the rounded cusp's end (_WakeFoam1.w), else anything at or beyond it.
			float WakeHeight(float along, float offset, float age, float speed, float length, float size, float path, float angle)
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
				// Past the rounded cusp the share is 1, with no arctangent to work out.
				float c = tanPhi >= _WakeFoam1.w ? 1.0 : WakeCuspShare(angle / _WakeKelvin0.x);
				float tanCusp = min(tanPhi, _WakeKelvin3.z);
				float k0 = _WakeKelvin1.w / (speed * speed);
				float kWave = max(k0, path / along);
				float discriminant = 1.0 - 8.0 * tanCusp * tanCusp;
				float root = discriminant > 0.0 ? sqrt(discriminant) : 0.0;

				float tT = 2.0 * tanCusp / (1.0 + root);
				float sumT = 1.0 + tT * tT;
				float phaseT = path * sqrt(sumT) * (1.0 - tT * tanPhi);
				float weightT = _WakeKelvin0.w * (1.0 - 0.5 * c * c) * WakeShortWave(WAKE_TWO_PI / (kWave * sumT));
				float sum = weightT * WakeCos(phaseT);

				float c2 = c * c;
				float weightD = (1.0 - 0.5 * _WakeKelvin0.w) * c2 * c2;
				if (weightD > 1e-6)
				{
					float tD = (1.0 + root) / (4.0 * tanCusp);
					float sumD = 1.0 + tD * tD;
					float waveD = WAKE_TWO_PI / (kWave * sumD);
					if (waveD > _WakeKelvin3.x)
					{
						float phaseD = path * sqrt(sumD) * (1.0 - tD * tanPhi);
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
			// angle as for WakeHeight: beyond the rounded cusp's end the cusp foam (narrower than the rounding) is zero anyway.
			float WakeFoam(float along, float offset, float age, float speed, float length, float beam, float height, float angle)
			{
				// No foam from its life on (as the life fade gives), with nothing more to work out.
				if (!(speed >= _WakeKelvin2.x) || !(age < _WakeFoam0.x) || !(along > 0.0) || !(length > 0.0))
				{
					return 0.0;
				}

				float life = WakeSpeedFade(speed) * (1.0 - WakeSmooth(age / _WakeFoam0.x));
				float width = 0.5 * beam + _WakeFoam0.y * along;
				float band = offset < width ? (1.0 - WakeSmooth(offset / width)) * sqrt(0.5 * beam / width) * saturate(speed / _WakeFoam0.z) : 0.0;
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
			// A segment where the vessel lay still (_WakeAlong.z, decided on the CPU in double) is out of reach.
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
				if (_WakeAlong[i].z != 0.0)
				{
					past = 3.402823e38;
					return 3.402823e38;
				}

				return qn * qn + qe * qe;
			}

			// Height and foam from the point a fraction s along segment i's line, for the source in slot.
			float2 WakeAt(int slot, int i, float s, float north, float east)
			{
				float4 source = _WakeSource[slot];
				float4 p = _WakePoints[i];
				float4 q = _WakePoints[i + 1];
				float fn = p.x + s * (q.x - p.x);
				float fe = p.y + s * (q.y - p.y);
				float offset = sqrt((north - fn) * (north - fn) + (east - fe) * (east - fe));
				float age = p.z + s * (q.z - p.z);
				float speed = p.w + s * (q.w - p.w);
				float segment = _WakeAlong[i + 1].x - _WakeAlong[i].x;
				float along = _WakeAlong[i].x + s * segment;
				float path = _WakeAlong[i].y + WakePath(p.w, q.w, segment, s);
				// One arctangent for both, and none past the rounded cusp (where neither needs it).
				float tanPhi = along > 0.0 ? offset / along : 0.0;
				float angle = tanPhi < _WakeFoam1.w ? atan(tanPhi) : 1.0e9;
				float height = WakeHeight(along, offset, age, speed, source.y, source.z, path, angle);
				return float2(height, WakeFoam(along, offset, age, speed, source.y, source.w, height, angle));
			}

			float WakeFade(float u)
			{
				return u <= 0.0 ? 1.0 : u >= 1.0 ? 0.0 : 1.0 - u * u * (3.0 - 2.0 * u);
			}

			// Keeps a segment that may share in the blend: up to four, in segment order, four bits each (few registers, which
			// lets more fragments run at once).
			void WakeKeep(inout int kept, inout uint packed, int i)
			{
				if (kept < 4)
				{
					packed |= (uint)i << (4 * kept);
				}

				kept++;
			}

			// The segments near the fragment, blended as TrafficWakeField.At blends them. Only the piece's window of segments is
			// visited: it holds the nearest and every segment within the seam width of it at any point of the piece. The first pass
			// finds the nearest segment and keeps, in order, every segment that could still be within the seam width of it (never
			// fewer than the blend takes: the nearest only shrinks); the blend then visits only those, or the whole window again if
			// more than four were kept.
			float4 Frag(Varyings input) : SV_Target
			{
				int slot = (int)(input.slot + 0.5);
				float4 source = _WakeSource[slot];
				int count = (int)(source.x + 0.5);
				if (count < 2)
				{
					return float4(0.0, 0.0, 0.0, 0.0);
				}

				// Nothing from the edge fade's end out (the edge texels stay zero for the water's clamped reads).
				float chebyshev = max(abs(input.rel.x), abs(input.rel.y));
				if (chebyshev >= _WakeEdge.z)
				{
					return float4(0.0, 0.0, 0.0, 0.0);
				}

				int first = slot * WAKE_POINTS;
				int lo = (int)(input.window.x + 0.5);
				int hi = min((int)(input.window.y + 0.5), count - 2);
				float north = input.rel.x;
				float east = input.rel.y;
				float seam = _WakeTransform.z;
				float nearest2 = 3.402823e38;
				float keep2 = 3.402823e38;
				int nearest = lo;
				float nearestFoot = 0.0;
				int kept = 0;
				uint packed = 0;
				float4 a = _WakePoints[first + lo];
				[loop]
				for (int j = lo; j <= hi; j++)
				{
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
					// A segment where the vessel lay still takes no share (as WakeSegment).
					float d2 = _WakeAlong[first + j].z != 0.0 ? 3.402823e38 : qn * qn + qe * qe;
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
						WakeKeep(kept, packed, j);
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
				// One loop with one wake evaluation: the kept segments in order (or, past four, every segment of the window), then
				// the nearest for the rest of the weight.
				int total = kept <= 4 ? kept : hi - lo + 1;
				[loop]
				for (int c = 0; c <= total; c++)
				{
					int i;
					float foot;
					float weight;
					if (c < total)
					{
						i = kept <= 4 ? (int)((packed >> (4 * c)) & 15u) : lo + c;
						float past;
						float d2 = WakeSegment(first + i, north, east, foot, past);
						if (!(d2 < reach2) || !(past < seam))
						{
							continue;
						}

						weight = WakeFade((sqrt(d2) - nearestDistance) / seam) * WakeFade(past / seam);
						if (!(weight > 0.0))
						{
							continue;
						}

						most = max(most, weight);
					}
					else
					{
						weight = 1.0 - most;
						if (!(weight > 0.0))
						{
							break;
						}

						i = nearest;
						foot = nearestFoot;
					}

					weights += weight;
					sum += weight * WakeAt(slot, first + i, foot, north, east);
				}

				sum /= weights;
				float fade = 1.0 - WakeSmooth((chebyshev - _WakeEdge.x) * _WakeEdge.y);
				// The breakup's noise is sampled only where there is foam to break up.
				return float4(sum.x * fade, sum.y > 0.0 ? WakeBreakup(sum.y, north, east) * fade : 0.0, 0.0, 0.0);
			}
			ENDHLSL
		}
	}

	Fallback Off
}
