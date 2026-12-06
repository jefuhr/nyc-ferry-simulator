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

		private static (double N, double E) Path(int step)
		{
			var t = step * 0.01;
			return (t * 8, 300 * Math.Sin(t / 20));
		}
	}
}
