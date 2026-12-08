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
	// no traffic; ranking by the wrong score; vessels whose wake cannot reach the target drawn; a slowing vessel's or own
	// ship's live wake dropped; tracks drifting from the core's knots; a segment
	// piece missing a texel its source draws (a hole in the wake), or pieces no tighter than one box per source.
	public class WakeSourcesTests
	{
		// Every texel where a source's height or foam is non-zero (the mirror, which is the shader) lies inside one of that
		// source's pieces, on straight tracks and on the own ship's weaving one; and the pieces cover much less of the target than
		// one box around each track.
		[Test]
		public void Pieces_CoverEveryTexelWithAWake_AndMuchLessThanBoxes()
		{
			const double start = 600.0;
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Crowd(40, 0, 0, 700, start + 5))), 0, -1);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			for (var i = 0; i <= 280; i++)
			{
				var t = start - 70 + i * 0.25;
				sources.Update(t, true, 10 * (t - start), 90 * Math.Sin(t / 9), 10, 0, 0, 0, 0);
			}

			Assert.That(sources.Count, Is.EqualTo(WakeSources.MaxSources));
			var vertices = new Vector3[WakeSources.MaxPieces * 4];
			sources.Pieces(vertices, new Vector2[WakeSources.MaxPieces * 4], 0.5 * WakeRenderer.Size);
			const int stride = 3;
			const int n = WakeRenderer.Resolution;
			var half = 0.5 * WakeRenderer.Size;
			long inPieces = 0, inBoxes = 0, nonZero = 0, pieceArea = 0;
			for (var slot = 0; slot < sources.Count; slot++)
			{
				BoxOf(sources, slot, out var south, out var north, out var west, out var east);
				for (var row = 1; row < n; row += stride)
				{
					var y = (float)(-half + (row + 0.5) * WakeRenderer.Texel);
					for (var column = 1; column < n; column += stride)
					{
						var x = (float)(-half + (column + 0.5) * WakeRenderer.Texel);
						var inside = InsideAny(vertices, slot, x, y, out var hits);
						pieceArea += hits;
						if (inside) inPieces++;
						if (y >= south && y <= north && x >= west && x <= east) inBoxes++;
						var value = WakeShaderMirror.Source(sources.PointData, sources.AlongData, sources.SourceData[slot], slot, y, x);
						if (value.x != 0f || value.y != 0f)
						{
							nonZero++;
							Assert.That(inside, Is.True, $"slot {slot}: texel at north {y} east {x} has a wake ({value.x}, {value.y}) outside the pieces");
						}
					}
				}
			}

			var ratio = (double)inPieces / inBoxes;
			TestContext.WriteLine($"texels (every {stride}th) with a wake {nonZero}; inside a piece {inPieces}; inside a box {inBoxes}; pieces / boxes {ratio:F3}; " +
				$"rasterised per texel covered (overlap) {(double)pieceArea / inPieces:F2}");
			Assert.That(nonZero, Is.GreaterThan(10000));
			Assert.That(ratio, Is.LessThan(0.6), "pieces hug the wedges");
		}

		[Test]
		public void PieceWindows_GiveEveryTexelTheFullSum_AndMissTheTarget()
		{
			const double start = 600.0;
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Crowd(40, 0, 0, 700, start + 5))), 0, -1);
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			for (var i = 0; i <= 280; i++)
			{
				var t = start - 70 + i * 0.25;
				sources.Update(t, true, 10 * (t - start), 90 * Math.Sin(t / 9), 10, 0, 0, 0, 0);
			}

			var vertices = new Vector3[WakeSources.MaxPieces * 4];
			var windows = new Vector2[WakeSources.MaxPieces * 4];
			sources.Pieces(vertices, windows, 0.5 * WakeRenderer.Size);
			// As the renderer asks: the shader works out the rectangle pieces' windows (its float mirror here), the rest come
			// from the main thread.
			var shaderVertices = new Vector3[WakeSources.MaxPieces * 4];
			var shaderWindows = new Vector2[WakeSources.MaxPieces * 4];
			sources.Pieces(shaderVertices, shaderWindows, 0.5 * WakeRenderer.Size, true);
			Assert.That(shaderVertices, Is.EqualTo(vertices));
			var differ = 0;
			for (var slot = 0; slot < sources.Count; slot++)
			{
				for (var piece = 0; piece < WakeSources.PiecesPerSource; piece++)
				{
					var v = (slot * WakeSources.PiecesPerSource + piece) * 4;
					if (vertices[v] == vertices[v + 2] || piece >= WakeSources.Points - 1)
					{
						Assert.That(shaderWindows[v], Is.EqualTo(windows[v]), "knot pieces and undrawn pieces as before");
						continue;
					}

					Assert.That(shaderWindows[v].x, Is.EqualTo(WakeSources.ShaderWindow));
					Assert.That(shaderWindows[v].y, Is.GreaterThan(0f), "the half width");
					WakeShaderMirror.SegmentWindow(sources.PointData, (int)sources.SourceData[slot].x, slot, piece, shaderWindows[v].y, out var lo, out var hi);
					if (lo != (int)windows[v].x || hi != (int)windows[v].y) differ++;
					shaderWindows[v] = shaderWindows[v + 1] = shaderWindows[v + 2] = shaderWindows[v + 3] = new Vector2(lo, hi);
				}
			}

			const int stride = 3;
			const int n = WakeRenderer.Resolution;
			var half = 0.5 * WakeRenderer.Size;
			long fragments = 0, visited = 0, full = 0, nonZero = 0;
			int drawn = 0, outside = 0;
			for (var slot = 0; slot < sources.Count; slot++)
			{
				var segments = sources.PointCount(slot) - 1;
				for (var piece = 0; piece < WakeSources.PiecesPerSource; piece++)
				{
					var v = (slot * WakeSources.PiecesPerSource + piece) * 4;
					if (vertices[v] == vertices[v + 2])
					{
						continue;
					}

					drawn++;
					float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
					for (var k = 0; k < 4; k++)
					{
						minX = Mathf.Min(minX, vertices[v + k].x);
						maxX = Mathf.Max(maxX, vertices[v + k].x);
						minY = Mathf.Min(minY, vertices[v + k].y);
						maxY = Mathf.Max(maxY, vertices[v + k].y);
						Assert.That(windows[v + k], Is.EqualTo(windows[v]), "one window per piece");
					}

					if (maxX < -half || minX > half || maxY < -half || minY > half)
					{
						outside++;
					}

					var lo = (int)windows[v].x;
					var hi = (int)windows[v].y;
					Assert.That(lo, Is.GreaterThanOrEqualTo(0));
					Assert.That(hi, Is.LessThan(segments));
					Assert.That(lo, Is.LessThanOrEqualTo(hi));
					for (var row = 1; row < n; row += stride)
					{
						var y = (float)(-half + (row + 0.5) * WakeRenderer.Texel);
						if (y < minY || y > maxY) continue;
						for (var column = 1; column < n; column += stride)
						{
							var x = (float)(-half + (column + 0.5) * WakeRenderer.Texel);
							if (x < minX || x > maxX || !Inside(vertices, v, x, y)) continue;
							fragments++;
							visited += hi - lo + 1;
							full += segments;
							var whole = WakeShaderMirror.Source(sources.PointData, sources.AlongData, sources.SourceData[slot], slot, y, x);
							var windowed = WakeShaderMirror.Source(sources.PointData, sources.AlongData, sources.SourceData[slot], slot, y, x, lo, hi);
							if (whole != Vector2.zero) nonZero++;
							Assert.That(windowed, Is.EqualTo(whole), $"slot {slot} piece {piece} window {lo}..{hi}: texel at north {y} east {x}");
							var shaderLo = (int)shaderWindows[v].x;
							var shaderHi = (int)shaderWindows[v].y;
							var shaded = WakeShaderMirror.Source(sources.PointData, sources.AlongData, sources.SourceData[slot], slot, y, x, shaderLo, shaderHi);
							Assert.That(shaded, Is.EqualTo(whole), $"slot {slot} piece {piece} shader window {shaderLo}..{shaderHi}: texel at north {y} east {x}");
						}
					}
				}
			}

			TestContext.WriteLine($"rectangle windows the shader works out differently from the main thread's: {differ}");
			TestContext.WriteLine($"pieces drawn {drawn}; texels (every {stride}th) inside a piece {fragments}, {nonZero} with a wake; " +
				$"segments per texel: window {(double)visited / fragments:F2}, whole track {(double)full / fragments:F2}");
			Assert.That(outside, Is.Zero, "pieces wholly off the target are not drawn");
			Assert.That(nonZero, Is.GreaterThan(10000));
			Assert.That((double)visited / fragments, Is.LessThan(0.65 * full / fragments), "windows visit far fewer segments");
		}

		private static bool Inside(Vector3[] vertices, int v, float x, float y)
		{
			var positive = 0;
			var negative = 0;
			for (var k = 0; k < 4; k++)
			{
				var a = vertices[v + k];
				var b = vertices[v + (k + 1) % 4];
				var cross = (b.x - a.x) * (y - a.y) - (b.y - a.y) * (x - a.x);
				if (cross > 0) positive++;
				else if (cross < 0) negative++;
			}

			return (positive == 0 || negative == 0) && positive + negative > 0;
		}

		// The box the renderer drew before pieces: the track's extent widened by the wedge at its oldest point.
		private static void BoxOf(WakeSources sources, int slot, out double south, out double north, out double west, out double east)
		{
			south = west = double.PositiveInfinity;
			north = east = double.NegativeInfinity;
			var count = sources.PointCount(slot);
			var along = 0.0;
			for (var i = 0; i < count; i++)
			{
				sources.Point(slot, i, out var pn, out var pe, out _, out _, out along);
				south = Math.Min(south, pn - sources.CenterNorth);
				north = Math.Max(north, pn - sources.CenterNorth);
				west = Math.Min(west, pe - sources.CenterEast);
				east = Math.Max(east, pe - sources.CenterEast);
			}

			var margin = (along + TrafficWakeField.SeamWidth) * KelvinWake.TanOuter + KelvinWake.EdgeMinimum + TrafficWakeField.SeamWidth + sources.SourceData[slot].w + 2.0;
			south -= margin;
			north += margin;
			west -= margin;
			east += margin;
		}

		private static bool InsideAny(Vector3[] vertices, int slot, float x, float y, out int hits)
		{
			hits = 0;
			for (var piece = 0; piece < WakeSources.PiecesPerSource; piece++)
			{
				var v = (slot * WakeSources.PiecesPerSource + piece) * 4;
				var positive = 0;
				var negative = 0;
				for (var k = 0; k < 4; k++)
				{
					var a = vertices[v + k];
					var b = vertices[v + (k + 1) % 4];
					var cross = (b.x - a.x) * (y - a.y) - (b.y - a.y) * (x - a.x);
					if (cross > 0) positive++;
					else if (cross < 0) negative++;
				}

				if ((positive == 0 || negative == 0) && positive + negative > 0)
				{
					hits++;
				}
			}

			return hits > 0;
		}

		// Issue 11 review, finding 3: a 42 x 12 x 2 m vessel runs north at 12.5 m/s through (500, 0) at 40 s and stops at
		// (550, 0) by 48 s. At 50 s it is stopped, but the core still reads +14.5 cm at (450, 0) from the speed it had when it
		// passed there. The source stays drawn while any of its track can still make a wake, and goes once the wake has aged out.
		[Test]
		public void SlowingVessel_KeepsItsLiveWake_UntilItAgesOut()
		{
			var reports = new List<WakeTraffic.Report>();
			for (var t = 0; t <= 40; t += 4) reports.Add(new WakeTraffic.Report(t, 500 - 12.5 * (40 - t), 0, 12.5, 0));
			reports.Add(new WakeTraffic.Report(48, 550, 0, 0, 0));
			reports.Add(new WakeTraffic.Report(80, 550, 0, 0, 0));
			reports.Add(new WakeTraffic.Report(200, 550, 0, 0, 0));
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Reported(366000001, 42, 12, 2, reports))), 0, -1);
			const double cameraNorth = 450, cameraEast = 0;
			var sources = new WakeSources();
			sources.Configure(field, 26, 8, 1.5);
			for (var t = 44.0; t <= 50.0; t += 0.5) Update(sources, t, cameraNorth, cameraEast);

			Assert.That(field.Replay.TrySample(0, 50, out var head), Is.True);
			Assert.That(head.SpeedOverGround, Is.LessThan(KelvinWake.SpeedCutoff), "stopped at 50 s");
			var core = field.Elevation(cameraNorth, cameraEast, 50);
			TestContext.WriteLine($"at 50 s: core {core * 100:F2} cm at the camera; sources {sources.Count}");
			Assert.That(core, Is.GreaterThan(0.1), "the core still has the wake (+14.5 cm in the review)");
			Assert.That(sources.Count, Is.EqualTo(1), "the source stays while its wake lives");
			var drawn = new DrawnWake(sources).At(cameraNorth, cameraEast);
			Assert.That(drawn, Is.EqualTo(core).Within(0.05), "drawn within 5 cm of the core");

			// Until it ages out: whenever the source is gone, the core has no wake left anywhere along the track.
			var dropped = double.NaN;
			for (var t = 51.0; t <= 140.0; t += 1.0)
			{
				Update(sources, t, cameraNorth, cameraEast);
				if (sources.Count > 0) continue;
				if (double.IsNaN(dropped)) dropped = t;
				for (var north = -20.0; north <= 580.0; north += 4.0)
					for (var east = -150.0; east <= 150.0; east += 6.0)
						Assert.That(field.Elevation(north, east, t), Is.Zero, $"core wake at ({north}, {east}) at {t} s after the source was dropped");
			}

			TestContext.WriteLine($"source dropped at {dropped} s");
			Assert.That(dropped, Is.LessThanOrEqualTo(120.0), "the wake ages out and the source goes");
		}

		// A segment where the ship lay still has no wake of its own (as in the core, TrafficWakeField.StillSegment): once the
		// moving part has aged out, the source goes, even when the frames jump past the age limit at once.
		[Test]
		public void OwnShip_StoppedAndAgedOut_InOneJump_HasNoWake()
		{
			var sources = new WakeSources();
			sources.Configure(null, 26, 8, 1.5);
			sources.Update(600, true, 0, 0, 10, 0, 0, 0, 0);
			sources.Update(604, true, 40, 0, 10, 0, 0, 0, 0);
			sources.Update(605, true, 40, 0, 0, 0, 0, 0, 0);
			Assert.That(sources.Count, Is.EqualTo(1), "stopped: the wake made while moving stays");
			sources.Update(604 + KelvinWake.AgeLimit + 1, true, 40, 0, 0, 0, 0, 0, 0);
			Assert.That(sources.Count, Is.Zero, "aged out: only still segments are left");
		}

		// The own ship's wake, like a traffic vessel's, stays after it slows below the cut-off until it ages out.
		[Test]
		public void OwnShip_SlowingBelowTheCutoff_KeepsItsWakeUntilItAgesOut()
		{
			var sources = new WakeSources();
			sources.Configure(null, 42, 12, 2);
			for (var i = 0; i <= 200; i++) OwnUpdate(sources, i * 0.25);
			Assert.That(sources.Count, Is.EqualTo(1), "still drawn at 50 s, stopped");
			Assert.That(sources.VesselAt(0), Is.EqualTo(WakeSources.OwnShip));
			var height = 0.0;
			for (var north = 300.0; north <= 540.0; north += 1.0)
				for (var east = -30.0; east <= 30.0; east += 1.0)
					height = Math.Max(height, Math.Abs(WakeShaderMirror.Sample(sources, (float)(north - sources.CenterNorth), (float)(east - sources.CenterEast)).x));
			Assert.That(height, Is.GreaterThan(0.05), "the wake made at speed is still drawn");

			for (var i = 201; i <= 560; i++) OwnUpdate(sources, i * 0.25);
			Assert.That(sources.Count, Is.Zero, "aged out by 140 s");

			var slow = new WakeSources();
			slow.Configure(null, 42, 12, 2);
			for (var i = 0; i <= 200; i++) slow.Update(i * 0.25, true, i * 0.25, 0, 1.0, 450, 0, 450, 0);
			Assert.That(slow.Count, Is.Zero, "an own ship that never reached the cut-off draws nothing");
		}

		// North 12.5 m/s for 40 s, stopping at 550 m by 48 s; the camera at (450, 0).
		private static void OwnUpdate(WakeSources sources, double t)
		{
			double north, speed;
			if (t <= 40)
			{
				north = 12.5 * t;
				speed = 12.5;
			}
			else if (t <= 48)
			{
				var s = t - 40;
				north = 500 + 12.5 * s - 0.78125 * s * s;
				speed = 12.5 - 1.5625 * s;
			}
			else
			{
				north = 550;
				speed = 0;
			}

			sources.Update(t, true, north, 0, speed, 450, 0, 450, 0);
		}

		private static void Update(WakeSources sources, double t, double cameraNorth, double cameraEast) =>
			sources.Update(t, false, 0, 0, 0, cameraNorth, cameraEast, Math.Round(cameraNorth / WakeRenderer.Texel) * WakeRenderer.Texel,
				Math.Round(cameraEast / WakeRenderer.Texel) * WakeRenderer.Texel);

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
				// Spread over 0.1 to 1 km from the camera at the origin, mixed speed and size: 45 of them have wakes reaching the
				// target, so the ranking chooses (sources are chosen by whether their wakes reach it, no longer by a range).
				var distance = 100 + i * 15.0;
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
				if (!ReachesTheTarget(field, v, t + 4) || s.SpeedOverGround < KelvinWake.SpeedCutoff) continue;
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
				Assert.That(ReachesTheTarget(field, sources.VesselAt(slot), t + 4), Is.True);
			}
		}

		// Whether a straight, steady vessel's wake can reach the target around the origin: its track's box, widened by the widest
		// its wedge, the seam and the stern foam reach (as BoxOf), meets the target square.
		private static bool ReachesTheTarget(TrafficWakeField field, int vessel, double time)
		{
			var points = new WakePoint[TrafficWakeField.TrackPoints];
			var count = field.Track(vessel, time, points);
			if (count < 2) return false;
			double south = double.PositiveInfinity, north = double.NegativeInfinity, west = double.PositiveInfinity, east = double.NegativeInfinity;
			for (var i = 0; i < count; i++)
			{
				south = Math.Min(south, points[i].North);
				north = Math.Max(north, points[i].North);
				west = Math.Min(west, points[i].East);
				east = Math.Max(east, points[i].East);
			}

			var margin = (points[count - 1].Along + TrafficWakeField.SeamWidth) * KelvinWake.TanOuter + KelvinWake.EdgeMinimum + TrafficWakeField.SeamWidth +
				0.5 * field.Replay.Pack.Vessels[vessel].Hull.Beam + 2.0;
			var half = 0.5 * WakeRenderer.Size;
			return north + margin >= -half && south - margin <= half && east + margin >= -half && west - margin <= half;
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
			var vertices = new Vector3[WakeSources.MaxPieces * 4];
			sources.Pieces(vertices, new Vector2[WakeSources.MaxPieces * 4], 0.5 * WakeRenderer.Size);
			foreach (var vertex in vertices) Assert.That(vertex, Is.EqualTo(Vector3.zero));
		}
	}
}
