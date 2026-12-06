using System;
using System.Collections.Generic;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using FerrySim.Core.Traffic;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	// Failure modes: the shader maths drifting from the core's; float precision of phases thousands of radians long; the
	// nearest-segment rule on a turning track; half-float storage; bilinear reads between texels aliasing short waves.
	public class WakeParityTests
	{
		private const double Tolerance = 0.05; // m, ADR 0006

		/// <summary>A vessel on a circle of <paramref name="radius"/> m, turning to starboard, reports every 20 s with SOG and COG.</summary>
		private static TrafficPack WithTurn(WakeTraffic.Vessel[] straight, double centreNorth, double centreEast, double radius, double speed)
		{
			var pack = WakeTraffic.Pack(straight);
			var vessels = new List<TrafficVessel>(pack.Vessels);
			var reports = pack.Reports;
			var index = new List<int>();
			var segment = new List<int>();
			var time = new List<double>();
			var north = new List<double>();
			var east = new List<double>();
			var sog = new List<float>();
			var cog = new List<float>();
			var heading = new List<float>();
			for (var i = 0; i < reports.Count; i++)
			{
				index.Add(reports.Vessel(i));
				segment.Add(reports.Segment(i));
				time.Add(reports.Time(i));
				north.Add(reports.North(i));
				east.Add(reports.East(i));
				sog.Add((float)reports.SpeedOverGround(i));
				cog.Add((float)reports.CourseOverGround(i));
				heading.Add((float)reports.Heading(i));
			}

			var mmsi = 366999990;
			var count = 60;
			for (var k = 0; k < count; k++)
			{
				var t = k * 20.0;
				var angle = speed * t / radius; // clockwise seen from above
				var course = Angles.WrapTwoPi(angle + Math.PI / 2);
				index.Add(vessels.Count);
				segment.Add(0);
				time.Add(t);
				north.Add(centreNorth + radius * Math.Cos(angle));
				east.Add(centreEast + radius * Math.Sin(angle));
				sog.Add((float)speed);
				cog.Add((float)course);
				heading.Add((float)course);
			}

			vessels.Add(new TrafficVessel(vessels.Count, mmsi, "TURNING", 60, TrafficClass.FerryPassenger, 30, 9, 1.8, 0, (count - 1) * 20.0, count, 1, true, false));
			return new TrafficPack(pack.Date, pack.EpochUtc, -3600.0, 90000.0, vessels,
				new TrafficReports(index.ToArray(), segment.ToArray(), time.ToArray(), north.ToArray(), east.ToArray(), sog.ToArray(), cog.ToArray(), heading.ToArray()),
				new string('0', 64));
		}

		private static TrafficWakeField Harbor(double epochOffset)
		{
			var pack = WithTurn(new[]
			{
				WakeTraffic.Through(366000001, 20, -10, 12.5, 0.3, 600 + epochOffset, 26),
				WakeTraffic.Through(366000002, 100, -150, 4.1, 2.0, 600 + epochOffset, 25),
				WakeTraffic.Through(366000003, -200, 100, 6.2, 4.0, 600 + epochOffset, 150),
				WakeTraffic.Through(366000004, -60, 220, 3.0, 5.5, 600 + epochOffset, 10),
				WakeTraffic.Through(366000005, 260, 240, 8.0, 3.3, 600 + epochOffset, 60),
			}, -120, 0, 250, 9);
			return new TrafficWakeField(new TrafficReplay(pack), epochOffset, -1);
		}

		[TestCase(600.0, 0.0, 3.0, -5.0)]
		[TestCase(611.37, 25.5, -40.2, 17.9)]
		public void DrawnTrafficWakes_StayWithin5cmOfTheCore(double time, double epochOffset, double cameraNorth, double cameraEast)
		{
			var field = Harbor(epochOffset);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			var centreNorth = Math.Round(cameraNorth / WakeRenderer.Texel) * WakeRenderer.Texel;
			var centreEast = Math.Round(cameraEast / WakeRenderer.Texel) * WakeRenderer.Texel;
			// Two frames so the rings take the shift path as well as a fill.
			sources.Update(time - 4, false, 0, 0, 0, cameraNorth, cameraEast, centreNorth, centreEast);
			sources.Update(time, false, 0, 0, 0, cameraNorth, cameraEast, centreNorth, centreEast);
			Assert.That(sources.Count, Is.EqualTo(6), "every vessel is a source");

			// At every texel centre, as the GPU shades it and stores it (half floats).
			const int n = WakeRenderer.Resolution;
			var texels = new float[n * n];
			double worst = 0, worstStored = 0, peak = 0;
			var nonZero = 0;
			for (var row = 0; row < n; row++)
			{
				var north = (float)(-0.5 * WakeRenderer.Size + (row + 0.5) * WakeRenderer.Texel);
				for (var column = 0; column < n; column++)
				{
					var east = (float)(-0.5 * WakeRenderer.Size + (column + 0.5) * WakeRenderer.Texel);
					var drawn = WakeShaderMirror.Sample(sources, north, east).x;
					var stored = Half(drawn);
					texels[row * n + column] = stored;
					var core = field.Elevation(centreNorth + north, centreEast + east, time);
					worst = Math.Max(worst, Math.Abs(drawn - core));
					worstStored = Math.Max(worstStored, Math.Abs(stored - core));
					peak = Math.Max(peak, Math.Abs(core));
					if (core != 0) nonZero++;
				}
			}

			// Between texels, as the water reads it (bilinear).
			var random = new System.Random(7);
			double worstBetween = 0;
			for (var i = 0; i < 40000; i++)
			{
				var u = 0.5 + random.NextDouble() * (n - 1);
				var v = 0.5 + random.NextDouble() * (n - 1);
				var column = (int)Math.Floor(u - 0.5);
				var row = (int)Math.Floor(v - 0.5);
				var fu = (float)(u - 0.5 - column);
				var fv = (float)(v - 0.5 - row);
				var low = Mathf.Lerp(texels[row * n + column], texels[row * n + column + 1], fu);
				var high = Mathf.Lerp(texels[(row + 1) * n + column], texels[(row + 1) * n + column + 1], fu);
				var drawn = Mathf.Lerp(low, high, fv);
				// u runs east (columns), v north (rows), in texels from the target's south-west corner.
				var core = field.Elevation(centreNorth - 0.5 * WakeRenderer.Size + v * WakeRenderer.Texel,
					centreEast - 0.5 * WakeRenderer.Size + u * WakeRenderer.Texel, time);
				worstBetween = Math.Max(worstBetween, Math.Abs(drawn - core));
			}

			TestContext.WriteLine($"t={time}: core peak {peak:F3} m over {nonZero} non-zero texels; worst |drawn - core| at texel centres {worst * 1000:F2} mm " +
				$"(after half-float storage {worstStored * 1000:F2} mm); bilinear between texels {worstBetween * 1000:F1} mm");
			Assert.That(nonZero, Is.GreaterThan(10000), "the target holds wakes");
			Assert.That(worstStored, Is.LessThan(Tolerance));
			Assert.That(worstBetween, Is.LessThan(Tolerance));
		}

		/// <summary>A float rounded to the nearest half float (11 significant bits), as an RGHalf target stores it.</summary>
		private static float Half(float value)
		{
			var bits = BitConverter.SingleToInt32Bits(value);
			bits += 0xFFF + ((bits >> 13) & 1);
			return BitConverter.Int32BitsToSingle(bits & ~0x1FFF);
		}

		[Test]
		public void MirrorHeight_EqualsTheCoreKelvinPattern()
		{
			var random = new System.Random(3);
			double worst = 0;
			for (var i = 0; i < 100000; i++)
			{
				var speed = 1 + random.NextDouble() * 14;
				var length = 8 + random.NextDouble() * 250;
				var size = KelvinWake.SizeScale(length, length / 4, 1 + length / 30);
				var along = random.NextDouble() * 900;
				var offset = random.NextDouble() * 0.45 * along;
				var age = random.NextDouble() * 70;
				var core = KelvinWake.Elevation(along, offset, age, speed, length, size);
				var mirror = WakeShaderMirror.Height((float)along, (float)offset, (float)age, (float)speed, (float)length, (float)size);
				worst = Math.Max(worst, Math.Abs(core - mirror));
			}

			TestContext.WriteLine($"worst |mirror - core| over 100000 random points: {worst * 1000:F3} mm");
			Assert.That(worst, Is.LessThan(0.005));
		}
	}
}
