using System;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The own-ship patch's layout and its mirror of the clipmap (<see cref="SeaShipPatch"/>,
	/// <see cref="SeaSurfaceEvaluator"/>). Failure modes: a grid that swims (vertices off the clipmap's half-metre
	/// lattice, so its triangles do not nest in the clipmap's and the hand-off is not exact), an exact region too small
	/// for a hull plus 5 m at some heading, a mesh too small for the region it must compute, a wrong winding, and a
	/// clipmap mirror that picks a different triangle than the real mesh (a step at the seam).
	/// </summary>
	public class SeaShipPatchTests
	{
		[Test]
		public void Layout_IsAHalfMetreGrid_WoundLikeTheClipmap()
		{
			SeaShipPatch.Build(out var vertices, out var triangles);
			Assert.That(vertices.Length, Is.EqualTo(SeaShipPatch.Side * SeaShipPatch.Side));
			Assert.That(vertices.Length, Is.EqualTo(SeaShipPatch.VertexCount));
			Assert.That(triangles.Length, Is.EqualTo(6 * (SeaShipPatch.Side - 1) * (SeaShipPatch.Side - 1)));
			for (var j = 0; j < SeaShipPatch.Side; j++)
			for (var i = 0; i < SeaShipPatch.Side; i++)
			{
				var expected = new Vector3(-SeaShipPatch.HalfSize + i * SeaShipPatch.Spacing, 0f, -SeaShipPatch.HalfSize + j * SeaShipPatch.Spacing);
				Assert.That(vertices[j * SeaShipPatch.Side + i], Is.EqualTo(expected), "rows south to north, west to east in each");
			}

			foreach (var v in vertices)
			{
				Assert.That(v.y, Is.Zero, "the shader adds curvature, still water and waves");
				Assert.That(Mathf.Max(Mathf.Abs(v.x), Mathf.Abs(v.z)), Is.LessThanOrEqualTo(SeaShipPatch.HalfSize));
				Assert.That(v.x / SeaShipPatch.Spacing, Is.EqualTo(Mathf.Round(v.x / SeaShipPatch.Spacing)).Within(1e-4f));
				Assert.That(v.z / SeaShipPatch.Spacing, Is.EqualTo(Mathf.Round(v.z / SeaShipPatch.Spacing)).Within(1e-4f));
			}

			// Same winding as the clipmap (clockwise seen from above), and the same diagonal (south-west to north-east).
			SeaClipmapLayout.Build(out var clipVertices, out var clipTriangles);
			var clipSign = Math.Sign(SignedArea(clipVertices, clipTriangles, 0));
			Assert.That(clipSign, Is.Not.Zero);
			for (var t = 0; t < triangles.Length; t += 3)
			{
				Assert.That(Math.Sign(SignedArea(vertices, triangles, t)), Is.EqualTo(clipSign), $"triangle {t / 3}");
				for (var k = 0; k < 3; k++)
				{
					var a = vertices[triangles[t + k]];
					var b = vertices[triangles[t + (k + 1) % 3]];
					var dx = b.x - a.x;
					var dz = b.z - a.z;
					Assert.That(dx == 0f || dz == 0f || Mathf.Approximately(dx, dz), Is.True, "edges along the axes or south-west to north-east");
				}
			}
		}

		[Test]
		public void Centre_SnapsToTheHalfMetreLattice_WithinAQuarterMetreOfTheShip()
		{
			var random = new System.Random(7);
			for (var i = 0; i < 2000; i++)
			{
				var ship = new Vector2((float)(random.NextDouble() * 700 - 350), (float)(random.NextDouble() * 700 - 350));
				var centre = SeaShipPatch.Centre(ship);
				Assert.That(centre.x / SeaShipPatch.Spacing, Is.EqualTo(Mathf.Round(centre.x / SeaShipPatch.Spacing)).Within(1e-4f));
				Assert.That(centre.y / SeaShipPatch.Spacing, Is.EqualTo(Mathf.Round(centre.y / SeaShipPatch.Spacing)).Within(1e-4f));
				Assert.That(Mathf.Abs(centre.x - ship.x), Is.LessThanOrEqualTo(SeaShipPatch.Spacing / 2 + 1e-4f));
				Assert.That(Mathf.Abs(centre.y - ship.y), Is.LessThanOrEqualTo(SeaShipPatch.Spacing / 2 + 1e-4f));
			}

			// The patch only draws where the clipmap has full waves (inside the fade start).
			Assert.That(SeaShipPatch.Fits(new Vector2(0, 0)), Is.True);
			Assert.That(SeaShipPatch.Fits(new Vector2(0, (float)SeaClipmapLayout.FadeStart - SeaShipPatch.HalfSize)), Is.True);
			Assert.That(SeaShipPatch.Fits(new Vector2(0, (float)SeaClipmapLayout.FadeStart - SeaShipPatch.HalfSize + 0.5f)), Is.False);
			Assert.That(SeaShipPatch.Fits(new Vector2(-380, 0)), Is.False);
		}

		[TestCase("k-class", 28.1, 8.5)]
		[TestCase("t-class", 26.0, 8.0)]
		public void ExactRegion_HoldsTheWaterlinePlusFiveMetres_AtAnyHeading(string vessel, double length, double beam)
		{
			// The pose is the hull's reference point, midships on the centreline (VesselState), so the waterline's farthest
			// point from it is a corner, whatever the heading; 5 m beyond every waterline point stays within this distance.
			// Waterline sizes from vessels/k-class.json and vessels/t-class.json.
			var reach = Math.Sqrt(length * length / 4 + beam * beam / 4) + 5.0;
			TestContext.WriteLine($"{vessel}: waterline plus 5 m reaches {reach:F2} m from the pose; exact radius {SeaShipPatch.ExactRadius} m");
			Assert.That(reach, Is.LessThanOrEqualTo(SeaShipPatch.ExactRadius));
			for (var h = 0; h < 360; h += 5)
			{
				var heading = h * Math.PI / 180;
				var forward = new Vector2((float)Math.Sin(heading), (float)Math.Cos(heading));
				var starboard = new Vector2(forward.y, -forward.x);
				foreach (var sx in new[] { -1, 1 })
				foreach (var sy in new[] { -1, 1 })
				{
					var corner = forward * (float)(sx * length / 2) + starboard * (float)(sy * beam / 2);
					Assert.That(corner.magnitude + 5f, Is.LessThanOrEqualTo(SeaShipPatch.ExactRadius + 1e-4f), $"heading {h}");
				}
			}

			Assert.That(SeaShipPatch.Filter(SeaShipPatch.ExactRadius), Is.Zero, "full height inside the exact region");
			Assert.That(SeaShipPatch.Blend(SeaShipPatch.ExactRadius), Is.Zero, "full height inside the exact region");
			Assert.That(SeaShipPatch.Filter(SeaShipPatch.FilterRadius), Is.EqualTo(1f), "the clipmap's filter before the blend into its surface");
			Assert.That(SeaShipPatch.Blend(SeaShipPatch.FilterRadius), Is.Zero);
			Assert.That(SeaShipPatch.Blend(SeaShipPatch.SeamRadius - SeaShipPatch.Spacing * Mathf.Sqrt(2f)), Is.EqualTo(1f),
				"every vertex of a triangle the seam crosses is on the clipmap's own surface");

			// Every triangle with a fragment inside the seam has its vertices computed, and the mesh holds them all for any
			// ship position within the snap of the centre.
			Assert.That(SeaShipPatch.SkipRadius, Is.GreaterThanOrEqualTo(SeaShipPatch.SeamRadius + SeaShipPatch.Spacing * Mathf.Sqrt(2f)));
			Assert.That(SeaShipPatch.SkipRadius + SeaShipPatch.Spacing / 2, Is.LessThanOrEqualTo(SeaShipPatch.HalfSize));
		}

		[Test]
		public void ClipmapMirror_PicksTheRealClipmapTriangle_EverywhereThePatchCanBe()
		{
			// A smooth test function on the real mesh's vertices, interpolated in its triangles, against the mirror's
			// triangle and weights. Points cover every ring and the fan cells along each ring boundary.
			SeaClipmapLayout.Build(out var vertices, out var triangles);
			var locator = new ClipmapTriangleLocator(vertices, triangles, (float)SeaClipmapLayout.FadeStart);
			var values = new float[vertices.Length];
			for (var i = 0; i < vertices.Length; i++)
			{
				values[i] = Probe(new Vector2(vertices[i].x, vertices[i].z));
			}

			var random = new System.Random(11);
			var worst = 0.0;
			var checkedPoints = 0;
			void Check(Vector2 p)
			{
				SeaSurfaceEvaluator.ClipmapTriangle(p, out var a, out var b, out var c, out var weights);
				Assert.That(weights.x + weights.y + weights.z, Is.EqualTo(1f).Within(1e-4f));
				Assert.That(Mathf.Min(weights.x, Mathf.Min(weights.y, weights.z)), Is.GreaterThanOrEqualTo(-1e-4f), $"({p.x}, {p.y}) lies in the mirror's triangle");
				var mirrored = weights.x * Probe(a) + weights.y * Probe(b) + weights.z * Probe(c);
				var real = locator.Interpolate(p, values);
				worst = Math.Max(worst, Math.Abs(mirrored - real));
				checkedPoints++;
			}

			for (var i = 0; i < 40000; i++)
			{
				Check(new Vector2((float)(random.NextDouble() * 800 - 400), (float)(random.NextDouble() * 800 - 400)));
			}

			foreach (var edge in new[] { 32f, 96f, 224f })
			{
				for (var s = -edge; s <= edge; s += 0.37f)
				{
					foreach (var offset in new[] { -0.3f, -0.01f, 0f, 0.01f, 0.3f, 1.1f })
					{
						Check(new Vector2(edge + offset, s));
						Check(new Vector2(-edge - offset, s));
						Check(new Vector2(s, edge + offset));
						Check(new Vector2(s, -edge - offset));
					}
				}
			}

			TestContext.WriteLine($"Mirror against the real clipmap triangles: worst {worst:E2} over {checkedPoints} points");
			Assert.That(worst, Is.LessThan(1e-4));
		}

		[Test]
		public void DrawnMesh_IsTheGridWithinReachOfTheSeam_GroupedByWhatEachVertexComputes()
		{
			// The drawn mesh is the grid's own triangles (so the parity tests, which interpolate in Build's grid, judge what
			// is drawn), without the corners no ship position within the centre's snap can need, and ordered so the GPU
			// shades vertices that take the same path together: a group of vertices costs as much as its dearest one, and
			// the blend ring evaluates the clipmap three more times.
			SeaShipPatch.Build(out var grid, out var gridTriangles);
			SeaShipPatch.BuildDrawn(out var vertices, out var triangles);
			var gridSet = new System.Collections.Generic.HashSet<(Vector3, Vector3, Vector3)>();
			for (var t = 0; t < gridTriangles.Length; t += 3)
			{
				gridSet.Add((grid[gridTriangles[t]], grid[gridTriangles[t + 1]], grid[gridTriangles[t + 2]]));
			}

			var drawnSet = new System.Collections.Generic.HashSet<(Vector3, Vector3, Vector3)>();
			for (var t = 0; t < triangles.Length; t += 3)
			{
				var key = (vertices[triangles[t]], vertices[triangles[t + 1]], vertices[triangles[t + 2]]);
				Assert.That(gridSet.Contains(key), Is.True, $"drawn triangle {t / 3} is a grid triangle, wound the same");
				Assert.That(drawnSet.Add(key), Is.True, $"drawn triangle {t / 3} appears once");
			}

			// Every point within the seam of any ship the centre can snap to lies in a drawn triangle.
			var random = new System.Random(5);
			for (var i = 0; i < 40000; i++)
			{
				var ship = new Vector2((float)(random.NextDouble() - 0.5) * SeaShipPatch.Spacing, (float)(random.NextDouble() - 0.5) * SeaShipPatch.Spacing);
				var angle = random.NextDouble() * 2 * Math.PI;
				var radius = SeaShipPatch.SeamRadius * Math.Sqrt(random.NextDouble());
				if (i % 4 == 0) radius = SeaShipPatch.SeamRadius - 1e-3;
				var p = ship + new Vector2((float)(radius * Math.Cos(angle)), (float)(radius * Math.Sin(angle)));
				Assert.That(drawnSet.Contains(GridTriangle(p)), Is.True, $"({p.x:F3}, {p.y:F3}), ship ({ship.x:F3}, {ship.y:F3})");
			}

			// Every vertex is used, in order of first use.
			var next = 0;
			foreach (var index in triangles)
			{
				Assert.That(index, Is.LessThanOrEqualTo(next));
				if (index == next) next++;
			}

			Assert.That(next, Is.EqualTo(vertices.Length));
			Assert.That(vertices.Length, Is.LessThan(0.85 * SeaShipPatch.VertexCount), "the corners are not drawn");

			// Vertices that may blend into the clipmap's surface come after those that never do, bar a few.
			var reach = SeaShipPatch.Spacing * Mathf.Sqrt(2f) / 2;
			var firstBlending = Array.FindIndex(vertices, v => new Vector2(v.x, v.z).magnitude + reach > SeaShipPatch.FilterRadius);
			Assert.That(firstBlending, Is.GreaterThan(0));
			var plainAfter = 0;
			for (var i = firstBlending; i < vertices.Length; i++)
			{
				if (new Vector2(vertices[i].x, vertices[i].z).magnitude + reach <= SeaShipPatch.FilterRadius) plainAfter++;
			}

			TestContext.WriteLine($"Drawn mesh: {vertices.Length} of {SeaShipPatch.VertexCount} vertices, {triangles.Length / 3} triangles; " +
				$"{vertices.Length - firstBlending} may blend, {plainAfter} plain vertices among them");
			Assert.That(plainAfter, Is.LessThan(0.05 * vertices.Length));
		}

		/// <summary>The grid triangle (as Build winds it) under a point offset from the centre, by Interpolate's rule.</summary>
		private static (Vector3, Vector3, Vector3) GridTriangle(Vector2 offset)
		{
			var gx = (offset.x + SeaShipPatch.HalfSize) / SeaShipPatch.Spacing;
			var gz = (offset.y + SeaShipPatch.HalfSize) / SeaShipPatch.Spacing;
			var i = Math.Min((int)Math.Floor(gx), SeaShipPatch.Side - 2);
			var j = Math.Min((int)Math.Floor(gz), SeaShipPatch.Side - 2);
			Vector3 At(int x, int z) => new Vector3(-SeaShipPatch.HalfSize + x * SeaShipPatch.Spacing, 0f, -SeaShipPatch.HalfSize + z * SeaShipPatch.Spacing);
			return gz - j >= gx - i
				? (At(i, j), At(i, j + 1), At(i + 1, j + 1))
				: (At(i, j), At(i + 1, j + 1), At(i + 1, j));
		}

		[Test]
		public void ShaderSpacingAndShape_MatchTheLayout()
		{
			var hlsl = System.IO.File.ReadAllText(System.IO.Path.Combine(Application.dataPath, "FerrySim/World/Sea/FerrySimSea.hlsl"));
			var match = System.Text.RegularExpressions.Regex.Match(hlsl, @"#define FERRYSIM_SEA_PATCH_SPACING ([0-9.]+)");
			Assert.That(match.Success, Is.True);
			Assert.That(float.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(SeaShipPatch.Spacing));
			Assert.That(SeaShipPatch.Shape, Is.EqualTo(new Vector4(SeaShipPatch.FilterStart, SeaShipPatch.FilterRadius, SeaShipPatch.BlendRadius, SeaShipPatch.SeamRadius)));
			Assert.That(SeaShipPatch.FilterStart, Is.GreaterThanOrEqualTo(SeaShipPatch.ExactRadius + SeaShipPatch.Spacing * Mathf.Sqrt(2f)),
				"every triangle with a point in the exact region has its vertices at full height");
			Assert.That(SeaShipPatch.FilterStart < SeaShipPatch.FilterRadius && SeaShipPatch.FilterRadius < SeaShipPatch.BlendRadius && SeaShipPatch.BlendRadius < SeaShipPatch.SeamRadius, Is.True);
		}

		private static float Probe(Vector2 p) => Mathf.Sin(0.37f * p.x) + Mathf.Cos(0.23f * p.y) + 0.002f * p.x * p.y;

		private static float SignedArea(Vector3[] vertices, int[] triangles, int t)
		{
			var a = vertices[triangles[t]];
			var b = vertices[triangles[t + 1]];
			var c = vertices[triangles[t + 2]];
			return (b.x - a.x) * (c.z - a.z) - (c.x - a.x) * (b.z - a.z);
		}
	}
}
