using System;
using System.Collections.Generic;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.HarborWater;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// Failure modes: vertices that swim as the camera moves, a snap that moves the mesh by other than one whole step,
	/// cracks or T-junctions between rings, counter-clockwise triangles (culled from above), a vertex budget far from the
	/// 40k plan, and object-space coordinates that drift from world north/east across a snap far from the world origin.
	/// </summary>
	public class SeaClipmapLayoutTests
	{
		private static Vector3[] _vertices;
		private static int[] _triangles;

		private static void Layout(out Vector3[] vertices, out int[] triangles)
		{
			if (_vertices == null)
			{
				SeaClipmapLayout.Build(out _vertices, out _triangles);
			}

			vertices = _vertices;
			triangles = _triangles;
		}

		[Test]
		public void Rings_HaveThePlannedSpacingAndVertexCounts()
		{
			Assert.That(SeaClipmapLayout.RingSpacing, Is.EqualTo(new[] { 1, 2, 4, 8 }));
			Assert.That(SeaClipmapLayout.RingOuterHalf, Is.EqualTo(new[] { 32, 96, 224, 576 }));
			Assert.That(SeaClipmapLayout.RingVertexCount(0), Is.EqualTo(65 * 65));
			Assert.That(SeaClipmapLayout.RingVertexCount(1), Is.EqualTo(97 * 97 - 33 * 33));
			Assert.That(SeaClipmapLayout.RingVertexCount(2), Is.EqualTo(113 * 113 - 49 * 49));
			Assert.That(SeaClipmapLayout.RingVertexCount(3), Is.EqualTo(145 * 145 - 57 * 57));
			Assert.That(SeaClipmapLayout.VertexCount, Is.EqualTo(40689));
			foreach (var half in SeaClipmapLayout.RingOuterHalf)
			{
				Assert.That(half % SeaClipmapLayout.SnapSpacing, Is.Zero, "ring edges sit on the snap lattice");
			}

			Layout(out var vertices, out _);
			Assert.That(vertices.Length, Is.EqualTo(SeaClipmapLayout.VertexCount));
			var seen = new HashSet<(int, int)>();
			foreach (var v in vertices)
			{
				var x = Mathf.RoundToInt(v.x);
				var z = Mathf.RoundToInt(v.z);
				Assert.That(v.x, Is.EqualTo(x));
				Assert.That(v.z, Is.EqualTo(z));
				Assert.That(seen.Add((x, z)), Is.True, $"duplicate vertex at ({x}, {z})");
				var ring = SeaClipmapLayout.RingAt(Math.Max(Math.Abs(x), Math.Abs(z)));
				Assert.That(x % SeaClipmapLayout.RingSpacing[ring], Is.Zero, "every vertex is on its ring's lattice");
				Assert.That(z % SeaClipmapLayout.RingSpacing[ring], Is.Zero);
				Assert.That(v.y, Is.EqualTo(-(float)SeaClipmapLayout.CurvatureDrop(x, z)).Within(1e-6f));
			}
		}

		[Test]
		public void Triangles_WindClockwiseFromAbove_AndCoverTheSquareWithoutCracks()
		{
			Layout(out var vertices, out var triangles);
			Assert.That(triangles.Length % 3, Is.Zero);
			var edges = new Dictionary<(int, int), int>();
			var area = 0.0;
			for (var t = 0; t < triangles.Length; t += 3)
			{
				var a = vertices[triangles[t]];
				var b = vertices[triangles[t + 1]];
				var c = vertices[triangles[t + 2]];

				// x east, z north: clockwise seen from above has a negative signed area.
				var signed = 0.5 * ((b.x - a.x) * (c.z - a.z) - (b.z - a.z) * (c.x - a.x));
				Assert.That(signed, Is.LessThan(0.0), $"triangle {t / 3} is not clockwise from above");
				area -= signed;
				for (var e = 0; e < 3; e++)
				{
					var i = triangles[t + e];
					var j = triangles[t + (e + 1) % 3];
					var key = (Math.Min(i, j), Math.Max(i, j));
					edges[key] = edges.TryGetValue(key, out var n) ? n + 1 : 1;
				}
			}

			var side = 2 * SeaClipmapLayout.HalfSize;
			Assert.That(area, Is.EqualTo(side * side).Within(1e-3), "the triangles tile the square exactly once");
			foreach (var pair in edges)
			{
				var a = vertices[pair.Key.Item1];
				var b = vertices[pair.Key.Item2];
				var onBoundary = (Math.Abs(a.x) == SeaClipmapLayout.HalfSize && a.x == b.x) || (Math.Abs(a.z) == SeaClipmapLayout.HalfSize && a.z == b.z);
				Assert.That(pair.Value, Is.EqualTo(onBoundary ? 1 : 2), $"edge {a} - {b}: a crack or T-junction leaves an edge unshared");
			}
		}

		[Test]
		public void Snap_StaysPutWithinACell_AndMovesByExactlyOneCellAcrossABoundary()
		{
			const double step = SeaClipmapLayout.SnapSpacing;
			var start = -17336.0 + 1.3;
			var centre = SeaClipmapLayout.Snap(start);
			Assert.That(Math.Abs(start - centre), Is.LessThanOrEqualTo(step / 2));
			Assert.That(centre / step, Is.EqualTo(Math.Round(centre / step)), "the centre is on the world lattice");
			for (var d = -2.5; d <= 2.5; d += 0.25)
			{
				Assert.That(SeaClipmapLayout.Snap(start + d), Is.EqualTo(centre), "moving less than a cell inside it does not move the mesh");
			}

			var boundary = centre + step / 2;
			Assert.That(SeaClipmapLayout.Snap(boundary - 1e-6), Is.EqualTo(centre));
			Assert.That(SeaClipmapLayout.Snap(boundary + 1e-6), Is.EqualTo(centre + step), "crossing the boundary shifts by exactly one cell");
			Assert.That(SeaClipmapLayout.Snap(centre - step / 2 - 1e-6), Is.EqualTo(centre - step));
		}

		[Test]
		public void ObjectSpace_IsWorldNorthEast_ContinuouslyAcrossASnap_FarFromTheOrigin()
		{
			// About 20 km from the world origin the local meridian is turned by several milliradians from world north:
			// over 576 m that would be metres if the frame were not aligned with the world grid.
			const double height = -31.8;
			var north = SeaClipmapLayout.Snap(-17336);
			var east = SeaClipmapLayout.Snap(9104);
			SeaClipmap.ComputeFrame(north, east, height, out var anchorA, out var frameA, out var inverseA);
			SeaClipmap.ComputeFrame(north, east + SeaClipmapLayout.SnapSpacing, height, out var anchorB, out var frameB, out _);
			Assert.That(frameA.EastPerX, Is.EqualTo(1).Within(1e-4));
			Assert.That(frameA.NorthPerZ, Is.EqualTo(1).Within(1e-4));
			Assert.That(Math.Abs(frameA.EastPerZ) + Math.Abs(frameA.NorthPerX), Is.LessThan(1e-5), "the axes follow world east and north");

			Layout(out var vertices, out _);
			var worstWorld = 0.0;
			var worstLattice = 0.0;
			var worstSnap = 0.0;
			for (var i = 0; i < vertices.Length; i += 37)
			{
				var v = vertices[i];

				// Where the vertex is, exactly: its ECEF position at the still-water height.
				var ecef = anchorA.ToEcef(new Vector3(v.x, v.y + (float)height, v.z));
				var exact = ExactNorthEast(ecef);
				frameA.ToWorld(v.x, v.z, out var e, out var n);
				worstWorld = Math.Max(worstWorld, Distance(e - exact.East, n - exact.North));

				// It lies on its ring's world lattice.
				var spacing = SeaClipmapLayout.RingSpacing[SeaClipmapLayout.RingAt(Math.Max(Math.Abs(v.x), Math.Abs(v.z)))];
				worstLattice = Math.Max(worstLattice, Distance(e - Math.Round(e / spacing) * spacing, n - Math.Round(n / spacing) * spacing));

				// After snapping one cell east, the vertex one cell to the west in the new mesh is the same point.
				if (v.x - SeaClipmapLayout.SnapSpacing >= -SeaClipmapLayout.HalfSize)
				{
					var moved = anchorB.ToEcef(new Vector3(v.x - (float)SeaClipmapLayout.SnapSpacing, v.y + (float)height, v.z));
					worstSnap = Math.Max(worstSnap, math.distance(moved, ecef));
					frameB.ToWorld(v.x - SeaClipmapLayout.SnapSpacing, v.z, out var e2, out var n2);
					worstSnap = Math.Max(worstSnap, Distance(e2 - e, n2 - n));
				}
			}

			Debug.Log($"Clipmap frame far from origin: object-to-world {worstWorld * 1000:F2} mm, off-lattice {worstLattice * 1000:F2} mm, across a snap {worstSnap * 1000:F2} mm");
			Assert.That(worstWorld, Is.LessThan(0.005), "object x/z map to the exact world north/east");
			Assert.That(worstLattice, Is.LessThan(0.005), "vertices sit on the world lattice, so they do not swim");
			Assert.That(worstSnap, Is.LessThan(0.002), "a snap moves vertices onto points the mesh already had");

			// The inverse the patches use to clip maps world offsets back to object x/z.
			var x = inverseA.x * 300.0 + inverseA.y * -200.0;
			var z = inverseA.z * 300.0 + inverseA.w * -200.0;
			frameA.ToWorld(x, z, out var backEast, out var backNorth);
			Assert.That(backEast - east, Is.EqualTo(300.0).Within(1e-3));
			Assert.That(backNorth - north, Is.EqualTo(-200.0).Within(1e-3));
		}

		[Test]
		public void AlignedFrame_AsCesiumMatrix_IsOrthonormalWithUpAlongTheEllipsoidNormal()
		{
			var frame = WaterFrame.AlignedAtNorthEast(-17336, 9104);
			var plain = WaterFrame.AtNorthEast(-17336, 9104);
			var m = frame.LocalToEcef;
			Assert.That(math.length(m.c0.xyz), Is.EqualTo(1).Within(1e-12));
			Assert.That(math.length(m.c2.xyz), Is.EqualTo(1).Within(1e-12));
			Assert.That(math.dot(m.c0.xyz, m.c2.xyz), Is.EqualTo(0).Within(1e-12));
			Assert.That(math.distance(m.c1.xyz, plain.Up), Is.LessThan(1e-12));
			Assert.That(math.distance(m.c3.xyz, plain.OriginEcef), Is.LessThan(1e-6));
			Assert.That(math.distance(math.cross(m.c1.xyz, m.c0.xyz), m.c2.xyz), Is.LessThan(1e-12), "north = up x east, as in the unrotated frame");
			var turn = Math.Atan2(math.dot(frame.East, plain.North), math.dot(frame.East, plain.East));
			Debug.Log($"World grid east is turned {turn * 1000:F2} mrad from local east here");
			Assert.That(Math.Abs(turn), Is.GreaterThan(1e-3), "far from the origin the alignment matters");
		}

		private static (double North, double East) ExactNorthEast(double3 ecef)
		{
			var llh = CesiumForUnity.CesiumWgs84Ellipsoid.EarthCenteredEarthFixedToLongitudeLatitudeHeight(ecef);
			var local = LocalTangentPlane.World.ToLocal(new GeodeticPosition(llh.y, llh.x));
			return (local.North, local.East);
		}

		private static double Distance(double a, double b) => Math.Sqrt(a * a + b * b);
	}
}
