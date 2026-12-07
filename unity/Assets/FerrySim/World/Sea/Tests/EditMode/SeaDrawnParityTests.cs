using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The drawn sea on the production path against the core's <c>ISeaSurface.Elevation</c>: the real clipmap mesh
	/// (<see cref="SeaClipmapLayout.Build"/>), the vertex shader's level-of-detail filter on (its real spacing rule and
	/// band), the real fade constants, and linear interpolation inside every triangle, so the surface is judged where it
	/// is drawn: at vertices, at edge midpoints and at triangle centroids. Failure modes: a filter that removes waves the
	/// core still has inside the near field (13.5 cm at 128 m and 23.5 cm at 320 m in review at 10 m/s, 10 km fetch);
	/// a mesh too coarse for the shortest waves, so the surface between vertices cuts through the crests; and the own
	/// ship's waterline sitting off the drawn water in the wheelhouse or chase view. The 2 cm rule is held out to
	/// <see cref="SeaClipmapLayout.ParityRadius"/> from the camera (the clipmap's centre); beyond it the filter is
	/// anti-aliasing, and the errors there are logged.
	/// </summary>
	public class SeaDrawnParityTests
	{
		private const double Tolerance = 0.02;
		private static readonly Vector4 Identity = new Vector4(1, 0, 0, 1);

		private static Vector3[] _vertices;
		private static int[] _triangles;

		private static void Mesh(out Vector3[] vertices, out int[] triangles)
		{
			if (_vertices == null)
			{
				SeaClipmapLayout.Build(out _vertices, out _triangles);
			}

			vertices = _vertices;
			triangles = _triangles;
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

		/// <summary>What the vertex shader draws at each mesh vertex, filter on, as the shader does it (mirror).</summary>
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

		[Test]
		public void ReviewTrigger_TenMetresPerSecond_DrawnVertexAt128m_IsWithinTwoCentimetresOfTheCore()
		{
			// The review's probe: anchor (0, 0), wind 10 m/s toward north, 10 km uniform fetch, no exposure, 30 m deep,
			// time 12 s; the core is -0.2164770 m at the vertex 128 m north, the filtered drawing was -0.0813735 m.
			var sea = Sea(10, 10000);
			var state = Pack(sea, 0, 0, 12);
			foreach (var north in new[] { 128f, 320f })
			{
				var core = sea.Elevation(north, 0, 12);
				var drawn = SeaSurfaceEvaluator.Elevation(state, Identity, 0f, north, filtered: true);
				TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "vertex {0} m north: core {1:F7} m, drawn {2:F7} m, difference {3:F2} cm", north, core, drawn, (drawn - core) * 100));
				if (north <= SeaClipmapLayout.ParityRadius)
				{
					Assert.That(drawn, Is.EqualTo(core).Within(Tolerance), $"{north} m north is inside the parity radius");
				}
			}
		}

		[TestCase(5.0, 15000.0)]
		[TestCase(8.0, 15000.0)]
		[TestCase(12.0, 15000.0)]
		[TestCase(16.0, 15000.0)]
		[TestCase(12.0, 2000.0)]
		public void DrawnSurface_FilterOn_IsWithinTwoCentimetresOfTheCore_AtVerticesAndBetweenThem_OutToTheParityRadius(double speed, double fetch)
		{
			// Far from the world origin, like the Lower Bay, so float phases are exercised too.
			const double anchorNorth = -17336, anchorEast = 9104;
			var radius = SeaClipmapLayout.ParityRadius;
			Mesh(out var vertices, out var triangles);
			var sea = Sea(speed, fetch);
			var bins = new[] { 25.0, 50, 75, 100, 125, 150, 200, 250, 300, 350, 400 };
			var worstVertex = new double[bins.Length];
			var worstBetween = new double[bins.Length];
			var samples = 0;
			var largest = 0.0;
			var worstInside = 0.0;
			string worstAt = null;

			// Inside the radius every triangle near a set of probe points is checked in full; elsewhere every 13th.
			var probes = new List<Vector2>();
			foreach (var bearing in new[] { 0.0, 0.7, 1.9, 3.1, 4.4 })
			foreach (var distance in new[] { 0.0, 20, 45, 70, 95, 120, 140, radius - 6 })
				probes.Add(new Vector2((float)(distance * Math.Sin(bearing)), (float)(distance * Math.Cos(bearing))));

			foreach (var time in new[] { 12.0, 3456.7 })
			{
				var state = Pack(sea, anchorNorth, anchorEast, time);
				var drawn = Drawn(state, vertices, Math.Max(radius, bins[bins.Length - 1]));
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
					if (distance <= radius && error > worstInside)
					{
						worstInside = error;
						worstAt = string.Format(CultureInfo.InvariantCulture, "{0} ({1:F2}, {2:F2}) m at {3} s", vertex ? "vertex" : "between vertices", at.x, at.y, time);
					}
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
					var near = centroid.magnitude <= radius && probes.Any(p => (p - centroid).sqrMagnitude < 100f);
					if (!near && (t / 3) % 13 != 0) continue;
					float ha = drawn[triangles[t]], hb = drawn[triangles[t + 1]], hc = drawn[triangles[t + 2]];
					Check(pa, ha, true);
					Check((pa + pb) / 2f, (ha + hb) / 2f, false);
					Check((pb + pc) / 2f, (hb + hc) / 2f, false);
					Check((pa + pc) / 2f, (ha + hc) / 2f, false);
					Check(centroid, (ha + hb + hc) / 3f, false);
				}
			}

			TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0} m/s over {1} km, {2} samples, largest core elevation {3:F2} m; worst within {4} m: {5:F2} cm ({6})",
				speed, fetch / 1000, samples, largest, radius, worstInside * 100, worstAt));
			TestContext.WriteLine("distance bin (m), worst at vertices (cm), worst between vertices (cm):");
			for (var i = 0; i < bins.Length; i++)
				TestContext.WriteLine(string.Format(CultureInfo.InvariantCulture, "  <= {0,3}: {1,6:F2} {2,6:F2}", bins[i], worstVertex[i] * 100, worstBetween[i] * 100));
			Assert.That(largest, Is.GreaterThan(0.1), "the sea is not trivially flat");
			Assert.That(worstInside, Is.LessThan(Tolerance), $"drawn surface within 2 cm of the core out to {radius} m");
		}

		[Test]
		public void OwnShipWaterline_DrawnWaterAtTheHull_IsWithinTwoCentimetresOfTheCore_AtEveryWindSpeed()
		{
			// The hull heaves on the core's surface; the drawn water around it must agree. The clipmap is centred on the
			// camera snapped to 8 m, so the hull sits up to 4 m off in each axis from where the camera is: under the
			// wheelhouse camera, and 75 m ahead of the chase camera (ChaseCamera's distance). A k-class waterline,
			// 28.1 m by 8.5 m, sampled every metre around it, at eight headings.
			Mesh(out var vertices, out var triangles);
			var locator = new TriangleLocator(vertices, triangles, 100);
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
					var drawn = Drawn(state, vertices, 100);
					foreach (var (view, ahead) in new[] { ("wheelhouse", 0.0), ("chase", 75.0) })
					foreach (var snap in new[] { new Vector2(0, 0), new Vector2(3.9f, -3.9f), new Vector2(-3.9f, 2.5f) })
					for (var h = 0; h < 8; h++)
					{
						var heading = h * Math.PI / 4;
						var forward = new Vector2((float)Math.Sin(heading), (float)Math.Cos(heading));
						var starboard = new Vector2(forward.y, -forward.x);
						var centre = snap + forward * (float)ahead;
						foreach (var point in Waterline(centre, forward, starboard, 28.1f, 8.5f))
						{
							var height = locator.Interpolate(point, drawn);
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

		private static IEnumerable<Vector2> Waterline(Vector2 centre, Vector2 forward, Vector2 starboard, float length, float beam)
		{
			for (var s = -length / 2; s <= length / 2; s += 1f)
			{
				yield return centre + forward * s + starboard * (beam / 2);
				yield return centre + forward * s - starboard * (beam / 2);
			}

			for (var s = -beam / 2; s <= beam / 2; s += 1f)
			{
				yield return centre + forward * (length / 2) + starboard * s;
				yield return centre - forward * (length / 2) + starboard * s;
			}
		}

		/// <summary>Finds the mesh triangle under a point and interpolates linearly inside it, as the rasterizer does.</summary>
		private sealed class TriangleLocator
		{
			private const float Cell = 2f;
			private readonly Vector3[] _vertices;
			private readonly int[] _triangles;
			private readonly Dictionary<(int, int), List<int>> _cells = new Dictionary<(int, int), List<int>>();

			public TriangleLocator(Vector3[] vertices, int[] triangles, float radius)
			{
				_vertices = vertices;
				_triangles = triangles;
				for (var t = 0; t < triangles.Length; t += 3)
				{
					var a = vertices[triangles[t]];
					var b = vertices[triangles[t + 1]];
					var c = vertices[triangles[t + 2]];
					var minX = Mathf.Min(a.x, Mathf.Min(b.x, c.x));
					var maxX = Mathf.Max(a.x, Mathf.Max(b.x, c.x));
					var minZ = Mathf.Min(a.z, Mathf.Min(b.z, c.z));
					var maxZ = Mathf.Max(a.z, Mathf.Max(b.z, c.z));
					if (Mathf.Max(Mathf.Abs(minX), Mathf.Abs(maxX), Mathf.Abs(minZ), Mathf.Abs(maxZ)) > radius + 16) continue;
					for (var x = Mathf.FloorToInt(minX / Cell); x <= Mathf.FloorToInt(maxX / Cell); x++)
					for (var z = Mathf.FloorToInt(minZ / Cell); z <= Mathf.FloorToInt(maxZ / Cell); z++)
					{
						if (!_cells.TryGetValue((x, z), out var list)) _cells[(x, z)] = list = new List<int>();
						list.Add(t);
					}
				}
			}

			public double Interpolate(Vector2 p, float[] heights)
			{
				if (_cells.TryGetValue((Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell)), out var list))
				{
					foreach (var t in list)
					{
						var a = _vertices[_triangles[t]];
						var b = _vertices[_triangles[t + 1]];
						var c = _vertices[_triangles[t + 2]];
						double x1 = a.x, y1 = a.z, x2 = b.x, y2 = b.z, x3 = c.x, y3 = c.z;
						var det = (y2 - y3) * (x1 - x3) + (x3 - x2) * (y1 - y3);
						var l1 = ((y2 - y3) * (p.x - x3) + (x3 - x2) * (p.y - y3)) / det;
						var l2 = ((y3 - y1) * (p.x - x3) + (x1 - x3) * (p.y - y3)) / det;
						var l3 = 1 - l1 - l2;
						if (l1 >= -1e-6 && l2 >= -1e-6 && l3 >= -1e-6)
						{
							return l1 * heights[_triangles[t]] + l2 * heights[_triangles[t + 1]] + l3 * heights[_triangles[t + 2]];
						}
					}
				}

				throw new InvalidOperationException($"No clipmap triangle under ({p.x}, {p.y}).");
			}
		}
	}
}
