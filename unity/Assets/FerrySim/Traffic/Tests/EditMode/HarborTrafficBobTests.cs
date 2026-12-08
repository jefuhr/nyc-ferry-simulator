using System;
using FerrySim.Sim;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using NUnit.Framework;
using UnityEngine;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace FerrySim.Traffic.Tests
{
	// Failure modes: the bob leaking into placement with no sea; a sea changing what the run sees (replay samples,
	// hull identity fields); big ships rocking like small ones; signs of roll and pitch; per-frame garbage; cost.
	public partial class HarborTrafficTests
	{
		// The fixture, for HarborTrafficBobTests.
		internal TrafficView View => _view;

		internal VesselSimulationRunner Runner => _runner;

		internal void StartFixture(params TrafficTestPacks.Track[] tracks) => Start(tracks);

		internal static int CountAllocations(Action action, out int calibration) => AllocationSamples(action, out calibration);

		/// <summary>Puts the fixture's camera 10 m above world (north, east), near enough the origin for the flat mapping.</summary>
		internal void CameraAt(double north, double east) => _camera.transform.localPosition = new Vector3((float)east, 10f, (float)north);

		internal Vector3 CameraPosition => _camera.transform.position;
	}

	public class HarborTrafficBobTests
	{
		private HarborTrafficTests _harbor;

		/// <summary>A plane wave A cos(k (n cos θ + e sin θ) − ω t), travelling toward θ.</summary>
		private sealed class PlaneWave : ISeaSurface
		{
			public double Amplitude = 0.5;
			public double Wavelength = 40;
			public double Toward;
			public bool IsCalm => false;

			public double Elevation(double north, double east, double time)
			{
				var k = 2 * Math.PI / Wavelength;
				var omega = Math.Sqrt(9.80665 * k);
				return Amplitude * Math.Cos(k * (north * Math.Cos(Toward) + east * Math.Sin(Toward)) - omega * time);
			}

			public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation) =>
				Stencil(Elevation, north, east, heading, length, beam, time, out excitation);
		}

		/// <summary>The ISeaSurface five-point waterplane stencil over an elevation function, as the core seas compute it.</summary>
		private static void Stencil(Func<double, double, double, double> elevation, double north, double east, double heading, double length, double beam,
			double time, out WaveExcitation excitation)
		{
			var halfLength = 0.5 * length;
			var halfBeam = 0.5 * beam;
			var cos = Math.Cos(heading);
			var sin = Math.Sin(heading);
			var centre = elevation(north, east, time);
			var bow = elevation(north + halfLength * cos, east + halfLength * sin, time);
			var stern = elevation(north - halfLength * cos, east - halfLength * sin, time);
			var starboard = elevation(north - halfBeam * sin, east + halfBeam * cos, time);
			var port = elevation(north + halfBeam * sin, east - halfBeam * cos, time);
			excitation = new WaveExcitation((centre + bow + stern + starboard + port) / 5.0, (bow - stern) / length, (starboard - port) / beam);
		}

		private sealed class Calm : ISeaSurface
		{
			public bool IsCalm => true;
			public double Elevation(double north, double east, double time) => throw new InvalidOperationException("a calm sea is never sampled");
			public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation) =>
				throw new InvalidOperationException("a calm sea is never sampled");
		}

		[SetUp]
		public void SetUp()
		{
			_harbor = new HarborTrafficTests();
			_harbor.SetUp();
		}

		[TearDown]
		public void TearDown() => _harbor.TearDown();

		[Test]
		public void NoSea_OrACalmSea_PlacesExactlyAsBefore()
		{
			_harbor.StartFixture(TrafficTestPacks.Track.Straight(366000001, 43100, 1000, 500, 5, 0.3, 12),
				TrafficTestPacks.Track.Straight(366000002, 43100, -2000, 800, 0, 0, 12));
			_harbor.CameraAt(1000, 400);
			var view = _harbor.View;
			_harbor.Runner.AdvanceFrame(0.5);
			view.Place();
			var before = Snapshot(view);
			view.Sea = new PlaneWave();
			view.Place();
			var waves = Snapshot(view);
			Assert.That(Same(before, waves), Is.False, "a sea moves the hulls");
			view.Sea = new Calm();
			view.Place();
			Assert.That(Same(before, Snapshot(view)), Is.True, "a calm sea is never sampled and changes nothing");
			view.Sea = null;
			view.Place();
			Assert.That(Same(before, Snapshot(view)), Is.True, "no sea: placement exactly as before");
		}

		[Test]
		public void Bob_HeavesRollsAndPitches_SmallHullsMoreThanBigShips_RunUnchanged()
		{
			var small = TrafficTestPacks.Track.Straight(366000001, 43100, 1000, 500, 0, 0, 12);
			small.Length = 26;
			small.Beam = 8;
			var big = TrafficTestPacks.Track.Straight(366000002, 43100, 1000, 1100, 0, 0, 12);
			big.Length = 300;
			big.Beam = 45;
			_harbor.StartFixture(small, big);
			_harbor.CameraAt(1000, 800);
			var view = _harbor.View;
			_harbor.Runner.AdvanceFrame(0.5);
			view.Place();
			var north = new double[view.Hulls.Count];
			var east = new double[view.Hulls.Count];
			for (var i = 0; i < north.Length; i++)
			{
				north[i] = view.Hulls[i].North;
				east[i] = view.Hulls[i].East;
			}

			// Heading north: a wave travelling north tilts the bow, one travelling east tilts the beam.
			var maxPitch = new double[2];
			var maxRoll = new double[2];
			var maxHeave = new double[2];
			foreach (var toward in new[] { 0.0, Math.PI / 2 })
			{
				for (var phase = 0; phase < 16; phase++)
				{
					// The same frame placed with no sea and with the wave: the fixture's water level moves between frames.
					_harbor.Runner.AdvanceFrame(0.37);
					view.Sea = null;
					view.Place();
					var flat = Snapshot(view);
					view.Sea = new PlaneWave { Toward = toward, Amplitude = 0.4, Wavelength = 60 + phase * 0.01 };
					view.Place();
					Assert.That(view.BobbedCount, Is.EqualTo(2));
					for (var i = 0; i < 2; i++)
					{
						var transform = view.Hulls[i].transform;
						var reference = flat.Rotations[i];
						var relative = Quaternion.Inverse(reference) * transform.localRotation;
						var forward = relative * Vector3.forward;
						var right = relative * Vector3.right;
						maxPitch[i] = Math.Max(maxPitch[i], Math.Abs(Math.Asin(forward.y)) * 180 / Math.PI);
						maxRoll[i] = Math.Max(maxRoll[i], Math.Abs(Math.Asin(right.y)) * 180 / Math.PI);
						maxHeave[i] = Math.Max(maxHeave[i], Math.Abs(Vector3.Dot(transform.localPosition - flat.Positions[i], reference * Vector3.up)));
						Assert.That(view.Hulls[i].North, Is.EqualTo(north[i]), "the hull still reports the replay's position");
						Assert.That(view.Hulls[i].East, Is.EqualTo(east[i]));
					}
				}
			}

			TestContext.WriteLine($"26 m hull: heave {maxHeave[0]:F3} m, pitch {maxPitch[0]:F3} deg, roll {maxRoll[0]:F3} deg; " +
				$"300 m ship: heave {maxHeave[1]:F3} m, pitch {maxPitch[1]:F3} deg, roll {maxRoll[1]:F3} deg");
			Assert.That(maxHeave[0], Is.GreaterThan(0.2));
			Assert.That(maxPitch[0], Is.GreaterThan(0.5));
			Assert.That(maxRoll[0], Is.GreaterThan(0.5));
			Assert.That(maxHeave[1], Is.LessThan(0.05), "a 300 m ship barely moves");
			Assert.That(maxPitch[1], Is.LessThan(0.1));
			Assert.That(maxRoll[1], Is.LessThan(0.2));
		}

		[Test]
		public void Bob_SignsFollowConventions()
		{
			var hull = TrafficTestPacks.Track.Straight(366000001, 43100, 1000, 500, 0, 0, 12);
			_harbor.StartFixture(hull);
			_harbor.CameraAt(1000, 400);
			var view = _harbor.View;
			_harbor.Runner.AdvanceFrame(0.5);
			view.Place();
			var flat = Snapshot(view).Rotations[0];
			var time = view.PlacedTime;
			var target = view.Hulls[0];
			// A long wave whose surface rises toward the bow (north) and toward starboard (east) at the hull.
			view.Sea = new Slope(target.North, target.East, time, 0.01, 0.02);
			view.Place();
			var relative = Quaternion.Inverse(flat) * target.transform.localRotation;
			Assert.That((relative * Vector3.forward).y, Is.GreaterThan(0f), "bow up on a forward rise");
			Assert.That((relative * Vector3.right).y, Is.GreaterThan(0f), "starboard side up on a starboard rise (roll negative)");
		}

		private sealed class Slope : ISeaSurface
		{
			private readonly double _north, _east, _time, _forward, _starboard;

			public Slope(double north, double east, double time, double forward, double starboard)
			{
				_north = north;
				_east = east;
				_time = time;
				_forward = forward;
				_starboard = starboard;
			}

			public bool IsCalm => false;

			public double Elevation(double north, double east, double time) =>
				time == _time ? _forward * (north - _north) + _starboard * (east - _east) : double.NaN;

			public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation) =>
				Stencil(Elevation, north, east, heading, length, beam, time, out excitation);
		}

		[Test]
		public void Bob_485Hulls_AllocatesNothing_AndReportsItsCost()
		{
			var tracks = new TrafficTestPacks.Track[485];
			for (var i = 0; i < tracks.Length; i++)
			{
				tracks[i] = TrafficTestPacks.Track.Straight(366100000 + i, 43100, -7000 + i % 25 * 1300, -9000 + i / 25 * 1400, 1 + i % 9, 0.2 + i * 0.1, 12);
			}

			_harbor.StartFixture(tracks);
			var view = _harbor.View;
			var runner = _harbor.Runner;
			var wind = new UniformEnvironment(HorizontalVector.Zero, new HorizontalVector(8, 3), 30);
			var sea = new CompositeSea(new WindSea(wind, new SeaField(8000, 0.5, 20)), TrafficWakeField.ForRun(runner.Traffic));
			void Frames(int count)
			{
				for (var i = 0; i < count; i++)
				{
					runner.AdvanceFrame(1.0 / 60.0);
					view.Place();
				}
			}

			double Mean(ISeaSurface surface)
			{
				view.Sea = surface;
				Frames(30);
				var total = 0.0;
				for (var i = 0; i < 120; i++)
				{
					runner.AdvanceFrame(1.0 / 60.0);
					view.Place();
					total += view.LastMilliseconds;
				}

				return total / 120;
			}

			var without = Mean(null);
			var with = Mean(sea);
			var bobbed = view.BobbedCount;
			var withoutAgain = Mean(null);
			var withAgain = Mean(sea);
			Assert.That(view.ShownCount, Is.EqualTo(485));
			TestContext.WriteLine($"PlaceHarbor on the 485-hull fixture (1.3 km grid, camera at the origin, {bobbed} hulls within {TrafficView.BobRange} m bob), " +
				$"mean LastMilliseconds over 120 frames: no sea {without:F3} / {withoutAgain:F3} ms; wind sea plus traffic wakes {with:F3} / {withAgain:F3} ms; " +
				$"added {(with + withAgain - without - withoutAgain) / 2:F3} ms");
			view.Sea = sea;
			var count = HarborTrafficTests.CountAllocations(() => Frames(100), out var calibration);
			TestContext.WriteLine("GC.Alloc positive control=" + calibration + "; measured samples=" + count);
			Assert.That(count, Is.Zero, "bobbing allocates nothing");
		}

		// Worst case: 485 hulls starting within 500 m of the camera, all in the full-bob range on the wind sea and every wake; only
		// the BobLimit nearest bob.
		[Test]
		public void Bob_485HullsAllNearTheCamera_AllocatesNothing_AndReportsItsCost()
		{
			var tracks = new TrafficTestPacks.Track[485];
			for (var i = 0; i < tracks.Length; i++)
			{
				tracks[i] = TrafficTestPacks.Track.Straight(366100000 + i, 43100, -330 + i % 25 * 27.5, -300 + i / 25 * 31.5, 1 + i % 9, 0.2 + i * 0.1, 12);
			}

			_harbor.StartFixture(tracks);
			_harbor.CameraAt(0, 0);
			var view = _harbor.View;
			var runner = _harbor.Runner;
			var wind = new UniformEnvironment(HorizontalVector.Zero, new HorizontalVector(8, 3), 30);
			var sea = new CompositeSea(new WindSea(wind, new SeaField(8000, 0.5, 20)), TrafficWakeField.ForRun(runner.Traffic));
			double Mean(ISeaSurface surface)
			{
				view.Sea = surface;
				for (var i = 0; i < 30; i++)
				{
					runner.AdvanceFrame(1.0 / 60.0);
					view.Place();
				}

				var total = 0.0;
				for (var i = 0; i < 120; i++)
				{
					runner.AdvanceFrame(1.0 / 60.0);
					view.Place();
					total += view.LastMilliseconds;
				}

				return total / 120;
			}

			var without = Mean(null);
			var with = Mean(sea);
			var bobbed = view.BobbedCount;
			var withoutAgain = Mean(null);
			var withAgain = Mean(sea);
			TestContext.WriteLine($"PlaceHarbor, worst case: 485 hulls starting within 500 m of the camera, {bobbed} bobbing; mean LastMilliseconds over 120 frames: " +
				$"no sea {without:F3} / {withoutAgain:F3} ms; wind sea plus traffic wakes {with:F3} / {withAgain:F3} ms; added {(with + withAgain - without - withoutAgain) / 2:F3} ms " +
				$"({(with + withAgain - without - withoutAgain) / 2 / Math.Max(1, bobbed) * 1000:F1} us per bobbing hull)");

			var added = (with + withAgain - without - withoutAgain) / 2;
			Assert.That(bobbed, Is.EqualTo(TrafficView.BobLimit), "only the nearest hulls bob");
			// Each bobbing hull's SampleHull sums every wake that may reach it: in this crowd about 230 at the start of the run, so the
			// capped bob still costs milliseconds in the editor (about 1.8 ms for the same frame in optimised .NET). Uncapped, the
			// same frame took 46 ms.
			Assert.That(added, Is.LessThan(10.0), "the bob's work per frame is capped");

			// The same frame placed flat and with the sea: exactly the BobLimit nearest hulls in range moved, the rest are placed
			// exactly as with no sea.
			runner.AdvanceFrame(1.0 / 60.0);
			view.Sea = null;
			view.Place();
			var flat = Snapshot(view);
			var where = new Vector3[flat.Positions.Length];
			for (var i = 0; i < where.Length; i++) where[i] = view.Hulls[i].transform.position;
			view.Sea = sea;
			view.Place();
			var waves = Snapshot(view);
			var eye = _harbor.CameraPosition;
			var nearestStill = double.PositiveInfinity;
			var farthestMoved = 0.0;
			var moved = 0;
			for (var i = 0; i < flat.Positions.Length; i++)
			{
				if (!view.Hulls[i].gameObject.activeSelf) continue;
				var distance = (where[i] - eye).magnitude;
				if (!flat.Positions[i].Equals(waves.Positions[i]) || !flat.Rotations[i].Equals(waves.Rotations[i]))
				{
					moved++;
					farthestMoved = Math.Max(farthestMoved, distance);
				}
				else if (distance < TrafficView.BobFadeStart)
				{
					nearestStill = Math.Min(nearestStill, distance);
				}
			}

			TestContext.WriteLine($"moved {moved}, farthest moved {farthestMoved:F1} m, nearest flat {nearestStill:F1} m");
			Assert.That(moved, Is.EqualTo(TrafficView.BobLimit));
			Assert.That(farthestMoved, Is.LessThanOrEqualTo(nearestStill + 0.5), "the nearest bob");
			view.Sea = sea;
			var count = HarborTrafficTests.CountAllocations(() =>
			{
				for (var i = 0; i < 100; i++)
				{
					runner.AdvanceFrame(1.0 / 60.0);
					view.Place();
				}
			}, out var calibration);
			TestContext.WriteLine("GC.Alloc positive control=" + calibration + "; measured samples=" + count);
			Assert.That(count, Is.Zero, "bobbing 485 hulls allocates nothing");
		}

		[Test]
		public void Bob_FadesOutWithDistance_AndStopsAtBobRange()
		{
			Assert.That(TrafficView.BobFade(0), Is.EqualTo(1.0));
			Assert.That(TrafficView.BobFade(TrafficView.BobFadeStart), Is.EqualTo(1.0));
			Assert.That(TrafficView.BobFade(0.5 * (TrafficView.BobFadeStart + TrafficView.BobRange)), Is.EqualTo(0.5).Within(1e-12));
			Assert.That(TrafficView.BobFade(TrafficView.BobRange), Is.EqualTo(0.0));
			Assert.That(TrafficView.BobFade(double.NaN), Is.EqualTo(1.0), "no camera distance: full bob");

			_harbor.StartFixture(TrafficTestPacks.Track.Straight(366000001, 43100, 1000, 500, 0, 0, 12));
			var view = _harbor.View;
			_harbor.Runner.AdvanceFrame(0.5);
			var wave = new PlaneWave { Toward = 0.4, Amplitude = 0.4, Wavelength = 50 };
			double Displacement(double cameraEast)
			{
				_harbor.CameraAt(1000, cameraEast);
				view.Sea = null;
				view.Place();
				var flat = Snapshot(view);
				view.Sea = wave;
				view.Place();
				var moved = Snapshot(view);
				return (moved.Positions[0] - flat.Positions[0]).magnitude + Quaternion.Angle(moved.Rotations[0], flat.Rotations[0]);
			}

			var near = Displacement(400);
			var fading = Displacement(500 - 0.5 * (TrafficView.BobFadeStart + TrafficView.BobRange));
			var beyond = Displacement(500 - TrafficView.BobRange - 50);
			TestContext.WriteLine($"bob (m + deg) at 100 m {near:F4}, mid-fade {fading:F4}, beyond the range {beyond:F4}");
			Assert.That(near, Is.GreaterThan(0.05));
			Assert.That(fading, Is.InRange(0.2 * near, 0.8 * near));
			Assert.That(beyond, Is.Zero, "beyond the range a hull is placed exactly as with no sea");
			Assert.That(view.BobbedCount, Is.Zero);
		}

		private readonly struct Placement
		{
			public Placement(Vector3[] positions, Quaternion[] rotations)
			{
				Positions = positions;
				Rotations = rotations;
			}

			public Vector3[] Positions { get; }
			public Quaternion[] Rotations { get; }
		}

		private static Placement Snapshot(TrafficView view)
		{
			var positions = new Vector3[view.Hulls.Count];
			var rotations = new Quaternion[view.Hulls.Count];
			for (var i = 0; i < positions.Length; i++)
			{
				positions[i] = view.Hulls[i].transform.localPosition;
				rotations[i] = view.Hulls[i].transform.localRotation;
			}

			return new Placement(positions, rotations);
		}

		private static bool Same(Placement a, Placement b)
		{
			for (var i = 0; i < a.Positions.Length; i++)
			{
				if (!a.Positions[i].Equals(b.Positions[i]) || !a.Rotations[i].Equals(b.Rotations[i]))
				{
					return false;
				}
			}

			return true;
		}
	}
}
