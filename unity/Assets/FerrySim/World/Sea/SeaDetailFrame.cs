using System;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>The world-fixed, wind-aligned frame of the roughness and streak textures. Not yet implemented.</summary>
	public sealed class SeaDetailFrame
	{
		public Vector4 OffsetsA { get; private set; }

		public Vector4 OffsetsB { get; private set; }

		public static double LayerSpeed(int layer) => throw new NotImplementedException();

		public void Update(double anchorNorth, double anchorEast, double windNorth, double windEast, double time)
		{
		}

		public Vector2 Position(int layer, double north, double east) => Vector2.zero;
	}
}
