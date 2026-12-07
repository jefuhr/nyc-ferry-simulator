using System;
using System.Collections.Generic;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The near-field sea mesh: nested square rings around the camera with 1, 2, 4 and 8 m vertex spacing out to
	/// <see cref="HalfSize"/>, built once. Every ring boundary and the half size are multiples of <see cref="SnapSpacing"/>,
	/// and the mesh moves only in whole snap steps, so every vertex always lands on its ring's world lattice and never
	/// swims. Where a ring meets the next coarser one, each coarse cell along the boundary is fanned from the fine
	/// vertex in the middle of its inner edge, so there are no T-junctions or cracks. Triangles wind clockwise seen from
	/// above (x east, z north). The mesh sits on the ellipsoid of its frame: y is the curvature drop below the frame's
	/// tangent plane; the shader adds the still water and the waves.
	/// </summary>
	public static class SeaClipmapLayout
	{
		/// <summary>Snap step of the whole mesh in world north and east, metres: the coarsest ring spacing.</summary>
		public const double SnapSpacing = 8.0;

		/// <summary>Half the side of the square mesh, metres.</summary>
		public const double HalfSize = 576.0;

		/// <summary>Chebyshev distance from the mesh centre where wave amplitude starts to fade, metres.</summary>
		public const double FadeStart = 400.0;

		/// <summary>Chebyshev distance where wave amplitude reaches zero; beyond it the mesh is still water only.</summary>
		public const double FadeEnd = 560.0;

		/// <summary>
		/// Distance from the camera (the mesh centre) out to which the drawn surface keeps within 2 cm of the core's
		/// <c>ISeaSurface.Elevation</c>, at vertices and between them, with the level-of-detail filter on. Beyond it the
		/// mesh cannot resolve the shortest waves and the filter is anti-aliasing.
		/// </summary>
		public const double ParityRadius = 150.0;

		/// <summary>Vertex spacing of each ring, metres, finest first.</summary>
		public static readonly float[] RingSpacing = { 1f, 2f, 4f, 8f };

		/// <summary>Outer half size of each ring, metres.</summary>
		public static readonly float[] RingOuterHalf = { 32f, 96f, 224f, 576f };

		// WGS84 radii of curvature at the harbor's latitude (about 40.6 N): the curvature drop differs from these by
		// well under a millimetre anywhere in the harbor, and the frame's small rotation does not matter at this size.
		private const double MeridianRadius = 6362600.0;
		private const double PrimeVerticalRadius = 6387800.0;

		/// <summary>Snaps a world north or east coordinate to the nearest point of the snap lattice.</summary>
		public static double Snap(double value) => Math.Floor(value / SnapSpacing + 0.5) * SnapSpacing;

		/// <summary>Curvature drop of the ellipsoid below a tangent plane at a local east/north offset, metres (positive down).</summary>
		public static double CurvatureDrop(double east, double north) =>
			east * east / (2.0 * PrimeVerticalRadius) + north * north / (2.0 * MeridianRadius);

		/// <summary>Number of distinct vertices a ring adds (its own lattice points not already in a finer ring).</summary>
		public static int RingVertexCount(int ring) => RingVertexCount(RingSpacing, RingOuterHalf, ring);

		/// <summary>Total vertices of the mesh.</summary>
		public static int VertexCount => VertexCountOf(RingSpacing, RingOuterHalf);

		/// <summary>Distinct vertices a ring of a layout adds.</summary>
		public static int RingVertexCount(float[] spacing, float[] outerHalf, int ring)
		{
			var outer = (int)Math.Round(2 * outerHalf[ring] / spacing[ring]) + 1;
			if (ring == 0)
			{
				return outer * outer;
			}

			var inner = (int)Math.Round(2 * outerHalf[ring - 1] / spacing[ring]) + 1;
			return outer * outer - inner * inner;
		}

		/// <summary>Total vertices of a layout.</summary>
		public static int VertexCountOf(float[] spacing, float[] outerHalf)
		{
			var total = 0;
			for (var ring = 0; ring < spacing.Length; ring++)
			{
				total += RingVertexCount(spacing, outerHalf, ring);
			}

			return total;
		}

		/// <summary>The ring a point at Chebyshev distance <paramref name="chebyshev"/> from the centre belongs to (a boundary belongs to the finer ring).</summary>
		public static int RingAt(double chebyshev)
		{
			for (var ring = 0; ring < RingOuterHalf.Length; ring++)
			{
				if (chebyshev <= RingOuterHalf[ring])
				{
					return ring;
				}
			}

			return RingOuterHalf.Length - 1;
		}

		/// <summary>
		/// The spacing the wave level-of-detail filter assumes at a Chebyshev distance: never finer than the ring's real
		/// spacing there, and continuous, so filtered components fade smoothly instead of stepping at ring edges.
		/// The shader and <see cref="SeaSurfaceEvaluator"/> use the same expression.
		/// </summary>
		public static float FilterSpacing(float chebyshev) => chebyshev <= 32f ? Mathf.Clamp(chebyshev / 16f, 1f, 2f) : Mathf.Min(1f + chebyshev / 32f, 8f);

		/// <summary>Builds the mesh arrays: positions (x east, y curvature drop, z north) and clockwise triangles.</summary>
		public static void Build(out Vector3[] vertices, out int[] triangles) => Build(RingSpacing, RingOuterHalf, out vertices, out triangles);

		/// <summary>
		/// Builds the mesh of a layout: rings of the given spacing out to the given half sizes, metres, finest first. Every
		/// spacing and half size must be a whole multiple of the finest spacing, each spacing twice the one before.
		/// </summary>
		public static void Build(float[] ringSpacing, float[] ringOuterHalf, out Vector3[] vertices, out int[] triangles)
		{
			// Work on the lattice of the finest spacing, in whole units of it, and scale at the end.
			var unit = ringSpacing[0];
			var spacingUnits = new int[ringSpacing.Length];
			var halfUnits = new int[ringSpacing.Length];
			for (var r = 0; r < ringSpacing.Length; r++)
			{
				spacingUnits[r] = (int)Math.Round(ringSpacing[r] / unit);
				halfUnits[r] = (int)Math.Round(ringOuterHalf[r] / unit);
				if (Math.Abs(spacingUnits[r] * unit - ringSpacing[r]) > 1e-6 || Math.Abs(halfUnits[r] * unit - ringOuterHalf[r]) > 1e-6 || halfUnits[r] % spacingUnits[r] != 0 ||
					(r > 0 && (spacingUnits[r] != 2 * spacingUnits[r - 1] || halfUnits[r - 1] % spacingUnits[r] != 0)))
				{
					throw new ArgumentException("Clipmap rings must sit on the finest lattice, each twice as coarse as the one inside it.");
				}
			}

			var half = halfUnits[halfUnits.Length - 1];
			var side = 2 * half + 1;
			var map = new int[side * side];
			for (var i = 0; i < map.Length; i++)
			{
				map[i] = -1;
			}

			var positions = new List<Vector3>(VertexCountOf(ringSpacing, ringOuterHalf));
			for (var ring = 0; ring < spacingUnits.Length; ring++)
			{
				var spacing = spacingUnits[ring];
				var outer = halfUnits[ring];
				var inner = ring == 0 ? -1 : halfUnits[ring - 1];
				for (var z = -outer; z <= outer; z += spacing)
				{
					for (var x = -outer; x <= outer; x += spacing)
					{
						if (Math.Max(Math.Abs(x), Math.Abs(z)) <= inner)
						{
							continue;
						}

						map[(z + half) * side + x + half] = positions.Count;
						positions.Add(new Vector3(x * unit, (float)-CurvatureDrop(x * unit, z * unit), z * unit));
					}
				}
			}

			int Index(int x, int z) => Math.Abs(x) > half || Math.Abs(z) > half ? -1 : map[(z + half) * side + x + half];

			var indices = new List<int>(positions.Count * 6);
			var polygon = new int[8];
			for (var ring = 0; ring < spacingUnits.Length; ring++)
			{
				var spacing = spacingUnits[ring];
				var outer = halfUnits[ring];
				var inner = ring == 0 ? int.MinValue : halfUnits[ring - 1];
				for (var z = -outer; z < outer; z += spacing)
				{
					for (var x = -outer; x < outer; x += spacing)
					{
						// A cell of this ring lies outside the finer square, touching it at most along one edge.
						if (ring > 0 && x >= -inner && x + spacing <= inner && z >= -inner && z + spacing <= inner)
						{
							continue;
						}

						var h = spacing / 2;

						// Clockwise from above: south-west, north-west, north-east, south-east, with any fine midpoints between.
						var count = 0;
						var midpoint = -1;
						polygon[count++] = Index(x, z);
						if (ring > 0 && Index(x, z + h) >= 0)
						{
							midpoint = count;
							polygon[count++] = Index(x, z + h);
						}

						polygon[count++] = Index(x, z + spacing);
						if (ring > 0 && Index(x + h, z + spacing) >= 0)
						{
							midpoint = count;
							polygon[count++] = Index(x + h, z + spacing);
						}

						polygon[count++] = Index(x + spacing, z + spacing);
						if (ring > 0 && Index(x + spacing, z + h) >= 0)
						{
							midpoint = count;
							polygon[count++] = Index(x + spacing, z + h);
						}

						polygon[count++] = Index(x + spacing, z);
						if (ring > 0 && Index(x + h, z) >= 0)
						{
							midpoint = count;
							polygon[count++] = Index(x + h, z);
						}

						if (count == 4)
						{
							indices.Add(polygon[0]);
							indices.Add(polygon[1]);
							indices.Add(polygon[2]);
							indices.Add(polygon[0]);
							indices.Add(polygon[2]);
							indices.Add(polygon[3]);
							continue;
						}

						if (count != 5)
						{
							throw new InvalidOperationException($"Sea clipmap cell at ({x}, {z}) touches the finer ring on more than one edge.");
						}

						// Fan from the midpoint over the other three edges.
						for (var k = 1; k < 4; k++)
						{
							indices.Add(polygon[midpoint]);
							indices.Add(polygon[(midpoint + k) % 5]);
							indices.Add(polygon[(midpoint + k + 1) % 5]);
						}
					}
				}
			}

			vertices = positions.ToArray();
			triangles = indices.ToArray();
		}
	}
}
