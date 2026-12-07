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
		public const string ModelVersion = "wind-swell/2";

		// All empirical sea-state tuning lives here. Estimates pending harbour wave measurements.
		private const double EpochSeconds = 600; // s, estimated wind-sea update interval
		private const int WindKnots = 6; // count, estimated quadrature resolution
		private const double WindKnotSeconds = 300; // s, estimated spacing over previous 1800 s
		private const int EpochComponents = 12; // count, fixed shader slot layout
		private const double MinWavelength = 3; // m, estimated near-mesh resolution floor
		private const double ReferenceFetch = 10000; // m, estimated common harbor fetch for shared wavelength grid
		private const double MinPeakRatio = 0.16; // dimensionless, estimated short tail extent relative to reference peak
		private const double MaxPeakRatio = 2; // dimensionless, estimated upper extent covering the 40 km fetch cap
		private const double ShortSpread = 0.55; // rad, estimated short-tail directional half-spread
		private const double LongSpread = 0.35; // rad, estimated long-wave directional half-spread
		private const double SpectrumDecay = 1.25; // dimensionless, Pierson-Moskowitz long-wave exponential decay
		private const double PeakEnhancement = 2.3; // dimensionless, estimated JONSWAP-like peak boost above the base spectrum
		private const double PeakWidth = 0.35; // dimensionless, estimated triangular peak half-width in wavelength ratio
		private const double BreakingSteepness = 1.0 / 7; // dimensionless, approximate deep-water individual wave height/length limit
		private const double SmbHeight = 0.283; // dimensionless, estimated SMB fetch-height coefficient
		private const double SmbFetch = 0.0125; // dimensionless, estimated SMB fetch-growth coefficient
		private const double SmbPower = 0.42; // dimensionless, estimated SMB fetch-growth exponent
		private const double SmbPeriod = 7.54; // dimensionless, SMB/CERC fetch-limited peak-period coefficient
		private const double SmbPeriodFetch = 0.077; // dimensionless, SMB/CERC fetch-period growth coefficient
		private const double SmbPeriodPower = 0.25; // dimensionless, SMB/CERC fetch-period growth exponent
		private const double DepthHeightRatio = 0.5; // dimensionless, estimated depth limit for Hs
		private const double SwellHeight = 0.45; // m Hs, estimated fully open ocean swell
		private const double SwellPeriod = 8; // s, estimated swell period
		private const int SwellFromSector = 6; // sector index, estimated source from south-east (135 degrees)
		private const double SwellPhase = 0.7; // rad, estimated fixed swell phase

		public const int ComponentCount = 2 * EpochComponents + 1;
		private readonly IEnvironment _environment;
		private readonly SeaField _field;
		private readonly UniformEnvironment _uniform;
		private readonly DataEnvironment _data;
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
			_data = _environment as DataEnvironment;
			_epochOffset = _data?.EpochOffset ?? 0;
			IsCalm = !field.HasExposureFrom(SwellFromSector) && (!field.HasFetch || (_uniform != null && _uniform.Wind.Magnitude == 0) ||
				(_data != null && !_data.HasNonzeroWind));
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
		/// Writes the instantaneous local cosines into caller-owned storage: 12 components in
		/// increasing wavelength for epoch e, 12 for e+1, then swell. Amplitudes already include the epoch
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
			// Normalize the smooth crossfade in variance, so equal-height epochs do not
			// lose half their component variance at the midpoint.
			var oldWeight = 1 - blend;
			var norm = Math.Sqrt(oldWeight * oldWeight + blend * blend);
			var a = MeanWind(epochTime);
			var b = MeanWind(epochTime + EpochSeconds);
			var swell = SwellAt(cell);
			WriteEpoch(a, cell, unchecked((long)epoch), elapsed, oldWeight / norm, destination.Slice(0, EpochComponents));
			WriteEpoch(b, cell, unchecked((long)(epoch + 1)), elapsed - EpochSeconds, blend / norm, destination.Slice(EpochComponents, EpochComponents));

			var omega = 2 * Math.PI / SwellPeriod;
			var k = omega * omega / PhysicalConstants.Gravity;
			var toward = (SwellFromSector + SeaField.SectorCount / 2) * (2 * Math.PI / SeaField.SectorCount);
			destination[ComponentCount - 1] = new WaveComponent(swell / Math.Sqrt(8), k * Math.Cos(toward),
				k * Math.Sin(toward), SwellPhase - omega * (packTime % SwellPeriod));
		}

		private HorizontalVector MeanWind(double epochTime)
		{
			if (_uniform != null) return _uniform.Wind;
			if (_data != null && !_data.HasNonzeroWind) return HorizontalVector.Zero;
			var wind = HorizontalVector.Zero;
			for (var i = 0; i < WindKnots; i++)
			{
				var knot = epochTime - (i + 0.5) * WindKnotSeconds - _epochOffset;
				// Harbor data wind is spatially uniform. For a spatially varying
				// provider use the fixed world origin as the epoch reference; shader
				// nodes must share vectors, frequencies, phases and sector.
				wind += _data != null ? _data.SampleWindUncounted(knot) : _environment.SampleWind(0, 0, knot);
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
			// A shared logarithmic wavelength grid follows the wind via the reference
			// fetch; local fetch selects the peak by varying amplitudes alone. This is
			// required by the renderer, which interpolates amplitudes on the lattice.
			var peak = PeakWavelength(speed, ReferenceFetch);
			var shortest = Math.Max(MinWavelength, MinPeakRatio * peak);
			var longest = Math.Max(shortest, MaxPeakRatio * peak);
			var step = Math.Pow(longest / shortest, 1.0 / (EpochComponents - 1));
			Span<double> wavelengths = stackalloc double[EpochComponents];
			wavelengths[0] = shortest;
			for (var i = 1; i < EpochComponents; i++) wavelengths[i] = wavelengths[i - 1] * step;

			Span<double> a = stackalloc double[EpochComponents];
			Span<double> b = stackalloc double[EpochComponents];
			Span<double> c = stackalloc double[EpochComponents];
			Span<double> d = stackalloc double[EpochComponents];
			NodeAmplitudes(cell.A, sector, speed, wavelengths, a);
			if (cell.B == cell.A) a.CopyTo(b);
			else NodeAmplitudes(cell.B, sector, speed, wavelengths, b);
			if (cell.C == cell.A) a.CopyTo(c);
			else NodeAmplitudes(cell.C, sector, speed, wavelengths, c);
			if (cell.D == cell.C) c.CopyTo(d);
			else if (cell.D == cell.B) b.CopyTo(d);
			else NodeAmplitudes(cell.D, sector, speed, wavelengths, d);

			for (var i = 0; i < EpochComponents; i++)
			{
				var fraction = i / (double)(EpochComponents - 1);
				var spread = ShortSpread + fraction * (LongSpread - ShortSpread);
				// Permute across the spectrum rather than correlating wavelength and direction.
				var spreadFraction = ((i * 5 + EpochComponents / 2) % EpochComponents) / (double)(EpochComponents - 1);
				var heading = direction + (2 * spreadFraction - 1) * spread;
				var k = 2 * Math.PI / wavelengths[i];
				var omega = Math.Sqrt(PhysicalConstants.Gravity * k);
				var phase = 2 * Math.PI * Hash(epoch, i) - omega * elapsed;
				var amplitude = weight * cell.Blend(a[i], b[i], c[i], d[i]);
				destination[i] = new WaveComponent(amplitude, k * Math.Cos(heading), k * Math.Sin(heading), phase);
			}
		}

		private void NodeAmplitudes(int node, int sector, double speed, ReadOnlySpan<double> wavelengths, Span<double> amplitudes)
		{
			var sample = _field.Node(node, sector);
			var swell = SwellHeightAt(node);
			var cap = DepthHeightRatio * sample.Depth;
			// Reserve swell variance before limiting wind sea. Hs = 4*sqrt(variance).
			var available = Math.Sqrt(Math.Max(0, cap * cap - swell * swell));
			var height = Math.Min(available, FetchHeight(speed, sample.Fetch));
			if (height == 0)
			{
				amplitudes.Clear();
				return;
			}
			var peak = Math.Max(MinWavelength, PeakWavelength(speed, sample.Fetch));
			var sum = 0.0;
			for (var i = 0; i < EpochComponents; i++)
			{
				var ratio = wavelengths[i] / peak;
				var squared = ratio * ratio;
				// PM spectral density integrated over equally spaced log-frequency bins:
				// f*S(f) proportional to (lambda/lambdaPeak)^2 * exp(-1.25*ratio^2).
				// A simple JONSWAP-like triangular enhancement concentrates the young sea
				// at its local peak; the tail retains some shorter, steeper waves.
				var boost = 1 + PeakEnhancement * Math.Max(0, 1 - Math.Abs(ratio - 1) / PeakWidth);
				var varianceWeight = squared * Math.Exp(-SpectrumDecay * squared) * boost;
				amplitudes[i] = varianceWeight;
				sum += varianceWeight;
			}
			var scale = height / Math.Sqrt(8 * sum);
			for (var i = 0; i < EpochComponents; i++)
			{
				// Normalize to the fetch/depth-limited Hs. The last-resort breaking
				// cap only removes variance if a component would be physically unstable.
				amplitudes[i] = Math.Min(scale * Math.Sqrt(amplitudes[i]), 0.5 * BreakingSteepness * wavelengths[i]);
			}
		}

		private static double PeakWavelength(double speed, double fetch)
		{
			var dimensionlessFetch = PhysicalConstants.Gravity * fetch / (speed * speed);
			var period = SmbPeriod * speed / PhysicalConstants.Gravity *
				Math.Tanh(SmbPeriodFetch * Math.Pow(dimensionlessFetch, SmbPeriodPower));
			return PhysicalConstants.Gravity * period * period / (2 * Math.PI);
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
