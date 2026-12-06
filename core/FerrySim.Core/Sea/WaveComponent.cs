using System;
using FerrySim.Core.Contracts;

namespace FerrySim.Core.Sea
{
	/// <summary>
	/// Instantaneous cosine A cos(kN*north + kE*east + phase), with amplitude in metres,
	/// wavenumber in rad/m and phase in radians. Coefficients are local to the sampled point;
	/// the renderer can use the same components as the core.
	/// </summary>
	public readonly struct WaveComponent
	{
		public WaveComponent(double amplitude, double waveNorth, double waveEast, double phase)
		{
			Amplitude = amplitude; WaveNorth = waveNorth; WaveEast = waveEast; Phase = phase;
		}

		public double Amplitude { get; }
		public double WaveNorth { get; }
		public double WaveEast { get; }
		public double Phase { get; }

		public double Elevation(double north, double east) =>
			Amplitude * Math.Cos(WaveNorth * north + WaveEast * east + Phase);

		public WaveExcitation SampleHull(double north, double east, double heading, double length, double beam) =>
			SampleHull(north, east, Math.Cos(heading), Math.Sin(heading), length, beam);

		internal WaveExcitation SampleHull(double north, double east, double cos, double sin, double length, double beam)
		{
			if (Amplitude == 0) return default;
			var forward = WaveNorth * cos + WaveEast * sin;
			var starboard = -WaveNorth * sin + WaveEast * cos;
			// Integrate the cosine and its gradient over a centred rectangular waterplane.
			var averaged = Amplitude * Sinc(forward * length * 0.5) * Sinc(starboard * beam * 0.5);
			var phase = WaveNorth * north + WaveEast * east + Phase;
			var slope = -averaged * Math.Sin(phase);
			return new WaveExcitation(averaged * Math.Cos(phase), slope * forward, slope * starboard);
		}

		private static double Sinc(double x) => x == 0 ? 1 : Math.Sin(x) / x;
	}
}
