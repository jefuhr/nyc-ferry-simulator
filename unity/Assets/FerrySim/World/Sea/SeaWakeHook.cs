using System;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// Where a wake renderer hands the water its wakes: a texture with wake height above the sea in metres in red and
	/// foam (0..1) in green, covering a rectangle fixed in world north/east (u runs east, v runs north). The sea clipmap
	/// adds the height to its displacement and the foam to its colour inside the rectangle, faded like the waves toward
	/// the clipmap edge. With no wake set the shader skips the texture entirely (<c>_FerrySimWakeRect.z</c> is zero).
	/// Shader globals: <c>_FerrySimWakeTexture</c>, <c>_FerrySimWakeRect</c> = (west edge east - anchor east, south edge
	/// north - anchor north, 1 / width east, 1 / height north), rewritten by the clipmap each frame against its anchor.
	/// </summary>
	public static class SeaWakeHook
	{
		public static readonly int TextureId = Shader.PropertyToID("_FerrySimWakeTexture");
		public static readonly int RectId = Shader.PropertyToID("_FerrySimWakeRect");

		private static Texture _texture;
		private static double _southNorth;
		private static double _westEast;
		private static double _sizeNorth;
		private static double _sizeEast;

		/// <summary>The wake texture, or null when no wake is set.</summary>
		public static Texture Texture => _texture;

		public static bool Active => _texture != null;

		/// <summary>Sets the wake texture and the world rectangle it covers: south-west corner and size, metres.</summary>
		public static void Set(Texture texture, double southNorth, double westEast, double sizeNorth, double sizeEast)
		{
			if (texture == null)
			{
				throw new ArgumentNullException(nameof(texture));
			}

			if (!(sizeNorth > 0) || !(sizeEast > 0) || double.IsInfinity(sizeNorth) || double.IsInfinity(sizeEast) || double.IsNaN(southNorth + westEast))
			{
				throw new ArgumentOutOfRangeException(nameof(sizeNorth), "A wake rectangle needs a finite corner and a positive size.");
			}

			_texture = texture;
			_southNorth = southNorth;
			_westEast = westEast;
			_sizeNorth = sizeNorth;
			_sizeEast = sizeEast;
		}

		/// <summary>Removes the wake; the water then draws no wake at no cost.</summary>
		public static void Clear()
		{
			_texture = null;
			Shader.SetGlobalVector(RectId, Vector4.zero);
		}

		/// <summary>The shader rectangle relative to an anchor, or zero when no wake is set.</summary>
		public static Vector4 Rect(double anchorNorth, double anchorEast) => _texture == null
			? Vector4.zero
			: new Vector4((float)(_westEast - anchorEast), (float)(_southNorth - anchorNorth), (float)(1.0 / _sizeEast), (float)(1.0 / _sizeNorth));

		/// <summary>Uploads the wake globals relative to the sea anchor. Called by the clipmap each frame.</summary>
		public static void Upload(double anchorNorth, double anchorEast)
		{
			if (_texture != null)
			{
				Shader.SetGlobalTexture(TextureId, _texture);
			}

			Shader.SetGlobalVector(RectId, Rect(anchorNorth, anchorEast));
		}
	}
}
