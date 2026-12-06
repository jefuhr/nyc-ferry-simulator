using System;
using FerrySim.Core.Contracts;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Env;

namespace FerrySim.Core.Sea
{
	/// <summary>
	/// Deterministic, estimated fetch-limited wind sea plus ocean swell. The spectrum is not measured;
	/// it is a local approximation with deep-water dispersion and a shallow-water height cap.
	/// </summary>
	public sealed class WindSea : ISeaSurface
	{
		/// <summary>Recording identity for the wind sea, swell and their tuning constants.</summary>
		public const string ModelVersion = "wind-swell/1";

		// All empirical sea-state tuning lives here. Estimates pending harbour wave measurements.
		private const double EpochSeconds = 600; // s, estimated wind-sea update interval
		private const int WindKnots = 6; // count, estimated quadrature resolution
		private const double WindKnotSeconds = 300; // s, estimated spacing over previous 1800 s
		private const int BandCount = 6; // count, estimated spectral resolution per band
		private const double ShortMin = 3; // m, estimated shortest chop wavelength
		private const double ShortMax = 10; // m, estimated longest chop wavelength
		private const double LongMin = 15; // m, estimated shortest long-band wavelength
		private const double LongMax = 55; // m, estimated longest long-band wavelength
		private const double ShortSpread = 0.55; // rad, estimated short-band directional half-spread
		private const double LongSpread = 0.35; // rad, estimated long-band directional half-spread
		private const double ShortFetchLimit = 3000; // m, estimated fetch that grows only chop
		private const double SmbHeight = 0.283; // dimensionless, estimated SMB fetch-height coefficient
		private const double SmbFetch = 0.0125; // dimensionless, estimated SMB fetch-growth coefficient
		private const double SmbPower = 0.42; // dimensionless, estimated SMB fetch-growth exponent
		private const double DepthHeightRatio = 0.5; // dimensionless, estimated depth limit for Hs
		private const double SwellHeight = 0.45; // m Hs, estimated fully open ocean swell
		private const double SwellPeriod = 8; // s, estimated swell period
		private const int SwellFromSector = 6; // sector index, estimated source from south-east (135 degrees)
		private const double SwellPhase = 0.7; // rad, estimated fixed swell phase

		public const int ComponentCount = 4 * BandCount + 1;
		private readonly IEnvironment _environment;
		private readonly SeaField _field;
		private readonly UniformEnvironment _uniform;
		private readonly double _epochOffset;

		/// <summary>
		/// A sea based on the supplied wind. DataEnvironment uses absolute pack time for epoch alignment;
		/// other environments use simulation time. The wind is sampled at fixed midpoint knots.
		/// </summary>
		public WindSea(IEnvironment environment, SeaField field)
		{
			_environment = SeaEnvironment.Unwrap(environment ?? throw new ArgumentNullException(nameof(environment)));
			_field = field ?? throw new ArgumentNullException(nameof(field));
			_uniform = _environment as UniformEnvironment;
			_epochOffset = (_environment as DataEnvironment)?.EpochOffset ?? 0;
			IsCalm = !field.HasExposure && (!field.HasFetch || (_uniform != null && _uniform.Wind.Magnitude == 0));
		}

		public bool IsCalm { get; }

		public double Elevation(double north, double east, double time)
		{
			Span<WaveComponent> components = stackalloc WaveComponent[ComponentCount];
			SampleComponents(north, east, time, components);
			var elevation = 0.0;
			foreach (var component in components)
				if (component.Amplitude != 0) elevation += component.Elevation(north, east);
			return elevation;
		}

		public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation)
		{
			excitation = default;
			if (!SeaField.Finite(heading) || !SeaField.Finite(length) || !SeaField.Finite(beam)) return;
			Span<WaveComponent> components = stackalloc WaveComponent[ComponentCount];
			SampleComponents(north, east, time, components);
			var cos = Math.Cos(heading); var sin = Math.Sin(heading);
			var elevation = 0.0; var forward = 0.0; var starboard = 0.0;
			foreach (var component in components)
			{
				var sample = component.SampleHull(north, east, cos, sin, length, beam);
				elevation += sample.Elevation; forward += sample.SlopeForward; starboard += sample.SlopeStarboard;
			}
			excitation = new WaveExcitation(elevation, forward, starboard);
		}

		/// <summary>
		/// Writes the instantaneous local cosines into caller-owned storage: short then long band
		/// for epoch e, short then long for e+1, then swell. Amplitudes already include the epoch
		/// blend and bilinear node exposure; outside coverage all coefficients are zero.
		/// A renderer can evaluate these at the sample point exactly; to reproduce the spatially
		/// varying field, sample coefficients at each point, not just at the camera.
		/// </summary>
		public void SampleComponents(double north, double east, double time, Span<WaveComponent> destination)
		{
			if (destination.Length < ComponentCount) throw new ArgumentException("Insufficient sea component storage.", nameof(destination));
			destination = destination.Slice(0, ComponentCount);
			var packTime = time + _epochOffset;
			if (IsCalm || !SeaField.Finite(packTime) || !_field.TryCell(north, east, out var cell))
			{
				destination.Clear();
				return;
			}

			var epoch = Math.Floor(packTime / EpochSeconds);
			var epochTime = epoch * EpochSeconds;
			var elapsed = packTime - epochTime;
			var fraction = elapsed / EpochSeconds;
			var blend = fraction * fraction * (3 - 2 * fraction);
			var a = MeanWind(north, east, epochTime);
			var b = MeanWind(north, east, epochTime + EpochSeconds);
			var swell = SwellAt(cell);
			WriteEpoch(a, cell, unchecked((long)epoch), elapsed, 1 - blend, destination.Slice(0, 2 * BandCount));
			WriteEpoch(b, cell, unchecked((long)(epoch + 1)), elapsed - EpochSeconds, blend, destination.Slice(2 * BandCount, 2 * BandCount));

			var omega = 2 * Math.PI / SwellPeriod;
			var k = omega * omega / PhysicalConstants.Gravity;
			var toward = (SwellFromSector + SeaField.SectorCount / 2) * (2 * Math.PI / SeaField.SectorCount);
			destination[ComponentCount - 1] = new WaveComponent(swell / Math.Sqrt(8), k * Math.Cos(toward),
				k * Math.Sin(toward), SwellPhase - omega * (packTime % SwellPeriod));
		}

		private HorizontalVector MeanWind(double north, double east, double epochTime)
		{
			if (_uniform != null) return _uniform.Wind;
			var wind = HorizontalVector.Zero;
			for (var i = 0; i < WindKnots; i++)
			{
				var knot = epochTime - (i + 0.5) * WindKnotSeconds - _epochOffset;
				wind += _environment.SampleWind(north, east, knot);
			}
			return wind * (1.0 / WindKnots);
		}

		private void WriteEpoch(HorizontalVector wind, SeaField.Cell cell, long epoch, double elapsed, double weight,
			Span<WaveComponent> destination)
		{
			var speed = wind.Magnitude;
			if (speed == 0 || weight == 0)
			{
				destination.Clear();
				return;
			}
			var direction = wind.Direction;
			// Nearest upwind sector (meteorological FROM direction).
			var sectorWidth = 2 * Math.PI / SeaField.SectorCount;
			var sector = ((int)Math.Floor((direction + Math.PI) / sectorWidth + 0.5)) % SeaField.SectorCount;
			BandHeights(cell.A, sector, speed, out var shortA, out var longA);
			BandHeights(cell.B, sector, speed, out var shortB, out var longB);
			BandHeights(cell.C, sector, speed, out var shortC, out var longC);
			BandHeights(cell.D, sector, speed, out var shortD, out var longD);
			var shortHeight = cell.Blend(shortA, shortB, shortC, shortD);
			var longHeight = cell.Blend(longA, longB, longC, longD);
			WriteBand(destination.Slice(0, BandCount), epoch, 0, elapsed, direction, ShortSpread, ShortMin, ShortMax, shortHeight * weight);
			WriteBand(destination.Slice(BandCount, BandCount), epoch, BandCount, elapsed, direction, LongSpread, LongMin, LongMax, longHeight * weight);
		}

		private void BandHeights(int node, int sector, double speed, out double shortHeight, out double longHeight)
		{
			var sample = _field.Node(node, sector);
			var swell = SwellHeightAt(node);
			var cap = DepthHeightRatio * sample.Depth;
			// Reserve the swell variance before limiting the wind sea. Hs = 4*sqrt(variance).
			var available = Math.Sqrt(Math.Max(0, cap * cap - swell * swell));
			var total = Math.Min(available, FetchHeight(speed, sample.Fetch));
			shortHeight = Math.Min(total, FetchHeight(speed, Math.Min(sample.Fetch, ShortFetchLimit)));
			longHeight = Math.Sqrt(Math.Max(0, total * total - shortHeight * shortHeight));
		}

		private static double FetchHeight(double speed, double fetch)
		{
			if (speed == 0 || fetch == 0) return 0;
			var speedSquared = speed * speed;
			return SmbHeight * speedSquared / PhysicalConstants.Gravity *
				Math.Tanh(SmbFetch * Math.Pow(PhysicalConstants.Gravity * fetch / speedSquared, SmbPower));
		}

		private double SwellHeightAt(int node)
		{
			var sample = _field.Node(node, SwellFromSector);
			return Math.Min(SwellHeight * sample.Exposure, DepthHeightRatio * sample.Depth);
		}

		private double SwellAt(SeaField.Cell cell) =>
			cell.Blend(SwellHeightAt(cell.A), SwellHeightAt(cell.B), SwellHeightAt(cell.C), SwellHeightAt(cell.D));

		private static void WriteBand(Span<WaveComponent> destination, long epoch, int firstIndex, double elapsed,
			double direction, double spread, double minWavelength, double maxWavelength, double height)
		{
			// Equal variance among the six cosine components: sum(A²/2) = (Hs/4)².
			var amplitude = height / Math.Sqrt(8 * BandCount);
			for (var i = 0; i < BandCount; i++)
			{
				var fraction = i / (double)(BandCount - 1);
				var wavelength = minWavelength + fraction * (maxWavelength - minWavelength);
				// Alternate direction across the spectrum rather than correlating wavelength and direction.
				var spreadFraction = ((i * (BandCount - 1) + BandCount / 2) % BandCount) / (double)(BandCount - 1);
				var heading = direction + (2 * spreadFraction - 1) * spread;
				var k = 2 * Math.PI / wavelength;
				var omega = Math.Sqrt(PhysicalConstants.Gravity * k);
				var phase = 2 * Math.PI * Hash(epoch, firstIndex + i) - omega * elapsed;
				destination[i] = new WaveComponent(amplitude, k * Math.Cos(heading), k * Math.Sin(heading), phase);
			}
		}

		private static double Hash(long epoch, int index)
		{
			// SplitMix64-style fixed integer mixing, matching GustOptions determinism.
			unchecked
			{
				var value = (ulong)epoch + ((ulong)index << 32) + 0x9e3779b97f4a7c15UL;
				value = (value ^ (value >> 30)) * 0xbf58476d1ce4e5b9UL;
				value = (value ^ (value >> 27)) * 0x94d049bb133111ebUL;
				value ^= value >> 31;
				return (value >> 11) * (1.0 / 9007199254740992.0);
			}
		}
	}
}
