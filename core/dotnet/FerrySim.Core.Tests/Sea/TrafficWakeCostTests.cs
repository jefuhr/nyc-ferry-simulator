using System;
using System.Diagnostics;
using FerrySim.Core.Sea;
using FerrySim.Core.Tests.Traffic;
using FerrySim.Core.Traffic;
using NUnit.Framework;

namespace FerrySim.Core.Tests.Sea
{
	public class TrafficWakeCostTests
	{
		/// <summary>
		/// 485 vessels on the harbor-scale grid of the Unity traffic fixture (25 columns, 1300 m by 1400 m), here moving at mixed
		/// speeds so they make wakes, plus a cluster of 20 fast vessels around the own ship's path.
		/// </summary>
		private static TrafficPack Harbor485()
		{
			var tracks = new TrafficFixtures.Track[485];
			var random = new Random(3);
			for (var i = 0; i < tracks.Length; i++)
			{
				double n, e;
				if (i < 20)
				{
					n = 200 + random.NextDouble() * 1600;
					e = -800 + random.NextDouble() * 1600;
				}
				else
				{
					n = -7000 + i % 25 * 1300;
					e = -9000 + i / 25 * 1400;
				}

				var speed = i < 20 ? 6 + random.NextDouble() * 7 : random.NextDouble() * 10;
				var course = random.NextDouble() * 2 * Math.PI;
				// Near (n, e) at pack time 43400, reports every 60 s from 43100.
				var track = TrafficFixtures.Straight(366100000 + i, 43100, n - speed * 300 * Math.Cos(course), e - speed * 300 * Math.Sin(course), speed, course, 12);
				track.Class = i % 3 == 0 ? TrafficClass.FerryPassenger : TrafficClass.TugTow;
				track.Length = 15 + random.NextDouble() * 60;
				track.Beam = track.Length / 3.5;
				track.Draft = 1.5 + track.Length / 40;
				tracks[i] = track;
			}

			return TrafficFixtures.Pack(tracks);
		}

		[Test]
		public void SampleHull_DoesNotAllocate()
		{
			var field = new TrafficWakeField(new TrafficReplay(Harbor485()), 43300, -1);
			for (var i = 0; i < 1000; i++) field.SampleHull(i * 0.5, 0, 0.1, 26, 8, i * 0.01, out _);
			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 10000; i++) field.SampleHull(500 + i * 0.1, 10, 0.1, 26, 8, 10 + i * 0.01, out _);
			Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
		}

		[Test]
		public void SampleHull_MeanCostOn485Vessels()
		{
			var field = new TrafficWakeField(new TrafficReplay(Harbor485()), 43300, -1);
			// The own ship's path at 100 Hz through the cluster: 0 to 1600 m north over 200 s, weaving east and west.
			const int steps = 20000;
			var nonZero = 0;
			for (var i = 0; i < 2000; i++) field.SampleHull(Path(i).N, Path(i).E, 0, 26, 8, i * 0.01, out _);
			var watch = Stopwatch.StartNew();
			for (var i = 0; i < steps; i++)
			{
				var p = Path(i);
				field.SampleHull(p.N, p.E, 0.2, 26, 8, i * 0.01, out var excitation);
				if (excitation.Elevation != 0) nonZero++;
			}

			watch.Stop();
			var micro = watch.Elapsed.TotalMilliseconds * 1000 / steps;

			// The slowest calls are the ones that refill the knot window, once every 4 s of pack time.
			var worst = 0.0;
			var timer = new Stopwatch();
			for (var i = steps; i < steps + 2000; i++)
			{
				var p = Path(i);
				timer.Restart();
				field.SampleHull(p.N, p.E, 0.2, 26, 8, i * 0.01, out _);
				timer.Stop();
				worst = Math.Max(worst, timer.Elapsed.TotalMilliseconds * 1000);
			}

			TestContext.Out.WriteLine($"TrafficWakeField.SampleHull on 485 vessels: {micro:F2} us mean per call over {steps} calls ({nonZero} in a wake); slowest of the next 2000 (knot window refills) {worst:F0} us");
			Assert.That(nonZero, Is.GreaterThan(steps / 20), "the path crosses wakes");
			Assert.That(micro, Is.LessThan(100), "runs inside the 100 Hz physics step");
		}

		// Busy water: a 26 m hull drifting at 0.5 m/s at 100 Hz through the part of the fast cluster where most calls are in a
		// wake (found by a search over the cluster), across knot windows (every 4 s of pack time). Empty water: the same hull
		// between the grid's vessels, where no wake reaches. Mean, 99th percentile and worst microseconds per call, the worst
		// including the window changes.
		[Test]
		public void SampleHull_BusyAndEmptyWater_MeanAndWorstOn485Vessels()
		{
			var field = new TrafficWakeField(new TrafficReplay(Harbor485()), 43300, -1);
			// A first pass of each warms the JIT (tiered compilation recompiles hot methods after their first calls); the second is
			// the measurement.
			Measure(field, 1600, -50, 0, out _, out _, out _, out _);
			Measure(field, -6350, -8300, 50, out _, out _, out _, out _);
			var busy = Measure(field, 1600, -50, 0, out var busyWorst, out var busyP99, out var busyNonZero, out var busyVisited);
			var empty = Measure(field, -6350, -8300, 50, out var emptyWorst, out var emptyP99, out var emptyNonZero, out var emptyVisited);
			TestContext.Out.WriteLine($"SampleHull, 485 vessels: busy water mean {busy:F2} us, p99 {busyP99:F1} us, worst {busyWorst:F0} us " +
				$"({busyNonZero} of {Calls} calls in a wake, up to {busyVisited} vessels visited); empty water mean {empty:F2} us, p99 {emptyP99:F1} us, " +
				$"worst {emptyWorst:F0} us ({emptyNonZero} in a wake, up to {emptyVisited} vessels visited)");
			Assert.That(busyNonZero, Is.GreaterThan(Calls / 2), "busy water is in wakes");
			Assert.That(emptyNonZero, Is.Zero, "empty water is calm");
			Assert.That(busy, Is.LessThan(20), "busy water");
			Assert.That(empty, Is.LessThan(2), "empty water costs next to nothing");
			Assert.That(busyVisited, Is.LessThan(60), "only the vessels whose wakes may reach the hull are visited");
			Assert.That(emptyVisited, Is.LessThan(5));
		}

		// The drawn traffic's bob in a crowd: 485 vessels on a 27.5 m by 31.5 m grid around the camera (the Unity worst case),
		// one SampleHull for each of the 32 nearest hulls per 60 Hz frame, all at the frame's time. The crowd moves at 3 to 9 m/s:
		// hulls under about 5 knots make no wake (KelvinWake.ShortestWave), so the former 1 to 9 m/s crowd left 88% of the
		// samples in no wake, and only so met its former 250 us a frame. In wakes nearly throughout, the crowd measured 393 to
		// 457 us a frame on the core before the band limit and integrated phase, and 458 to 518 us after (loaded machine);
		// the limit is 600 us a frame (19 us a hull, under 4% of a 60 Hz frame).
		[Test]
		public void SampleHull_32NearestHullsInACrowd_PerFrame()
		{
			var tracks = new TrafficFixtures.Track[485];
			for (var i = 0; i < tracks.Length; i++)
				tracks[i] = TrafficFixtures.Straight(366100000 + i, 43100, -330 + i % 25 * 27.5, -300 + i / 25 * 31.5, 3 + i % 7, 0.2 + i * 0.1, 12);
			var replay = new TrafficReplay(TrafficFixtures.Pack(tracks));
			var field = new TrafficWakeField(replay, 0, -1);
			var north = new double[tracks.Length];
			var east = new double[tracks.Length];
			var order = new int[tracks.Length];
			var distance = new double[tracks.Length];
			var watch = new Stopwatch();
			var nonZero = 0;
			double Frame(double packTime)
			{
				for (var v = 0; v < tracks.Length; v++)
				{
					replay.TrySample(v, packTime, out var sample);
					north[v] = sample.North;
					east[v] = sample.East;
					distance[v] = sample.North * sample.North + sample.East * sample.East;
					order[v] = v;
				}

				Array.Sort(distance, order);
				watch.Restart();
				for (var k = 0; k < 32; k++)
				{
					var v = order[k];
					field.SampleHull(north[v], east[v], 0.3, 30, 10, packTime, out var excitation);
					if (excitation.Elevation != 0) nonZero++;
				}

				watch.Stop();
				return watch.Elapsed.TotalMilliseconds;
			}

			for (var f = 0; f < 120; f++) Frame(43400 + f / 60.0);
			nonZero = 0;
			var total = 0.0;
			var worst = 0.0;
			const int frames = 600;
			for (var f = 0; f < frames; f++)
			{
				var ms = Frame(43402 + f / 60.0);
				total += ms;
				worst = Math.Max(worst, ms);
			}

			TestContext.Out.WriteLine($"32 hulls in a 485-vessel crowd, one SampleHull each: {total / frames * 1000:F0} us mean per frame, worst {worst * 1000:F0} us; {nonZero} of {frames * 32} in a wake");
			Assert.That(nonZero, Is.GreaterThan(frames * 32 / 20), "some of the crowd's hulls are in wakes");
			Assert.That(total / frames, Is.LessThan(0.6), "0.6 ms a frame");
		}

		private const int Calls = 20000;

		private static double Measure(TrafficWakeField field, double north, double east, double start, out double worst, out double p99,
			out int nonZero, out int visited)
		{
			var samples = new double[Calls];
			var timer = new Stopwatch();
			nonZero = 0;
			visited = 0;
			for (var i = 0; i < 400; i++) field.SampleHull(north, east, 0.3, 26, 8, start - 4 + i * 0.01, out _);
			for (var i = 0; i < Calls; i++)
			{
				var t = start + i * 0.01;
				timer.Restart();
				field.SampleHull(north + 0.5 * i * 0.01 * 0.8, east + 0.5 * i * 0.01 * 0.6, 0.3, 26, 8, t, out var excitation);
				timer.Stop();
				samples[i] = timer.Elapsed.TotalMilliseconds * 1000;
				if (excitation.Elevation != 0) nonZero++;
				visited = Math.Max(visited, field.LastVesselsVisited);
			}

			var mean = 0.0;
			foreach (var x in samples) mean += x;
			Array.Sort(samples);
			worst = samples[Calls - 1];
			p99 = samples[(int)(0.99 * Calls)];
			return mean / Calls;
		}

		private static (double N, double E) Path(int step)
		{
			var t = step * 0.01;
			return (t * 8, 300 * Math.Sin(t / 20));
		}
	}
}
