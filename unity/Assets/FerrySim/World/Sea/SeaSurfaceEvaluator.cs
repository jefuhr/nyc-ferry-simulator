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

		/// <summary>The shader's <c>SeaFade</c>: 1 inside the fade start, 0 from the fade end out.</summary>
		public static float Fade(SeaShaderState state, float chebyshev) => 1f - SmoothStep(state.Params.y, state.Params.z, chebyshev);

		/// <summary>The shader's <c>SeaLod</c>: components shorter than three footprints fade out, two or fewer are gone.</summary>
		public static float Lod(Vector4 wave, float footprint)
		{
			if (footprint <= 0f)
			{
				return 1f;
			}

			var k = Mathf.Sqrt(wave.x * wave.x + wave.y * wave.y);
			var wavelength = 6.2831853f / k;
			return SmoothStep(2f, 3f, wavelength / footprint);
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
