using System;
using FerrySim.Core.World;

namespace FerrySim.Core.Sea
{
	/// <summary>
	/// Immutable decoded harbor sea pack. A usable field requires its verified runtime pack,
	/// which owns the shared lattice's active-cell mask. JSON and raw-byte verification live in
	/// FerrySim.Core.Serialization, as for the runtime and chart packs.
	/// </summary>
	public sealed class SeaPack
	{
		public const string Format = "ferrysim-harbor-sea/1";
		public const string CoordinateFrame = "NED horizontal metres; north,east; heights NAVD88 unless explicitly stated";
		private readonly SeaField _field;
		private readonly bool[] _hasData;

		/// <summary>Construct from decoded, validated pack data; arrays are copied.</summary>
		public SeaPack(string digest, string runtimeDigest, string environmentDepthDigest, double north, double east,
			double spacing, int rows, int columns, double[] fetch, double[] exposure, double[] depth, bool[] hasData)
		{
			Digest = digest; RuntimeDigest = runtimeDigest; EnvironmentDepthDigest = environmentDepthDigest;
			OriginNorth = north; OriginEast = east; CellSize = spacing; Rows = rows; Columns = columns;
			if (hasData == null || hasData.Length != (long)rows * columns)
				throw new ArgumentException("Sea node availability must match the lattice.", nameof(hasData));
			_hasData = (bool[])hasData.Clone();
			_field = SeaField.FromArrays(north, east, spacing, rows, columns, fetch, exposure, depth);
		}

		public string Digest { get; }
		public string RuntimeDigest { get; }
		public string EnvironmentDepthDigest { get; }
		public double OriginNorth { get; }
		public double OriginEast { get; }
		public double CellSize { get; }
		public int Rows { get; }
		public int Columns { get; }

		/// <summary>Validate runtime linkage and attach its mask before permitting sea sampling.</summary>
		public SeaField CreateField(HarborRuntimePack runtime)
		{
			if (runtime == null) throw new ArgumentNullException(nameof(runtime));
			if (runtime.Digest != RuntimeDigest || runtime.EnvironmentDepthDigest != EnvironmentDepthDigest)
				throw new ArgumentException("Sea pack runtime or environment depth digest mismatch.", nameof(runtime));
			var lattice = runtime.Geoid;
			var origin = runtime.Manifest?["origin_latlon"].Items;
			if (runtime.Region != "harbor" || runtime.Manifest?["coordinate_frame"].Text != CoordinateFrame ||
				origin == null || origin.Count != 2 || origin[0].Number != 40.7 || origin[1].Number != -74.015 ||
				lattice == null || lattice.OriginNorth != OriginNorth || lattice.OriginEast != OriginEast ||
				lattice.CellSize != CellSize || lattice.Rows != Rows || lattice.Columns != Columns)
				throw new ArgumentException("Sea pack runtime coordinate frame or lattice mismatch.", nameof(runtime));
			for (var row = 0; row < Rows; row++)
				for (var column = 0; column < Columns; column++)
				{
					if (!_hasData[row * Columns + column]) continue;
					if (!lattice.CellActive(row, column) && !lattice.CellActive(row - 1, column) &&
						!lattice.CellActive(row, column - 1) && !lattice.CellActive(row - 1, column - 1))
						throw new ArgumentException("Sea fetch.bin contains data outside active runtime nodes.", nameof(runtime));
				}
			return _field.WithCoverage(lattice);
		}
	}
}
