using System;
using UnityEngine;

namespace FerrySim.HarborWater
{
	/// <summary>
	/// How one water renderer's object space maps to world north/east, so ripples and waves use the same world
	/// coordinates in every patch and in the sea clipmap (no seams where patches meet). World east/north of an
	/// object-space point (x, z) is origin + axes * (x, z). The origin is passed to the shader split into a multiple of
	/// 64 m, which a float holds exactly, and the rest, so differences against the sea anchor stay exact far from the
	/// world origin. Also owns the <c>_FerrySimTime</c> global: simulation render time, so the water stops when the
	/// simulation is paused.
	/// </summary>
	public readonly struct WaterRendererFrame
	{
		public static readonly int OriginHiId = Shader.PropertyToID("_WaterOriginHi");
		public static readonly int OriginLoId = Shader.PropertyToID("_WaterOriginLo");
		public static readonly int AxesId = Shader.PropertyToID("_WaterAxes");
		public static readonly int FlagsId = Shader.PropertyToID("_WaterFlags");
		public static readonly int TimeId = Shader.PropertyToID("_FerrySimTime");

		/// <summary>The exactly representable step of the high part of a split coordinate, metres.</summary>
		public const double SplitStep = 64.0;

		public WaterRendererFrame(double originEast, double originNorth, double eastPerX, double eastPerZ, double northPerX, double northPerZ, double maxResidual = 0)
		{
			OriginEast = originEast;
			OriginNorth = originNorth;
			EastPerX = eastPerX;
			EastPerZ = eastPerZ;
			NorthPerX = northPerX;
			NorthPerZ = northPerZ;
			MaxResidual = maxResidual;
		}

		public double OriginEast { get; }

		public double OriginNorth { get; }

		public double EastPerX { get; }

		public double EastPerZ { get; }

		public double NorthPerX { get; }

		public double NorthPerZ { get; }

		/// <summary>Largest distance between a fitted and an exact world position, metres (zero when not fitted).</summary>
		public double MaxResidual { get; }

		/// <summary>The shader's <c>_WaterAxes</c>: (east per x, east per z, north per x, north per z).</summary>
		public Vector4 Axes => new Vector4((float)EastPerX, (float)EastPerZ, (float)NorthPerX, (float)NorthPerZ);

		/// <summary>World (east, north) of an object-space point.</summary>
		public void ToWorld(double x, double z, out double east, out double north)
		{
			east = OriginEast + EastPerX * x + EastPerZ * z;
			north = OriginNorth + NorthPerX * x + NorthPerZ * z;
		}

		/// <summary>
		/// Least-squares affine fit of object-space (x, z) to exact world (east, north) over a set of points, in doubles.
		/// The residual measures how far the frame is from linear over that extent.
		/// </summary>
		public static WaterRendererFrame Fit(int count, Func<int, double> x, Func<int, double> z, Func<int, double> east, Func<int, double> north)
		{
			if (count < 3)
			{
				throw new ArgumentException("A frame fit needs at least three points.", nameof(count));
			}

			double mx = 0, mz = 0, me = 0, mn = 0;
			for (var i = 0; i < count; i++)
			{
				mx += x(i);
				mz += z(i);
				me += east(i);
				mn += north(i);
			}

			mx /= count;
			mz /= count;
			me /= count;
			mn /= count;
			double sxx = 0, sxz = 0, szz = 0, sxe = 0, sze = 0, sxn = 0, szn = 0;
			for (var i = 0; i < count; i++)
			{
				var dx = x(i) - mx;
				var dz = z(i) - mz;
				var de = east(i) - me;
				var dn = north(i) - mn;
				sxx += dx * dx;
				sxz += dx * dz;
				szz += dz * dz;
				sxe += dx * de;
				sze += dz * de;
				sxn += dx * dn;
				szn += dz * dn;
			}

			var det = sxx * szz - sxz * sxz;
			if (!(Math.Abs(det) > 0))
			{
				throw new ArgumentException("A frame fit needs points spread in two directions.", nameof(count));
			}

			var ex = (sxe * szz - sze * sxz) / det;
			var ez = (sze * sxx - sxe * sxz) / det;
			var nx = (sxn * szz - szn * sxz) / det;
			var nz = (szn * sxx - sxn * sxz) / det;
			var originEast = me - ex * mx - ez * mz;
			var originNorth = mn - nx * mx - nz * mz;
			var residual = 0.0;
			for (var i = 0; i < count; i++)
			{
				var de = originEast + ex * x(i) + ez * z(i) - east(i);
				var dn = originNorth + nx * x(i) + nz * z(i) - north(i);
				residual = Math.Max(residual, Math.Sqrt(de * de + dn * dn));
			}

			return new WaterRendererFrame(originEast, originNorth, ex, ez, nx, nz, residual);
		}

		/// <summary>Splits a coordinate into a multiple of <see cref="SplitStep"/> (exact in a float) and the float remainder.</summary>
		public static void Split(double value, out float high, out float low)
		{
			var h = Math.Round(value / SplitStep) * SplitStep;
			high = (float)h;
			low = (float)(value - h);
		}

		/// <summary>
		/// Writes the frame and the role flags into a property block and applies it. <paramref name="clipUnderSea"/>: the
		/// renderer is a far-field patch that hides inside the sea clipmap's square. <paramref name="clipmap"/>: the renderer
		/// is the sea clipmap. Both use simulation time.
		/// </summary>
		public void Apply(Renderer renderer, MaterialPropertyBlock block, bool clipUnderSea, bool clipmap) => Apply(renderer, block, clipUnderSea, clipmap, false);

		/// <summary>
		/// As <see cref="Apply(Renderer, MaterialPropertyBlock, bool, bool)"/>; <paramref name="shipPatch"/>: the renderer
		/// is the sea's own-ship patch, drawn in the clipmap's object space (it is also a clipmap renderer).
		/// </summary>
		public void Apply(Renderer renderer, MaterialPropertyBlock block, bool clipUnderSea, bool clipmap, bool shipPatch)
		{
			Split(OriginEast, out var eastHi, out var eastLo);
			Split(OriginNorth, out var northHi, out var northLo);
			block.SetVector(OriginHiId, new Vector4(eastHi, northHi, 0f, 0f));
			block.SetVector(OriginLoId, new Vector4(eastLo, northLo, 0f, 0f));
			block.SetVector(AxesId, Axes);
			block.SetVector(FlagsId, new Vector4(1f, clipUnderSea ? 1f : 0f, clipmap || shipPatch ? 1f : 0f, shipPatch ? 1f : 0f));
			renderer.SetPropertyBlock(block);
		}

		/// <summary>Sets the water's simulation time global, seconds.</summary>
		public static void SetSimulationTime(double time) => Shader.SetGlobalFloat(TimeId, (float)time);
	}
}
