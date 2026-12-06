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
