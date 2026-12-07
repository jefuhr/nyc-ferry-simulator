using System;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Sea;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The wake shader (<c>FerrySim/WakeRibbon</c>, <c>WakeRibbon.shader</c>) on the CPU, in single precision with the
	/// shader's operations in the same order: the segments of each source's track near the point, then
	/// <see cref="KelvinWake"/>'s pattern, plus the foam. The tests hold it to the core's <see cref="TrafficWakeField"/> and to
	/// a GPU readback of the target. A change to either side must be made to both. The one step it leaves out is the shader's
	/// last: breaking the foam into patches with the ripple normal map, which only lowers foam where it is non-zero; so the
	/// mirror's foam is the foam before that breakup.
	/// </summary>
	public static class WakeShaderMirror
	{
		// The shader's constants, from the core's (see KelvinWake for what each one is and which are estimates).
		public static readonly float HalfAngle = (float)KelvinWake.HalfAngle;
		public static readonly float EdgeWidth = (float)KelvinWake.EdgeWidth;
		public static readonly float TanHalf = (float)KelvinWake.TanHalf;
		public static readonly float TanOuter = (float)KelvinWake.TanOuter;
		public const float EdgeMinimum = (float)KelvinWake.EdgeMinimum;
		public const float TransverseShare = (float)KelvinWake.TransverseShare;
		public const float AmplitudeCoefficient = (float)KelvinWake.AmplitudeCoefficient;
		public const float HighFroude = (float)KelvinWake.HighFroude;
		public const float NearField = (float)KelvinWake.NearField;
		public const float SpeedCutoff = (float)KelvinWake.SpeedCutoff;
		public const float SpeedFull = (float)KelvinWake.SpeedFull;
		public const float AgeLimit = (float)KelvinWake.AgeLimit;
		public const float AgeFadeStart = (float)KelvinWake.AgeFadeStart;
		public const float ShortestWave = (float)KelvinWake.ShortestWave;
		public const float ShortWaveFull = (float)KelvinWake.ShortWaveFull;
		public const float CuspRounding = (float)KelvinWake.CuspRounding;

		/// <summary>Tangent of the angle off the track where the cusp's rounding ends: from it on the cusp share is 1.</summary>
		public static readonly float TanCuspRounded = (float)Math.Tan((1.0 + KelvinWake.CuspRounding) * KelvinWake.HalfAngle);
		public const float Gravity = (float)PhysicalConstants.Gravity;
		public const float SeamWidth = (float)TrafficWakeField.SeamWidth;

		// Foam, drawn only (no parity): the turbulent wake behind the stern and breaking crests along the cusp lines. Estimates.
		/// <summary>Age over which all foam fades, s.</summary>
		public const float FoamLife = 45f;

		/// <summary>
		/// Half width of the turbulent band behind the stern: half the beam plus this share of the distance astern. Its foam
		/// thins as the square root of half the beam over the half width, as the same foam spreads.
		/// </summary>
		public const float FoamSpread = 0.08f;

		/// <summary>Speed at which the stern's foam is fully white, m/s.</summary>
		public const float FoamSpeed = 6f;

		/// <summary>Half width of the foam along each cusp line, rad (1.5°).</summary>
		public static readonly float CuspFoamWidth = 1.5f * Mathf.Deg2Rad;

		/// <summary>Wave height at a crest on a cusp line at which its foam is fully white, m; troughs have none.</summary>
		public const float CuspFoamHeight = 0.25f;

		/// <summary>The cusp foam's share of full white.</summary>
		public const float CuspFoamShare = 0.6f;

		private const float TwoPi = 6.28318530718f;

		/// <summary>Chebyshev distance from the target centre where the wake starts to fade toward the edge, m (<see cref="WakeRenderer.EdgeFadeStart"/>).</summary>
		public const float EdgeStart = (float)WakeRenderer.EdgeFadeStart;

		/// <summary>Where it has faded to zero, m (<see cref="WakeRenderer.EdgeFadeEnd"/>).</summary>
		public const float EdgeEnd = (float)WakeRenderer.EdgeFadeEnd;

		/// <summary>One over the fade's width, 1/m.</summary>
		public const float EdgeScale = (float)(1.0 / (WakeRenderer.EdgeFadeEnd - WakeRenderer.EdgeFadeStart));

		/// <summary>
		/// The fade toward the target's edge at a point relative to its centre: 1 within <see cref="EdgeStart"/> (Chebyshev),
		/// smoothly to 0 at <see cref="EdgeEnd"/>. The shader scales each source's height and foam by it.
		/// </summary>
		public static float EdgeFade(float north, float east) => 1f - Smooth((Mathf.Max(Mathf.Abs(north), Mathf.Abs(east)) - EdgeStart) * EdgeScale);

		/// <summary>Height (m, x) and foam (0..1, y) at a point relative to the target centre: every source summed, as the target holds.</summary>
		public static Vector2 Sample(WakeSources sources, float north, float east)
		{
			var height = 0f;
			var foam = 0f;
			for (var slot = 0; slot < sources.Count; slot++)
			{
				var value = Source(sources.PointData, sources.AlongData, sources.SourceData[slot], slot, north, east);
				height += value.x;
				foam += value.y;
			}

			return new Vector2(height, foam);
		}

		/// <summary>
		/// One source's height and foam at a point: the fragment shader's body, and <see cref="TrafficWakeField"/>'s blend of the
		/// segments near the point (see its <c>At</c>).
		/// </summary>
		public static Vector2 Source(Vector4[] points, Vector4[] alongs, Vector4 source, int slot, float north, float east) =>
			Source(points, alongs, source, slot, north, east, 0, WakeSources.Points - 2);

		/// <summary>
		/// <see cref="Source(Vector4[], Vector4[], Vector4, int, float, float)"/> visiting only segments
		/// <paramref name="lo"/> to <paramref name="hi"/>, as the shader does for a piece's window (<see cref="WakeSources.Pieces"/>).
		/// </summary>
		public static Vector2 Source(Vector4[] points, Vector4[] alongs, Vector4 source, int slot, float north, float east, int lo, int hi)
		{
			var count = (int)source.x;
			if (count < 2)
			{
				return Vector2.zero;
			}

			var end = Mathf.Min(hi + 1, count - 1);

			var first = slot * WakeSources.Points;
			var nearest2 = float.MaxValue;
			var nearest = lo;
			var nearestFoot = 0f;
			for (var j = lo; j < end; j++)
			{
				if (alongs[first + j].z != 0f)
				{
					continue;
				}

				var d2 = Segment(points, alongs, first + j, north, east, out var foot, out _);
				if (d2 < nearest2)
				{
					nearest2 = d2;
					nearest = j;
					nearestFoot = Mathf.Clamp01(foot);
				}
			}

			// Exactly zero far off the track: every candidate's foot is at least sqrt(nearest² − seam²) off its line, beyond the
			// widest the wedge (from up to a seam width past the oldest point), its narrowest edge and the stern foam reach.
			var outer = (alongs[first + count - 1].x + SeamWidth) * TanOuter + EdgeMinimum + 0.5f * source.w;
			if (nearest2 >= outer * outer + SeamWidth * SeamWidth)
			{
				return Vector2.zero;
			}

			var nearestDistance = Mathf.Sqrt(nearest2);
			var reach = nearestDistance + SeamWidth;
			var reach2 = reach * reach;
			var height = 0f;
			var foam = 0f;
			var weights = 0f;
			var most = 0f;
			for (var j = lo; j < end; j++)
			{
				if (alongs[first + j].z != 0f)
				{
					continue;
				}

				var d2 = Segment(points, alongs, first + j, north, east, out var foot, out var past);
				if (!(d2 < reach2) || !(past < SeamWidth))
				{
					continue;
				}

				var weight = Fade((Mathf.Sqrt(d2) - nearestDistance) / SeamWidth) * Fade(past / SeamWidth);
				if (!(weight > 0f))
				{
					continue;
				}

				weights += weight;
				most = Mathf.Max(most, weight);
				var value = Wake(points, alongs, source, first + j, foot, north, east);
				height += weight * value.x;
				foam += weight * value.y;
			}

			var rest = 1f - most;
			if (rest > 0f)
			{
				var value = Wake(points, alongs, source, first + nearest, nearestFoot, north, east);
				weights += rest;
				height += rest * value.x;
				foam += rest * value.y;
			}

			return new Vector2(height / weights, foam / weights);
		}

		/// <summary>
		/// The segment window of rectangle piece <paramref name="k"/> (around segment k, half width <paramref name="half"/>) of
		/// the source in <paramref name="slot"/> with <paramref name="count"/> points, in single precision as the vertex shader
		/// works it out (WakeRibbon.shader's WakeWindow); WakeSources.ScanSegment in double precision is the reference.
		/// </summary>
		public static void SegmentWindow(Vector4[] points, int count, int slot, int k, float half, out int lo, out int hi)
		{
			var first = slot * WakeSources.Points;
			var a = points[first + k];
			var b = points[first + k + 1];
			var dn = b.x - a.x;
			var de = b.y - a.y;
			var length = Mathf.Sqrt(dn * dn + de * de);
			var un = length > 0f ? dn / length : 1f;
			var ue = length > 0f ? de / length : 0f;
			var extend = (float)WakeSources.SegmentExtend;
			var limit = (float)WakeSources.SegmentWindowLimit;
			var last = count - 2;
			lo = 0;
			while (lo < last && !SegmentNeeded(points, first + lo, a, un, ue, -extend, length + extend, half, limit))
			{
				lo++;
			}

			hi = last;
			while (hi > lo && !SegmentNeeded(points, first + hi, a, un, ue, -extend, length + extend, half, limit))
			{
				hi--;
			}
		}

		private static bool SegmentNeeded(Vector4[] points, int j, Vector4 a, float un, float ue, float s0, float s1, float half, float limit)
		{
			float rn = points[j].x - a.x, re = points[j].y - a.y, qn = points[j + 1].x - a.x, qe = points[j + 1].y - a.y;
			var sa = rn * un + re * ue;
			var sb = qn * un + qe * ue;
			var gs = Mathf.Max(0f, Mathf.Max(Mathf.Min(sa, sb) - s1, s0 - Mathf.Max(sa, sb)));
			var ha = -rn * ue + re * un;
			var hb = -qn * ue + qe * un;
			var low = Mathf.Min(ha, hb);
			var high = Mathf.Max(ha, hb);
			var g0 = Mathf.Max(0f, Mathf.Max(low + half, -half - high));
			var g1 = Mathf.Max(0f, Mathf.Max(low - half, half - high));
			var least = Mathf.Min(Mathf.Sqrt(gs * gs + g0 * g0), Mathf.Sqrt(gs * gs + g1 * g1)) - half;
			return least <= limit;
		}

		/// <summary>Squared distance to a segment, its line's foot (fraction, unclamped) and how far past the segment's ends the foot lies, m.</summary>
		private static float Segment(Vector4[] points, Vector4[] alongs, int i, float north, float east, out float foot, out float past)
		{
			var a = points[i];
			var b = points[i + 1];
			var dn = b.x - a.x;
			var de = b.y - a.y;
			var rn = north - a.x;
			var re = east - a.y;
			var length2 = dn * dn + de * de;
			foot = length2 > 0f ? (rn * dn + re * de) / length2 : 0f;
			var s = Mathf.Clamp01(foot);
			past = (foot < 0f ? -foot : foot > 1f ? foot - 1f : 0f) * (alongs[i + 1].x - alongs[i].x);
			var qn = rn - s * dn;
			var qe = re - s * de;
			return qn * qn + qe * qe;
		}

		/// <summary>Height and foam from the point a fraction <paramref name="s"/> along segment <paramref name="i"/>'s line.</summary>
		private static Vector2 Wake(Vector4[] points, Vector4[] alongs, Vector4 source, int i, float s, float north, float east)
		{
			var p = points[i];
			var q = points[i + 1];
			var fn = p.x + s * (q.x - p.x);
			var fe = p.y + s * (q.y - p.y);
			var offset = Mathf.Sqrt((north - fn) * (north - fn) + (east - fe) * (east - fe));
			var age = p.z + s * (q.z - p.z);
			var speed = p.w + s * (q.w - p.w);
			var length = alongs[i + 1].x - alongs[i].x;
			var along = alongs[i].x + s * length;
			var path = alongs[i].y + Path(p.w, q.w, length, s);
			var height = Height(along, offset, age, speed, source.y, source.z, path);
			return new Vector2(height, Foam(along, offset, age, speed, source.y, source.w, height));
		}

		private static float Fade(float u) => u <= 0f ? 1f : u >= 1f ? 0f : 1f - u * u * (3f - 2f * u);

		/// <summary><see cref="KelvinWake.Elevation(double, double, double, double, double, double)"/> (a steady track) in single precision.</summary>
		public static float Height(float along, float offset, float age, float speed, float length, float size) =>
			Height(along, offset, age, speed, length, size, Gravity / (speed * speed) * along);

		/// <summary><see cref="KelvinWake.Path"/> in single precision, as the shader computes it.</summary>
		public static float Path(float speed0, float speed1, float length, float s)
		{
			if (s == 0f || !(length > 0f))
			{
				return 0f;
			}

			var low = s < 0f ? s : 0f;
			var high = s < 0f ? 0f : s;
			var slope = speed1 - speed0;
			var crossing = slope != 0f ? (SpeedCutoff - speed0) / slope : float.NaN;
			var integral = crossing > low && crossing < high
				? PathPiece(speed0, slope, low, crossing) + PathPiece(speed0, slope, crossing, high)
				: PathPiece(speed0, slope, low, high);
			return (s < 0f ? -integral : integral) * Gravity * length;
		}

		private static float PathPiece(float a, float b, float low, float high)
		{
			var w0 = a + b * low;
			var w1 = a + b * high;
			return w0 + w1 >= 2f * SpeedCutoff ? (high - low) / (w0 * w1) : (high - low) / (SpeedCutoff * SpeedCutoff);
		}

		/// <summary><see cref="KelvinWake.CuspShare"/> in single precision.</summary>
		public static float CuspShare(float u)
		{
			if (u <= 1f - CuspRounding) return u;
			if (u >= 1f + CuspRounding) return 1f;
			var d = u - (1f - CuspRounding);
			return u - d * d / (4f * CuspRounding);
		}

		/// <summary><see cref="KelvinWake.Elevation(double, double, double, double, double, double, double)"/> in single precision, as the shader computes it.</summary>
		public static float Height(float along, float offset, float age, float speed, float length, float size, float path)
		{
			if (!(speed >= SpeedCutoff) || !(age < AgeLimit) || !(along > 0f) || !(offset >= 0f) || !(length > 0f) || !(size > 0f))
			{
				return 0f;
			}

			var inner = along * TanHalf;
			var width = Mathf.Max(along * (TanOuter - TanHalf), EdgeMinimum);
			if (!(offset < inner + width))
			{
				return 0f;
			}

			var edge = offset <= inner ? 1f : 1f - Smooth((offset - inner) / width);
			var tan = offset / along;
			var c = tan >= TanCuspRounded ? 1f : CuspShare(Mathf.Atan(tan) / HalfAngle);
			var tanCusp = Mathf.Min(tan, TanHalf);
			var k0 = Gravity / (speed * speed);
			var kWave = Mathf.Max(k0, path / along);
			var discriminant = 1f - 8f * tanCusp * tanCusp;
			var root = discriminant > 0f ? Mathf.Sqrt(discriminant) : 0f;

			var tT = 2f * tanCusp / (1f + root);
			var sumT = 1f + tT * tT;
			var phaseT = path * Mathf.Sqrt(sumT) * (1f - tT * tan);
			var weightT = TransverseShare * (1f - 0.5f * c * c) * ShortWave(TwoPi / (kWave * sumT));
			var sum = weightT * Cos(phaseT);

			var c2 = c * c;
			var weightD = (1f - 0.5f * TransverseShare) * c2 * c2;
			if (weightD > 1e-6f)
			{
				var tD = (1f + root) / (4f * tanCusp);
				var sumD = 1f + tD * tD;
				var waveD = TwoPi / (kWave * sumD);
				if (waveD > ShortestWave)
				{
					var phaseD = path * Mathf.Sqrt(sumD) * (1f - tD * tan);
					sum += weightD * ShortWave(waveD) * Cos(phaseD);
				}
			}

			var distance = Mathf.Max(along, NearField * length) / length;
			var amplitude = CuspAmplitude(speed, length, size) / Mathf.Pow(distance, 1f / 3f) * Smooth(along / length) *
				SpeedFade(speed) * AgeFade(age) * edge;
			return amplitude * sum;
		}

		/// <summary>
		/// Foam, 0..1, before the shader's breakup: the turbulent band behind the stern, widening and thinning astern, and foam on
		/// the wave crests (<paramref name="height"/>, the wake's height here) along the cusp lines; all fading with age.
		/// </summary>
		public static float Foam(float along, float offset, float age, float speed, float length, float beam, float height)
		{
			if (!(speed >= SpeedCutoff) || !(age < FoamLife) || !(along > 0f) || !(length > 0f))
			{
				return 0f;
			}

			var life = SpeedFade(speed) * (1f - Smooth(age / FoamLife));
			var width = 0.5f * beam + FoamSpread * along;
			var band = (1f - Smooth(offset / width)) * Mathf.Sqrt(0.5f * beam / width) * Mathf.Clamp01(speed / FoamSpeed);
			var angle = Mathf.Atan(offset / along);
			var cusp = Mathf.Clamp01(1f - Mathf.Abs(angle - HalfAngle) / CuspFoamWidth);
			var crest = Mathf.Clamp01(height / CuspFoamHeight);
			return life * Mathf.Max(band, CuspFoamShare * cusp * crest);
		}

		public static float CuspAmplitude(float speed, float length, float size)
		{
			var froude = speed / Mathf.Sqrt(Gravity * length);
			var high = froude / HighFroude;
			return AmplitudeCoefficient * size * froude * Mathf.Sqrt(froude) / (1f + high * high);
		}

		private static float SpeedFade(float speed) => speed <= SpeedCutoff ? 0f : speed >= SpeedFull ? 1f : Smooth((speed - SpeedCutoff) / (SpeedFull - SpeedCutoff));

		private static float AgeFade(float age) => age <= AgeFadeStart ? 1f : age >= AgeLimit ? 0f : 1f - Smooth((age - AgeFadeStart) / (AgeLimit - AgeFadeStart));

		private static float ShortWave(float wavelength) =>
			wavelength <= ShortestWave ? 0f : wavelength >= ShortWaveFull ? 1f : Smooth((wavelength - ShortestWave) / (ShortWaveFull - ShortestWave));

		private static float Smooth(float u)
		{
			u = Mathf.Clamp01(u);
			return u * u * (3f - 2f * u);
		}

		/// <summary>The shader's cosine: the phase reduced to one turn first, so a phase of thousands of radians keeps its precision.</summary>
		private static float Cos(float phase) => Mathf.Cos(phase - TwoPi * Mathf.Floor(phase * (1f / TwoPi)));
	}
}
