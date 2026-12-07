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

		// The shader works out no arctangent past the rounded cusp: there the cusp share is 1 and the cusp foam, narrower than the
		// rounding, is zero, so the shortcut changes nothing.
		[Test]
		public void CuspFoam_IsNarrowerThanTheCuspRounding()
		{
			Assert.That(WakeShaderMirror.CuspFoamWidth, Is.LessThan(WakeShaderMirror.CuspRounding * WakeShaderMirror.HalfAngle));
			Assert.That(WakeShaderMirror.CuspShare(1f + WakeShaderMirror.CuspRounding), Is.EqualTo(1f));
		}

		// A vessel that lay still before starting off leaves segments of no length where it lay, or of a fraction of a micrometre
		// as interpolated reports give, which single precision cannot tell apart: the shader (here its mirror) gives them no share
		// of the wake, as the core does, so the drawn wake beside where it started matches the core.
		[TestCase(0.0)]
		[TestCase(1e-9)]
		public void StillSegments_DrawLikeTheCore(double jitter)
		{
			var reports = new List<WakeTraffic.Report>();
			const double change = 300, top = 12.5, ramp = 8;
			for (var t = 0.0; t <= 600; t += 4)
			{
				var u = t - change;
				var along = u <= 0 ? jitter * t : u <= ramp ? top / (2 * ramp) * u * u : top * ramp / 2 + top * (u - ramp);
				var speed = u <= 0 ? 0 : u <= ramp ? top / ramp * u : top;
				reports.Add(new WakeTraffic.Report(t, along, 0.3 * along, speed, Math.Atan2(0.3, 1)));
			}

			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Reported(366000001, 25, 7, 2, reports))), 0, -1);
			var random = new System.Random(5);
			double worst = 0, peak = 0;
			foreach (var time in new[] { 330.0, 345.0, 360.0 })
			{
				var sources = new WakeSources();
				sources.Configure(field, 26, 8, 1.5);
				for (var t = time - 8; t <= time; t += 0.5) sources.Update(t, false, 0, 0, 0, 0, 0, 0, 0);
				Assert.That(sources.Count, Is.EqualTo(1));
				for (var i = 0; i < 20000; i++)
				{
					var north = -150 + random.NextDouble() * 400;
					var east = -150 + random.NextDouble() * 400;
					var core = field.Elevation(north, east, time);
					peak = Math.Max(peak, Math.Abs(core));
					worst = Math.Max(worst, Math.Abs(WakeShaderMirror.Sample(sources, (float)north, (float)east).x - core));
				}
			}

			TestContext.WriteLine($"still reports {jitter} m apart: core peak {peak * 1000:F1} mm, worst |mirror - core| {worst * 1000:F2} mm");
			Assert.That(peak, Is.GreaterThan(0.05), "the fixture has a wake");
			Assert.That(worst, Is.LessThan(0.002));
		}

		// Issue 11 review, finding 4: the camera at the origin and a 42 x 12 x 2 m vessel running north from it at 12.5 m/s, 625 m
		// north at 50 s. The core reads +9.6 cm at (320, 0), inside the square the sea draws at full amplitude (400 m) but beyond
		// a 300 m half-width target. Out to that square's edge, the height the water reads stays within 5 cm of the core.
		[Test]
		public void WakeBeyond300m_IsDrawnOutToTheSeaFullAmplitudeEdge()
		{
			var reports = new List<WakeTraffic.Report>();
			for (var t = 0; t <= 120; t += 4) reports.Add(new WakeTraffic.Report(t, 12.5 * t, 0, 12.5, 0));
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Reported(366000001, 42, 12, 2, reports))), 0, -1);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			for (var t = 44.0; t <= 50.0; t += 0.5) sources.Update(t, false, 0, 0, 0, 0, 0, 0, 0);
			Assert.That(sources.Count, Is.EqualTo(1));

			var drawn = new DrawnWake(sources);
			var core = field.Elevation(320, 0, 50);
			TestContext.WriteLine($"at (320, 0): core {core * 100:F2} cm, drawn {drawn.At(320, 0) * 100:F2} cm");
			Assert.That(core, Is.GreaterThan(0.09), "the review's +9.6 cm");
			Assert.That(drawn.At(320, 0), Is.EqualTo(core).Within(Tolerance));
			double worst = 0, peak = 0;
			for (var north = 250.0; north <= SeaClipmapLayout.FadeStart; north += 0.25)
			{
				for (var east = -30.0; east <= 30.0; east += 0.75)
				{
					var expected = field.Elevation(north, east, 50);
					peak = Math.Max(peak, Math.Abs(expected));
					worst = Math.Max(worst, Math.Abs(drawn.At(north, east) - expected));
				}
			}

			TestContext.WriteLine($"north 250 to {SeaClipmapLayout.FadeStart} m: core peak {peak * 100:F1} cm, worst |drawn - core| {worst * 1000:F1} mm");
			Assert.That(worst, Is.LessThan(Tolerance));
		}

		// For random traffic (straight, slowing to a stop, starting off, turning; reports 4 to 20 s apart) around random cameras, the
		// height the water reads (DrawnWake: the pieces, their windows, the edge fade, half floats, bilinear between texels) stays
		// within 5 cm of TrafficWakeField.Elevation at every point the sea draws at full amplitude: within FadeStart, Chebyshev in
		// the clipmap's frame, of the camera snapped to the clipmap's grid. Texel centres are held to it too.
		[TestCase(1)]
		[TestCase(2)]
		[TestCase(3)]
		[TestCase(4)]
		[TestCase(5)]
		[TestCase(6)]
		public void DrawnWakes_StayWithin5cmOfTheCore_WhereverTheSeaIsAtFullAmplitude(int seed)
		{
			var random = new System.Random(seed);
			var cameraNorth = -3000 + random.NextDouble() * 6000;
			var cameraEast = -3000 + random.NextDouble() * 6000;
			var time = 600 + random.NextDouble() * 400;
			var field = RandomTraffic(random, time, cameraNorth, cameraEast, out var vessels);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			var centreNorth = Math.Round(cameraNorth / WakeRenderer.Texel) * WakeRenderer.Texel;
			var centreEast = Math.Round(cameraEast / WakeRenderer.Texel) * WakeRenderer.Texel;
			for (var t = time - 8; t < time; t += 0.5) sources.Update(t, false, 0, 0, 0, cameraNorth, cameraEast, centreNorth, centreEast);
			sources.Update(time, false, 0, 0, 0, cameraNorth, cameraEast, centreNorth, centreEast);
			var drawn = new DrawnWake(sources);

			var clipNorth = SeaClipmapLayout.Snap(cameraNorth);
			var clipEast = SeaClipmapLayout.Snap(cameraEast);
			SeaClipmap.ComputeFrame(clipNorth, clipEast, 0.0, out _, out _, out var clip);
			bool Full(double north, double east)
			{
				var rn = north - clipNorth;
				var re = east - clipEast;
				return Math.Max(Math.Abs(clip.x * re + clip.y * rn), Math.Abs(clip.z * re + clip.w * rn)) <= SeaClipmapLayout.FadeStart;
			}

			double worstCentre = 0, worstBetween = 0, peak = 0;
			int centres = 0, points = 0, nonZero = 0;
			const int n = WakeRenderer.Resolution;
			for (var row = random.Next(3); row < n; row += 3)
			{
				for (var column = random.Next(3); column < n; column += 3)
				{
					var north = centreNorth + DrawnWake.CentreNorth(row);
					var east = centreEast + DrawnWake.CentreEast(column);
					if (!Full(north, east)) continue;
					var core = field.Elevation(north, east, time);
					worstCentre = Math.Max(worstCentre, Math.Abs(drawn.Texel(row, column) - core));
					centres++;
				}
			}

			var span = SeaClipmapLayout.FadeStart + 0.5 * SeaClipmapLayout.SnapSpacing + 1.0;
			while (points < 40000)
			{
				var north = clipNorth + (2 * random.NextDouble() - 1) * span;
				var east = clipEast + (2 * random.NextDouble() - 1) * span;
				if (!Full(north, east)) continue;
				var core = field.Elevation(north, east, time);
				peak = Math.Max(peak, Math.Abs(core));
				if (core != 0) nonZero++;
				worstBetween = Math.Max(worstBetween, Math.Abs(drawn.At(north, east) - core));
				points++;
			}

			TestContext.WriteLine($"seed {seed}: camera ({cameraNorth:F0}, {cameraEast:F0}), t {time:F1} s, {vessels}; {sources.Count} sources, {drawn.PiecesDrawn} pieces; " +
				$"core peak {peak * 100:F1} cm, {nonZero} of {points} points with a wake; worst |drawn - core| at {centres} texel centres {worstCentre * 1000:F2} mm, " +
				$"between texels {worstBetween * 1000:F1} mm");
			Assert.That(nonZero, Is.GreaterThan(2000), "the fixture has wakes in the square");
			Assert.That(worstCentre, Is.LessThan(Tolerance), "at texel centres");
			Assert.That(worstBetween, Is.LessThan(Tolerance), "between texels");
		}

		/// <summary>
		/// 10 to 19 vessels, 10 to 150 m long at 2 to 13 m/s, within 900 m of the camera: by turns straight, slowing to a stop over
		/// 8 s, starting off over 8 s (both within the last minute or so), and on a circle of 150 to 600 m; reports 4, 10 or 20 s apart.
		/// </summary>
		private static TrafficWakeField RandomTraffic(System.Random random, double time, double cameraNorth, double cameraEast, out string summary)
		{
			var vessels = new List<WakeTraffic.Vessel>();
			var count = 10 + random.Next(10);
			var kinds = new int[4];
			for (var i = 0; i < count; i++)
			{
				var length = 10 + random.NextDouble() * 140;
				var speed = 2 + random.NextDouble() * 11;
				var course = random.NextDouble() * 2 * Math.PI;
				var distance = random.NextDouble() * 900;
				var bearing = random.NextDouble() * 2 * Math.PI;
				var pn = cameraNorth + distance * Math.Cos(bearing);
				var pe = cameraEast + distance * Math.Sin(bearing);
				var kind = i % 4;
				kinds[kind]++;
				var step = new[] { 4.0, 10.0, 20.0 }[random.Next(3)];
				var change = time - 50 + random.NextDouble() * 60;
				var radius = 150 + random.NextDouble() * 450;
				var turn = random.Next(2) == 0 ? 1.0 : -1.0;
				var reports = new List<WakeTraffic.Report>();
				for (var t = time - 300; t <= time + 60; t += step)
				{
					double along, sog;
					switch (kind)
					{
						case 0:
							along = speed * (t - time);
							sog = speed;
							break;
						case 1:
						{
							var u = t - change;
							along = u <= 0 ? speed * u : u <= 8 ? speed * u - speed / 16 * u * u : 4 * speed;
							sog = u <= 0 ? speed : u <= 8 ? speed - speed / 8 * u : 0;
							break;
						}

						case 2:
						{
							var u = t - change;
							along = u <= 0 ? 0 : u <= 8 ? speed / 16 * u * u : 4 * speed + speed * (u - 8);
							sog = u <= 0 ? 0 : u <= 8 ? speed / 8 * u : speed;
							break;
						}

						default:
						{
							var angle = course + turn * speed * (t - time) / radius;
							var north = pn + radius * (Math.Cos(angle) - Math.Cos(course));
							var east = pe + radius * (Math.Sin(angle) - Math.Sin(course));
							reports.Add(new WakeTraffic.Report(t, north, east, speed, Math.Atan2(turn * Math.Cos(angle), -turn * Math.Sin(angle))));
							continue;
						}
					}

					reports.Add(new WakeTraffic.Report(t, pn + along * Math.Cos(course), pe + along * Math.Sin(course), sog, course));
				}

				vessels.Add(WakeTraffic.Reported(366200000 + i, length, length / 4, 1 + length / 30, reports));
			}

			summary = $"{count} vessels ({kinds[0]} straight, {kinds[1]} slowing, {kinds[2]} starting, {kinds[3]} turning)";
			return new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(vessels.ToArray())), 0, -1);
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
