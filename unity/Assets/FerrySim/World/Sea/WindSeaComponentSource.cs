using System;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Sea;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// Reads the core's <see cref="WindSea"/> into a <see cref="SeaComponentTable"/>. The core gives the same wave vectors
	/// and phases everywhere in an epoch and amplitudes that are bilinear on its sea lattice, so the amplitude grid is laid
	/// on that lattice: the shader's bilinear read then reproduces the core's amplitude field exactly. Phases are moved
	/// to the anchor in doubles. Allocation-free after construction.
	/// </summary>
	public sealed class WindSeaComponentSource : ISeaComponentSource
	{
		private const double Gravity = 9.80665;
		private readonly WindSea _sea;
		private readonly FerrySim.Core.Contracts.IEnvironment _environment;
		private double _gridNorth;
		private double _gridEast;
		private readonly Func<double> _time;
		private readonly double _latticeNorth;
		private readonly double _latticeEast;
		private readonly double _spacing;
		private readonly int _size;
		private readonly WaveComponent[] _sample = new WaveComponent[WindSea.ComponentCount];
		private readonly double[] _waveNorth = new double[WindSea.ComponentCount];
		private readonly double[] _waveEast = new double[WindSea.ComponentCount];
		private readonly double[] _phase = new double[WindSea.ComponentCount];
		private readonly bool[] _known = new bool[WindSea.ComponentCount];
		private readonly double[] _amplitudes = new double[WindSea.ComponentCount * SeaComponentTable.GridNodes];

		/// <summary>
		/// <paramref name="latticeNorth"/>, <paramref name="latticeEast"/> and <paramref name="latticeSpacing"/> describe the
		/// sea field's node lattice (any node and its spacing). <paramref name="time"/> returns the simulation render time.
		/// </summary>
		public WindSeaComponentSource(WindSea sea, double latticeNorth, double latticeEast, double latticeSpacing, Func<double> time)
			: this(sea, null, latticeNorth, latticeEast, latticeSpacing, time)
		{
		}

		/// <summary>
		/// As above, with the environment the sea was built from: its wind at the anchor is passed on for shading. Without
		/// one (null), the wind is read back off the spectrum's wavelengths and directions.
		/// </summary>
		public WindSeaComponentSource(WindSea sea, FerrySim.Core.Contracts.IEnvironment environment, double latticeNorth, double latticeEast, double latticeSpacing, Func<double> time)
		{
			_environment = environment;
			_sea = sea ?? throw new ArgumentNullException(nameof(sea));
			_time = time ?? throw new ArgumentNullException(nameof(time));
			if (!(latticeSpacing > 0) || double.IsInfinity(latticeSpacing) || double.IsNaN(latticeNorth + latticeEast))
			{
				throw new ArgumentOutOfRangeException(nameof(latticeSpacing));
			}

			if (WindSea.ComponentCount > SeaComponentTable.MaxComponents)
			{
				throw new InvalidOperationException("The core sea has more components than the shader evaluates.");
			}

			_latticeNorth = latticeNorth;
			_latticeEast = latticeEast;

			// Whole lattice cells per grid cell, so grid nodes stay on lattice nodes and the bilinear read stays exact.
			var span = 2 * SeaComponentTable.RequiredHalfSpan;
			var multiple = 1;
			while (Math.Ceiling(span / (latticeSpacing * multiple)) + 2 > SeaComponentTable.MaxGridSize)
			{
				multiple++;
			}

			_spacing = latticeSpacing * multiple;
			_size = (int)Math.Ceiling(span / _spacing) + 2;
		}

		/// <summary>Amplitude grid spacing, metres: the lattice spacing, or a whole multiple of it when the lattice is too fine for the grid.</summary>
		public double GridSpacing => _spacing;

		/// <summary>Nodes per side of the amplitude grid.</summary>
		public int GridSize => _size;

		/// <summary>How many grid nodes in the last fill disagreed with the first node on a wave vector (the wind varies in space).</summary>
		public int WaveVectorMismatches { get; private set; }

		public void Fill(double anchorNorth, double anchorEast, SeaComponentTable table)
		{
			var time = _time();
			table.Reset(anchorNorth, anchorEast, time);
			WaveVectorMismatches = 0;
			if (_sea.IsCalm)
			{
				return;
			}

			var gridNorth = _latticeNorth + Math.Floor((anchorNorth - SeaComponentTable.RequiredHalfSpan - _latticeNorth) / _spacing) * _spacing;
			var gridEast = _latticeEast + Math.Floor((anchorEast - SeaComponentTable.RequiredHalfSpan - _latticeEast) / _spacing) * _spacing;
			table.SetGrid(gridNorth, gridEast, _spacing, _size);
			_gridNorth = gridNorth;
			_gridEast = gridEast;
			Array.Clear(_known, 0, _known.Length);
			var span = new Span<WaveComponent>(_sample);
			for (var row = 0; row < _size; row++)
			{
				for (var column = 0; column < _size; column++)
				{
					_sea.SampleComponents(gridNorth + row * _spacing, gridEast + column * _spacing, time, span);
					for (var i = 0; i < WindSea.ComponentCount; i++)
					{
						var component = _sample[i];
						_amplitudes[i * SeaComponentTable.GridNodes + row * SeaComponentTable.MaxGridSize + column] = component.Amplitude;
						if (component.Amplitude == 0)
						{
							continue;
						}

						if (!_known[i])
						{
							_known[i] = true;
							_waveNorth[i] = component.WaveNorth;
							_waveEast[i] = component.WaveEast;
							_phase[i] = component.Phase;
						}
						else if (component.WaveNorth != _waveNorth[i] || component.WaveEast != _waveEast[i] || component.Phase != _phase[i])
						{
							WaveVectorMismatches++;
						}
					}
				}
			}

			for (var i = 0; i < WindSea.ComponentCount; i++)
			{
				if (!_known[i])
				{
					continue;
				}

				var k = Math.Sqrt(_waveNorth[i] * _waveNorth[i] + _waveEast[i] * _waveEast[i]);
				var index = table.AddAbsolute(_waveNorth[i], _waveEast[i], Math.Sqrt(Gravity * k), _phase[i]);
				for (var row = 0; row < _size; row++)
				{
					for (var column = 0; column < _size; column++)
					{
						table.SetAmplitude(index, row, column, _amplitudes[i * SeaComponentTable.GridNodes + row * SeaComponentTable.MaxGridSize + column]);
					}
				}
			}

			if (table.Count == 0)
			{
				return;
			}

			if (_environment != null)
			{
				var wind = _environment.SampleWind(anchorNorth, anchorEast, time);
				table.SetWind(wind.North, wind.East);
			}
			else if (EstimateWind(anchorNorth, anchorEast, out var north, out var east))
			{
				table.SetWind(north, east);
			}
		}

		// The wind-swell/2 layout the estimate reads back (core WindSea, private there; the model version is pinned by
		// SeaWindTests): 12 log-spaced wavelengths per epoch from max(3 m, 0.16 Lp) to 2 Lp, Lp the SMB/CERC peak
		// wavelength for the wind over a 10 km reference fetch; component i heads at the wind direction plus
		// (2 ((5 i + 6) mod 12) / 11 - 1) times a half-spread going from 0.55 rad (shortest) to 0.35 rad (longest).
		private const int EpochComponents = 12;
		private const double MinWavelength = 3;
		private const double ReferenceFetch = 10000;
		private const double MinPeakRatio = 0.16;
		private const double MaxPeakRatio = 2;
		private const double ShortSpread = 0.55;
		private const double LongSpread = 0.35;
		private const double SmbPeriod = 7.54;
		private const double SmbPeriodFetch = 0.077;
		private const double SmbPeriodPower = 0.25;

		/// <summary>
		/// The wind each epoch's spectrum was built for, read back off its components' wavelengths and headings, blended by
		/// the epochs' variance at the anchor. False when no epoch component is present.
		/// </summary>
		private bool EstimateWind(double anchorNorth, double anchorEast, out double north, out double east)
		{
			north = 0;
			east = 0;
			var total = 0.0;
			for (var epoch = 0; epoch < 2; epoch++)
			{
				var variance = 0.0;
				var longest = -1;
				for (var j = 0; j < EpochComponents; j++)
				{
					var i = epoch * EpochComponents + j;
					if (!_known[i])
					{
						continue;
					}

					longest = j;
					var a = AnchorAmplitude(i, anchorNorth, anchorEast);
					variance += a * a;
				}

				if (longest < 0 || !(variance > 0))
				{
					continue;
				}

				var component = epoch * EpochComponents + longest;
				var k = Math.Sqrt(_waveNorth[component] * _waveNorth[component] + _waveEast[component] * _waveEast[component]);
				var speed = SpeedForWavelength(longest, 2 * Math.PI / k);
				var fraction = longest / (double)(EpochComponents - 1);
				var spread = ShortSpread + fraction * (LongSpread - ShortSpread);
				var spreadFraction = ((longest * 5 + EpochComponents / 2) % EpochComponents) / (double)(EpochComponents - 1);
				var direction = Math.Atan2(_waveEast[component], _waveNorth[component]) - (2 * spreadFraction - 1) * spread;
				north += variance * speed * Math.Cos(direction);
				east += variance * speed * Math.Sin(direction);
				total += variance;
			}

			if (!(total > 0))
			{
				return false;
			}

			north /= total;
			east /= total;
			return true;
		}

		private double AnchorAmplitude(int component, double anchorNorth, double anchorEast)
		{
			// Nearest grid node to the anchor: enough to weigh the epochs.
			var row = (int)Math.Round((anchorNorth - _gridNorth) / _spacing);
			var column = (int)Math.Round((anchorEast - _gridEast) / _spacing);
			row = Math.Max(0, Math.Min(_size - 1, row));
			column = Math.Max(0, Math.Min(_size - 1, column));
			return _amplitudes[component * SeaComponentTable.GridNodes + row * SeaComponentTable.MaxGridSize + column];
		}

		/// <summary>The wind speed whose wind-swell/2 grid puts component <paramref name="index"/> at a wavelength (bisection).</summary>
		private static double SpeedForWavelength(int index, double wavelength)
		{
			double low = 0.05, high = 80;
			for (var i = 0; i < 60; i++)
			{
				var middle = 0.5 * (low + high);
				if (GridWavelength(index, middle) < wavelength) low = middle;
				else high = middle;
			}

			return 0.5 * (low + high);
		}

		private static double GridWavelength(int index, double speed)
		{
			var dimensionlessFetch = PhysicalConstants.Gravity * ReferenceFetch / (speed * speed);
			var period = SmbPeriod * speed / PhysicalConstants.Gravity * Math.Tanh(SmbPeriodFetch * Math.Pow(dimensionlessFetch, SmbPeriodPower));
			var peak = PhysicalConstants.Gravity * period * period / (2 * Math.PI);
			var shortest = Math.Max(MinWavelength, MinPeakRatio * peak);
			var longest = Math.Max(shortest, MaxPeakRatio * peak);
			return shortest * Math.Pow(longest / shortest, index / (double)(EpochComponents - 1));
		}
	}
}
