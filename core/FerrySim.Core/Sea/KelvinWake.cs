using System;
using FerrySim.Core.Dynamics;

namespace FerrySim.Core.Sea
{
	/// <summary>
	/// The shape of one vessel's wake at a point, from where the point sits relative to the vessel's recent track: the distance
	/// astern along the track, the distance off it, the age of the water there and the speed the vessel had when it passed.
	/// A deep-water Kelvin pattern: inside a wedge of half angle asin(1/3) a transverse system (crests across the track,
	/// wavelength 2πU²/g on it) and a divergent system that meets it on the cusp lines, by stationary phase. The amplitude comes
	/// from the vessel's speed and size through the length Froude number and decays astern like (x / L)^(−1/3), as cusp waves do.
	/// It ramps in over the first ship length astern of the reported position (the hull and the stern's forming waves).
	/// <para>
	/// The pattern is theory; every amplitude, fade and edge constant here is an estimate, pending crew observations or measured
	/// wake heights. The drawn wake (Unity's <c>WakeRenderer</c>) mirrors this maths in single precision, so a change here must be
	/// made there too.
	/// </para>
	/// </summary>
	public static class KelvinWake
	{
		/// <summary>Half angle of the Kelvin wedge, rad: asin(1/3), 19.47°. Deep-water theory, not an estimate.</summary>
		public static readonly double HalfAngle = Math.Asin(1.0 / 3.0);

		/// <summary>Soft outer edge beyond the cusp lines, rad (2°). Estimate: the cusp's Airy decay, simplified.</summary>
		public const double EdgeWidth = 2.0 * Math.PI / 180.0;

		/// <summary>Transverse amplitude on the track as a share of the cusp amplitude, dimensionless. Estimate.</summary>
		public const double TransverseShare = 0.5;

		/// <summary>Cusp amplitude one length astern per metre of size scale at the reference Froude response, dimensionless. Estimate.</summary>
		public const double AmplitudeCoefficient = 0.08;

		/// <summary>Length Froude number above which the response stops growing (semi-displacement and planing hulls), dimensionless. Estimate.</summary>
		public const double HighFroude = 0.6;

		/// <summary>Distance astern, as a share of the length, inside which the (x / L)^(−1/3) growth is capped, dimensionless. Estimate.</summary>
		public const double NearField = 0.5;

		/// <summary>No wake below this speed through the ground, m/s (about 3 kn). Estimate.</summary>
		public const double SpeedCutoff = 1.5;

		/// <summary>Speed at which the wake reaches its full amplitude, m/s; it fades in from <see cref="SpeedCutoff"/>. Estimate.</summary>
		public const double SpeedFull = 2.5;

		/// <summary>Age at which a wake has gone, s. Estimate.</summary>
		public const double AgeLimit = 60.0;

		/// <summary>Age at which a wake starts fading to zero at <see cref="AgeLimit"/>, s. Estimate.</summary>
		public const double AgeFadeStart = 40.0;

		/// <summary>
		/// The texel of the drawn wake target, m (Unity's <c>WakeRenderer.Texel</c> is defined from it). The wake carries no wave
		/// the target cannot resolve, so that the drawn wake stays within 5 cm of this one between texels too (ADR 0006): the
		/// short-wave cut below is tied to it.
		/// </summary>
		public const double DrawnTexel = 1.5625;

		/// <summary>
		/// Wavelength below which a wave system is left out, m, fading in to <see cref="ShortWaveFull"/>: three texels of the drawn
		/// target. Hulls of 10 m and more average such waves out too.
		/// </summary>
		public const double ShortestWave = 3.0 * DrawnTexel;

		/// <summary>Wavelength from which a wave system has its full weight, m: five texels of the drawn target.</summary>
		public const double ShortWaveFull = 5.0 * DrawnTexel;

		/// <summary>tan <see cref="HalfAngle"/>: 1 / (2√2).</summary>
		public static readonly double TanHalf = Math.Tan(HalfAngle);

		/// <summary>tan of the wedge's outer edge (<see cref="HalfAngle"/> + <see cref="EdgeWidth"/>).</summary>
		public static readonly double TanOuter = Math.Tan(HalfAngle + EdgeWidth);

		/// <summary>
		/// Narrowest soft edge outside the cusp lines, m: four texels of the drawn target (<see cref="DrawnTexel"/>). Near the stern
		/// the 2° edge is narrower, and a steeper edge would not survive the target's bilinear read within 5 cm.
		/// </summary>
		public const double EdgeMinimum = 4.0 * DrawnTexel;

		/// <summary>
		/// The size scale of a hull, m: √(L ∛(L B T)), the geometric mean of the length and the cube root of the box volume. The
		/// block coefficient is left out (taken as 1). Estimate.
		/// </summary>
		public static double SizeScale(double length, double beam, double draft)
		{
			if (!(length > 0) || !(beam > 0) || !(draft > 0)) return 0.0;
			return Math.Sqrt(length * Math.Pow(length * beam * draft, 1.0 / 3.0));
		}

		/// <summary>
		/// Crest elevation at a cusp one ship length astern, m, at <paramref name="speed"/> m/s for a hull of
		/// <paramref name="length"/> m and <see cref="SizeScale"/> <paramref name="size"/>: C · size · Fr^1.5 / (1 + (Fr / Fr_high)²),
		/// before the speed fade. Estimate.
		/// </summary>
		public static double CuspAmplitude(double speed, double length, double size)
		{
			if (!(speed > 0) || !(length > 0) || !(size > 0)) return 0.0;
			var froude = speed / Math.Sqrt(PhysicalConstants.Gravity * length);
			var high = froude / HighFroude;
			return AmplitudeCoefficient * size * froude * Math.Sqrt(froude) / (1.0 + high * high);
		}

		/// <summary>
		/// The wake's elevation behind a vessel that has kept its speed: <see cref="Elevation(double, double, double, double, double, double, double)"/>
		/// with the path k0 × <paramref name="along"/>, k0 = g / <paramref name="speed"/>².
		/// </summary>
		public static double Elevation(double along, double offset, double age, double speed, double length, double size) =>
			Elevation(along, offset, age, speed, length, size, PhysicalConstants.Gravity / (speed * speed) * along);

		/// <summary>
		/// The transverse phase the wake builds up along a straight piece of track <paramref name="length"/> m long, over which the
		/// vessel's speed ran linearly from <paramref name="speed0"/> to <paramref name="speed1"/> m/s, from its start to the
		/// fraction <paramref name="s"/> of it (outside 0 to 1 on the line extended), rad: g L ∫ du / W(u)² from 0 to s, W the
		/// speed held at no less than <see cref="SpeedCutoff"/> (where it is slower there is no wake, and the phase stays finite).
		/// On a steady track it is k0 times the distance; summed along the track from the vessel it is the path for
		/// <see cref="Elevation(double, double, double, double, double, double, double)"/>.
		/// </summary>
		public static double Path(double speed0, double speed1, double length, double s)
		{
			if (s == 0.0 || !(length > 0))
			{
				return 0.0;
			}

			var low = s < 0.0 ? s : 0.0;
			var high = s < 0.0 ? 0.0 : s;
			var slope = speed1 - speed0;
			double integral;
			var crossing = slope != 0.0 ? (SpeedCutoff - speed0) / slope : double.NaN;
			if (crossing > low && crossing < high)
			{
				integral = PathPiece(speed0, slope, low, crossing) + PathPiece(speed0, slope, crossing, high);
			}
			else
			{
				integral = PathPiece(speed0, slope, low, high);
			}

			return (s < 0.0 ? -integral : integral) * PhysicalConstants.Gravity * length;
		}

		// ∫ du / W(u)² from low to high where the speed a + b u stays on one side of the cut-off: (high − low) / (W(low) W(high)).
		private static double PathPiece(double a, double b, double low, double high)
		{
			var w0 = a + b * low;
			var w1 = a + b * high;
			return w0 + w1 >= 2.0 * SpeedCutoff ? (high - low) / (w0 * w1) : (high - low) / (SpeedCutoff * SpeedCutoff);
		}

		/// <summary>
		/// The wake's elevation, m, at a point <paramref name="along"/> metres astern along the track (from the vessel's reported
		/// position) and <paramref name="offset"/> metres off it (unsigned), where the water is <paramref name="age"/> s old and the
		/// vessel passed at <paramref name="speed"/> m/s. <paramref name="path"/> is the transverse phase built up along the track
		/// from the vessel to there (<see cref="Path"/> summed, rad): the phase of each system is the path times its stationary
		/// factor, so where the speed changed along the track the pattern stays a wave field, its wavenumber along the track the
		/// local g / U², instead of rippling with the change of speed times the distance astern. Each system's weight takes the
		/// shorter of the local wavelength and the path's mean one. Zero outside the wedge (<see cref="OuterOffset"/>), below the
		/// speed cut-off and from the age limit on.
		/// </summary>
		public static double Elevation(double along, double offset, double age, double speed, double length, double size, double path)
		{
			if (!(speed >= SpeedCutoff) || !(age < AgeLimit) || !(along > 0) || !(offset >= 0) || !(length > 0) || !(size > 0))
				return 0.0;
			var inner = along * TanHalf;
			var width = Math.Max(along * (TanOuter - TanHalf), EdgeMinimum);
			if (!(offset < inner + width)) return 0.0;
			var edge = offset <= inner ? 1.0 : 1.0 - Smooth((offset - inner) / width);
			var tan = offset / along;
			var c = CuspShare(Math.Atan(tan) / HalfAngle);

			// Each system's waves travel at θ to the track, tan φ = tan θ / (1 + 2 tan² θ), with phase
			// k0 x √(1 + tan² θ) (1 − tan θ tan φ), which is stationary in θ there. Beyond the cusp line both systems keep the
			// cusp's wave direction (tan θ = 1/√2).
			var tanCusp = Math.Min(tan, TanHalf);
			var k0 = PhysicalConstants.Gravity / (speed * speed);
			// The wavenumber the short-wave weights see: the local one, or the path's mean where that is higher.
			var kWave = Math.Max(k0, path / along);
			var discriminant = 1.0 - 8.0 * tanCusp * tanCusp;
			var root = discriminant > 0 ? Math.Sqrt(discriminant) : 0.0;

			// Transverse system: tan θ = 2 tan φ / (1 + √(1 − 8 tan² φ)), the small root, written so it is exact on the track.
			var tT = 2.0 * tanCusp / (1.0 + root);
			var sumT = 1.0 + tT * tT;
			var phaseT = path * Math.Sqrt(sumT) * (1.0 - tT * tan);
			var weightT = TransverseShare * (1.0 - 0.5 * c * c) * ShortWave(2.0 * Math.PI / (kWave * sumT));
			var sum = weightT * Math.Cos(phaseT);

			// Divergent system: the large root; it carries no weight near the track, where its waves are very short.
			var c2 = c * c;
			var weightD = (1.0 - 0.5 * TransverseShare) * c2 * c2;
			if (weightD > 1e-6)
			{
				var tD = (1.0 + root) / (4.0 * tanCusp);
				var sumD = 1.0 + tD * tD;
				var waveD = 2.0 * Math.PI / (kWave * sumD);
				if (waveD > ShortestWave)
				{
					var phaseD = path * Math.Sqrt(sumD) * (1.0 - tD * tan);
					sum += weightD * ShortWave(waveD) * Math.Cos(phaseD);
				}
			}

			var distance = Math.Max(along, NearField * length) / length;
			var amplitude = CuspAmplitude(speed, length, size) / Math.Pow(distance, 1.0 / 3.0) * Smooth(along / length) *
				SpeedFade(speed) * AgeFade(age) * edge;
			return amplitude * sum;
		}

		/// <summary>
		/// How far toward the cusp line a point lies, from its angle off the track as a share <paramref name="u"/> of
		/// <see cref="HalfAngle"/>: u itself, reaching 1 smoothly within <see cref="CuspRounding"/> of the cusp line (a quadratic
		/// over u from 1 − r to 1 + r), so the systems' weights have no kink there that the drawn target's bilinear read would cut.
		/// </summary>
		public static double CuspShare(double u)
		{
			const double r = CuspRounding;
			if (u <= 1.0 - r) return u;
			if (u >= 1.0 + r) return 1.0;
			var d = u - (1.0 - r);
			return u - d * d / (4.0 * r);
		}

		/// <summary>Half width of the cusp's rounding, as a share of <see cref="HalfAngle"/>. Estimate: the least that keeps the drawn read within 5 cm.</summary>
		public const double CuspRounding = 0.1;

		/// <summary>Distance off the track beyond which a wake is zero, <paramref name="along"/> metres astern, m.</summary>
		public static double OuterOffset(double along) => along * TanHalf + Math.Max(along * (TanOuter - TanHalf), EdgeMinimum);

		/// <summary>0 at the speed cut-off, 1 from <see cref="SpeedFull"/>, smooth between.</summary>
		public static double SpeedFade(double speed) =>
			speed <= SpeedCutoff ? 0.0 : speed >= SpeedFull ? 1.0 : Smooth((speed - SpeedCutoff) / (SpeedFull - SpeedCutoff));

		/// <summary>1 until <see cref="AgeFadeStart"/>, 0 from <see cref="AgeLimit"/>, smooth between.</summary>
		public static double AgeFade(double age) =>
			age <= AgeFadeStart ? 1.0 : age >= AgeLimit ? 0.0 : 1.0 - Smooth((age - AgeFadeStart) / (AgeLimit - AgeFadeStart));

		/// <summary>Weight of a wave system of <paramref name="wavelength"/> m: 0 up to <see cref="ShortestWave"/>, 1 from <see cref="ShortWaveFull"/>.</summary>
		public static double ShortWave(double wavelength) =>
			wavelength <= ShortestWave ? 0.0 : wavelength >= ShortWaveFull ? 1.0 : Smooth((wavelength - ShortestWave) / (ShortWaveFull - ShortestWave));

		private static double Smooth(double u)
		{
			u = u < 0.0 ? 0.0 : u > 1.0 ? 1.0 : u;
			return u * u * (3.0 - 2.0 * u);
		}
	}
}
