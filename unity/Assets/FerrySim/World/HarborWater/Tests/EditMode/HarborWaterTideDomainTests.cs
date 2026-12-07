using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.Core.Env;
using FerrySim.Core.Serialization;
using FerrySim.Core.World;
using FerrySim.Sim;
using FerrySim.World;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace FerrySim.HarborWater.Tests
{
	/// <summary>
	/// The drawn still water against the core's water level when a day pack carries the southern tide domain
	/// (<see cref="WaterLevelBlend"/>): north of the Narrows the three-gauge blend, south of it Sandy Hook and North Channel
	/// along the inlet, with smooth transitions. Failure modes: baked weights that blend all five gauges everywhere (wrong
	/// south of the Narrows and, with five stations, north of it too); weights that leave the domain's northern gauges
	/// unnormalized; a smoothstep or projection that differs from the core's; an old pack without the domain whose weights
	/// change at all; and allocation in the per-frame update. Uses the rebuilt 2025-07-14 environment pack alone
	/// (data/processed/harbor/env) with a synthetic flat datum, since the worktree's runtime export predates the southern
	/// extent; the vectors are the core worker's (rockaway-followup tide-vectors.json, 2025-07-14 local day).
	/// </summary>
	public class HarborWaterTideDomainTests
	{
		private const string Day = "2025-07-14";
		private static readonly string[] VectorIds = { "8518750", "8516945", "8516990", "8531680", "8517201" };

		private static readonly (string Name, double North, double East, double Time, double Level, double[] Weights)[] Vectors =
		{
			("Battery", 61.520989255491685, 70.1472902628736, 0.0, 0.913, new[] { 1.0, 0.0, 0.0, 0.0, 0.0 }),
			("Battery", 61.520989255491685, 70.1472902628736, 43200.0, 0.815, new[] { 1.0, 0.0, 0.0, 0.0, 0.0 }),
			("Kings Point", 12278.750282128694, 21102.357042823896, 0.0, 0.65, new[] { 0.0, 1.0, 0.0, 0.0, 0.0 }),
			("Kings Point", 12278.750282128694, 21102.357042823896, 43200.0, 0.338, new[] { 0.0, 1.0, 0.0, 0.0, 0.0 }),
			("outer gauge", -25884.704696313835, 474.93270563490387, 0.0, 0.837, new[] { 0.0, 0.0, 0.0, 1.0, 0.0 }),
			("outer gauge", -25884.704696313835, 474.93270563490387, 43200.0, 0.762, new[] { 0.0, 0.0, 0.0, 1.0, 0.0 }),
			("inlet", -15299.413505077016, 6648.071238628581, 0.0, 0.837, new[] { 0.0, 0.0, 0.0, 1.0, 0.0 }),
			("inlet", -15299.413505077016, 6648.071238628581, 43200.0, 0.762, new[] { 0.0, 0.0, 0.0, 1.0, 0.0 }),
			("inner gauge", -6092.313849861688, 15081.47783091699, 0.0, 0.736, new[] { 6.564968683951418e-31, 4.623351345373529e-31, 5.9014056446198185e-31, 0.0, 1.0 }),
			("inner gauge", -6092.313849861688, 15081.47783091699, 43200.0, 0.629, new[] { 6.564968683951418e-31, 4.623351345373529e-31, 5.9014056446198185e-31, 0.0, 1.0 }),
			("Bay Ridge", -6678.361992277469, -1956.6007054783286, 0.0, 0.8776194241297616, new[] { 0.8922347068974186, 0.0495974932326677, 0.058167799869913744, 0.0, 0.0 }),
			("Bay Ridge", -6678.361992277469, -1956.6007054783286, 43200.0, 0.7474253068262325, new[] { 0.8922347068974186, 0.0495974932326677, 0.058167799869913744, 0.0, 0.0 }),
			("Sunset Park/BAT", -5965.857187850459, -967.2954179016166, 0.0, 0.8832675171214448, new[] { 0.9094975397757196, 0.0414914202278395, 0.049011039996440936, 0.0, 0.0 }),
			("Sunset Park/BAT", -5965.857187850459, -967.2954179016166, 43200.0, 0.7582052573540076, new[] { 0.9094975397757196, 0.0414914202278395, 0.049011039996440936, 0.0, 0.0 }),
			("St. George", -5986.885060415954, -5009.971976678007, 0.0, 0.8746420009910769, new[] { 0.8830144113839309, 0.054251793550805665, 0.06273379506526348, 0.0, 0.0 }),
			("St. George", -5986.885060415954, -5009.971976678007, 43200.0, 0.7417578792019918, new[] { 0.8830144113839309, 0.054251793550805665, 0.06273379506526348, 0.0, 0.0 }),
			("Rockaway", -12839.918590260197, 15527.259623435713, 0.0, 0.7678718939291397, new[] { 0.0, 0.0, 0.0, 0.3155633062291058, 0.6844366937708942 }),
			("Rockaway", -12839.918590260197, 15527.259623435713, 43200.0, 0.6709699197284711, new[] { 0.0, 0.0, 0.0, 0.3155633062291058, 0.6844366937708942 }),
			("transition midpoint", -7478.849530689879, 4672.519639912767, 0.0, 0.8262985480297459, new[] { 0.3963680269134545, 0.04684546996748118, 0.056786503119062685, 0.35569231513775973, 0.14430768486224194 }),
			("transition midpoint", -7478.849530689879, 4672.519639912767, 43200.0, 0.7040879788839409, new[] { 0.3963680269134545, 0.04684546996748118, 0.056786503119062685, 0.35569231513775973, 0.14430768486224194 }),
		};

		private static string RepoRoot => Directory.GetParent(Application.dataPath).Parent.FullName;

		private static EnvironmentPack Pack()
		{
			var folder = Path.Combine(RepoRoot, "data/processed/harbor/env/days", Day);
			Assert.That(Directory.Exists(folder), Is.True, $"the rebuilt environment pack ({folder}) must be copied into the worktree");
			var pack = EnvironmentPackJson.Load(folder);
			Assert.That(pack.WaterLevelBlend, Is.Not.Null, "the rebuilt pack carries the southern tide domain");
			return pack;
		}

		/// <summary>A flat, fully active datum covering the Battery, the Sound side, the Narrows, the Lower Bay and Rockaway.</summary>
		private static HarborWaterService Service(EnvironmentPack pack)
		{
			const double cell = 250;
			const double north = -28000, east = -8000;
			const int rows = 177, columns = 125;
			var values = new double[rows * columns];
			for (var i = 0; i < values.Length; i++) values[i] = -32.5;
			var active = new byte[(rows - 1) * (columns - 1)];
			for (var i = 0; i < active.Length; i++) active[i] = 1;
			return new HarborWaterService(new HarborDatum(new HarborGeoidLattice(north, east, cell, rows, columns, values, active)), RunEnvironment.ForPack(pack, pack.EpochUtc));
		}

		private static int[] VectorOrder(EnvironmentPack pack) =>
			pack.WaterLevelStations.Select(gauge => Array.IndexOf(VectorIds, gauge.Id)).ToArray();

		[Test]
		public void GaugeWeights_FollowTheCoreTideDomain_AtTheCoreWorkersVectors()
		{
			var pack = Pack();
			var service = Service(pack);
			var core = new DataEnvironment(pack, pack.EpochUtc);
			var order = VectorOrder(pack);
			Assert.That(order, Has.None.EqualTo(-1), "the pack's gauges are the vectors' five");
			var weights = new double[service.GaugeCount];
			var levels = new double[service.GaugeCount];
			var worstWeight = 0.0;
			var worstLevel = 0.0;
			foreach (var vector in Vectors)
			{
				service.GaugeWeights(vector.North, vector.East, weights, 0);
				service.SampleGaugeLevels(vector.Time, levels);
				var level = 0.0;
				for (var i = 0; i < weights.Length; i++)
				{
					worstWeight = Math.Max(worstWeight, Math.Abs(weights[i] - vector.Weights[order[i]]));
					level += weights[i] * levels[i];
				}

				var exact = core.SampleWaterLevel(vector.North, vector.East, vector.Time);
				worstLevel = Math.Max(worstLevel, Math.Abs(level - exact));
				Assert.That(weights.Sum(), Is.EqualTo(1).Within(1e-12), vector.Name);
				Assert.That(level, Is.EqualTo(vector.Level).Within(1e-9), vector.Name + " level against the vectors");
				Assert.That(level, Is.EqualTo(exact).Within(1e-12), vector.Name + " level against DataEnvironment.SampleWaterLevel");
			}

			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0} vectors: worst weight difference {1:E2}, worst level difference from the core {2:E2} m",
				Vectors.Length, worstWeight, worstLevel));
			Assert.That(worstWeight, Is.LessThan(1e-12));
		}

		[Test]
		public void DrawnStillWater_MatchesTheCore_AtLatticeNodesNorthThroughTheTransitionToRockaway()
		{
			var pack = Pack();
			var service = Service(pack);
			var core = new DataEnvironment(pack, pack.EpochUtc);
			var blend = pack.WaterLevelBlend;
			var narrows = LocalTangentPlane.World.ToLocal(new GeodeticPosition(40.6066, -74.0447));
			var places = new List<(string Name, double North, double East)>
			{
				("Battery", Vectors[0].North, Vectors[0].East),
				("Kings Point side", Vectors[2].North, Vectors[2].East),
				("Narrows", narrows.North, narrows.East),
				("transition midpoint", -7479, 4673),
				("Lower Bay", -14000, -2000),
				("inlet", blend.InletNorth, blend.InletEast),
				("Rockaway landing", -12840.0, 15527.0),
			};

			// A 100 m transect from the Battery through the Narrows into the Lower Bay and on to Rockaway, which crosses the
			// whole transition, plus a 2 km block of 100 m nodes around each named place.
			var nodes = new List<(string Name, double North, double East)>();
			void Block(string name, double north, double east)
			{
				var n0 = Math.Round(north / 100) * 100 - 1000;
				var e0 = Math.Round(east / 100) * 100 - 1000;
				for (var row = 0; row <= 20; row++)
				for (var column = 0; column <= 20; column++)
					nodes.Add((name, n0 + row * 100, e0 + column * 100));
			}

			foreach (var place in places) Block(place.Name, place.North, place.East);
			void Transect(string name, (double North, double East) from, (double North, double East) to)
			{
				var steps = (int)Math.Ceiling(Math.Sqrt(Math.Pow(to.North - from.North, 2) + Math.Pow(to.East - from.East, 2)) / 100);
				// In 2 km pieces, each with its own patch frame, as the patches are.
				for (var i = 0; i <= steps; i++)
					nodes.Add((name + "#" + (nodes.Count / 20).ToString(CultureInfo.InvariantCulture), Math.Round((from.North + (to.North - from.North) * i / steps) / 100) * 100, Math.Round((from.East + (to.East - from.East) * i / steps) / 100) * 100));
			}

			Transect("transect", (Vectors[0].North, Vectors[0].East), (narrows.North, narrows.East));
			Transect("transect", (narrows.North, narrows.East), (-14000, -2000));
			Transect("transect", (-14000, -2000), (blend.InletNorth, blend.InletEast));
			Transect("transect", (blend.InletNorth, blend.InletEast), (-12840.0, 15527.0));

			double Projected((string Name, double North, double East) node) => node.North * blend.AxisNorth + node.East * blend.AxisEast;
			var north = nodes.Count(node => Projected(node) >= blend.North);
			var south = nodes.Count(node => Projected(node) <= blend.South);
			var transition = nodes.Count - north - south;
			Assert.That(north, Is.GreaterThan(100));
			Assert.That(south, Is.GreaterThan(100));
			Assert.That(transition, Is.GreaterThan(100), "the sample covers the transition band");

			// One patch frame per place, as a patch would: baked nodes, the per-frame update and float local positions.
			var times = Enumerable.Range(0, 25).Select(hour => hour * 3600.0).Concat(new[] { 1234.5, 43200.0 + 777 }).ToArray();
			var worst = new Dictionary<string, double>();
			var worstAll = 0.0;
			string worstAt = null;
			foreach (var group in nodes.GroupBy(node => node.Name))
			{
				var list = group.Distinct().ToArray();
				var centre = (North: list.Average(node => node.North), East: list.Average(node => node.East));
				var frame = WaterFrame.AtNorthEast(centre.North, centre.East);
				var weights = new double[list.Length * service.GaugeCount];
				var baked = new WaterNode[list.Length];
				for (var i = 0; i < list.Length; i++) baked[i] = service.BakeNode(list[i].North, list[i].East, frame, weights, i * service.GaugeCount);
				var levels = new double[service.GaugeCount];
				var vertices = new Vector3[list.Length];
				foreach (var time in times)
				{
					service.SampleGaugeLevels(time, levels);
					service.UpdateNodes(baked, weights, levels, vertices);
					for (var i = 0; i < list.Length; i++)
					{
						var expected = WaterFrame.Ecef(list[i].North, list[i].East, -32.5 + core.SampleWaterLevel(list[i].North, list[i].East, time));
						var error = math.distance(frame.ToEcef(vertices[i]), expected);
						var key = group.Key.Split('#')[0];
						worst[key] = Math.Max(worst.TryGetValue(key, out var w) ? w : 0, error);
						if (error > worstAll)
						{
							worstAll = error;
							worstAt = string.Format(CultureInfo.InvariantCulture, "{0} ({1:F0}, {2:F0}) at {3:F0} s", key, list[i].North, list[i].East, time);
						}
					}
				}
			}

			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0} lattice nodes ({1} north, {2} transition, {3} south) at {4} times; worst drawn - core {5:F5} m at {6}",
				nodes.Count, north, transition, south, times.Length, worstAll, worstAt));
			foreach (var pair in worst) TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0}: {1:F5} m", pair.Key, pair.Value));
			Assert.That(worstAll, Is.LessThan(0.001), "drawn still water within 1 mm of the core's level (the surface rule is 2 cm, the vessel rule 1 cm)");
		}

		[Test]
		public void PackWithoutTheDomain_GivesTodaysWeights_BitForBit()
		{
			var rebuilt = Pack();
			var stripped = new EnvironmentPack(rebuilt.Region, rebuilt.Date, rebuilt.EpochUtc, rebuilt.CoverageStart, rebuilt.CoverageEnd, rebuilt.Depth,
				rebuilt.CurrentStations, rebuilt.WaterLevelStations, rebuilt.WindStations, rebuilt.Notes, rebuilt.Digest, rebuilt.CurrentField);
			Assert.That(stripped.WaterLevelBlend, Is.Null);
			foreach (var service in new[] { Service(stripped), HarborWaterTests.Synthetic() })
			{
				var weights = new double[service.GaugeCount];
				var expected = new double[service.GaugeCount];
				var points = 0;
				var gauges = service.Environment.Pack.WaterLevelStations;
				var probes = new List<(double North, double East)> { (gauges[0].North, gauges[0].East), (gauges[gauges.Count - 1].North, gauges[gauges.Count - 1].East) };
				for (var north = -27000.0; north <= 14000; north += 1300)
				for (var east = -7000.0; east <= 22000; east += 1700)
					probes.Add((north + 0.37, east - 0.61));
				foreach (var (n, e) in probes)
				{
					service.GaugeWeights(n, e, weights, 0);
					PreDomainWeights(gauges, n, e, expected);
					for (var i = 0; i < weights.Length; i++)
						Assert.That(BitConverter.DoubleToInt64Bits(weights[i]), Is.EqualTo(BitConverter.DoubleToInt64Bits(expected[i])), $"({n}, {e}) gauge {i}");
					points++;
				}

				TestContext.WriteLine($"{service.Environment.Pack.Name}: {points} points, {service.GaugeCount} gauges, bit-identical");
			}
		}

		[Test]
		public void PerFrameUpdate_WithTheDomain_AllocatesNothing()
		{
			var service = Service(Pack());
			var frame = WaterFrame.AtNorthEast(-12840, 15527);
			var weights = new double[400 * service.GaugeCount];
			var nodes = new WaterNode[400];
			for (var i = 0; i < nodes.Length; i++) nodes[i] = service.BakeNode(-13840 + (i / 20) * 100, 14527 + (i % 20) * 100, frame, weights, i * service.GaugeCount);
			var levels = new double[service.GaugeCount];
			var vertices = new Vector3[nodes.Length];
			HarborWaterTests.CalibrateAllocationRecorder();
			for (var i = 0; i < 10; i++)
			{
				service.SampleGaugeLevels(i, levels);
				service.UpdateNodes(nodes, weights, levels, vertices);
			}

			var recorder = HarborWaterTests.BeginAllocations();
			for (var i = 0; i < 1000; i++)
			{
				service.SampleGaugeLevels(i * 30.0, levels);
				service.UpdateNodes(nodes, weights, levels, vertices);
			}

			Assert.That(HarborWaterTests.EndAllocations(recorder), Is.Zero, "calibrated main-thread GC.Alloc samples");
		}

		/// <summary>The weights HarborWaterService.GaugeWeights wrote before the tide domain, verbatim: inverse-distance over every gauge.</summary>
		private static void PreDomainWeights(IReadOnlyList<WaterLevelStation> gauges, double north, double east, double[] weights)
		{
			var total = 0.0;
			var atStation = -1;
			for (var i = 0; i < gauges.Count; i++)
			{
				var dn = north - gauges[i].North;
				var de = east - gauges[i].East;
				var squared = dn * dn + de * de;
				if (squared <= 1e-12)
				{
					atStation = i;
					break;
				}

				weights[i] = 1.0 / squared;
				total += weights[i];
			}

			for (var i = 0; i < gauges.Count; i++)
			{
				weights[i] = atStation >= 0 ? (i == atStation ? 1.0 : 0.0) : weights[i] / total;
			}
		}
	}
}
