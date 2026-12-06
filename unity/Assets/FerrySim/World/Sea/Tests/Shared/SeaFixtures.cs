using System;
using FerrySim.Core.Contracts;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.Core.Env;
using FerrySim.Core.Sea;
using FerrySim.Core.World;
using FerrySim.HarborWater;
using FerrySim.Sim;
using FerrySim.World;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>Synthetic harbor water and seas for the sea tests. Nothing here is real data.</summary>
	public static class SeaFixtures
	{
		/// <summary>
		/// A harbor water service over a square datum lattice of 250 m cells, all active, with a gently sloping datum around
		/// <paramref name="datum"/> metres and two gauges whose tide differs across the area.
		/// </summary>
		public static HarborWaterService Water(double originNorth, double originEast, int cells, double datum = -32.0, double tide = 0.5, double tideSpread = 0.2)
		{
			var nodes = cells + 1;
			var heights = new double[nodes * nodes];
			for (var row = 0; row < nodes; row++)
			{
				for (var column = 0; column < nodes; column++)
				{
					heights[row * nodes + column] = datum + 0.00002 * row * 250 - 0.00001 * column * 250 + 0.01 * Math.Sin(row * 0.7) * Math.Cos(column * 0.4);
				}
			}

			var mask = new byte[cells * cells];
			for (var i = 0; i < mask.Length; i++)
			{
				mask[i] = 1;
			}

			var grid = new HarborGeoidLattice(originNorth, originEast, 250, nodes, nodes, heights, mask);
			var times = new double[] { -3600, 0, 3600, 90000 };
			var size = cells * 250.0;
			var southWest = LocalTangentPlane.World.ToGeodetic(originNorth, originEast);
			var northEast = LocalTangentPlane.World.ToGeodetic(originNorth + size, originEast + size);
			var gauges = new[]
			{
				new WaterLevelStation("a", "a", southWest.LatitudeDegrees, southWest.LongitudeDegrees, originNorth, originEast, "synthetic", "",
					new ScalarSeries(times, new[] { tide - 0.5, tide, tide + 0.5, tide }), new bool[4]),
				new WaterLevelStation("b", "b", northEast.LatitudeDegrees, northEast.LongitudeDegrees, originNorth + size, originEast + size, "synthetic", "",
					new ScalarSeries(times, new[] { tide + tideSpread - 0.5, tide + tideSpread, tide + tideSpread + 0.5, tide + tideSpread }), new bool[4]),
			};
			var depth = new DepthSet("harbor", "NAVD88", 20, new[] { new DepthGrid("synthetic", originNorth, originEast, size, 2, 2, new float[] { -10, -10, -10, -10 }) }, Array.Empty<DepthSource>(), "");
			var currents = new[]
			{
				new CurrentStation("c", "c", "harmonic-prediction", southWest.LatitudeDegrees, southWest.LongitudeDegrees, originNorth, originEast, null, "synthetic", "",
					new VectorSeries(times, new double[4], new double[4]))
			};
			var epoch = new DateTimeOffset(2025, 7, 14, 4, 0, 0, TimeSpan.Zero);
			var pack = new EnvironmentPack("harbor", "2025-07-14", epoch, -3600, 90000, depth, currents, gauges, Array.Empty<WindStation>(), Array.Empty<string>(), "");
			return new HarborWaterService(new HarborDatum(grid), RunEnvironment.ForPack(pack, epoch));
		}

		/// <summary>
		/// The core's wind sea over a 250 m sea lattice whose fetch, exposure and depth vary from node to node, so its
		/// amplitudes vary in space. Wind toward the north-east at <paramref name="windSpeed"/> m/s.
		/// </summary>
		public static WindSea CoreSea(double originNorth, double originEast, int cells, double windSpeed, out SeaField field)
		{
			var nodes = cells + 1;
			var fetch = new double[nodes * nodes * SeaField.SectorCount];
			var exposure = new double[nodes * nodes];
			var depth = new double[nodes * nodes];
			for (var row = 0; row < nodes; row++)
			{
				for (var column = 0; column < nodes; column++)
				{
					var node = row * nodes + column;
					for (var sector = 0; sector < SeaField.SectorCount; sector++)
					{
						fetch[node * SeaField.SectorCount + sector] = 1500 + 450 * row + 300 * Math.Sin(column * 0.9 + sector);
					}

					exposure[node] = Math.Min(1.0, 0.05 * column);
					depth[node] = 4 + 2 * ((row + column) % 5);
				}
			}

			field = SeaField.FromArrays(originNorth, originEast, 250, nodes, nodes, fetch, exposure, depth);
			var wind = new HorizontalVector(windSpeed * Math.Cos(0.8), windSpeed * Math.Sin(0.8));
			return new WindSea(new UniformEnvironment(HorizontalVector.Zero, wind, 50), field);
		}

		/// <summary>The core's wind sea with the same fetch, exposure and depth everywhere.</summary>
		public static WindSea UniformCoreSea(double windSpeed, double fetch, double exposure, double depth)
		{
			var wind = new HorizontalVector(windSpeed * Math.Cos(0.8), windSpeed * Math.Sin(0.8));
			return new WindSea(new UniformEnvironment(HorizontalVector.Zero, wind, 50), new SeaField(fetch, exposure, depth));
		}
	}

	/// <summary>
	/// A synthetic sea that uses the table's own epoch blend: per 600 s epoch, eight cosines with hashed phases; epochs
	/// e and e + 1 are blended by smoothstep, and a swell never blends. Amplitudes scale with a factor that is bilinear on
	/// a 250 m lattice. Its <see cref="ISeaComponentSource"/> tags components <see cref="SeaEpoch.Older"/> and
	/// <see cref="SeaEpoch.Newer"/> and lets the table apply <see cref="SeaComponentTable.BlendWeight"/>, so tests cover
	/// that path as well as the core's pre-blended one.
	/// </summary>
	public sealed class SyntheticSea : ISeaSurface, ISeaComponentSource
	{
		private const double Epoch = 600;
		private const double Lattice = 250;
		private const double Gravity = 9.80665;
		private static readonly double[] Wavelengths = { 4, 6, 9, 13, 19, 27, 38, 52 };
		private static readonly double[] Amplitudes = { 0.03, 0.04, 0.05, 0.07, 0.09, 0.1, 0.11, 0.12 };
		private readonly double _scale;

		public SyntheticSea(double scale = 1.0)
		{
			_scale = scale;
		}

		/// <summary>The render time <see cref="Fill"/> uses.</summary>
		public double Time { get; set; }

		public bool IsCalm => _scale == 0;

		/// <summary>Spatial amplitude factor: bilinear between 250 m lattice nodes (origin at world 0, 0).</summary>
		public static double Factor(double north, double east)
		{
			var r = north / Lattice;
			var c = east / Lattice;
			var r0 = Math.Floor(r);
			var c0 = Math.Floor(c);
			var fr = r - r0;
			var fc = c - c0;
			var south = Node(r0, c0) + fc * (Node(r0, c0 + 1) - Node(r0, c0));
			var north2 = Node(r0 + 1, c0) + fc * (Node(r0 + 1, c0 + 1) - Node(r0 + 1, c0));
			return south + fr * (north2 - south);
		}

		private static double Node(double row, double column) => 0.6 + 0.4 * Math.Sin(row * 1.3) * Math.Cos(column * 0.7);

		public double Elevation(double north, double east, double time)
		{
			var epoch = Math.Floor(time / Epoch);
			var blend = Blend(time - epoch * Epoch);
			var factor = Factor(north, east) * _scale;
			var sum = 0.0;
			for (var i = 0; i < Wavelengths.Length; i++)
			{
				Wave((long)epoch, i, out var kn, out var ke, out var omega, out var phase);
				sum += (1 - blend) * Amplitudes[i] * factor * Math.Cos(kn * north + ke * east - omega * time + phase);
				Wave((long)epoch + 1, i, out kn, out ke, out omega, out phase);
				sum += blend * Amplitudes[i] * factor * Math.Cos(kn * north + ke * east - omega * time + phase);
			}

			Swell(out var skn, out var ske, out var somega);
			return sum + 0.15 * factor * Math.Cos(skn * north + ske * east - somega * time + 0.3);
		}

		public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation) =>
			excitation = new WaveExcitation(Elevation(north, east, time), 0, 0);

		public void Fill(double anchorNorth, double anchorEast, SeaComponentTable table)
		{
			table.Reset(anchorNorth, anchorEast, Time);
			if (IsCalm)
			{
				return;
			}

			var epoch = Math.Floor(Time / Epoch);
			table.BlendWeight = Blend(Time - epoch * Epoch);
			var gridNorth = Math.Floor((anchorNorth - SeaComponentTable.RequiredHalfSpan) / Lattice) * Lattice;
			var gridEast = Math.Floor((anchorEast - SeaComponentTable.RequiredHalfSpan) / Lattice) * Lattice;
			var size = (int)Math.Ceiling(2 * SeaComponentTable.RequiredHalfSpan / Lattice) + 2;
			table.SetGrid(gridNorth, gridEast, Lattice, size);
			for (var e = 0; e < 2; e++)
			{
				for (var i = 0; i < Wavelengths.Length; i++)
				{
					Wave((long)epoch + e, i, out var kn, out var ke, out var omega, out var phase);
					var index = table.AddAbsolute(kn, ke, omega, phase - omega * Time, e == 0 ? SeaEpoch.Older : SeaEpoch.Newer);
					SetAmplitudes(table, index, Amplitudes[i]);
				}
			}

			Swell(out var skn, out var ske, out var somega);
			var swell = table.AddAbsolute(skn, ske, somega, 0.3 - somega * Time);
			SetAmplitudes(table, swell, 0.15);
		}

		private void SetAmplitudes(SeaComponentTable table, int index, double amplitude)
		{
			for (var row = 0; row < table.GridSize; row++)
			{
				for (var column = 0; column < table.GridSize; column++)
				{
					table.SetAmplitude(index, row, column, amplitude * _scale * Factor(table.GridNorth + row * table.GridSpacing, table.GridEast + column * table.GridSpacing));
				}
			}
		}

		private static double Blend(double elapsed)
		{
			var f = elapsed / Epoch;
			return f * f * (3 - 2 * f);
		}

		private static void Wave(long epoch, int index, out double kn, out double ke, out double omega, out double phase)
		{
			var k = 2 * Math.PI / Wavelengths[index];
			var direction = 0.6 + 0.5 * Math.Sin(epoch * 0.37 + index * 1.7);
			kn = k * Math.Cos(direction);
			ke = k * Math.Sin(direction);
			omega = Math.Sqrt(Gravity * k);
			phase = 2 * Math.PI * Fraction(epoch * 7919 + index * 104729);
		}

		private static double Fraction(long value)
		{
			unchecked
			{
				var x = (ulong)value * 0x9e3779b97f4a7c15UL;
				x ^= x >> 29;
				x *= 0xbf58476d1ce4e5b9UL;
				x ^= x >> 32;
				return (x >> 11) * (1.0 / 9007199254740992.0);
			}
		}

		private static void Swell(out double kn, out double ke, out double omega)
		{
			omega = 2 * Math.PI / 8;
			var k = omega * omega / Gravity;
			kn = -k * Math.Cos(0.4);
			ke = k * Math.Sin(0.4);
		}
	}
}
