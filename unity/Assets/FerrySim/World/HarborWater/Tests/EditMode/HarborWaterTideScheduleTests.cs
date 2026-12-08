using System;
using System.Collections.Generic;
using System.Linq;
using CesiumForUnity;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.Core.Env;
using FerrySim.Core.World;
using FerrySim.Sim;
using FerrySim.World;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FerrySim.HarborWater.Tests
{
	/// <summary>
	/// The patches' tide schedule: a patch re-uploads its vertices only when the tide could have moved its drawn water by
	/// more than <see cref="HarborWaterPatch.TideRefreshAt"/>, a few patches a frame, and at once past
	/// <see cref="HarborWaterPatch.TideErrorBound"/> or on a time jump. Failure modes: the drawn water drifting past the bound
	/// while patches queue for the frame budget, a fast tide or a low frame rate outrunning the queue, a scrub or a new start
	/// drawing stale water for a frame, paused water still doing work or creeping, and the schedule allocating.
	/// </summary>
	public class HarborWaterTideScheduleTests
	{
		/// <summary>
		/// Fastest gauge rate in the 28 day packs (2024-10-07 to 2025-07-20), from the knots of every water_levels.csv:
		/// 0.286 mm/s, station 8516945 on 2025-01-13 at 72,000 s. The tests use a faster 0.3 mm/s.
		/// </summary>
		private const double FastestPackRate = 0.0003;

		/// <summary>A semidiurnal (M2) tide cycle, seconds.</summary>
		private const double Cycle = 44714;

		private readonly List<GameObject> _roots = new List<GameObject>();

		[TearDown]
		public void TearDown()
		{
			foreach (var root in _roots)
			{
				Object.DestroyImmediate(root);
			}

			_roots.Clear();
		}

		/// <summary>
		/// The synthetic 500 m harbor with two gauges whose levels run a triangle wave at <paramref name="rate"/>, half a cycle
		/// out of phase, so the tide both rises and falls everywhere and the spread between gauges swings both ways.
		/// </summary>
		internal static HarborWaterService TriangleTide(double rate)
		{
			var grid = new HarborGeoidLattice(0, 0, 250, 3, 3, new double[] { -32, -31.9, -31.8, -31.9, -31.8, -31.7, -31.8, -31.7, -31.6 }, new byte[] { 1, 1, 1, 1 });
			var half = Cycle / 2;
			var times = new List<double>();
			var a = new List<double>();
			var b = new List<double>();
			// Six-minute knots, as in the packs: the core holds the nearer sample across a gap over 30 minutes.
			for (var time = -half; time <= 5 * half; time += 360)
			{
				var phase = time - Math.Floor(time / Cycle) * Cycle;
				var level = rate * (phase < half ? phase : Cycle - phase);
				times.Add(time);
				a.Add(level);
				b.Add(rate * half - level);
			}

			var origin = LocalTangentPlane.World.ToGeodetic(0, 0);
			var remote = LocalTangentPlane.World.ToGeodetic(500, 500);
			var gauges = new[]
			{
				new WaterLevelStation("a", "a", origin.LatitudeDegrees, origin.LongitudeDegrees, 0, 0, "synthetic", "", new ScalarSeries(times, a), new bool[times.Count]),
				new WaterLevelStation("b", "b", remote.LatitudeDegrees, remote.LongitudeDegrees, 500, 500, "synthetic", "", new ScalarSeries(times, b), new bool[times.Count]),
			};
			var depth = new DepthSet("harbor", "NAVD88", 20, new[] { new DepthGrid("synthetic", 0, 0, 500, 2, 2, new float[] { -10, -10, -10, -10 }) }, Array.Empty<DepthSource>(), "");
			var currents = new[]
			{
				new CurrentStation("c", "c", "harmonic-prediction", origin.LatitudeDegrees, origin.LongitudeDegrees, 0, 0, null, "synthetic", "", new VectorSeries(new double[] { -half, 5 * half }, new double[2], new double[2]))
			};
			var epoch = new DateTimeOffset(2025, 7, 14, 4, 0, 0, TimeSpan.Zero);
			var pack = new EnvironmentPack("harbor", "2025-07-14", epoch, times[0], times[times.Count - 1], depth, currents, gauges, Array.Empty<WindStation>(), Array.Empty<string>(), "");
			return new HarborWaterService(new HarborDatum(grid), RunEnvironment.ForPack(pack, epoch));
		}

		/// <summary>Nine patches tiling the 500 m harbor (2, 2 and 1 cells a side), more than one frame's refresh budget.</summary>
		private HarborWaterPatch[] Tiles(HarborWaterService service)
		{
			var root = new GameObject("harbor-water-tide-schedule");
			_roots.Add(root);
			root.AddComponent<CesiumGeoreference>();
			var starts = new[] { 0, 2, 4 };
			var sizes = new[] { 2, 2, 1 };
			var patches = new List<HarborWaterPatch>();
			for (var row = 0; row < 3; row++)
			{
				for (var column = 0; column < 3; column++)
				{
					var child = new GameObject("patch " + row + "," + column);
					child.transform.SetParent(root.transform, false);
					var patch = child.AddComponent<HarborWaterPatch>();
					patch.Configure(service, starts[row], starts[column], sizes[row], sizes[column], null);
					patches.Add(patch);
				}
			}

			return patches.ToArray();
		}

		private readonly Dictionary<int, Vector3[]> _scratch = new Dictionary<int, Vector3[]>();

		/// <summary>Largest distance between the drawn and the exact vertices of a patch at a time, metres.</summary>
		private double Lag(HarborWaterPatch patch, double time)
		{
			if (!_scratch.TryGetValue(patch.NodeCount, out var exact))
			{
				exact = new Vector3[patch.NodeCount];
				_scratch.Add(patch.NodeCount, exact);
			}

			patch.ExactVertices(time, exact);
			var drawn = patch.Vertices;
			var lag = 0.0;
			for (var i = 0; i < patch.NodeCount; i++)
			{
				lag = Math.Max(lag, Vector3.Distance(drawn[i], exact[i]));
			}

			return lag;
		}

		/// <summary>Largest height error of the drawn nodes against the sampler at their own positions, metres.</summary>
		private static double SamplerError(HarborWaterService service, HarborWaterPatch patch, double time)
		{
			var error = 0.0;
			var drawn = patch.Vertices;
			for (var i = 0; i < patch.NodeCount; i++)
			{
				var llh = CesiumWgs84Ellipsoid.EarthCenteredEarthFixedToLongitudeLatitudeHeight(patch.Frame.ToEcef(drawn[i]));
				var ne = LocalTangentPlane.World.ToLocal(new GeodeticPosition(llh.y, llh.x));
				// Nodes lie on the 100 m lattice; take the exact lattice input rather than the float vertex's inverse error.
				var north = Math.Round(ne.North / HarborWaterPatch.Spacing) * HarborWaterPatch.Spacing;
				var east = Math.Round(ne.East / HarborWaterPatch.Spacing) * HarborWaterPatch.Spacing;
				error = Math.Max(error, Math.Abs(llh.z - service.EllipsoidalHeight(north, east, time)));
			}

			return error;
		}

		[TestCase(60, 1.0, Cycle)]
		[TestCase(15, 1.0, Cycle)]
		[TestCase(60, 20.0, Cycle)]
		public void LagBound_HoldsEveryFrame_OverATideCycleAtTheFastestPackRate(double framesPerSecond, double timeScale, double span)
		{
			var service = TriangleTide(FastestPackRate);
			var patches = Tiles(service);
			var step = timeScale / framesPerSecond;
			var frames = (int)(span / step);
			var start = 1000.0;
			var maxLag = 0.0;
			var maxSampler = 0.0;
			var maxUploads = 0;
			long uploads = 0;
			var uploadsBefore = 0;
			foreach (var patch in patches)
			{
				patch.UpdateWater(start);
				uploadsBefore += patch.Uploads;
			}

			for (var frame = 1; frame <= frames; frame++)
			{
				var time = start + frame * step;
				var frameUploads = 0;
				foreach (var patch in patches)
				{
					var before = patch.Uploads;
					patch.UpdateWater(time);
					frameUploads += patch.Uploads - before;
					maxLag = Math.Max(maxLag, Lag(patch, time));
					if (frame % 997 == 0)
					{
						maxSampler = Math.Max(maxSampler, SamplerError(service, patch, time));
					}
				}

				uploads += frameUploads;
				maxUploads = Math.Max(maxUploads, frameUploads);
			}

			TestContext.WriteLine($"{framesPerSecond} fps x{timeScale}: {frames} frames, max lag {maxLag * 1000:F3} mm, max sampler error {maxSampler * 1000:F3} mm, " +
				$"{uploads / (double)frames:F3} uploads a frame (max {maxUploads}) for {patches.Length} patches");
			Assert.That(maxLag, Is.LessThanOrEqualTo(HarborWaterPatch.TideErrorBound + 1e-5), "drawn against exact vertices, every frame (float rounding allowed)");
			Assert.That(maxSampler, Is.LessThan(.02), "drawn nodes against the sampler (ADR 0005 2 cm)");
			Assert.That(maxSampler, Is.LessThan(HarborWaterPatch.TideErrorBound + .001), "the bound plus the float frame's own rounding");
			Assert.That(uploads, Is.GreaterThan(0), "the tide moved the water");
			Assert.That(patches.All(patch => patch.ConvexWeights), "the core's gauge blend is convex at every node");
			if (timeScale == 1.0 && framesPerSecond >= 60)
			{
				// Each patch's water moves at most 0.3 mm/s, so with a convex blend a patch need not refresh more than every
				// TideRefreshAt / 0.3 mm/s = 0.83 s: nine patches, about 0.18 a frame at 60 fps.
				Assert.That(uploads / (double)frames, Is.LessThan(patches.Length * FastestPackRate / HarborWaterPatch.TideRefreshAt / framesPerSecond * 1.05), "the bound is no looser than the tide's own rate");
				Assert.That(maxUploads, Is.LessThanOrEqualTo(HarborWaterPatch.RefreshesPerFrame), "at real time no patch outruns the queue");
				Assert.That(uploads / (double)frames, Is.LessThan(0.25), "far below one patch a frame");
			}
		}

		[Test]
		public void TimeJump_IsExactOnTheNextFrame_ForwardBackwardAndSmall()
		{
			var service = TriangleTide(FastestPackRate);
			var patches = Tiles(service);
			var time = 2000.0;
			for (var frame = 0; frame < 600; frame++)
			{
				time += 1 / 60.0;
				foreach (var patch in patches) patch.UpdateWater(time);
			}

			Assert.That(patches[0].Vertices, Is.Not.EqualTo(Exact(patches[0], time)), "precondition: steady frames hold the water within the bound, not exactly");
			foreach (var jump in new[] { 1800.0, -900.0, 1.5, -0.01, 20000.0 })
			{
				time += jump;
				foreach (var patch in patches)
				{
					patch.UpdateWater(time);
					Assert.That(patch.Vertices, Is.EqualTo(Exact(patch, time)), "jump " + jump + " s on " + patch.name);
				}
			}
		}

		[Test]
		public void Configure_DrawsExactWater_AndARebindIsExactOnItsFirstFrame()
		{
			var service = TriangleTide(FastestPackRate);
			var patches = Tiles(service);
			foreach (var patch in patches)
			{
				Assert.That(patch.Vertices, Is.EqualTo(Exact(patch, 0)), "configured at time 0");
				patch.UpdateWater(0.5);
				Assert.That(patch.Vertices, Is.EqualTo(Exact(patch, 0.5)), "the first frame after Configure is exact");
			}

			var later = TriangleTide(FastestPackRate);
			var rebound = patches[4];
			rebound.UpdateWater(0.6);
			rebound.Configure(later, 2, 2, 2, 2, null);
			rebound.UpdateWater(0.61);
			Assert.That(rebound.Vertices, Is.EqualTo(Exact(rebound, 0.61)), "a rebind (new start or scenario) is exact on its first frame");
		}

		[Test]
		public void PausedTime_DoesNoWork_AndDoesNotDrift()
		{
			var service = TriangleTide(FastestPackRate);
			var patches = Tiles(service);
			var time = 5000.0;
			for (var frame = 0; frame < 300; frame++)
			{
				time += 1 / 60.0;
				foreach (var patch in patches) patch.UpdateWater(time);
			}

			var drawn = new Vector3[patches.Length][];
			var checks = new int[patches.Length];
			var uploads = new int[patches.Length];
			for (var i = 0; i < patches.Length; i++)
			{
				drawn[i] = patches[i].Vertices.ToArray();
				checks[i] = patches[i].Checks;
				uploads[i] = patches[i].Uploads;
			}

			for (var frame = 0; frame < 300; frame++)
			{
				foreach (var patch in patches) patch.UpdateWater(time);
			}

			for (var i = 0; i < patches.Length; i++)
			{
				Assert.That(patches[i].Checks, Is.EqualTo(checks[i]), "paused: not even a gauge sample");
				Assert.That(patches[i].Uploads, Is.EqualTo(uploads[i]), "paused: no upload");
				Assert.That(patches[i].Vertices, Is.EqualTo(drawn[i]), "paused: no drift");
			}
		}

		[Test]
		public void Schedule_AllocatesNothing_Over300Frames_HoldingRefreshingAndJumping()
		{
			// A fast tide so that frames hold, queue, force and jump within the measured window.
			var service = TriangleTide(FastestPackRate * 50);
			var patches = Tiles(service);
			var time = 3000.0;
			for (var frame = 0; frame < 20; frame++)
			{
				time += frame % 7 == 0 ? 30 : 1 / 60.0;
				foreach (var patch in patches) patch.UpdateWater(time);
			}

			HarborWaterTests.CalibrateAllocationRecorder();
			var uploads = 0;
			foreach (var patch in patches) uploads -= patch.Uploads;
			var recorder = HarborWaterTests.BeginAllocations();
			for (var frame = 0; frame < 300; frame++)
			{
				time += frame % 50 == 0 ? 30 : frame % 10 == 0 ? 0 : 1 / 60.0;
				foreach (var patch in patches) patch.UpdateWater(time);
			}

			var allocations = HarborWaterTests.EndAllocations(recorder);
			foreach (var patch in patches) uploads += patch.Uploads;
			Assert.That(uploads, Is.GreaterThan(patches.Length * 6), "the window really uploaded (jumps and forced refreshes)");
			Assert.That(allocations, Is.Zero, "calibrated main-thread GC.Alloc samples, including Mesh.SetVertices");
		}

		private static Vector3[] Exact(HarborWaterPatch patch, double time)
		{
			var exact = new Vector3[patch.NodeCount];
			patch.ExactVertices(time, exact);
			return exact;
		}
	}
}
