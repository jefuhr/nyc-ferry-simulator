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
		/// Wavelength below which a wave system is left out, m, fading in to <see cref="ShortWaveFull"/>. Estimate: hulls of 10 m and
		/// more average such waves out, and the drawn wake target (about 1.2 m per texel) cannot show them.
		/// </summary>
		public const double ShortestWave = 2.5;

		/// <summary>Wavelength from which a wave system has its full weight, m. Estimate.</summary>
		public const double ShortWaveFull = 5.0;

		/// <summary>tan <see cref="HalfAngle"/>: 1 / (2√2).</summary>
		public static readonly double TanHalf = Math.Tan(HalfAngle);

		/// <summary>tan of the wedge's outer edge (<see cref="HalfAngle"/> + <see cref="EdgeWidth"/>).</summary>
		public static readonly double TanOuter = Math.Tan(HalfAngle + EdgeWidth);

		/// <summary>
		/// Narrowest soft edge outside the cusp lines, m. Estimate: near the stern the 2° edge is narrower than the drawn wake
		/// target's 1.2 m texels, and a cliff there could not be drawn.
		/// </summary>
		public const double EdgeMinimum = 3.0;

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
		/// The wake's elevation, m, at a point <paramref name="along"/> metres astern along the track (from the vessel's reported
		/// position) and <paramref name="offset"/> metres off it (unsigned), where the water is <paramref name="age"/> s old and the
		/// vessel passed at <paramref name="speed"/> m/s. Zero outside the wedge (<see cref="OuterOffset"/>), below the speed
		/// cut-off and from the age limit on.
		/// </summary>
		public static double Elevation(double along, double offset, double age, double speed, double length, double size)
		{
			if (!(speed >= SpeedCutoff) || !(age < AgeLimit) || !(along > 0) || !(offset >= 0) || !(length > 0) || !(size > 0))
				return 0.0;
			var inner = along * TanHalf;
			var width = Math.Max(along * (TanOuter - TanHalf), EdgeMinimum);
			if (!(offset < inner + width)) return 0.0;
			var edge = offset <= inner ? 1.0 : 1.0 - Smooth((offset - inner) / width);
			var tan = offset / along;
			var c = tan < TanHalf ? Math.Atan(tan) / HalfAngle : 1.0;

			// Each system's waves travel at θ to the track, tan φ = tan θ / (1 + 2 tan² θ), with phase
			// k0 x √(1 + tan² θ) (1 − tan θ tan φ), which is stationary in θ there. Beyond the cusp line both systems keep the
			// cusp's wave direction (tan θ = 1/√2).
			var tanCusp = Math.Min(tan, TanHalf);
			var k0 = PhysicalConstants.Gravity / (speed * speed);
			var discriminant = 1.0 - 8.0 * tanCusp * tanCusp;
			var root = discriminant > 0 ? Math.Sqrt(discriminant) : 0.0;

			// Transverse system: tan θ = 2 tan φ / (1 + √(1 − 8 tan² φ)), the small root, written so it is exact on the track.
			var tT = 2.0 * tanCusp / (1.0 + root);
			var sumT = 1.0 + tT * tT;
			var phaseT = k0 * along * Math.Sqrt(sumT) * (1.0 - tT * tan);
			var weightT = TransverseShare * (1.0 - 0.5 * c * c) * ShortWave(2.0 * Math.PI / (k0 * sumT));
			var sum = weightT * Math.Cos(phaseT);

			// Divergent system: the large root; it carries no weight near the track, where its waves are very short.
			var c2 = c * c;
			var weightD = (1.0 - 0.5 * TransverseShare) * c2 * c2;
			if (weightD > 1e-6)
			{
				var tD = (1.0 + root) / (4.0 * tanCusp);
				var sumD = 1.0 + tD * tD;
				var waveD = 2.0 * Math.PI / (k0 * sumD);
				if (waveD > ShortestWave)
				{
					var phaseD = k0 * along * Math.Sqrt(sumD) * (1.0 - tD * tan);
					sum += weightD * ShortWave(waveD) * Math.Cos(phaseD);
				}
			}

			var distance = Math.Max(along, NearField * length) / length;
			var amplitude = CuspAmplitude(speed, length, size) / Math.Pow(distance, 1.0 / 3.0) * Smooth(along / length) *
				SpeedFade(speed) * AgeFade(age) * edge;
			return amplitude * sum;
		}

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
