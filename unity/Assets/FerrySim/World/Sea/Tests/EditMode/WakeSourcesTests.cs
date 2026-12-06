using System;
using System.Collections.Generic;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using FerrySim.Core.Traffic;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	// Failure modes: the ring losing order on wrap; more than 24 sources; the own ship dropped for traffic or when there is
	// no traffic; ranking by the wrong score; vessels beyond 1.5 km drawn; tracks drifting from the core's knots.
	public class WakeSourcesTests
	{
		[Test]
		public void Track_RingWrapsNewestFirst()
		{
			var track = new WakeTrack();
			Assert.That(track.Count, Is.Zero);
			for (var i = 0; i < 40; i++) track.Push(i * 4.0, i, -i, 0.5 * i);
			Assert.That(track.Count, Is.EqualTo(WakeTrack.Capacity));
			for (var j = 0; j < WakeTrack.Capacity; j++)
			{
				track.Get(j, out var time, out var north, out var east, out var speed);
				var i = 39 - j;
				Assert.That(time, Is.EqualTo(i * 4.0));
				Assert.That(north, Is.EqualTo(i));
				Assert.That(east, Is.EqualTo(-i));
				Assert.That(speed, Is.EqualTo(0.5 * i));
			}

			track.Clear();
			Assert.That(track.Count, Is.Zero);
			track.Push(1, 2, 3, 4);
			track.Get(0, out var t0, out _, out _, out _);
			Assert.That(t0, Is.EqualTo(1));
		}

		[Test]
		public void Ranking_KeepsTheOwnShipAndTheTop23BySpeedTimesLengthOverDistance()
		{
			var vessels = new List<WakeTraffic.Vessel>();
			for (var i = 0; i < 60; i++)
			{
				// Spread over 0 to 2 km from the camera at the origin, mixed speed and size.
				var distance = 100 + i * 31.0;
				var bearing = i * 0.7;
				vessels.Add(WakeTraffic.Through(366000000 + i, distance * Math.Cos(bearing), distance * Math.Sin(bearing), 3 + i % 7, i * 0.3, length: 15 + (i * 37) % 90));
			}

			vessels.Add(WakeTraffic.Through(366999999, 50, 50, 0.5, 0)); // too slow to make a wake
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(vessels.ToArray())), 0, -1);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			const double t = 600;
			sources.Update(t, true, 0, 0, 10, 0, 0, 0, 0);
			sources.Update(t + 4, true, 40, 0, 10, 0, 0, 0, 0);
			Assert.That(sources.Count, Is.EqualTo(WakeSources.MaxSources));
			Assert.That(sources.VesselAt(0), Is.EqualTo(WakeSources.OwnShip));

			// The expected top 23 by the same score, from the replay.
			var scores = new List<(double Score, int Vessel)>();
			for (var v = 0; v < field.Count; v++)
			{
				if (!field.MakesWake(v) || !field.Replay.TrySample(v, field.PackTime(t + 4), out var s)) continue;
				var d = Math.Sqrt(s.North * s.North + s.East * s.East);
				if (d > WakeSources.Range || s.SpeedOverGround < KelvinWake.SpeedCutoff) continue;
				scores.Add((s.SpeedOverGround * field.Length(v) / Math.Max(d, 1.0), v));
			}

			scores.Sort((a, b) => b.Score.CompareTo(a.Score));
			var expected = new HashSet<int>();
			for (var i = 0; i < WakeSources.MaxSources - 1; i++) expected.Add(scores[i].Vessel);
			var actual = new HashSet<int>();
			for (var slot = 1; slot < sources.Count; slot++) actual.Add(sources.VesselAt(slot));
			Assert.That(actual, Is.EquivalentTo(expected));
			for (var slot = 1; slot < sources.Count; slot++)
			{
				field.Replay.TrySample(sources.VesselAt(slot), field.PackTime(t + 4), out var s);
				Assert.That(Math.Sqrt(s.North * s.North + s.East * s.East), Is.LessThanOrEqualTo(WakeSources.Range));
			}
		}

		[Test]
		public void OwnShip_AlwaysHasAWakeWhenMoving_EvenWithoutTraffic()
		{
			var sources = new WakeSources();
			sources.Configure(null, 26, 8, 1.5);
			sources.Update(0, true, 0, 0, 0, 0, 0, 0, 0);
			Assert.That(sources.Count, Is.Zero, "one point is no track");
			for (var i = 1; i <= 100; i++) sources.Update(i * 0.1, true, i * 1.0, 0, 10, 0, 0, 0, 0);
			Assert.That(sources.Count, Is.EqualTo(1));
			Assert.That(sources.VesselAt(0), Is.EqualTo(WakeSources.OwnShip));
			Assert.That(sources.PointCount(0), Is.GreaterThanOrEqualTo(3));
			var height = 0.0;
			for (var x = 5.0; x < 90; x += 0.5)
				for (var y = -30.0; y < 30; y += 1)
					height = Math.Max(height, Math.Abs(WakeShaderMirror.Sample(sources, (float)(100 - x), (float)y).x));
			Assert.That(height, Is.GreaterThan(0.01), "the own ship draws a wake astern");
			Assert.That(WakeShaderMirror.Sample(sources, 130, 0).x, Is.Zero, "and none ahead");
		}

		[Test]
		public void TrafficTracks_AreTheCoreKnots_AcrossShiftsAndJumps()
		{
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Through(366000001, 0, 0, 8, 0.4))), 100, -1);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			var points = new WakePoint[TrafficWakeField.TrackPoints];
			// Forward in small steps, across knots, a jump of many knots, then back in time (the vessel stays within range).
			foreach (var t in new[] { 480.0, 480.3, 481.9, 484.1, 491.0, 600.5, 420.25, 420.26 })
			{
				sources.Update(t, false, 0, 0, 0, 0, 0, 10, -20);
				Assert.That(sources.Count, Is.EqualTo(1), "at " + t);
				var count = field.Track(0, t, points);
				Assert.That(sources.PointCount(0), Is.EqualTo(count), "at " + t);
				for (var i = 0; i < count; i++)
				{
					sources.Point(0, i, out var north, out var east, out var age, out var speed, out var along);
					Assert.That(north, Is.EqualTo(points[i].North), "north at " + t + ", point " + i);
					Assert.That(east, Is.EqualTo(points[i].East));
					Assert.That(age, Is.EqualTo(points[i].Age));
					Assert.That(speed, Is.EqualTo(points[i].Speed));
					Assert.That(along, Is.EqualTo(points[i].Along));
				}
			}
		}

		[Test]
		public void FarVesselsAndUnusedSlots_DrawNothing()
		{
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Through(366000001, 3000, 0, 8, 0))), 0, -1);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			sources.Update(600, false, 0, 0, 0, 0, 0, 0, 0);
			Assert.That(sources.Count, Is.Zero, "3 km from the camera");
			var vertices = new Vector3[WakeSources.MaxSources * 4];
			sources.Quads(vertices, 300);
			foreach (var vertex in vertices) Assert.That(vertex, Is.EqualTo(Vector3.zero));
		}
	}
}
