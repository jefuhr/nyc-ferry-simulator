using System;
using FerrySim.Core.World;

namespace FerrySim.Core.Sea
{
	/// <summary>Immutable exposure lattice in north/east metres, with meteorological sectors.</summary>
	public sealed class SeaField
	{
		public const int SectorCount = 16;
		private readonly double _north, _east, _spacing;
		private readonly int _rows, _columns;
		private readonly double[] _fetch, _exposure, _depth;
		private readonly bool _uniform, _sectorExposure;
		private readonly HarborGeoidLattice _coverage;

		/// <summary>Uniform exposure at every position, primarily for trials and tests.</summary>
		public SeaField(double fetch, double exposure, double depth)
			: this(0, 0, 1, 1, 1, UniformFetch(fetch), new[] { exposure }, new[] { depth }, true)
		{
		}

		/// <summary>
		/// Copies arrays in row-major order (north increases with row, east with column).
		/// Each node has 16 consecutive fetch values (metres), from north clockwise in 22.5-degree
		/// steps. Exposure is either one value per node or 16 values in the same order.
		/// Depth is one nonnegative cap (metres) per node. Dry/unknown nodes should have zero depth.
		/// Coverage includes the outermost nodes; outside the rectangle there is no sea.
		/// </summary>
		public static SeaField FromArrays(double north, double east, double spacing, int rows, int columns,
			double[] fetch, double[] exposure, double[] depth) =>
			new SeaField(north, east, spacing, rows, columns, fetch, exposure, depth, false);

		private SeaField(double north, double east, double spacing, int rows, int columns,
			double[] fetch, double[] exposure, double[] depth, bool uniform)
		{
			if (!Finite(north) || !Finite(east) || !Finite(spacing) || spacing <= 0 || rows < 1 || columns < 1)
				throw new ArgumentException("Sea lattice must have finite coordinates, positive spacing and dimensions.");
			var count = checked(rows * columns);
			var sectors = checked(count * SectorCount);
			if (fetch == null || fetch.Length != sectors || depth == null || depth.Length != count ||
				exposure == null || (exposure.Length != count && exposure.Length != sectors))
				throw new ArgumentException("Sea lattice array lengths must match its dimensions.");
			_north = north; _east = east; _spacing = spacing; _rows = rows; _columns = columns;
			_uniform = uniform; _sectorExposure = exposure.Length == sectors;
			_fetch = CopyValidated(fetch, double.MaxValue);
			_exposure = CopyValidated(exposure, 1);
			_depth = CopyValidated(depth, double.MaxValue);
			for (var node = 0; node < count; node++)
			{
				if (_depth[node] == 0) continue;
				for (var sector = 0; sector < SectorCount; sector++)
				{
					HasFetch |= Node(node, sector).Fetch > 0;
					HasExposure |= Node(node, sector).Exposure > 0;
				}
			}
		}

		public bool HasFetch { get; }
		public bool HasExposure { get; }
		public bool IsCalm => !HasFetch && !HasExposure;

		// A swell model with a fixed incoming sector must not mistake exposure in
		// another sector for a nonzero component.
		internal bool HasExposureFrom(int sector)
		{
			if (!HasExposure) return false;
			for (var node = 0; node < _depth.Length; node++)
				if (_depth[node] > 0 && Node(node, sector).Exposure > 0) return true;
			return false;
		}

		// Share immutable values when attaching the verified runtime cell mask.
		internal SeaField WithCoverage(HarborGeoidLattice coverage) => new SeaField(this, coverage);

		private SeaField(SeaField source, HarborGeoidLattice coverage)
		{
			_north = source._north; _east = source._east; _spacing = source._spacing;
			_rows = source._rows; _columns = source._columns;
			_fetch = source._fetch; _exposure = source._exposure; _depth = source._depth;
			_uniform = source._uniform; _sectorExposure = source._sectorExposure;
			HasFetch = source.HasFetch; HasExposure = source.HasExposure;
			_coverage = coverage;
		}

		/// <summary>Interpolated raw values for a particular incoming direction sector.</summary>
		public bool TrySample(double north, double east, int sector, out SeaNode sample)
		{
			if ((uint)sector >= SectorCount) throw new ArgumentOutOfRangeException(nameof(sector));
			if (!TryCell(north, east, out var cell))
			{
				sample = default;
				return false;
			}
			var a = Node(cell.A, sector); var b = Node(cell.B, sector);
			var c = Node(cell.C, sector); var d = Node(cell.D, sector);
			sample = new SeaNode(cell.Blend(a.Fetch, b.Fetch, c.Fetch, d.Fetch),
				cell.Blend(a.Exposure, b.Exposure, c.Exposure, d.Exposure),
				cell.Blend(a.Depth, b.Depth, c.Depth, d.Depth));
			return true;
		}

		internal SeaNode Node(int node, int sector) => new SeaNode(_fetch[node * SectorCount + sector],
			_exposure[_sectorExposure ? node * SectorCount + sector : node], _depth[node]);

		internal bool TryCell(double north, double east, out Cell cell)
		{
			cell = default;
			if (!Finite(north) || !Finite(east)) return false;
			if (_uniform) return true;
			var row = (north - _north) / _spacing;
			var column = (east - _east) / _spacing;
			if (row < 0 || row > _rows - 1 || column < 0 || column > _columns - 1) return false;
			if (_coverage != null)
			{
				// Use the runtime lattice's owner order, including shared edges/corners:
				// an inactive cell must never interpolate even if four neighbours have data.
				var ri = Math.Min((int)row, _rows - 2);
				var ci = Math.Min((int)column, _columns - 2);
				for (var a = ri; a >= ri - 1; a--)
					for (var b = ci; b >= ci - 1; b--)
					{
						if (!_coverage.CellActive(a, b) || row < a || row > a + 1 || column < b || column > b + 1)
							continue;
						var index = a * _columns + b;
						cell = new Cell(index, index + 1, index + _columns, index + _columns + 1, row - a, column - b);
						return true;
					}
				return false;
			}
			var r = (int)row; var c = (int)column;
			var nextR = Math.Min(r + 1, _rows - 1);
			var nextC = Math.Min(c + 1, _columns - 1);
			cell = new Cell(r * _columns + c, r * _columns + nextC,
				nextR * _columns + c, nextR * _columns + nextC, row - r, column - c);
			return true;
		}

		internal readonly struct Cell
		{
			public readonly int A, B, C, D;
			private readonly double _row, _column;

			public Cell(int a, int b, int c, int d, double row, double column)
			{
				A = a; B = b; C = c; D = d; _row = row; _column = column;
			}

			public double Blend(double a, double b, double c, double d)
			{
				var low = a + _column * (b - a);
				var high = c + _column * (d - c);
				return low + _row * (high - low);
			}
		}

		private static double[] UniformFetch(double fetch)
		{
			var result = new double[SectorCount];
			for (var i = 0; i < result.Length; i++) result[i] = fetch;
			return result;
		}

		private static double[] CopyValidated(double[] values, double maximum)
		{
			var copy = (double[])values.Clone();
			foreach (var value in copy)
				if (!Finite(value) || value < 0 || value > maximum)
					throw new ArgumentException("Sea lattice values must be finite and within their physical range.");
			return copy;
		}

		internal static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
	}

	public readonly struct SeaNode
	{
		public SeaNode(double fetch, double exposure, double depth)
		{
			Fetch = fetch; Exposure = exposure; Depth = depth;
		}

		public double Fetch { get; }
		public double Exposure { get; }
		public double Depth { get; }
	}
}
