using System;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// Supplies the sea the water draws. The renderer calls <see cref="Fill"/> once per frame with an anchor near the
	/// camera; the source writes the components the core sea uses at its current render time. Implementations must
	/// not allocate in <see cref="Fill"/>.
	/// </summary>
	public interface ISeaComponentSource
	{
		/// <summary>
		/// Resets <paramref name="table"/> to the anchor and the source's render time, then writes every component with
		/// its phase at the anchor and its amplitude at each node of an amplitude grid that covers the anchor plus or minus
		/// <see cref="SeaComponentTable.RequiredHalfSpan"/> metres. A calm sea writes no components.
		/// </summary>
		void Fill(double anchorNorth, double anchorEast, SeaComponentTable table);
	}

	/// <summary>Which epoch weight scales a component: the older epoch's (1 - w), the newer's (w), or none.</summary>
	public enum SeaEpoch : byte
	{
		/// <summary>Amplitudes already carry any blend (the core's <c>WindSea.SampleComponents</c> does this), or the component never blends.</summary>
		Steady = 0,

		/// <summary>Scaled by 1 - <see cref="SeaComponentTable.BlendWeight"/>.</summary>
		Older = 1,

		/// <summary>Scaled by <see cref="SeaComponentTable.BlendWeight"/>.</summary>
		Newer = 2,
	}

	/// <summary>
	/// One cosine of the sea, A cos(kN (north - anchorNorth) + kE (east - anchorEast) + phase), with the same sign
	/// convention as the core's <c>WaveComponent</c>.
	/// </summary>
	public struct SeaWave
	{
		/// <summary>North component of the wave vector, rad/m.</summary>
		public double WaveNorth;

		/// <summary>East component of the wave vector, rad/m.</summary>
		public double WaveEast;

		/// <summary>Angular frequency, rad/s. Informational: the phase already includes time.</summary>
		public double AngularFrequency;

		/// <summary>Phase at the table's anchor and time, radians, wrapped to [0, 2 pi) in doubles.</summary>
		public double Phase;

		/// <summary>Which epoch weight applies.</summary>
		public SeaEpoch Epoch;

		/// <summary>Wavelength in metres, or infinity for a zero wave vector.</summary>
		public double Wavelength => 2.0 * Math.PI / Math.Sqrt(WaveNorth * WaveNorth + WaveEast * WaveEast);
	}

	/// <summary>
	/// A fixed-size snapshot of the sea near the camera: up to <see cref="MaxComponents"/> cosines with their phases at
	/// one anchor (computed in doubles, so the shader only ever sees small coordinates), and each component's amplitude
	/// on a small square grid of nodes, read with bilinear interpolation. Allocated once; filling it allocates nothing.
	/// </summary>
	public sealed class SeaComponentTable
	{
		/// <summary>Most components the shader evaluates.</summary>
		public const int MaxComponents = 32;

		/// <summary>Most amplitude nodes per grid side.</summary>
		public const int MaxGridSize = 12;

		/// <summary>Amplitude grid storage per component.</summary>
		public const int GridNodes = MaxGridSize * MaxGridSize;

		/// <summary>How far the amplitude grid must reach from the anchor in north and east, metres.</summary>
		public const double RequiredHalfSpan = SeaClipmapLayout.HalfSize + SeaClipmapLayout.SnapSpacing;

		private readonly SeaWave[] _waves = new SeaWave[MaxComponents];
		private readonly double[] _amplitudes = new double[MaxComponents * GridNodes];

		public SeaComponentTable()
		{
			Reset(0, 0, 0);
		}

		public double AnchorNorth { get; private set; }

		public double AnchorEast { get; private set; }

		/// <summary>The simulation render time the phases belong to, seconds.</summary>
		public double Time { get; private set; }

		/// <summary>Weight of the newer epoch, 0..1, for components tagged <see cref="SeaEpoch.Older"/> or <see cref="SeaEpoch.Newer"/>.</summary>
		public double BlendWeight { get; set; }

		public int Count { get; private set; }

		/// <summary>True when the source supplied the wind at 10 m over the sea (<see cref="SetWind"/>); cleared by <see cref="Reset"/>.</summary>
		public bool HasWind { get; private set; }

		/// <summary>Wind velocity toward north at 10 m, m/s (zero without wind).</summary>
		public double WindNorth { get; private set; }

		/// <summary>Wind velocity toward east at 10 m, m/s (zero without wind).</summary>
		public double WindEast { get; private set; }

		/// <summary>Sets the wind (direction the air moves toward) the sea was raised by, for shading: roughness and whitecaps.</summary>
		public void SetWind(double north, double east)
		{
			HasWind = true;
			WindNorth = north;
			WindEast = east;
		}

		/// <summary>World north of the grid's first (south) row of nodes.</summary>
		public double GridNorth { get; private set; }

		/// <summary>World east of the grid's first (west) column of nodes.</summary>
		public double GridEast { get; private set; }

		/// <summary>Node spacing, metres.</summary>
		public double GridSpacing { get; private set; }

		/// <summary>Nodes per side in use, 2..<see cref="MaxGridSize"/>.</summary>
		public int GridSize { get; private set; }

		/// <summary>Read-only view of the components; only the first <see cref="Count"/> are meaningful.</summary>
		public ReadOnlySpan<SeaWave> Waves => new ReadOnlySpan<SeaWave>(_waves, 0, Count);

		/// <summary>Clears the components and binds the table to a new anchor and time. The grid defaults to one uniform cell over the required span.</summary>
		public void Reset(double anchorNorth, double anchorEast, double time)
		{
			AnchorNorth = anchorNorth;
			AnchorEast = anchorEast;
			Time = time;
			BlendWeight = 0;
			Count = 0;
			HasWind = false;
			WindNorth = 0;
			WindEast = 0;
			SetGrid(anchorNorth - RequiredHalfSpan, anchorEast - RequiredHalfSpan, 2 * RequiredHalfSpan, 2);
		}

		/// <summary>Places the amplitude grid: south-west node, spacing and nodes per side. Amplitudes are not cleared.</summary>
		public void SetGrid(double north, double east, double spacing, int size)
		{
			if (!(spacing > 0) || double.IsInfinity(spacing) || size < 2 || size > MaxGridSize || double.IsNaN(north + east))
			{
				throw new ArgumentOutOfRangeException(nameof(spacing), "The amplitude grid needs a positive spacing and 2 to 12 nodes per side.");
			}

			GridNorth = north;
			GridEast = east;
			GridSpacing = spacing;
			GridSize = size;
		}

		/// <summary>True when the grid reaches <see cref="RequiredHalfSpan"/> around the anchor.</summary>
		public bool GridCoversRequiredSpan =>
			GridNorth <= AnchorNorth - RequiredHalfSpan && GridEast <= AnchorEast - RequiredHalfSpan &&
			GridNorth + (GridSize - 1) * GridSpacing >= AnchorNorth + RequiredHalfSpan &&
			GridEast + (GridSize - 1) * GridSpacing >= AnchorEast + RequiredHalfSpan;

		/// <summary>
		/// Adds a component given its phase at the anchor (already including time); returns its index. Its amplitudes start
		/// at zero.
		/// </summary>
		public int Add(double waveNorth, double waveEast, double angularFrequency, double phaseAtAnchor, SeaEpoch epoch = SeaEpoch.Steady)
		{
			if (Count >= MaxComponents)
			{
				throw new InvalidOperationException("The sea table holds at most 32 components.");
			}

			var index = Count++;
			_waves[index] = new SeaWave
			{
				WaveNorth = waveNorth,
				WaveEast = waveEast,
				AngularFrequency = angularFrequency,
				Phase = WrapPhase(phaseAtAnchor),
				Epoch = epoch,
			};
			Array.Clear(_amplitudes, index * GridNodes, GridNodes);
			return index;
		}

		/// <summary>
		/// Adds a component from a core-style phase, A cos(kN north + kE east + phase), moving the phase to the anchor in doubles.
		/// </summary>
		public int AddAbsolute(double waveNorth, double waveEast, double angularFrequency, double phase, SeaEpoch epoch = SeaEpoch.Steady) =>
			Add(waveNorth, waveEast, angularFrequency, waveNorth * AnchorNorth + waveEast * AnchorEast + phase, epoch);

		/// <summary>Sets one component's amplitude at one node, metres. Row runs north, column east.</summary>
		public void SetAmplitude(int component, int row, int column, double amplitude)
		{
			if ((uint)component >= (uint)Count || (uint)row >= (uint)GridSize || (uint)column >= (uint)GridSize)
			{
				throw new ArgumentOutOfRangeException(nameof(component));
			}

			_amplitudes[component * GridNodes + row * MaxGridSize + column] = amplitude;
		}

		/// <summary>Sets one component's amplitude at every node.</summary>
		public void SetUniformAmplitude(int component, double amplitude)
		{
			for (var row = 0; row < GridSize; row++)
			{
				for (var column = 0; column < GridSize; column++)
				{
					SetAmplitude(component, row, column, amplitude);
				}
			}
		}

		public double Amplitude(int component, int row, int column) => _amplitudes[component * GridNodes + row * MaxGridSize + column];

		/// <summary>The epoch weight that scales a component.</summary>
		public double EpochWeight(int component)
		{
			switch (_waves[component].Epoch)
			{
				case SeaEpoch.Older: return 1.0 - BlendWeight;
				case SeaEpoch.Newer: return BlendWeight;
				default: return 1.0;
			}
		}

		public SeaWave Wave(int component) => _waves[component];

		/// <summary>
		/// The reference: the table's own sum of cosines in doubles at a world point, with the amplitude grid read bilinearly
		/// (clamped to its edge) and no fade or level-of-detail filter.
		/// </summary>
		public double ReferenceElevation(double north, double east)
		{
			Cell(north, east, out var row, out var column, out var fn, out var fe);
			var dn = north - AnchorNorth;
			var de = east - AnchorEast;
			var sum = 0.0;
			for (var i = 0; i < Count; i++)
			{
				var w = _waves[i];
				var amplitude = BilinearAmplitude(i, row, column, fn, fe);
				sum += EpochWeight(i) * amplitude * Math.Cos(w.WaveNorth * dn + w.WaveEast * de + w.Phase);
			}

			return sum;
		}

		/// <summary>Bilinear amplitude of a component at a world point, clamped to the grid.</summary>
		public double AmplitudeAt(int component, double north, double east)
		{
			Cell(north, east, out var row, out var column, out var fn, out var fe);
			return BilinearAmplitude(component, row, column, fn, fe);
		}

		private void Cell(double north, double east, out int row, out int column, out double fn, out double fe)
		{
			var last = GridSize - 1;
			var r = Math.Max(0.0, Math.Min(last, (north - GridNorth) / GridSpacing));
			var c = Math.Max(0.0, Math.Min(last, (east - GridEast) / GridSpacing));
			row = Math.Min((int)Math.Floor(r), last - 1);
			column = Math.Min((int)Math.Floor(c), last - 1);
			fn = r - row;
			fe = c - column;
		}

		private double BilinearAmplitude(int component, int row, int column, double fn, double fe)
		{
			var b = component * GridNodes + row * MaxGridSize + column;
			var south = _amplitudes[b] + fe * (_amplitudes[b + 1] - _amplitudes[b]);
			var north = _amplitudes[b + MaxGridSize] + fe * (_amplitudes[b + MaxGridSize + 1] - _amplitudes[b + MaxGridSize]);
			return south + fn * (north - south);
		}

		/// <summary>Wraps a phase to [0, 2 pi) in doubles.</summary>
		public static double WrapPhase(double phase)
		{
			const double turn = 2.0 * Math.PI;
			var wrapped = phase - turn * Math.Floor(phase / turn);
			return wrapped >= turn ? 0.0 : wrapped;
		}
	}
}
