using System;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The own-ship patch: a fine square of sea that follows the own ship, drawn by its own renderer in the clipmap's
	/// object space with the clipmap's material, where the drawn water must match the core's
	/// <c>ISeaSurface.Elevation</c> within 2 cm (ADR 0006): the hull sits on the drawn water in every view.
	/// <para>
	/// Its vertices lie on the clipmap's lattice at half-metre spacing (the centre snaps to it), so every patch triangle
	/// lies inside one clipmap triangle except along the clipmap's fanned ring boundaries. Within
	/// <see cref="ExactRadius"/> of the hull's reference point every component is drawn at full height (no
	/// level-of-detail filter; half a metre resolves the model's 3 m shortest wave within 2 cm between vertices). From
	/// there to <see cref="FilterRadius"/> each component turns to the clipmap's filter at the vertex (smoothstep of the
	/// distance from the ship), and from there to <see cref="BlendRadius"/> each vertex blends into the clipmap's own
	/// surface at that point (the clipmap triangle's interpolated height, slope, crests and foam inputs), which costs three
	/// more evaluations and so is kept to a narrow ring.
	/// At the seam, a circle of <see cref="SeamRadius"/> around the ship, the clipmap stops drawing and the patch starts,
	/// so the two never overlap and meet without a step. The blend follows the ship, not the snapped centre, so the
	/// surface does not pop when the centre snaps. Vertices farther than <see cref="SkipRadius"/> from the ship belong to
	/// no drawn fragment and are not evaluated.
	/// </para>
	/// </summary>
	public static class SeaShipPatch
	{
		/// <summary>Vertex spacing, metres: a divisor of the clipmap's finest spacing.</summary>
		public const float Spacing = 0.5f;

		/// <summary>Half the side of the square mesh, metres.</summary>
		public const float HalfSize = 26f;

		/// <summary>Within this distance of the hull's reference point every component is drawn at full height, metres.</summary>
		public const float ExactRadius = 20f;

		/// <summary>
		/// Where each component's weight starts to turn to the clipmap's filter: one triangle beyond the exact region, so
		/// every triangle with a point inside it has all three vertices at full height, metres.
		/// </summary>
		public const float FilterStart = ExactRadius + 1.5f * Spacing;

		/// <summary>
		/// By this distance each component's weight has turned to the clipmap's level-of-detail filter at the vertex (the
		/// same sum, so nearly free), metres.
		/// </summary>
		public const float FilterRadius = 22.5f;

		/// <summary>
		/// From <see cref="FilterRadius"/> to this distance each vertex turns into the clipmap's drawn surface, metres: one
		/// triangle short of the seam, so every triangle the seam crosses has all three vertices on the clipmap's surface.
		/// </summary>
		public const float BlendRadius = 24f;

		/// <summary>The circle around the ship where the patch hands over to the clipmap, metres.</summary>
		public const float SeamRadius = 25f;

		/// <summary>Beyond this distance from the ship no triangle reaches inside the seam: such vertices are skipped.</summary>
		public const float SkipRadius = SeamRadius + 1.5f * Spacing;

		/// <summary>Vertices along each side.</summary>
		public const int Side = (int)(2 * HalfSize / Spacing) + 1;

		public static int VertexCount => Side * Side;

		/// <summary>
		/// The shader's <c>_FerrySimSeaPatchShape</c> when the patch draws: (filter start, filter, blend, seam radius); all zero
		/// when it does not. The spacing is the shader's <c>FERRYSIM_SEA_PATCH_SPACING</c>.
		/// </summary>
		public static Vector4 Shape => new Vector4(FilterStart, FilterRadius, BlendRadius, SeamRadius);

		/// <summary>The patch centre for a ship at a clipmap object-space position: the nearest point of the half-metre lattice.</summary>
		public static Vector2 Centre(Vector2 shipLocal) =>
			new Vector2(Mathf.Round(shipLocal.x / Spacing) * Spacing, Mathf.Round(shipLocal.y / Spacing) * Spacing);

		/// <summary>Whether a patch at this centre lies inside the clipmap's full-height waves (inside the fade start).</summary>
		public static bool Fits(Vector2 centre) =>
			Mathf.Max(Mathf.Abs(centre.x), Mathf.Abs(centre.y)) + HalfSize <= (float)SeaClipmapLayout.FadeStart;

		/// <summary>The shader's turn toward the clipmap's filter at a distance from the ship: 0 inside <see cref="FilterStart"/>, 1 from <see cref="FilterRadius"/> out.</summary>
		public static float Filter(float distance) => SeaSurfaceEvaluator.SmoothStep(FilterStart, FilterRadius, distance);

		/// <summary>The shader's blend into the clipmap's drawn surface: 0 inside <see cref="FilterRadius"/>, 1 from <see cref="BlendRadius"/> out.</summary>
		public static float Blend(float distance) => SeaSurfaceEvaluator.SmoothStep(FilterRadius, BlendRadius, distance);

		/// <summary>
		/// Builds the mesh: <see cref="Side"/> rows south to north of <see cref="Side"/> vertices west to east, at y 0
		/// (the shader adds curvature, still water and waves), each cell split south-west to north-east and wound like the
		/// clipmap (clockwise seen from above).
		/// </summary>
		public static void Build(out Vector3[] vertices, out int[] triangles)
		{
			vertices = new Vector3[VertexCount];
			for (var j = 0; j < Side; j++)
			{
				for (var i = 0; i < Side; i++)
				{
					vertices[j * Side + i] = new Vector3(-HalfSize + i * Spacing, 0f, -HalfSize + j * Spacing);
				}
			}

			triangles = new int[6 * (Side - 1) * (Side - 1)];
			var t = 0;
			for (var j = 0; j < Side - 1; j++)
			{
				for (var i = 0; i < Side - 1; i++)
				{
					var sw = j * Side + i;
					var se = sw + 1;
					var nw = sw + Side;
					var ne = nw + 1;
					triangles[t++] = sw;
					triangles[t++] = nw;
					triangles[t++] = ne;
					triangles[t++] = sw;
					triangles[t++] = ne;
					triangles[t++] = se;
				}
			}
		}

		/// <summary>
		/// The mesh the renderer draws: <see cref="Build"/>'s triangles, wound the same, less those no ship within the
		/// centre's snap can need (every point of them farther than <see cref="SeamRadius"/> from any such ship), ordered for
		/// the GPU. A group of vertices shaded together costs as much as its dearest member, and vertices that may blend into
		/// the clipmap's surface evaluate it three more times: so triangles whose vertices never blend come first, then the
		/// rest, each part in Morton order of its cells (neighbours together, for vertex reuse), and vertices are numbered in
		/// order of first use.
		/// </summary>
		public static void BuildDrawn(out Vector3[] vertices, out int[] triangles)
		{
			Build(out var grid, out var gridTriangles);
			// The ship lies within half a cell diagonal of the centre; a point of a triangle lies within 0.75 legs of its centroid.
			var shipReach = Spacing * Mathf.Sqrt(2f) / 2;
			var pointReach = 0.75f * Spacing;
			var kept = new System.Collections.Generic.List<(int Band, int Order, int Triangle)>();
			for (var t = 0; t < gridTriangles.Length; t += 3)
			{
				var a = grid[gridTriangles[t]];
				var b = grid[gridTriangles[t + 1]];
				var c = grid[gridTriangles[t + 2]];
				var centroid = new Vector2(a.x + b.x + c.x, a.z + b.z + c.z) / 3f;
				if (centroid.magnitude - pointReach > SeamRadius + shipReach)
				{
					continue;
				}

				var farthest = Mathf.Max(Flat(a).magnitude, Mathf.Max(Flat(b).magnitude, Flat(c).magnitude));
				var band = farthest + shipReach > FilterRadius ? 1 : 0;
				var cell = t / 6;
				kept.Add((band, Morton(cell % (Side - 1), cell / (Side - 1)), t));
			}

			kept.Sort((x, y) => x.Band != y.Band ? x.Band.CompareTo(y.Band) : x.Order != y.Order ? x.Order.CompareTo(y.Order) : x.Triangle.CompareTo(y.Triangle));
			var remap = new int[grid.Length];
			for (var i = 0; i < remap.Length; i++)
			{
				remap[i] = -1;
			}

			var drawn = new System.Collections.Generic.List<Vector3>();
			triangles = new int[kept.Count * 3];
			var n = 0;
			foreach (var (_, _, t) in kept)
			{
				for (var k = 0; k < 3; k++)
				{
					var source = gridTriangles[t + k];
					if (remap[source] < 0)
					{
						remap[source] = drawn.Count;
						drawn.Add(grid[source]);
					}

					triangles[n++] = remap[source];
				}
			}

			vertices = drawn.ToArray();
		}

		private static Vector2 Flat(Vector3 v) => new Vector2(v.x, v.z);

		private static int Morton(int x, int y)
		{
			var code = 0;
			for (var bit = 0; bit < 8; bit++)
			{
				code |= ((x >> bit) & 1) << (2 * bit);
				code |= ((y >> bit) & 1) << (2 * bit + 1);
			}

			return code;
		}

		/// <summary>
		/// A value given at each vertex (in <see cref="Build"/>'s order), linear in the triangle under a point
		/// <paramref name="offset"/> from the patch centre, as the rasterizer interpolates it. NaN outside the mesh.
		/// </summary>
		public static float Interpolate(float[] values, Vector2 offset)
		{
			var gx = (offset.x + HalfSize) / Spacing;
			var gz = (offset.y + HalfSize) / Spacing;
			if (gx < 0f || gz < 0f || gx > Side - 1 || gz > Side - 1)
			{
				return float.NaN;
			}

			var i = Math.Min((int)Math.Floor(gx), Side - 2);
			var j = Math.Min((int)Math.Floor(gz), Side - 2);
			var fx = gx - i;
			var fz = gz - j;
			var sw = values[j * Side + i];
			var se = values[j * Side + i + 1];
			var nw = values[(j + 1) * Side + i];
			var ne = values[(j + 1) * Side + i + 1];
			return fz >= fx
				? sw + fz * (nw - sw) + fx * (ne - nw)
				: sw + fx * (se - sw) + fz * (ne - se);
		}
	}
}
