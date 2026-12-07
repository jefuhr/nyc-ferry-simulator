using System;
using System.Collections.Generic;
using FerrySim.Core.Contracts;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Sea;
using FerrySim.Core.Tests.Traffic;
using FerrySim.Core.Traffic;
using NUnit.Framework;

namespace FerrySim.Core.Tests.Sea
{
	public class TrafficWakeFieldTests
	{
		private const double Knots = 1852.0 / 3600.0;

		/// <summary>A vessel heading north at <paramref name="speed"/> from the origin at pack time 0, reports every 60 s.</summary>
		private static TrafficFixtures.Track North(int mmsi, double speed, TrafficClass vesselClass = TrafficClass.FerryPassenger,
			double length = 26, double beam = 8, double draft = 1.5, double east = 0)
		{
			var track = TrafficFixtures.Straight(mmsi, 0, 0, east, speed, 0, 40);
			track.Class = vesselClass;
			track.Length = length;
			track.Beam = beam;
			track.Draft = draft;
			return track;
		}

		private static TrafficWakeField Field(params TrafficFixtures.Track[] tracks) =>
			new TrafficWakeField(new TrafficReplay(TrafficFixtures.Pack(tracks)), 0.0, -1);

		[Test]
		public void NoWakeAheadOrAbeam_OutsideTheWedge_NonZeroInside()
		{
			var field = Field(North(366000001, 10));
			const double t = 600; // the vessel is at (6000, 0)
			Assert.That(field.IsCalm, Is.False);
			foreach (var ahead in new[] { 1.0, 20, 100, 400 })
				Assert.That(field.Elevation(6000 + ahead, 0, t), Is.Zero, "ahead " + ahead);
			foreach (var abeam in new[] { 5.0, 30, 100, 300 })
			{
				Assert.That(field.Elevation(6000, abeam, t), Is.Zero, "abeam starboard " + abeam);
				Assert.That(field.Elevation(6000, -abeam, t), Is.Zero, "abeam port " + abeam);
			}

			var inside = 0;
			for (var x = 20.0; x < 550; x += 7)
			{
				var outside = KelvinWake.OuterOffset(x) + 0.01;
				Assert.That(outside, Is.LessThan(x * Math.Tan(KelvinWake.HalfAngle + 3 * Math.PI / 180) + KelvinWake.EdgeMinimum), "the edge is narrow");
				Assert.That(field.Elevation(6000 - x, outside, t), Is.Zero, "outside starboard at " + x);
				Assert.That(field.Elevation(6000 - x, -outside, t), Is.Zero, "outside port at " + x);
				for (var f = 0.0; f < 0.95; f += 0.1)
					if (field.Elevation(6000 - x, f * x * Math.Tan(KelvinWake.HalfAngle), t) != 0) inside++;
			}

			Assert.That(inside, Is.GreaterThan(700), "almost every point inside the wedge has a wake");
		}

		// Stationary phase: each system's phase must be stationary in the wave direction, so its gradient is the wavenumber
		// and the pattern is smooth. A wrong sign there leaves the phase varying without bound near the cusp, where the wave
		// direction turns fastest (a pattern finer than any wave and finer than the drawn wake's texels).
		[TestCase(6.2, 150.0, 25.0, 8.0)]
		[TestCase(12.5, 26.0, 8.0, 1.5)]
		public void KelvinPattern_IsSmooth_AcrossTheCuspAndTheEdge(double speed, double length, double beam, double draft)
		{
			var size = KelvinWake.SizeScale(length, beam, draft);
			var k0 = PhysicalConstants.Gravity / (speed * speed);
			// From tan φ = 0.2 outwards the divergent system is the shortest: tan θ = (1 + √(1 − 8 tan² φ)) / (4 tan φ).
			var tD = (1 + Math.Sqrt(1 - 8 * 0.04)) / 0.8;
			var kMax = k0 * (1 + tD * tD);
			const double step = 0.01;
			var worstRatio = 0.0;
			for (var along = length; along < 500; along += 13)
			{
				var amplitude = KelvinWake.CuspAmplitude(speed, length, size) / Math.Pow(Math.Max(along, KelvinWake.NearField * length) / length, 1.0 / 3.0);
				// The weights sum to at most 1.25; the edge and the ramps add at most 1.5 / width per metre.
				var bound = 1.25 * amplitude * (kMax + 1.5 / KelvinWake.EdgeMinimum + 1.5 / length);
				var previous = KelvinWake.Elevation(along, 0.2 * along, 0, speed, length, size);
				for (var offset = 0.2 * along + step; offset < KelvinWake.OuterOffset(along) + 1; offset += step)
				{
					var value = KelvinWake.Elevation(along, offset, 0, speed, length, size);
					var slope = Math.Abs(value - previous) / step;
					worstRatio = Math.Max(worstRatio, slope / bound);
					Assert.That(slope, Is.LessThanOrEqualTo(bound), $"along {along}, offset {offset:F2} (tan {offset / along:F4})");
					previous = value;
				}
			}

			TestContext.Out.WriteLine($"worst slope across the cusp {worstRatio:P0} of the wavenumber bound");
		}

		// The track is a polyline: on the inside of a turn two segments are equally near along each knot's bisector, and the
		// nearest one's distance astern jumps there by about the offset times the turn at the knot. The elevation must not.
		[Test]
		public void Elevation_IsContinuous_OnTheInsideOfATurn()
		{
			const double radius = 250, speed = 9, step = 20;
			var track = new TrafficFixtures.Track { Mmsi = 366000001, Class = TrafficClass.FerryPassenger, Length = 30, Beam = 9, Draft = 1.8 };
			for (var k = 0; k < 60; k++)
			{
				var angle = speed * k * step / radius; // clockwise seen from above: a starboard turn round (0, 0)
				track.Reports.Add(new TrafficFixtures.Report(k * step, radius * Math.Cos(angle), radius * Math.Sin(angle), speed, angle + Math.PI / 2, angle + Math.PI / 2));
			}

			var field = Field(track);
			const double t = 600;
			var now = speed * t / radius;
			var size = KelvinWake.SizeScale(30, 9, 1.8);
			// Steepest anything in the pattern may be: the largest amplitude, the shortest wave kept, the edges and the ramps.
			var amplitude = KelvinWake.CuspAmplitude(speed, 30, size) / Math.Pow(KelvinWake.NearField, 1.0 / 3.0);
			var bound = 1.25 * amplitude * (2 * Math.PI / KelvinWake.ShortestWave + 1.5 / KelvinWake.EdgeMinimum + 1.5 / 30 +
				1.5 / TrafficWakeField.SeamWidth);
			const double ds = 0.01;
			var nonZero = 0;
			var worst = 0.0;
			foreach (var r in new[] { 140.0, 170, 200, 225, 240 })
			{
				// Along an arc inside the turn, across every knot's bisector, from abeam the vessel back 140 degrees.
				var dAngle = ds / r;
				var previous = double.NaN;
				for (var a = now; a > now - 2.45; a -= dAngle)
				{
					var value = field.Elevation(r * Math.Cos(a), r * Math.Sin(a), t);
					if (value != 0) nonZero++;
					if (!double.IsNaN(previous))
					{
						var slope = Math.Abs(value - previous) / ds;
						worst = Math.Max(worst, slope);
						Assert.That(slope, Is.LessThanOrEqualTo(bound), $"radius {r}, {(now - a) * 180 / Math.PI:F3} deg astern");
					}

					previous = value;
				}
			}

			TestContext.Out.WriteLine($"steepest slope inside the turn {worst:F3} (bound {bound:F3}); {nonZero} non-zero samples");
			Assert.That(nonZero, Is.GreaterThan(50000), "the arcs cross the wake");
		}

		[Test]
		public void EnvelopeHalfAngle_IsKelvinsWithinTwoDegrees()
		{
			const double speed = 10;
			var field = Field(North(366000001, speed));
			const double t = 600;
			var wavelength = 2 * Math.PI * speed * speed / PhysicalConstants.Gravity;
			var envelope = new List<double>();
			var angles = new List<double>();
			for (var deg = 0.0; deg <= 30.0; deg += 0.05)
			{
				var tan = Math.Tan(deg * Math.PI / 180);
				var peak = 0.0;
				// At a fixed angle the phase runs through every value over a wavelength astern; the envelope barely changes.
				for (var k = 0; k < 400; k++)
				{
					var x = 150 + k * (1.5 * wavelength / 400);
					peak = Math.Max(peak, Math.Abs(field.Elevation(6000 - x, x * tan, t)));
				}

				angles.Add(deg);
				envelope.Add(peak);
			}

			var max = 0.0;
			foreach (var value in envelope) max = Math.Max(max, value);
			var halfAngle = double.NaN;
			for (var i = envelope.Count - 1; i >= 0; i--)
			{
				if (envelope[i] >= 0.5 * max)
				{
					halfAngle = angles[i];
					break;
				}
			}

			TestContext.Out.WriteLine($"measured envelope half angle {halfAngle:F2} deg (Kelvin 19.47 deg), peak {max:F3} m");
			Assert.That(halfAngle, Is.EqualTo(19.47).Within(2.0));
		}

		[Test]
		public void NoWake_BelowCutoff_MooredOrStopped_OrFromTheLeftOutVessel()
		{
			var slow = North(366000001, 1.45);
			var stopped = North(366000002, 0, east: 2000);
			var moored = North(366000003, 0, east: 4000);
			moored.Moving = false;
			var fast = North(366000004, 6, east: 6000);
			var pack = TrafficFixtures.Pack(slow, stopped, moored, fast);
			var replay = new TrafficReplay(pack);
			var all = new TrafficWakeField(replay, 0.0, -1);
			var withoutFast = new TrafficWakeField(replay, 0.0, 3);
			const double t = 600;
			for (var x = 5.0; x < 300; x += 3)
			{
				for (var y = -80.0; y <= 80; y += 8)
				{
					Assert.That(all.Elevation(t * 1.45 - x, y, t), Is.Zero, "below the cut-off");
					Assert.That(all.Elevation(-x, 2000 + y, t), Is.Zero, "stopped");
					Assert.That(all.Elevation(-x, 4000 + y, t), Is.Zero, "moored");
					Assert.That(withoutFast.Elevation(t * 6 - x, 6000 + y, t), Is.Zero, "left out");
				}
			}

			Assert.That(MaxAstern(all, t * 6, 6000, t), Is.Positive, "the fast vessel makes a wake when it is not left out");
			Assert.That(MaxAstern(Field(North(366000001, 3)), t * 3, 0, t), Is.Positive, "3 m/s is above the cut-off");
		}

		[Test]
		public void IsCalm_WhenNoVesselCanMakeAWake()
		{
			Assert.That(Field().IsCalm, Is.True, "no vessels");
			Assert.That(Field().Elevation(0, 0, 0), Is.Zero);
			var moored = North(366000003, 0);
			moored.Moving = false;
			Assert.That(Field(moored).IsCalm, Is.True, "only a moored vessel");
			var replay = new TrafficReplay(TrafficFixtures.Pack(North(366000001, 10)));
			Assert.That(new TrafficWakeField(replay, 0.0, 0).IsCalm, Is.True, "only the left-out vessel");
			Assert.That(new TrafficWakeField(replay, 0.0, -1).IsCalm, Is.False);
		}

		[Test]
		public void TransverseWavelengthOnTheTrack_Is2PiUSquaredOverG()
		{
			foreach (var speed in new[] { 4.0, 7.5, 12.0 })
			{
				var field = Field(North(366000001, speed, TrafficClass.TugTow, 25, 9, 3.5));
				const double t = 600;
				var head = speed * t;
				var crossings = new List<double>();
				var previous = field.Elevation(head - 30, 0, t);
				for (var x = 30.05; x < speed * 55; x += 0.05)
				{
					var value = field.Elevation(head - x, 0, t);
					if (value != 0 && previous != 0 && Math.Sign(value) != Math.Sign(previous)) crossings.Add(x);
					previous = value;
				}

				Assert.That(crossings.Count, Is.GreaterThanOrEqualTo(4), "speed " + speed);
				var measured = 2 * (crossings[crossings.Count - 1] - crossings[0]) / (crossings.Count - 1);
				var expected = 2 * Math.PI * speed * speed / PhysicalConstants.Gravity;
				TestContext.Out.WriteLine($"{speed} m/s: transverse wavelength {measured:F2} m, 2 pi U^2 / g = {expected:F2} m");
				Assert.That(measured, Is.EqualTo(expected).Within(5).Percent);
			}
		}

		[Test]
		public void CuspHeightOneLengthAstern_IsPlausible()
		{
			var ferry = KelvinWake.CuspAmplitude(25 * Knots, 26, KelvinWake.SizeScale(26, 8, 1.5));
			var tug = KelvinWake.CuspAmplitude(8 * Knots, 25, KelvinWake.SizeScale(25, 9, 3.5));
			var ship = KelvinWake.CuspAmplitude(12 * Knots, 150, KelvinWake.SizeScale(150, 25, 8));
			TestContext.Out.WriteLine($"cusp crest one length astern: 26 m ferry at 25 kn {ferry:F3} m, tug at 8 kn {tug:F3} m, 150 m ship at 12 kn {ship:F3} m");
			Assert.That(ferry, Is.InRange(0.15, 0.6));
			Assert.That(tug, Is.InRange(0.05, 0.2));
			Assert.That(ship, Is.InRange(0.25, 0.9));

			// The field reaches about that amplitude on the cusp line within one cusp wavelength (2/3 of 2πU²/g) astern of one
			// length, where a crest must fall, and never exceeds it there.
			var field = Field(North(366000001, 25 * Knots));
			const double t = 600;
			var head = 25 * Knots * t;
			var cuspWave = 2.0 / 3.0 * 2 * Math.PI * Math.Pow(25 * Knots, 2) / PhysicalConstants.Gravity;
			var peak = 0.0;
			for (var x = 26.0; x <= 26 + cuspWave; x += 0.1)
				for (var deg = 18.0; deg <= 19.47; deg += 0.05)
					peak = Math.Max(peak, Math.Abs(field.Elevation(head - x, x * Math.Tan(deg * Math.PI / 180), t)));

			TestContext.Out.WriteLine($"ferry cusp peak within a cusp wavelength astern of one length {peak:F3} m");
			Assert.That(peak, Is.InRange(0.5 * ferry, 1.1 * ferry));
		}

		[Test]
		public void AgeLimit_FadesToZeroWithoutAPop()
		{
			var field = Field(North(366000001, 8));
			const double t = 600;
			var head = 8 * t;
			var lastNonZero = 0.0;
			var previousEnvelope = double.NaN;
			for (var x = 300.0; x < 8 * 70; x += 0.5)
			{
				var e = 0.0;
				for (var y = 0.0; y < 0.3 * x; y += 1) e = Math.Max(e, Math.Abs(field.Elevation(head - x, y, t)));
				if (e > 0) lastNonZero = x;
				if (!double.IsNaN(previousEnvelope)) Assert.That(Math.Abs(e - previousEnvelope), Is.LessThan(0.02), "at " + x);
				previousEnvelope = e;
			}

			Assert.That(lastNonZero, Is.LessThanOrEqualTo(8 * TrafficWakeField.AgeLimit + 1));
		}

		[Test]
		public void CulledSum_HasTheSameBitsAsTheUnculledSum()
		{
			var tracks = Crowd(60, 3000);
			var pack = TrafficFixtures.Pack(tracks);
			var culled = new TrafficWakeField(new TrafficReplay(pack), 12.5, 7);
			var unculled = new TrafficWakeField(new TrafficReplay(pack), 12.5, 7, cull: false);
			var nonZero = 0;
			foreach (var time in new[] { 300.0, 312.5 - 12.5, 333.999, 334.0, 400.25, 401, 587.5, 588.0 })
			{
				for (var n = -3000.0; n <= 3000; n += 61)
				{
					for (var e = -3000.0; e <= 3000; e += 59)
					{
						var a = culled.Elevation(n, e, time);
						var b = unculled.Elevation(n, e, time);
						Bits(a, b);
						if (a != 0) nonZero++;
						culled.SampleHull(n, e, 0.3 * n, 26, 8, time, out var x);
						unculled.SampleHull(n, e, 0.3 * n, 26, 8, time, out var y);
						Bits(x.Elevation, y.Elevation);
						Bits(x.SlopeForward, y.SlopeForward);
						Bits(x.SlopeStarboard, y.SlopeStarboard);
					}
				}
			}

			TestContext.Out.WriteLine("non-zero grid samples: " + nonZero);
			Assert.That(nonZero, Is.GreaterThan(500), "the grid crosses wakes");
		}

		[Test]
		public void Pure_SameBitsInAnyCallOrderAndFromTwoInstances()
		{
			var pack = TrafficFixtures.Pack(Crowd(30, 1500));
			var a = new TrafficWakeField(new TrafficReplay(pack), -40, -1);
			var b = new TrafficWakeField(new TrafficReplay(pack), -40, -1);
			var queries = new List<(double N, double E, double T)>();
			var random = new Random(11);
			for (var i = 0; i < 2000; i++)
				queries.Add((random.NextDouble() * 3000 - 1500, random.NextDouble() * 3000 - 1500, 300 + random.NextDouble() * 400));
			var forward = new double[queries.Count * 4];
			for (var i = 0; i < queries.Count; i++) Record(a, queries[i], forward, i);
			var backward = new double[queries.Count * 4];
			for (var i = queries.Count - 1; i >= 0; i--) Record(a, queries[i], backward, i);
			var other = new double[queries.Count * 4];
			for (var i = 0; i < queries.Count; i += 2) Record(b, queries[i], other, i);
			for (var i = 1; i < queries.Count; i += 2) Record(b, queries[i], other, i);
			var nonZero = 0;
			for (var i = 0; i < forward.Length; i++)
			{
				Bits(forward[i], backward[i]);
				Bits(forward[i], other[i]);
				if (forward[i] != 0) nonZero++;
			}

			Assert.That(nonZero, Is.GreaterThan(50));
		}

		// The culling state (knots prepared per vessel, the candidates around the last query) must never change a result: queries
		// that jump kilometres away and back, across many knot windows and back in time, give the unculled sum's bits.
		[Test]
		public void Culled_EqualsUnculled_AcrossFarJumpsAndTimeJumps()
		{
			var pack = TrafficFixtures.Pack(Crowd(60, 3000));
			var culled = new TrafficWakeField(new TrafficReplay(pack), 12.5, 7);
			var unculled = new TrafficWakeField(new TrafficReplay(pack), 12.5, 7, cull: false);
			var random = new Random(5);
			var nonZero = 0;
			var time = 400.0;
			for (var i = 0; i < 6000; i++)
			{
				double n, e;
				switch (i % 5)
				{
					case 0: n = random.NextDouble() * 6000 - 3000; e = random.NextDouble() * 6000 - 3000; break;
					case 1: n = 25000 * (random.NextDouble() - 0.5); e = 25000 * (random.NextDouble() - 0.5); break;
					case 2: n = 300 * Math.Sin(i * 0.01); e = 300 * Math.Cos(i * 0.013); break;
					case 3: n = -2900 + random.NextDouble() * 50; e = 2900 - random.NextDouble() * 50; break;
					default: n = random.NextDouble() * 600 - 300; e = random.NextDouble() * 600 - 300; break;
				}

				// Mostly forward in small steps, sometimes a jump of minutes either way.
				time += i % 97 == 0 ? (random.NextDouble() - 0.5) * 400 : 0.01 + random.NextDouble() * 0.3;
				time = Math.Max(300, Math.Min(700, time));
				var a = culled.Elevation(n, e, time);
				Bits(a, unculled.Elevation(n, e, time));
				if (a != 0) nonZero++;
				culled.SampleHull(n, e, 0.7 * i, 40, 12, time, out var x);
				unculled.SampleHull(n, e, 0.7 * i, 40, 12, time, out var y);
				Bits(x.Elevation, y.Elevation);
				Bits(x.SlopeForward, y.SlopeForward);
				Bits(x.SlopeStarboard, y.SlopeStarboard);
			}

			TestContext.Out.WriteLine("non-zero samples: " + nonZero);
			Assert.That(nonZero, Is.GreaterThan(300), "the queries cross wakes");
		}

		[Test]
		public void KnotWindowShift_HasTheBitsOfAFullFill()
		{
			var pack = TrafficFixtures.Pack(Crowd(30, 1500));
			var walking = new TrafficWakeField(new TrafficReplay(pack), 0, -1);
			var jumping = new TrafficWakeField(new TrafficReplay(pack), 0, -1);
			var nonZero = 0;
			for (var t = 300.0; t < 700; t += 0.37)
			{
				var n = 1500 * Math.Sin(t / 50);
				var e = 1500 * Math.Cos(t / 70);
				var a = walking.Elevation(n, e, t);
				jumping.Elevation(n, e, t + 1000);
				Bits(a, jumping.Elevation(n, e, t));
				walking.SampleHull(n, e, 0.4, 26, 8, t, out var x);
				jumping.SampleHull(n, e, 0.4, 26, 8, t - 1000, out _);
				jumping.SampleHull(n, e, 0.4, 26, 8, t, out var y);
				Bits(x.Elevation, y.Elevation);
				Bits(x.SlopeForward, y.SlopeForward);
				Bits(x.SlopeStarboard, y.SlopeStarboard);
				if (a != 0) nonZero++;
			}

			Assert.That(nonZero, Is.GreaterThan(20));
		}

		[Test]
		public void SampleHull_FivePointStencil_SignsFollowConventions()
		{
			// A wake crest running north-south (transverse crests across an eastbound track): find a point where the surface
			// rises to the east and check that a hull heading north sees a positive starboard slope, heading south a negative one.
			var track = TrafficFixtures.Straight(366000001, 0, 0, 0, 10, Math.PI / 2, 40);
			var field = Field(track);
			const double t = 600;
			var head = 10 * t;
			for (var x = 100.0; x < 400; x += 0.5)
			{
				var west = field.Elevation(0, head - x - 1, t);
				var east = field.Elevation(0, head - x + 1, t);
				if (east - west < 0.002) continue;
				field.SampleHull(0, head - x, 0, 26, 8, t, out var north);
				field.SampleHull(0, head - x, Math.PI, 26, 8, t, out var south);
				field.SampleHull(0, head - x, Math.PI / 2, 26, 8, t, out var eastbound);
				Assert.That(north.SlopeStarboard, Is.Positive);
				Assert.That(south.SlopeStarboard, Is.Negative);
				Assert.That(eastbound.SlopeForward, Is.Not.Zero);
				var centre = field.Elevation(0, head - x, t);
				var mean = (centre + field.Elevation(13, head - x, t) + field.Elevation(-13, head - x, t) +
					field.Elevation(0, head - x + 4, t) + field.Elevation(0, head - x - 4, t)) / 5;
				Assert.That(north.Elevation, Is.EqualTo(mean).Within(1e-12));
				return;
			}

			Assert.Fail("no rising slope found astern");
		}

		[Test]
		public void NonFinite_IsZero()
		{
			var field = Field(North(366000001, 10));
			Assert.That(field.Elevation(double.NaN, 0, 600), Is.Zero);
			Assert.That(field.Elevation(5900, 10, double.PositiveInfinity), Is.Zero);
			field.SampleHull(5900, 10, double.NaN, 26, 8, 600, out var excitation);
			Assert.That(excitation.Elevation, Is.Zero);
			Assert.That(excitation.SlopeForward, Is.Zero);
			field.SampleHull(5900, 10, 0, 0, 0, 600, out var point);
			Assert.That(double.IsNaN(point.Elevation) || double.IsNaN(point.SlopeForward) || double.IsNaN(point.SlopeStarboard), Is.False);
		}

		[Test]
		public void Track_MatchesTheKnotsTheFieldUses()
		{
			var field = Field(North(366000001, 10));
			var points = new WakePoint[TrafficWakeField.TrackPoints];
			var count = field.Track(0, 601.5, points);
			Assert.That(count, Is.EqualTo(TrafficWakeField.TrackPoints));
			Assert.That(points[0].Age, Is.Zero);
			Assert.That(points[0].North, Is.EqualTo(6015).Within(1e-9));
			Assert.That(points[1].Age, Is.EqualTo(1.5));
			Assert.That(points[1].North, Is.EqualTo(6000).Within(1e-9));
			Assert.That(points[2].Age, Is.EqualTo(5.5));
			Assert.That(points[TrafficWakeField.TrackPoints - 1].Age, Is.EqualTo(61.5));
			Assert.That(points[3].Along, Is.EqualTo(95).Within(1e-9));
			Assert.That(points[3].Speed, Is.EqualTo(10).Within(1e-9));
			Assert.That(field.Track(0, -100, points), Is.Zero, "absent");
		}

		// The drawn wake picks its vessels by where their tracks can be: every point a vessel passes within a span of time lies
		// within its speed bound times that span of where it is, on straight runs, through stops and starts and with irregular
		// reports. Static and left-out vessels have none.
		[Test]
		public void SpeedBound_BoundsTheReplaySpeedEverywhere()
		{
			var stopping = new TrafficFixtures.Track { Mmsi = 366000002 };
			var r = new Random(11);
			double n = 0, e = 0, sog = 9, cog = 0.3;
			for (var t = 0.0; t <= 600; t += 4 + r.Next(17))
			{
				stopping.Reports.Add(new TrafficFixtures.Report(t, n, e, sog, cog, cog));
				var next = r.NextDouble() < 0.3 ? 0 : 2 + r.NextDouble() * 10;
				cog += (r.NextDouble() - 0.5) * 0.6;
				n += 0.5 * (sog + next) * 8 * Math.Cos(cog);
				e += 0.5 * (sog + next) * 8 * Math.Sin(cog);
				sog = next;
			}

			var moored = North(366000003, 0);
			moored.Moving = false;
			var field = new TrafficWakeField(new TrafficReplay(TrafficFixtures.Pack(North(366000001, 10), stopping, moored, North(366000004, 7))), 0.0, 3);
			for (var v = 0; v < 2; v++)
			{
				var bound = field.SpeedBound(v);
				Assert.That(bound, Is.GreaterThan(0));
				double worst = 0;
				for (var t = 0.0; t < 600; t += 0.5)
				{
					if (!field.Replay.TrySample(v, t, out var a) || !field.Replay.TrySample(v, t + 0.5, out var b)) continue;
					var step = Math.Sqrt((b.North - a.North) * (b.North - a.North) + (b.East - a.East) * (b.East - a.East)) / 0.5;
					worst = Math.Max(worst, Math.Max(step, a.SpeedOverGround) / bound);
				}

				TestContext.WriteLine($"vessel {v}: bound {bound:F2} m/s, highest speed over it {worst:F3}");
				Assert.That(worst, Is.LessThanOrEqualTo(1.0));
				Assert.That(worst, Is.GreaterThan(0.5), "and not far above it");
			}

			Assert.That(field.SpeedBound(2), Is.Zero, "moored");
			Assert.That(field.SpeedBound(3), Is.Zero, "left out");
			Assert.That(field.SpeedBound(-1), Is.Zero);
			Assert.That(field.SpeedBound(4), Is.Zero);
		}

		// The wake carries no wave the drawn target cannot resolve: nothing shorter than three of its texels has weight, and full
		// weight starts at five (one constant ties them to the texel).
		[Test]
		public void ShortWaveCut_IsTiedToTheDrawnTexel()
		{
			Assert.That(KelvinWake.ShortestWave, Is.EqualTo(3 * KelvinWake.DrawnTexel));
			Assert.That(KelvinWake.ShortWaveFull, Is.EqualTo(5 * KelvinWake.DrawnTexel));
			Assert.That(KelvinWake.DrawnTexel, Is.EqualTo(1.5625), "the wake target's texel, exact in binary");
			Assert.That(KelvinWake.ShortWave(3 * KelvinWake.DrawnTexel), Is.Zero);
			Assert.That(KelvinWake.ShortWave(5 * KelvinWake.DrawnTexel), Is.EqualTo(1.0));
		}

		// The phase the wake builds up along the track is the wavenumber g / U² integrated over the track, with the speed held at
		// no less than the cut-off; per straight piece the speed runs linearly, and the line may be extended past its ends.
		[Test]
		public void Path_IsTheWavenumberIntegratedAlongTheTrack()
		{
			var random = new Random(17);
			double worst = 0;
			for (var i = 0; i < 2000; i++)
			{
				var speed0 = random.NextDouble() * 14;
				var speed1 = i % 5 == 0 ? speed0 : random.NextDouble() * 14;
				var length = 0.01 + random.NextDouble() * 60;
				var s = -0.5 + random.NextDouble() * 2;
				double numeric = 0;
				const int steps = 20000;
				for (var k = 0; k < steps; k++)
				{
					var u = s * (k + 0.5) / steps;
					var w = Math.Max(speed0 + (speed1 - speed0) * u, KelvinWake.SpeedCutoff);
					numeric += PhysicalConstants.Gravity / (w * w) * length * s / steps;
				}

				var path = KelvinWake.Path(speed0, speed1, length, s);
				worst = Math.Max(worst, Math.Abs(path - numeric) / Math.Max(1.0, Math.Abs(numeric)));
			}

			Assert.That(worst, Is.LessThan(1e-6));
			Assert.That(KelvinWake.Path(10, 10, 40, 0.75), Is.EqualTo(PhysicalConstants.Gravity / 100 * 30).Within(1e-12), "steady: k0 times the distance");
			Assert.That(KelvinWake.Path(0, 0, 40, 1), Is.EqualTo(PhysicalConstants.Gravity / (KelvinWake.SpeedCutoff * KelvinWake.SpeedCutoff) * 40).Within(1e-9));
			Assert.That(KelvinWake.Path(8, 3, 40, 0), Is.Zero);
			// The steady pattern is unchanged: the path of a steady track is k0 times the distance astern.
			Assert.That(KelvinWake.Elevation(120, 20, 5, 9, 40, 20, PhysicalConstants.Gravity / 81 * 120),
				Is.EqualTo(KelvinWake.Elevation(120, 20, 5, 9, 40, 20)).Within(1e-12));
		}

		// The wake is a field the drawn target can hold: sampled on its texel grid and read back bilinearly (as the water reads
		// it), it stays within 5 cm of itself (ADR 0006) behind a steady vessel, one braking from 12.5 m/s to a stop within 8 s
		// and one starting off as fast, of 20 to 150 m. Where the speed changes along the track, a phase of the local
		// wavenumber times the distance astern would ripple on centimetre scales far astern; with short waves left in, steady
		// wakes would alias between texels.
		[TestCase(0, 60.0)]
		[TestCase(1, 60.0)]
		[TestCase(2, 60.0)]
		[TestCase(0, 20.0)]
		[TestCase(1, 150.0)]
		[TestCase(2, 20.0)]
		public void Wake_ReadBilinearlyFromTheDrawnTexelGrid_StaysWithin5cm(int kind, double length)
		{
			var track = new TrafficFixtures.Track { Mmsi = 366000001, Length = length, Beam = length / 4, Draft = 1 + length / 30 };
			const double change = 300, top = 12.5, ramp = 8;
			for (var t = 0.0; t <= 600; t += 4)
			{
				var u = t - change;
				double along, speed;
				switch (kind)
				{
					case 0:
						along = top * u;
						speed = top;
						break;
					case 1:
						along = u <= 0 ? top * u : u <= ramp ? top * u - top / (2 * ramp) * u * u : top * ramp / 2;
						speed = u <= 0 ? top : u <= ramp ? top - top / ramp * u : 0;
						break;
					default:
						along = u <= 0 ? 0 : u <= ramp ? top / (2 * ramp) * u * u : top * ramp / 2 + top * (u - ramp);
						speed = u <= 0 ? 0 : u <= ramp ? top / ramp * u : top;
						break;
				}

				track.Reports.Add(new TrafficFixtures.Report(t, along, 0.3 * along, speed, Math.Atan2(0.3, 1), Math.Atan2(0.3, 1)));
			}

			var field = new TrafficWakeField(new TrafficReplay(TrafficFixtures.Pack(track)), 0.0, -1);
			const double texel = KelvinWake.DrawnTexel;
			var random = new Random(23 + kind);
			double worst = 0, peak = 0;
			foreach (var time in new[] { change + 12, change + 30, change + 50 })
			{
				var points = new WakePoint[TrafficWakeField.TrackPoints];
				var count = field.Track(0, time, points);
				double south = double.MaxValue, north = double.MinValue, west = double.MaxValue, east = double.MinValue;
				for (var k = 0; k < count; k++)
				{
					south = Math.Min(south, points[k].North);
					north = Math.Max(north, points[k].North);
					west = Math.Min(west, points[k].East);
					east = Math.Max(east, points[k].East);
				}

				var margin = 0.45 * points[count - 1].Along + 10;
				for (var i = 0; i < 30000; i++)
				{
					var n = south - margin + random.NextDouble() * (north - south + 2 * margin);
					var e = west - margin + random.NextDouble() * (east - west + 2 * margin);
					var r0 = Math.Floor(n / texel);
					var c0 = Math.Floor(e / texel);
					var fy = n / texel - r0;
					var fx = e / texel - c0;
					double At(double r, double c) => field.Elevation(r * texel, c * texel, time);
					var read = (1 - fy) * ((1 - fx) * At(r0, c0) + fx * At(r0, c0 + 1)) + fy * ((1 - fx) * At(r0 + 1, c0) + fx * At(r0 + 1, c0 + 1));
					var exact = field.Elevation(n, e, time);
					peak = Math.Max(peak, Math.Abs(exact));
					worst = Math.Max(worst, Math.Abs(read - exact));
				}
			}

			TestContext.Out.WriteLine($"{(kind == 0 ? "steady" : kind == 1 ? "stopping" : "starting")} {length} m: peak {peak:F3} m, worst bilinear read {worst * 1000:F1} mm");
			Assert.That(peak, Is.GreaterThan(0.05), "the fixture has a wake");
			Assert.That(worst, Is.LessThan(0.05));
		}

		// A vessel that lay still before starting off leaves segments of no length where it lay (or of a fraction of a micrometre,
		// as interpolated reports give): they carry no track, so they take no share of the wake. The field is the same whether the
		// still reports are exactly equal or differ by 0.1 µm, and the same as with the still reports left out but one.
		[Test]
		public void StillSegments_TakeNoShareOfTheWake()
		{
			TrafficWakeField Field(double jitter, bool still)
			{
				var track = new TrafficFixtures.Track { Mmsi = 366000001, Length = 25, Beam = 7, Draft = 2 };
				const double change = 300, top = 12.5, ramp = 8;
				for (var t = still ? 0.0 : change; t <= 600; t += 4)
				{
					var u = t - change;
					var along = u <= 0 ? jitter * t : u <= ramp ? top / (2 * ramp) * u * u : top * ramp / 2 + top * (u - ramp);
					var speed = u <= 0 ? 0 : u <= ramp ? top / ramp * u : top;
					track.Reports.Add(new TrafficFixtures.Report(t, along, 0.3 * along, speed, Math.Atan2(0.3, 1), Math.Atan2(0.3, 1)));
				}

				return new TrafficWakeField(new TrafficReplay(TrafficFixtures.Pack(track)), 0.0, -1);
			}

			var exact = Field(0, true);
			var jittered = Field(1e-9, true);
			var started = Field(0, false);
			var random = new Random(5);
			double worst = 0, worstStarted = 0, peak = 0;
			foreach (var time in new[] { 330.0, 345.0, 360.0 })
			{
				for (var i = 0; i < 20000; i++)
				{
					var north = -150 + random.NextDouble() * 400;
					var east = -150 + random.NextDouble() * 400;
					var a = exact.Elevation(north, east, time);
					peak = Math.Max(peak, Math.Abs(a));
					worst = Math.Max(worst, Math.Abs(a - jittered.Elevation(north, east, time)));
					worstStarted = Math.Max(worstStarted, Math.Abs(a - started.Elevation(north, east, time)));
				}
			}

			TestContext.Out.WriteLine($"peak {peak * 1000:F1} mm; worst exact vs 0.1 um apart {worst * 1000:F2} mm; vs still reports left out {worstStarted * 1000:F2} mm");
			Assert.That(peak, Is.GreaterThan(0.05), "the fixture has a wake");
			Assert.That(worst, Is.LessThan(1e-4));
			Assert.That(worstStarted, Is.LessThan(1e-4));
		}

		/// <summary>Vessels criss-crossing a square of half-size <paramref name="half"/> metres at mixed speeds and classes.</summary>
		internal static TrafficFixtures.Track[] Crowd(int count, double half)
		{
			var random = new Random(5);
			var tracks = new TrafficFixtures.Track[count];
			for (var i = 0; i < count; i++)
			{
				var speed = i % 7 == 0 ? 0.8 : 2 + random.NextDouble() * 11;
				var course = random.NextDouble() * 2 * Math.PI;
				var n = (random.NextDouble() * 2 - 1) * half;
				var e = (random.NextDouble() * 2 - 1) * half;
				// Start so the vessel is near (n, e) at pack time 500.
				var track = TrafficFixtures.Straight(366200000 + i, 0, n - speed * 500 * Math.Cos(course), e - speed * 500 * Math.Sin(course), speed, course, 20);
				track.Class = (TrafficClass)(i % 5);
				track.Length = 10 + random.NextDouble() * 140;
				track.Beam = track.Length / 4;
				track.Draft = 1 + track.Length / 30;
				track.Moving = i % 11 != 0;
				tracks[i] = track;
			}

			return tracks;
		}

		private static double MaxAstern(ISeaSurface sea, double headNorth, double east, double t)
		{
			var max = 0.0;
			for (var x = 5.0; x < 300; x += 1)
				for (var y = -60.0; y <= 60; y += 3)
					max = Math.Max(max, Math.Abs(sea.Elevation(headNorth - x, east + y, t)));
			return max;
		}

		private static void Record(TrafficWakeField field, (double N, double E, double T) q, double[] into, int i)
		{
			into[4 * i] = field.Elevation(q.N, q.E, q.T);
			field.SampleHull(q.N, q.E, 1.1, 26, 8, q.T, out var x);
			into[4 * i + 1] = x.Elevation;
			into[4 * i + 2] = x.SlopeForward;
			into[4 * i + 3] = x.SlopeStarboard;
		}

		private static void Bits(double actual, double expected) =>
			Assert.That(BitConverter.DoubleToInt64Bits(actual), Is.EqualTo(BitConverter.DoubleToInt64Bits(expected)));
	}
}
