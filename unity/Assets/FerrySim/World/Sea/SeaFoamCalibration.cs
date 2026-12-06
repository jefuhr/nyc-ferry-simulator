using System;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// Sets the whitecap level so the drawn sea's foam covers <see cref="SeaWind.WhitecapCoverage"/>. The crests come from
	/// the table's own distinct waves (<see cref="SeaWind.MergedSlopes"/>: the core's two epochs share wave vectors and add
	/// coherently), not from a Gaussian: a dozen waves have short tails, and the crest now and the remembered crests are
	/// correlated, and a Gaussian model with independent instants missed sampled foam by up to a factor of two. A fixed set
	/// of <see cref="Samples"/> random phase draws (what surface points see: the wave vectors are not commensurate) gives
	/// each draw's crest now and at the two delays; each draw's foam probability over the Gaussian breakup and streak noise
	/// is exact, so cover is smooth in the level and a bisection finds it. Levels are in crest standard deviations, so the
	/// shader can scale them by the crests it actually draws. Recomputed only when the normalized spectrum or the wind
	/// moves (about 1 ms on the main thread when it does); allocation-free after construction.
	/// </summary>
	public sealed class SeaFoamCalibration
	{
		public const int Samples = 1024;
		private const int MaxComponents = SeaComponentTable.MaxComponents;
		private const double Tolerance = 0.005; // normalized crest amplitude or relative cover change that forces a recompute
		private static readonly float[] DrawCos = new float[Samples * MaxComponents];
		private static readonly float[] DrawSin = new float[Samples * MaxComponents];

		private readonly double[] _amplitude = new double[MaxComponents];
		private readonly double[] _frequency = new double[MaxComponents];
		private readonly double[] _turn = new double[MaxComponents * 4];
		private readonly double[] _slope = new double[MaxComponents];
		private readonly double[] _merged = new double[MaxComponents];
		private readonly double[] _peak = new double[Samples];
		private int _count = -1;
		private double _coverage = -1;

		static SeaFoamCalibration()
		{
			// A fixed linear congruential sequence: every run calibrates on the same draws.
			uint state = 0x9E3779B9u;
			for (var i = 0; i < DrawCos.Length; i++)
			{
				state = state * 1664525u + 1013904223u;
				var phase = state / 4294967296.0 * 2 * Math.PI;
				DrawCos[i] = (float)Math.Cos(phase);
				DrawSin[i] = (float)Math.Sin(phase);
			}
		}

		/// <summary>Crest standard deviation at the anchor (square root of the resolved slope variance).</summary>
		public double Deviation { get; private set; }

		/// <summary>The cover the levels give, 0..1.</summary>
		public double TargetCoverage { get; private set; }

		/// <summary>Level, in crest standard deviations, with the breakup and streak noise; <see cref="SeaWind.NoFoam"/> for none.</summary>
		public double Level { get; private set; } = SeaWind.NoFoam;

		/// <summary>Level with the material's breakup off (residual breakup noise only, no streaks).</summary>
		public double CleanLevel { get; private set; } = SeaWind.NoFoam;

		/// <summary>
		/// Spread of the summed level shift, crest standard deviations: the breakup and streak noise, or with the material's
		/// breakup off, only the residual breakup noise (<see cref="SeaWind.ResidualBreakup"/>).
		/// </summary>
		public static double Spread(bool breakup) =>
			breakup ? Math.Sqrt(SeaWind.Breakup * SeaWind.Breakup + SeaWind.Streak * SeaWind.Streak) : SeaWind.ResidualBreakup;

		/// <summary>Updates the levels for a table and the wind speed over it.</summary>
		public void Update(SeaComponentTable table, double windSpeed)
		{
			var coverage = SeaWind.WhitecapCoverage(windSpeed);
			var variance = SeaWind.ResolvedSlopeVariance(table);
			Deviation = Math.Sqrt(variance);
			TargetCoverage = coverage;
			if (!(coverage > 0) || !(variance > 0) || table.Count == 0)
			{
				Level = SeaWind.NoFoam;
				CleanLevel = SeaWind.NoFoam;
				_count = -1;
				return;
			}

			// Recompute when the cover or the normalized spectrum moved.
			var count = SeaWind.MergedSlopes(table, _slope, _merged);
			var changed = _count != count || Math.Abs(coverage - _coverage) > Tolerance * coverage;
			for (var i = 0; i < count; i++)
			{
				var amplitude = _slope[i] / Deviation;
				if (!changed && (Math.Abs(amplitude - _amplitude[i]) > Tolerance || _merged[i] != _frequency[i]))
				{
					changed = true;
				}

				_amplitude[i] = amplitude;
				_frequency[i] = _merged[i];
			}

			if (!changed)
			{
				return;
			}

			_count = count;
			_coverage = coverage;
			var reach0 = SeaWind.FoamWidth * SeaWind.VisibleFoam;
			var reach1 = SeaWind.FoamWidth * SeaWind.VisibleFoam / SeaWind.PastDecayFirst;
			var reach2 = SeaWind.FoamWidth * SeaWind.VisibleFoam / SeaWind.PastDecaySecond;
			for (var i = 0; i < _count; i++)
			{
				// cos(phase + w d) = cos(phase) cos(w d) - sin(phase) sin(w d), with the turns per delay computed once.
				_turn[4 * i] = Math.Cos(_frequency[i] * SeaWind.PastDelayFirst);
				_turn[4 * i + 1] = Math.Sin(_frequency[i] * SeaWind.PastDelayFirst);
				_turn[4 * i + 2] = Math.Cos(_frequency[i] * SeaWind.PastDelaySecond);
				_turn[4 * i + 3] = Math.Sin(_frequency[i] * SeaWind.PastDelaySecond);
			}

			for (var s = 0; s < Samples; s++)
			{
				double now = 0, first = 0, second = 0;
				var row = s * MaxComponents;
				for (var i = 0; i < _count; i++)
				{
					var a = _amplitude[i];
					double c = DrawCos[row + i], sn = DrawSin[row + i];
					now += a * c;
					first += a * (c * _turn[4 * i] - sn * _turn[4 * i + 1]);
					second += a * (c * _turn[4 * i + 2] - sn * _turn[4 * i + 3]);
				}

				// The highest level at which this draw still shows foam with no noise shift.
				_peak[s] = Math.Max(now - reach0, Math.Max(first - reach1, second - reach2));
			}

			Array.Sort(_peak);
			Level = Solve(coverage, Spread(true), Level);
			CleanLevel = Solve(coverage, Spread(false), CleanLevel);
		}

		/// <summary>Foam cover the calibrated draws give at a level (crest standard deviations) and noise spread.</summary>
		public double Coverage(double level, double spread)
		{
			// Sorted ascending: walk down from the highest draw until the rest cannot show foam.
			var sum = 0.0;
			var limit = level - 5.5 * spread;
			for (var s = Samples - 1; s >= 0 && _peak[s] > limit; s--)
			{
				sum += SeaWind.UpperTail((level - _peak[s]) / spread);
			}

			return sum / Samples;
		}

		private double Solve(double coverage, double spread, double previous)
		{
			// Bracket around the previous level (the spectrum moves slowly), widening as needed, then bisect to 0.001
			// deviations (about 0.3 % in cover).
			var start = previous < SeaWind.NoFoam ? previous : _peak[Samples - 1];
			double low = start - 0.25, high = start + 0.25;
			for (var i = 0; i < 40 && Coverage(low, spread) <= coverage; i++) low -= 2 * (high - low);
			for (var i = 0; i < 40 && Coverage(high, spread) > coverage; i++) high += 2 * (high - low);
			while (high - low > 0.001)
			{
				var middle = 0.5 * (low + high);
				if (Coverage(middle, spread) > coverage) low = middle;
				else high = middle;
			}

			return 0.5 * (low + high);
		}
	}
}
