using System;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The wind's shading terms. Nothing here changes the drawn elevation. Published relations, with constants that are
	/// estimates for this harbour until photographs or crew judgement tune them:
	/// <list type="bullet">
	/// <item>Whitecap coverage: Monahan and O'Muircheartaigh (1980), W = 3.84e-6 U^3.41 (U the 10 m wind, m/s), about 1.8 %
	/// at 12 m/s; none below <see cref="WhitecapOnset"/>.</item>
	/// <item>Small-scale roughness: Cox and Munk (1954), clean-surface mean square slope 0.003 + 5.12e-3 U. The waves the
	/// model resolves supply part of it; the rest is drawn as detail normals (near) or statistical roughness (far). The
	/// 0.003 calm-air term is left out, so a calm sea keeps today's look.</item>
	/// <item>Foam: the drawn crests (sum of A k cos) now and <see cref="PastDelayFirst"/> and <see cref="PastDelaySecond"/>
	/// seconds ago, so foam trails a breaking crest, against a level shifted by world-fixed breakup noise and down-wind
	/// streak noise. <see cref="SeaFoamCalibration"/> sets the level each frame so the drawn sea's foam covers W.
	/// <see cref="FoamIntensity"/> mirrors Water.shader: change both together.</item>
	/// <item>Crest sharpening, normals only: a trochoid's slope over a sine's is 1 / (1 - Q A k cos), steeper at the crest
	/// and flatter in the trough. The shader divides the waves' slope by 1 - s * crest, clamped, with s chosen so the 1 %
	/// highest crests look <see cref="SharpenedSlope"/> times steeper.</item>
	/// </list>
	/// </summary>
	public static class SeaWind
	{
		/// <summary>Wind below which no whitecaps form, m/s (estimate; Monahan and O'Muircheartaigh's data start near 4 m/s).</summary>
		public const double WhitecapOnset = 4.0;
		private const double MonahanCoefficient = 3.84e-6; // published fit
		private const double MonahanExponent = 3.41; // published fit
		private const double CoxMunkSlope = 5.12e-3; // s/m, published clean-surface fit

		/// <summary>Seconds ago of the two earlier crests the foam remembers (estimates: foam trails about a crest width).</summary>
		public const double PastDelayFirst = 0.6;
		public const double PastDelaySecond = 1.2;

		/// <summary>How much fainter the remembered foam is (estimates).</summary>
		public const double PastDecayFirst = 0.85;
		public const double PastDecaySecond = 0.7;

		/// <summary>Foam ramps from none to full over this many standard deviations of the crest (estimate: soft edges).</summary>
		public const double FoamWidth = 0.35;

		/// <summary>Level shift per unit of the world-fixed breakup noise and of the down-wind streak noise, in crest standard deviations (estimates).</summary>
		public const double Breakup = 0.4;
		public const double Streak = 0.6;

		/// <summary>Breakup noise left with the material's breakup off (no streaks): keeps the level well defined.</summary>
		public const double ResidualBreakup = 0.25;

		/// <summary>Noise is clamped to this many of its standard deviations, as in the shader.</summary>
		public const double NoiseClamp = 3.5;

		/// <summary>Foam intensity at which a pixel counts as foam (half foam colour).</summary>
		public const double VisibleFoam = 0.5;

		/// <summary>Level, in crest standard deviations, meaning "no foam".</summary>
		public const double NoFoam = 1e6;

		/// <summary>The crest quantile (1 % exceedance for a Gaussian crest) and how much steeper it looks.</summary>
		public const double SharpenedQuantile = 2.33;
		public const double SharpenedSlope = 2.5;

		/// <summary>Fraction of the sea surface covered by whitecaps at a 10 m wind speed, 0..1.</summary>
		public static double WhitecapCoverage(double windSpeed) =>
			windSpeed < WhitecapOnset ? 0 : MonahanCoefficient * Math.Pow(windSpeed, MonahanExponent);

		/// <summary>Mean square slope the drawn waves leave to the detail roughness: Cox-Munk minus what they resolve, never negative.</summary>
		public static double DetailSlopeVariance(double windSpeed, double resolvedSlopeVariance) =>
			windSpeed > 0 ? Math.Max(0, CoxMunkSlope * windSpeed - resolvedSlopeVariance) : 0;

		/// <summary>
		/// Mean square slope of the table's components at its anchor, sum of (A k)^2 / 2: also the crest variance. Components
		/// with the same wave vector (the core's two epochs in a uniform wind) are one wave in space: they add coherently.
		/// </summary>
		public static double ResolvedSlopeVariance(SeaComponentTable table)
		{
			Span<double> slope = stackalloc double[SeaComponentTable.MaxComponents];
			Span<double> frequency = stackalloc double[SeaComponentTable.MaxComponents];
			var count = MergedSlopes(table, slope, frequency);
			var sum = 0.0;
			for (var i = 0; i < count; i++)
			{
				sum += 0.5 * slope[i] * slope[i];
			}

			return sum;
		}

		/// <summary>
		/// The table's distinct waves at its anchor: slope amplitude A k (components with equal wave vectors summed as phasors,
		/// their phase difference fixed because their frequency is equal) and angular frequency. Returns how many.
		/// </summary>
		public static int MergedSlopes(SeaComponentTable table, Span<double> slope, Span<double> frequency)
		{
			Span<double> re = stackalloc double[SeaComponentTable.MaxComponents];
			Span<double> im = stackalloc double[SeaComponentTable.MaxComponents];
			Span<int> first = stackalloc int[SeaComponentTable.MaxComponents];
			var count = 0;
			for (var i = 0; i < table.Count; i++)
			{
				var wave = table.Wave(i);
				var ak = table.AmplitudeAt(i, table.AnchorNorth, table.AnchorEast) * table.EpochWeight(i) * (2 * Math.PI / wave.Wavelength);
				var group = 0;
				for (; group < count; group++)
				{
					var other = table.Wave(first[group]);
					if (other.WaveNorth == wave.WaveNorth && other.WaveEast == wave.WaveEast)
					{
						break;
					}
				}

				if (group == count)
				{
					first[count] = i;
					re[count] = 0;
					im[count] = 0;
					frequency[count] = wave.AngularFrequency;
					count++;
				}

				re[group] += ak * Math.Cos(wave.Phase);
				im[group] += ak * Math.Sin(wave.Phase);
			}

			for (var g = 0; g < count; g++)
			{
				slope[g] = Math.Sqrt(re[g] * re[g] + im[g] * im[g]);
			}

			return count;
		}

		/// <summary>
		/// Foam intensity 0..1 from the crests now and earlier, a level in crest standard deviations and the two unit noises:
		/// the shader's formula (Water.shader), with the breakup on.
		/// </summary>
		public static double FoamIntensity(double crest, double crestFirst, double crestSecond, double level, double deviation, double breakup, double streak)
		{
			if (!(deviation > 0))
			{
				return 0;
			}

			var shifted = level - Breakup * Clamp(breakup) - Streak * Clamp(streak);
			var now = Saturate((crest / deviation - shifted) / FoamWidth);
			var first = PastDecayFirst * Saturate((crestFirst / deviation - shifted) / FoamWidth);
			var second = PastDecaySecond * Saturate((crestSecond / deviation - shifted) / FoamWidth);
			return Math.Max(now, Math.Max(first, second));
		}

		/// <summary>The crest coefficient s in slope / (1 - s * crest), per unit crest; zero without waves.</summary>
		public static double Sharpening(double deviation) =>
			deviation > 0 ? (1 - 1 / SharpenedSlope) / (SharpenedQuantile * deviation) : 0;

		/// <summary>Standard normal upper tail, 1 - Phi(x) (Abramowitz and Stegun 7.1.26, error under 1.5e-7).</summary>
		internal static double UpperTail(double x)
		{
			var z = Math.Abs(x) * 0.70710678118654752;
			var t = 1 / (1 + 0.3275911 * z);
			var erfc = t * (0.254829592 + t * (-0.284496736 + t * (1.421413741 + t * (-1.453152027 + t * 1.061405429)))) * Math.Exp(-z * z);
			return x >= 0 ? 0.5 * erfc : 1 - 0.5 * erfc;
		}

		private static double Clamp(double noise) => Math.Max(-NoiseClamp, Math.Min(NoiseClamp, noise));

		private static double Saturate(double x) => x < 0 ? 0 : x > 1 ? 1 : x;
	}
}
