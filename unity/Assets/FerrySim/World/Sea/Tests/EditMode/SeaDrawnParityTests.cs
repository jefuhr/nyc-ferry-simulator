using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The drawn sea on the production path against the core's <c>ISeaSurface.Elevation</c>. The rule (ADR 0006 as the
	/// owner amended it): the drawn water is within 2 cm of the core inside the own-ship patch's exact region
	/// (<see cref="SeaShipPatch.ExactRadius"/> around the hull's reference point), so the hull sits on the drawn water in
	/// every view; everywhere else the waves are visual only, and their error is recorded, not asserted.
	/// <para>
	/// Inside the patch the mirror of the patch's vertex shader is evaluated at the real patch vertices
	/// (<see cref="SeaShipPatch.Build"/>) and interpolated in its triangles, so the surface is judged where it is drawn: at
	/// vertices, edge midpoints and centroids. Outside, the real clipmap mesh with its level-of-detail filter on.
	/// Failure modes: a filter that removes waves the core still has at the hull (13.5 cm at 128 m and 23.5 cm at 320 m
	/// in review at 10 m/s, 10 km fetch); a mesh too coarse for the shortest waves; the patch left behind or misplaced
	/// while the ship runs, turns, or the clipmap and the patch snap; a seam or a step where the patch meets the clipmap;
	/// and a pop when the patch's centre snaps.
	/// </para>
	/// </summary>
	public class SeaDrawnParityTests
	{
		private const double Tolerance = 0.02;
		private const float ChaseDistance = 75f; // ChaseCamera's distance astern
		private static readonly Vector4 Identity = new Vector4(1, 0, 0, 1);

		private static Vector3[] _vertices;
		private static int[] _triangles;
		private static Vector3[] _patchVertices;
		private static int[] _patchTriangles;

		private static void Mesh(out Vector3[] vertices, out int[] triangles)
		{
			if (_vertices == null)
			{
				SeaClipmapLayout.Build(out _vertices, out _triangles);
			}

			vertices = _vertices;
			triangles = _triangles;
		}

		private static void PatchMesh(out Vector3[] vertices, out int[] triangles)
		{
			if (_patchVertices == null)
			{
				SeaShipPatch.Build(out _patchVertices, out _patchTriangles);
			}

			vertices = _patchVertices;
			triangles = _patchTriangles;
		}

		/// <summary>A core wind sea over uniform fetch with no exposure (no swell) in 30 m of water, wind toward north.</summary>
		private static WindSea Sea(double speed, double fetch) =>
			new WindSea(new UniformEnvironment(HorizontalVector.Zero, HorizontalVector.FromSpeedToward(speed, 0.0), 30), new SeaField(fetch, 0, 30));

		private static SeaShaderState Pack(WindSea sea, double anchorNorth, double anchorEast, double time)
		{
			var source = new WindSeaComponentSource(sea, anchorNorth - 2000, anchorEast - 2000, 250, () => time);
			var table = new SeaComponentTable();
			source.Fill(anchorNorth, anchorEast, table);
			Assert.That(table.GridCoversRequiredSpan, Is.True);
			var state = new SeaShaderState();
			state.PackWaves(table);
			return state;
		}

		/// <summary>What the clipmap's vertex shader draws at each mesh vertex, filter on (mirror).</summary>
		private static float[] Drawn(SeaShaderState state, Vector3[] vertices, double radius)
		{
			var drawn = new float[vertices.Length];
			for (var i = 0; i < vertices.Length; i++)
			{
				var v = vertices[i];
				drawn[i] = Math.Sqrt(v.x * v.x + v.z * v.z) <= radius + 32 ? SeaSurfaceEvaluator.Elevation(state, Identity, v.x, v.z, filtered: true) : float.NaN;
			}

			return drawn;
		}

		/// <summary>
		/// The own-ship patch as drawn for a ship at <paramref name="ship"/> (clipmap object space, identity axes): its
		/// centre and the waves its vertex shader gives each vertex (mirror), NaN where it skips the vertex.
		/// </summary>
		private sealed class DrawnPatch
		{
			public readonly Vector2 Centre;
			public readonly Vector2 Ship;
			public readonly float[] Height;

			public DrawnPatch(SeaShaderState state, Vector2 ship)
			{
				PatchMesh(out var vertices, out _);
				Ship = ship;
				Centre = SeaShipPatch.Centre(ship);
				Assert.That(SeaShipPatch.Fits(Centre), Is.True, "the patch fits inside the clipmap's full waves");
				Height = new float[vertices.Length];
				for (var i = 0; i < vertices.Length; i++)
				{
					var local = Centre + new Vector2(vertices[i].x, vertices[i].z);
					Height[i] = SeaSurfaceEvaluator.PatchVertexWave(state, Identity, ship, local, out var h, out _) ? h : float.NaN;
				}
			}

			/// <summary>The drawn height at a point (clipmap object space), linear in the patch triangle under it.</summary>
			public double At(Vector2 local)
			{
				var value = SeaShipPatch.Interpolate(Height, local - Centre);
				Assert.That(float.IsNaN(value), Is.False, $"({local.x}, {local.y}) is drawn by the patch");
				return value;
			}
		}

		[Test]
		public void ReviewTrigger_TenMetresPerSecond_WithTheOwnShipThere_DrawnWaterIsWithinTwoCentimetresOfTheCore()
		{
			// The review's probe: anchor (0, 0), wind 10 m/s toward north, 10 km uniform fetch, no exposure, 30 m deep,
			// time 12 s; the core is -0.2164770 m at the vertex 128 m north, the filtered clipmap drew -0.0813735 m. With
			// the own ship there, the patch draws it; the clipmap's own error is recorded.
			var sea = Sea(10, 10000);
			var state = Pack(sea, 0, 0, 12);
			foreach (var north in new[] { 128f, 320f })
			{
				var core = sea.Elevation(north, 0, 12);
				var clipmap = SeaSurfaceEvaluator.Elevation(state, Identity, 0f, north, filtered: true);
				var patch = new DrawnPatch(state, new Vector2(0f, north));
				var drawn = patch.At(new Vector2(0f, north));
				TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture,
					"{0} m north: core {1:F7} m; own-ship patch {2:F7} m ({3:F2} cm); clipmap alone {4:F7} m ({5:F2} cm, recorded)",
					north, core, drawn, (drawn - core) * 100, clipmap, (clipmap - core) * 100));
				Assert.That(drawn, Is.EqualTo(core).Within(Tolerance), $"{north} m north, under the own ship");
			}
		}

		[TestCase(5.0, 15000.0)]
		[TestCase(8.0, 15000.0)]
		[TestCase(12.0, 15000.0)]
		[TestCase(16.0, 15000.0)]
		[TestCase(12.0, 2000.0)]
		public void OwnShipPatch_DrawnSurface_IsWithinTwoCentimetresOfTheCore_InsideTheExactRegion(double speed, double fetch)
		{
			// A ship running at 0 to 20 m/s, straight or turning at 4 degrees a second, seen from the wheelhouse (camera at
			// the ship) and the chase camera (75 m astern). Each frame the clipmap snaps to the camera on its 8 m grid and
			// the components are packed there at that frame's time, and the patch snaps to the ship on its half-metre
			// lattice. Far from the world origin, like the Lower Bay, so float phases are exercised too.
			PatchMesh(out var vertices, out var triangles);
			var sea = Sea(speed, fetch);
			const double startNorth = -17336.4, startEast = 9104.7;
			var worst = 0.0;
			string worstAt = null;
			var samples = 0;
			var largest = 0.0;
			var snaps = 0;
			foreach (var shipSpeed in new[] { 0.0, 5, 10, 15, 20 })
			foreach (var turn in new[] { 0.0, 4.0 })
			foreach (var (view, astern) in new[] { ("wheelhouse", 0f), ("chase", ChaseDistance) })
			{
				var north = startNorth;
				var east = startEast;
				var heading = 37.0 * Math.PI / 180;
				var lastCentre = new Vector2(float.NaN, float.NaN);
				for (var frame = 0; frame < 6; frame++)
				{
					var time = 1234.5 + frame * 0.9;
					var forward = new Vector2((float)Math.Sin(heading), (float)Math.Cos(heading));
					var cameraNorth = north - astern * forward.y;
					var cameraEast = east - astern * forward.x;
					var anchorNorth = SeaClipmapLayout.Snap(cameraNorth);
					var anchorEast = SeaClipmapLayout.Snap(cameraEast);
					var state = Pack(sea, anchorNorth, anchorEast, time);
					var ship = new Vector2((float)(east - anchorEast), (float)(north - anchorNorth));
					var patch = new DrawnPatch(state, ship);
					if (patch.Centre != lastCentre) snaps++;
					lastCentre = patch.Centre;

					void Check(Vector2 local, double drawn, string what)
					{
						var core = sea.Elevation(anchorNorth + local.y, anchorEast + local.x, time);
						var error = Math.Abs(drawn - core);
						largest = Math.Max(largest, Math.Abs(core));
						samples++;
						if (error > worst)
						{
							worst = error;
							worstAt = string.Format(CultureInfo.InvariantCulture, "{0} at {1:F2} m from the ship, ship {2} m/s turning {3} deg/s, {4} view, frame {5}",
								what, (local - ship).magnitude, shipSpeed, turn, view, frame);
						}
					}

					// Every triangle of the exact region on the first frame, every fourth after.
					for (var t = 0; t < triangles.Length; t += 3)
					{
						if (frame > 0 && (t / 3) % 4 != frame % 4) continue;
						var ia = triangles[t];
						var ib = triangles[t + 1];
						var ic = triangles[t + 2];
						var pa = patch.Centre + new Vector2(vertices[ia].x, vertices[ia].z);
						var pb = patch.Centre + new Vector2(vertices[ib].x, vertices[ib].z);
						var pc = patch.Centre + new Vector2(vertices[ic].x, vertices[ic].z);
						var centroid = (pa + pb + pc) / 3f;
						if ((centroid - ship).magnitude > SeaShipPatch.ExactRadius) continue;
						float ha = patch.Height[ia], hb = patch.Height[ib], hc = patch.Height[ic];
						Check(pa, ha, "vertex");
						Check((pa + pb) / 2f, (ha + hb) / 2f, "mid-edge");
						Check((pb + pc) / 2f, (hb + hc) / 2f, "mid-edge");
						Check((pa + pc) / 2f, (ha + hc) / 2f, "mid-edge");
						Check(centroid, (ha + hb + hc) / 3f, "centroid");
					}

					// The k-class waterline, every half metre.
					var starboard = new Vector2(forward.y, -forward.x);
					foreach (var point in Waterline(ship, forward, starboard, 28.1f, 8.5f, 0.5f))
					{
						Check(point, patch.At(point), "waterline");
					}

					// Advance the ship 0.9 s in small steps, turning.
					for (var step = 0; step < 9; step++)
					{
						north += shipSpeed * 0.1 * Math.Cos(heading);
						east += shipSpeed * 0.1 * Math.Sin(heading);
						heading += turn * Math.PI / 180 * 0.1;
					}
				}
			}

			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture,
				"{0} m/s over {1} km: {2} samples, {3} patch placements, largest core elevation {4:F2} m; worst inside the exact region ({5} m) {6:F2} cm ({7})",
				speed, fetch / 1000, samples, snaps, largest, SeaShipPatch.ExactRadius, worst * 100, worstAt));
			Assert.That(largest, Is.GreaterThan(0.1), "the sea is not trivially flat");
			Assert.That(snaps, Is.GreaterThan(20), "the patch snapped while the ship moved");
			Assert.That(worst, Is.LessThan(Tolerance), "drawn surface within 2 cm of the core inside the own-ship patch");
		}

		[Test]
		public void OwnShipWaterline_DrawnWaterAtTheHull_IsWithinTwoCentimetresOfTheCore_AtEveryWindSpeed()
		{
			// The hull heaves on the core's surface; the drawn water around it must agree. The clipmap is centred on the
			// camera snapped to 8 m, so the hull sits up to 4 m off in each axis from where the camera is: under the
			// wheelhouse camera, and 75 m ahead of the chase camera. A k-class waterline, 28.1 m by 8.5 m, sampled every
			// metre around it, at eight headings, in wind from calm to 20 m/s.
			const double anchorNorth = 4321, anchorEast = -2468;
			var worst = 0.0;
			string worstAt = null;
			foreach (var fetch in new[] { 15000.0, 2000.0 })
			foreach (var speed in new[] { 0.0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20 })
			{
				var sea = Sea(speed, fetch);
				foreach (var time in new[] { 12.0, 2345.6 })
				{
					var state = Pack(sea, anchorNorth, anchorEast, time);
					foreach (var (view, ahead) in new[] { ("wheelhouse", 0.0), ("chase", (double)ChaseDistance) })
					foreach (var snap in new[] { new Vector2(0, 0), new Vector2(3.9f, -3.9f), new Vector2(-3.9f, 2.5f) })
					for (var h = 0; h < 8; h++)
					{
						var heading = h * Math.PI / 4;
						var forward = new Vector2((float)Math.Sin(heading), (float)Math.Cos(heading));
						var starboard = new Vector2(forward.y, -forward.x);
						var centre = snap + forward * (float)ahead;
						var patch = new DrawnPatch(state, centre);
						foreach (var point in Waterline(centre, forward, starboard, 28.1f, 8.5f, 1f))
						{
							var height = patch.At(point);
							var core = sea.Elevation(anchorNorth + point.y, anchorEast + point.x, time);
							var error = Math.Abs(height - core);
							if (error > worst)
							{
								worst = error;
								worstAt = string.Format(CultureInfo.InvariantCulture, "{0} m/s over {1} km, {2} view, heading {3} deg, ({4:F1}, {5:F1}) m from the clipmap centre, {6} s",
									speed, fetch / 1000, view, h * 45, point.x, point.y, time);
							}
						}
					}
				}
			}

			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "Own-ship waterline: worst drawn - core {0:F2} cm at {1}", worst * 100, worstAt));
			Assert.That(worst, Is.LessThan(Tolerance));
		}

		[Test]
		public void OwnShipPatch_MeetsTheClipmapWithoutAStep_InHeightOrSlope()
		{
			// Just inside the seam the patch draws; just outside, the clipmap. The patch has turned into the clipmap's own
			// surface there (its vertices take the clipmap triangle's interpolated height and gradient), so both agree.
			// Ships under the wheelhouse camera and 75 m ahead of the chase camera, so the seam crosses the clipmap's 1 m,
			// 2 m and 4 m rings and the fanned cells along their boundaries.
			var sea = Sea(12, 15000);
			var state = Pack(sea, -17336, 9104, 777.7);
			var worstHeight = 0.0;
			var worstSlope = 0.0;
			var worstBoundary = 0.0;
			var points = 0;
			var boundaryPoints = 0;
			foreach (var ship in new[] { new Vector2(0.3f, -2.1f), new Vector2(3.9f, 3.9f), new Vector2(-20.1f, 70.6f), new Vector2(53.2f, -53.4f), new Vector2(96.4f, 31.7f) })
			{
				PatchMesh(out var vertices, out _);
				var patch = new DrawnPatch(state, ship);
				var gradients = new Vector2[vertices.Length];
				for (var i = 0; i < vertices.Length; i++)
				{
					var local = patch.Centre + new Vector2(vertices[i].x, vertices[i].z);
					SeaSurfaceEvaluator.PatchVertexWave(state, Identity, ship, local, out _, out gradients[i]);
				}

				var gx = new float[vertices.Length];
				var gz = new float[vertices.Length];
				for (var i = 0; i < vertices.Length; i++)
				{
					gx[i] = gradients[i].x;
					gz[i] = gradients[i].y;
				}

				for (var a = 0.0; a < 2 * Math.PI; a += 0.004)
				{
					var direction = new Vector2((float)Math.Cos(a), (float)Math.Sin(a));
					var p = ship + direction * (SeaShipPatch.SeamRadius - 0.001f);
					var patchHeight = patch.At(p);
					var patchSlope = new Vector2(SeaShipPatch.Interpolate(gx, p - patch.Centre), SeaShipPatch.Interpolate(gz, p - patch.Centre));
					SeaSurfaceEvaluator.ClipmapSurfaceWave(state, Identity, p, out var clipHeight, out var clipSlope);
					var chebyshev = Mathf.Max(Mathf.Abs(p.x), Mathf.Abs(p.y));
					var boundary = Mathf.Abs(chebyshev - 32f) < 2f || Mathf.Abs(chebyshev - 96f) < 4f || Mathf.Abs(chebyshev - 224f) < 8f;
					if (boundary)
					{
						worstBoundary = Math.Max(worstBoundary, Math.Abs(patchHeight - clipHeight));
						boundaryPoints++;
					}
					else
					{
						worstHeight = Math.Max(worstHeight, Math.Abs(patchHeight - clipHeight));
					}

					worstSlope = Math.Max(worstSlope, (patchSlope - clipSlope).magnitude);
					points++;
				}
			}

			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture,
				"Seam over {0} points: worst height step {1:F3} mm; where the seam crosses a clipmap ring boundary ({2} points) {3:F3} mm; worst slope step {4:E2}",
				points, worstHeight * 1000, boundaryPoints, worstBoundary * 1000, worstSlope));
			// Where the seam crosses a ring boundary the clipmap's fanned cells bend along lines the half-metre grid cannot
			// follow: a chord error, sub-pixel at those distances (about 8 cm a pixel at 75 m in 1080p); bounded, not zero.
			Assert.That(boundaryPoints, Is.GreaterThan(0), "the seam crossed a ring boundary");
			Assert.That(worstHeight, Is.LessThan(0.0002), "no height step at the seam");
			Assert.That(worstBoundary, Is.LessThan(0.01), "at most a centimetre where the seam crosses a ring boundary");
			Assert.That(worstSlope, Is.LessThan(0.002), "no slope (normal) step at the seam");
		}

		[Test]
		public void OwnShipPatch_DoesNotPop_WhenItsCentreSnaps()
		{
			// The ship moves 0.2 mm across a snap of the patch's centre; the drawn water anywhere the patch draws must not
			// move by more than the ship's own motion can explain.
			var sea = Sea(12, 15000);
			var state = Pack(sea, 812, -96, 4321.0);
			var before = new DrawnPatch(state, new Vector2(10.2499f, -7.7499f));
			var after = new DrawnPatch(state, new Vector2(10.2501f, -7.7501f));
			Assert.That(after.Centre, Is.Not.EqualTo(before.Centre), "the centre snapped");
			var worst = 0.0;
			for (var x = -25.9f; x <= 25.9f; x += 0.13f)
			for (var z = -25.9f; z <= 25.9f; z += 0.13f)
			{
				var p = before.Ship + new Vector2(x, z);
				if ((p - before.Ship).magnitude > SeaShipPatch.SeamRadius - 0.01f || (p - after.Ship).magnitude > SeaShipPatch.SeamRadius - 0.01f) continue;
				worst = Math.Max(worst, Math.Abs(before.At(p) - after.At(p)));
			}

			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "Across a patch snap: worst change {0:F4} mm", worst * 1000));
			Assert.That(worst, Is.LessThan(0.0005));
		}

		[TestCase(5.0, 15000.0)]
		[TestCase(8.0, 15000.0)]
		[TestCase(12.0, 15000.0)]
		[TestCase(16.0, 15000.0)]
		[TestCase(12.0, 2000.0)]
		public void OutsideTheOwnShipPatch_ClipmapError_IsRecordedByDistanceBand(double speed, double fetch)
		{
			// Away from the own ship the clipmap's waves are visual only: its level-of-detail filter is anti-aliasing and
			// its mesh is too coarse for the shortest waves. No height is asserted here; the worst error by distance from
			// the camera is recorded in artifacts/unity/sea-far-field-error.tsv for ADR 0006.
			const double anchorNorth = -17336, anchorEast = 9104;
			Mesh(out var vertices, out var triangles);
			var sea = Sea(speed, fetch);
			var bins = new[] { 25.0, 50, 75, 100, 125, 150, 200, 250, 300, 350, 400 };
			var worstVertex = new double[bins.Length];
			var worstBetween = new double[bins.Length];
			var samples = 0;
			var largest = 0.0;
			foreach (var time in new[] { 12.0, 3456.7 })
			{
				var state = Pack(sea, anchorNorth, anchorEast, time);
				var drawn = Drawn(state, vertices, bins[bins.Length - 1]);
				void Check(Vector2 at, double height, bool vertex)
				{
					var distance = at.magnitude;
					var bin = Array.FindIndex(bins, edge => distance <= edge);
					if (bin < 0) return;
					var core = sea.Elevation(anchorNorth + at.y, anchorEast + at.x, time);
					var error = Math.Abs(height - core);
					largest = Math.Max(largest, Math.Abs(core));
					samples++;
					if (vertex) worstVertex[bin] = Math.Max(worstVertex[bin], error);
					else worstBetween[bin] = Math.Max(worstBetween[bin], error);
				}

				for (var t = 0; t < triangles.Length; t += 3)
				{
					var a = vertices[triangles[t]];
					var b = vertices[triangles[t + 1]];
					var c = vertices[triangles[t + 2]];
					var pa = new Vector2(a.x, a.z);
					var pb = new Vector2(b.x, b.z);
					var pc = new Vector2(c.x, c.z);
					var centroid = (pa + pb + pc) / 3f;
					if (centroid.magnitude > bins[bins.Length - 1]) continue;
					if (centroid.magnitude > 150 && (t / 3) % 7 != 0) continue;
					float ha = drawn[triangles[t]], hb = drawn[triangles[t + 1]], hc = drawn[triangles[t + 2]];
					Check(pa, ha, true);
					Check((pa + pb) / 2f, (ha + hb) / 2f, false);
					Check((pb + pc) / 2f, (hb + hc) / 2f, false);
					Check((pa + pc) / 2f, (ha + hc) / 2f, false);
					Check(centroid, (ha + hb + hc) / 3f, false);
				}
			}

			var record = new StringBuilder();
			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0} m/s over {1} km, {2} samples, largest core elevation {3:F2} m (recorded, not asserted)",
				speed, fetch / 1000, samples, largest));
			TestContext.WriteLine("distance from the camera (m), worst at vertices (cm), worst between vertices (cm):");
			for (var i = 0; i < bins.Length; i++)
			{
				TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "  <= {0,3}: {1,6:F2} {2,6:F2}", bins[i], worstVertex[i] * 100, worstBetween[i] * 100));
				record.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3:F2}\t{4:F2}", speed, fetch, bins[i], worstVertex[i] * 100, worstBetween[i] * 100));
				Assert.That(double.IsNaN(worstVertex[i]) || double.IsNaN(worstBetween[i]), Is.False);
			}

			Assert.That(largest, Is.GreaterThan(0.1), "the sea is not trivially flat");
			var directory = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..")), "artifacts", "unity");
			Directory.CreateDirectory(directory);
			var path = Path.Combine(directory, "sea-far-field-error.tsv");
			lock (typeof(SeaDrawnParityTests))
			{
				var lines = File.Exists(path) ? new List<string>(File.ReadAllLines(path)) : new List<string>();
				if (lines.Count == 0) lines.Add("wind m/s\tfetch m\tdistance band to m\tworst at vertices cm\tworst between vertices cm");
				var key = string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t", speed, fetch);
				lines.RemoveAll(line => line.StartsWith(key, StringComparison.Ordinal));
				lines.AddRange(record.ToString().TrimEnd().Split('\n'));
				File.WriteAllLines(path, lines);
			}

			Assert.That(File.ReadAllText(path), Does.Contain(string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t400\t", speed, fetch)));
		}

		private static IEnumerable<Vector2> Waterline(Vector2 centre, Vector2 forward, Vector2 starboard, float length, float beam, float step)
		{
			for (var s = -length / 2; s <= length / 2; s += step)
			{
				yield return centre + forward * s + starboard * (beam / 2);
				yield return centre + forward * s - starboard * (beam / 2);
			}

			for (var s = -beam / 2; s <= beam / 2; s += step)
			{
				yield return centre + forward * (length / 2) + starboard * s;
				yield return centre - forward * (length / 2) + starboard * s;
			}
		}
	}
}
