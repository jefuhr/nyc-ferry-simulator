using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The CPU mirror of the sea maths in <c>FerrySim/Water</c>: the same packed inputs, the same operations in the same
	/// order, in single precision. Change both together; the EditMode tests hold this mirror to the reference sum of
	/// cosines and to the core sea.
	/// </summary>
	public static class SeaSurfaceEvaluator
	{
		/// <summary>World east/north offset from the anchor of a clipmap-local point (the clipmap's origin is the anchor).</summary>
		public static Vector2 Relative(Vector4 axes, float localX, float localZ) =>
			new Vector2(axes.x * localX + axes.y * localZ, axes.z * localX + axes.w * localZ);

		/// <summary>
		/// Wave elevation the vertex shader adds at a clipmap-local point, metres: <c>SeaHeight</c> with the mesh's
		/// level-of-detail filter when <paramref name="filtered"/>, or without it.
		/// </summary>
		public static float Elevation(SeaShaderState state, Vector4 axes, float localX, float localZ, bool filtered)
		{
			var rel = Relative(axes, localX, localZ);
			var chebyshev = Mathf.Max(Mathf.Abs(localX), Mathf.Abs(localZ));
			var footprint = filtered ? SeaClipmapLayout.FilterSpacing(chebyshev) : 0f;
			return Height(state, rel, chebyshev, footprint);
		}

		/// <summary>The shader's <c>SeaHeight(rel, chebyshev, footprint)</c>; a footprint of zero disables the filter.</summary>
		public static float Height(SeaShaderState state, Vector2 rel, float chebyshev, float footprint)
		{
			var count = (int)state.Params.x;
			if (count <= 0)
			{
				return 0f;
			}

			Cell(state.Grid, rel, out var n00, out var fx, out var fy);
			var n01 = n00 + SeaShaderState.ComponentGroups;
			var n10 = n00 + SeaComponentTable.MaxGridSize * SeaShaderState.ComponentGroups;
			var n11 = n10 + SeaShaderState.ComponentGroups;
			var h = 0f;
			var groups = (count + 3) / 4;
			for (var g = 0; g < groups; g++)
			{
				var a = Lerp(Lerp(state.Amplitude[n00 + g], state.Amplitude[n01 + g], fx), Lerp(state.Amplitude[n10 + g], state.Amplitude[n11 + g], fx), fy);
				for (var j = 0; j < 4; j++)
				{
					var c = g * 4 + j;
					if (c >= count)
					{
						break;
					}

					var w = state.Waves[c];
					var lod = Lod(w, footprint);
					var phase = w.x * rel.x + w.y * rel.y + w.z;
					h += w.w * a[j] * lod * Mathf.Cos(phase);
				}
			}

			return h * Fade(state, chebyshev);
		}

		/// <summary>
		/// The height and world gradient (d/dEast, d/dNorth) of <c>SeaEvaluateWind</c>, faded: a footprint of zero
		/// disables the filter.
		/// </summary>
		public static void Wave(SeaShaderState state, Vector2 rel, float chebyshev, float footprint, out float height, out Vector2 gradient) =>
			WaveToward(state, rel, chebyshev, footprint, footprint, 0f, out height, out gradient);

		/// <summary>
		/// The height and gradient of <c>SeaEvaluateWindToward</c>: each component's level-of-detail weight moved a
		/// fraction <paramref name="t"/> of the way from <paramref name="footprint"/>'s toward <paramref name="toward"/>'s.
		/// </summary>
		public static void WaveToward(SeaShaderState state, Vector2 rel, float chebyshev, float footprint, float toward, float t, out float height, out Vector2 gradient)
		{
			height = 0f;
			gradient = Vector2.zero;
			var count = (int)state.Params.x;
			if (count <= 0)
			{
				return;
			}

			Cell(state.Grid, rel, out var n00, out var fx, out var fy);
			var n01 = n00 + SeaShaderState.ComponentGroups;
			var n10 = n00 + SeaComponentTable.MaxGridSize * SeaShaderState.ComponentGroups;
			var n11 = n10 + SeaShaderState.ComponentGroups;
			var groups = (count + 3) / 4;
			for (var g = 0; g < groups; g++)
			{
				var a = Lerp(Lerp(state.Amplitude[n00 + g], state.Amplitude[n01 + g], fx), Lerp(state.Amplitude[n10 + g], state.Amplitude[n11 + g], fx), fy);
				for (var j = 0; j < 4; j++)
				{
					var c = g * 4 + j;
					if (c >= count)
					{
						break;
					}

					var w = state.Waves[c];
					var amplitude = w.w * a[j] * Lerp(Lod(w, footprint), Lod(w, toward), t);
					var phase = w.x * rel.x + w.y * rel.y + w.z;
					height += amplitude * Mathf.Cos(phase);
					var s = Mathf.Sin(phase);
					gradient.x -= amplitude * s * w.x;
					gradient.y -= amplitude * s * w.y;
				}
			}

			var fade = Fade(state, chebyshev);
			height *= fade;
			gradient *= fade;
		}

		/// <summary>
		/// The shader's <c>SeaClipmapTriangle</c>: the clipmap mesh's triangle under an object-space point, as
		/// <see cref="SeaClipmapLayout.Build"/> triangulates (cells split south-west to north-east; a cell along a finer
		/// ring fanned from the midpoint of its inner edge), and the point's barycentric weights in it.
		/// </summary>
		public static void ClipmapTriangle(Vector2 p, out Vector2 a, out Vector2 b, out Vector2 c, out Vector3 weights)
		{
			var chebyshev = Mathf.Max(Mathf.Abs(p.x), Mathf.Abs(p.y));
			var ring = SeaClipmapLayout.RingOuterHalf.Length - 1;
			for (var r = 0; r < SeaClipmapLayout.RingOuterHalf.Length; r++)
			{
				if (chebyshev <= SeaClipmapLayout.RingOuterHalf[r])
				{
					ring = r;
					break;
				}
			}

			var spacing = SeaClipmapLayout.RingSpacing[ring];
			var outer = SeaClipmapLayout.RingOuterHalf[ring];
			var inner = ring == 0 ? 0f : SeaClipmapLayout.RingOuterHalf[ring - 1];
			var o = new Vector2(Mathf.Clamp(Mathf.Floor(p.x / spacing) * spacing, -outer, outer - spacing),
				Mathf.Clamp(Mathf.Floor(p.y / spacing) * spacing, -outer, outer - spacing));
			var sw = o;
			var nw = o + new Vector2(0f, spacing);
			var ne = o + new Vector2(spacing, spacing);
			var se = o + new Vector2(spacing, 0f);
			var half = 0.5f * spacing;
			const float eps = 1e-3f;
			var fan = false;
			var m = Vector2.zero;
			if (inner > 0f)
			{
				var spansZ = sw.y >= -inner - eps && nw.y <= inner + eps;
				var spansX = sw.x >= -inner - eps && se.x <= inner + eps;
				if (Mathf.Abs(sw.x - inner) < eps && spansZ) { m = new Vector2(inner, o.y + half); fan = true; }
				else if (Mathf.Abs(se.x + inner) < eps && spansZ) { m = new Vector2(-inner, o.y + half); fan = true; }
				else if (Mathf.Abs(sw.y - inner) < eps && spansX) { m = new Vector2(o.x + half, inner); fan = true; }
				else if (Mathf.Abs(nw.y + inner) < eps && spansX) { m = new Vector2(o.x + half, -inner); fan = true; }
			}

			if (fan)
			{
				// The fan's three triangles; the fourth candidate, along the edge holding the midpoint, is degenerate.
				a = m;
				b = sw;
				c = nw;
				weights = Barycentric(p, m, sw, nw);
				Better(p, m, nw, ne, ref b, ref c, ref weights);
				Better(p, m, ne, se, ref b, ref c, ref weights);
				Better(p, m, se, sw, ref b, ref c, ref weights);
				return;
			}

			a = sw;
			if (p.y - o.y >= p.x - o.x)
			{
				b = nw;
				c = ne;
			}
			else
			{
				b = ne;
				c = se;
			}

			weights = Barycentric(p, a, b, c);
		}

		/// <summary>What the clipmap's vertex shader gives a vertex at an object-space lattice point: waves, filter on.</summary>
		public static void ClipmapVertexWave(SeaShaderState state, Vector4 axes, Vector2 local, out float height, out Vector2 gradient)
		{
			var rel = Relative(axes, local.x, local.y);
			var chebyshev = Mathf.Max(Mathf.Abs(local.x), Mathf.Abs(local.y));
			Wave(state, rel, chebyshev, SeaClipmapLayout.FilterSpacing(chebyshev), out height, out gradient);
		}

		/// <summary>The clipmap's drawn waves at an object-space point: its vertices' waves, linear in the triangle under it.</summary>
		public static void ClipmapSurfaceWave(SeaShaderState state, Vector4 axes, Vector2 local, out float height, out Vector2 gradient)
		{
			ClipmapTriangle(local, out var a, out var b, out var c, out var w);
			ClipmapVertexWave(state, axes, a, out var ha, out var ga);
			ClipmapVertexWave(state, axes, b, out var hb, out var gb);
			ClipmapVertexWave(state, axes, c, out var hc, out var gc);
			height = w.x * ha + w.y * hb + w.z * hc;
			gradient = w.x * ga + w.y * gb + w.z * gc;
		}

		/// <summary>
		/// What the own-ship patch's vertex shader gives a vertex at an object-space point, for a ship at
		/// <paramref name="shipRel"/> (world east/north from the anchor): every component at full height, turned by
		/// <see cref="SeaShipPatch.Filter"/> toward the clipmap's filter and blended by <see cref="SeaShipPatch.Blend"/> into
		/// the clipmap's drawn surface. False (and zero) beyond
		/// <see cref="SeaShipPatch.SkipRadius"/>, where the shader skips the vertex.
		/// </summary>
		public static bool PatchVertexWave(SeaShaderState state, Vector4 axes, Vector2 shipRel, Vector2 local, out float height, out Vector2 gradient)
		{
			var rel = Relative(axes, local.x, local.y);
			var distance = (rel - shipRel).magnitude;
			if (distance > SeaShipPatch.SkipRadius)
			{
				height = 0f;
				gradient = Vector2.zero;
				return false;
			}

			var chebyshev = Mathf.Max(Mathf.Abs(local.x), Mathf.Abs(local.y));
			WaveToward(state, rel, chebyshev, SeaShipPatch.Spacing, SeaClipmapLayout.FilterSpacing(chebyshev), SeaShipPatch.Filter(distance), out height, out gradient);
			var blend = SeaShipPatch.Blend(distance);
			if (blend > 0f)
			{
				ClipmapSurfaceWave(state, axes, local, out var clipHeight, out var clipGradient);
				height = Lerp(height, clipHeight, blend);
				gradient = new Vector2(Lerp(gradient.x, clipGradient.x, blend), Lerp(gradient.y, clipGradient.y, blend));
			}

			return true;
		}

		private static Vector3 Barycentric(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
		{
			var det = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
			if (Mathf.Abs(det) < 1e-6f)
			{
				return new Vector3(-1f, -1f, 3f);
			}

			var l1 = ((b.y - c.y) * (p.x - c.x) + (c.x - b.x) * (p.y - c.y)) / det;
			var l2 = ((c.y - a.y) * (p.x - c.x) + (a.x - c.x) * (p.y - c.y)) / det;
			return new Vector3(l1, l2, 1f - l1 - l2);
		}

		private static void Better(Vector2 p, Vector2 m, Vector2 b, Vector2 c, ref Vector2 bestB, ref Vector2 bestC, ref Vector3 best)
		{
			var w = Barycentric(p, m, b, c);
			if (Mathf.Min(w.x, Mathf.Min(w.y, w.z)) > Mathf.Min(best.x, Mathf.Min(best.y, best.z)))
			{
				bestB = b;
				bestC = c;
				best = w;
			}
		}

		/// <summary>The shader's <c>SeaFade</c>: 1 inside the fade start, 0 from the fade end out.</summary>
		public static float Fade(SeaShaderState state, float chebyshev) => 1f - SmoothStep(state.Params.y, state.Params.z, chebyshev);

		/// <summary>The shader's <c>SeaLod</c>: components shorter than four footprints fade out, two or fewer are gone.</summary>
		public static float Lod(Vector4 wave, float footprint)
		{
			if (footprint <= 0f)
			{
				return 1f;
			}

			var k = Mathf.Sqrt(wave.x * wave.x + wave.y * wave.y);
			var wavelength = 6.2831853f / k;
			return SmoothStep(2f, 4f, wavelength / footprint);
		}

		/// <summary>The shader's <c>SeaStillHeight</c>: bilinear still-water ellipsoidal height, clamped to the grid.</summary>
		public static float StillHeight(SeaShaderState state, Vector2 rel)
		{
			var grid = state.StillGrid;
			var gx = Mathf.Clamp((rel.x - grid.x) * grid.z, 0f, grid.w);
			var gy = Mathf.Clamp((rel.y - grid.y) * grid.z, 0f, grid.w);
			var cx = Mathf.Min(Mathf.Floor(gx), grid.w - 1f);
			var cy = Mathf.Min(Mathf.Floor(gy), grid.w - 1f);
			var fx = gx - cx;
			var fy = gy - cy;
			var i = (int)cy * SeaShaderState.StillGridSize + (int)cx;
			var south = Lerp(Still(state, i), Still(state, i + 1), fx);
			var north = Lerp(Still(state, i + SeaShaderState.StillGridSize), Still(state, i + SeaShaderState.StillGridSize + 1), fx);
			return Lerp(south, north, fy);
		}

		/// <summary>The shader's <c>SeaCovered</c>: whether the 100 m cell under a point is drawn by the clipmap.</summary>
		public static bool Covered(SeaShaderState state, Vector2 rel)
		{
			var grid = state.CoverageGrid;
			var cx = Mathf.Floor((rel.x - grid.x) * grid.z);
			var cy = Mathf.Floor((rel.y - grid.y) * grid.z);
			if (cx < 0f || cy < 0f || cx >= grid.w || cy >= grid.w)
			{
				return false;
			}

			var i = (int)cy * SeaShaderState.CoverageCells + (int)cx;
			return state.Coverage[i >> 2][i & 3] > 0.5f;
		}

		private static float Still(SeaShaderState state, int index) => state.Still[index >> 2][index & 3];

		private static void Cell(Vector4 grid, Vector2 rel, out int n00, out float fx, out float fy)
		{
			var gx = Mathf.Clamp((rel.x - grid.x) * grid.z, 0f, grid.w);
			var gy = Mathf.Clamp((rel.y - grid.y) * grid.z, 0f, grid.w);
			var cx = Mathf.Min(Mathf.Floor(gx), grid.w - 1f);
			var cy = Mathf.Min(Mathf.Floor(gy), grid.w - 1f);
			fx = gx - cx;
			fy = gy - cy;
			n00 = ((int)cy * SeaComponentTable.MaxGridSize + (int)cx) * SeaShaderState.ComponentGroups;
		}

		private static float Lerp(float a, float b, float t) => a + t * (b - a);

		private static Vector4 Lerp(Vector4 a, Vector4 b, float t) => new Vector4(Lerp(a.x, b.x, t), Lerp(a.y, b.y, t), Lerp(a.z, b.z, t), Lerp(a.w, b.w, t));

		/// <summary>HLSL smoothstep.</summary>
		public static float SmoothStep(float edge0, float edge1, float x)
		{
			var t = Mathf.Clamp01((x - edge0) / (edge1 - edge0));
			return t * t * (3f - 2f * t);
		}
	}
}
