using System;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The world-fixed, wind-aligned texture frame of the small-scale roughness (two layers of the ripple normal map
	/// below the core's 3 m wavelength floor) and of the down-wind foam streaks. A texture position is
	/// (along-wind offset / along tile, cross-wind offset / cross tile) + the layer's offset, measured from a pivot that
	/// follows the clipmap anchor. When the anchor moves, the offsets take up the move, so every world point keeps its
	/// texture position (modulo whole tiles) and nothing swims under a snap or an origin shift. The patterns drift
	/// down-wind with simulation time only: paused, they stop; a jump in time (a seek) does not fling them. When the wind
	/// turns, they turn about the pivot, so the water near the camera does not slide. Offsets stay in [0, 1) for float
	/// precision. Tiles and speeds are estimates; FerrySimSea.hlsl repeats the tiles: change both together.
	/// </summary>
	public sealed class SeaDetailFrame
	{
		public const int Layers = 3;

		/// <summary>Longest time step the patterns drift through; a longer one (a seek) moves them not at all, seconds.</summary>
		public const double MaxStep = 1.0;

		// Layer 0 and 1: roughness, 0.3 to 2 m and 0.12 to 0.8 m features, a little longer across the wind (Cox and Munk:
		// up-wind slopes exceed cross-wind ones by about 1.3). Layer 2: foam streaks, long down-wind, narrow across.
		internal static readonly double[] AlongTile = { 4.1, 1.55, 70.0 };
		internal static readonly double[] AcrossTile = { 5.3, 2.0, 7.0 };
		private static readonly double[] DriftSpeed = { 0.8, 0.5, 0.4 }; // m/s down-wind

		private readonly double[] _along = new double[Layers];
		private readonly double[] _across = new double[Layers];
		private double _pivotNorth;
		private double _pivotEast;
		private double _axisNorth;
		private double _axisEast = 1;
		private double _time;
		private bool _started;

		/// <summary>Down-wind unit vector, east component (east until a wind is seen).</summary>
		public double AxisEast => _axisEast;

		/// <summary>Down-wind unit vector, north component.</summary>
		public double AxisNorth => _axisNorth;

		/// <summary>Layers 0 and 1: (along, across) offsets, in tiles.</summary>
		public Vector4 OffsetsA => new Vector4((float)_along[0], (float)_across[0], (float)_along[1], (float)_across[1]);

		/// <summary>Layer 2 (streaks): (along, across) offsets, in tiles; zw unused.</summary>
		public Vector4 OffsetsB => new Vector4((float)_along[2], (float)_across[2], 0f, 0f);

		/// <summary>Down-wind drift of a layer's pattern, tiles per second.</summary>
		public static double LayerSpeed(int layer) => DriftSpeed[layer] / AlongTile[layer];

		/// <summary>Moves the pivot to the anchor, turns to the wind (if any) and drifts with the time step.</summary>
		public void Update(double anchorNorth, double anchorEast, double windNorth, double windEast, double time)
		{
			if (!_started)
			{
				_started = true;
				_pivotNorth = anchorNorth;
				_pivotEast = anchorEast;
				_time = time;
				Turn(windNorth, windEast);
				return;
			}

			var north = anchorNorth - _pivotNorth;
			var east = anchorEast - _pivotEast;
			if (north != 0 || east != 0)
			{
				for (var layer = 0; layer < Layers; layer++)
				{
					_along[layer] += (east * _axisEast + north * _axisNorth) / AlongTile[layer];
					_across[layer] += (-east * _axisNorth + north * _axisEast) / AcrossTile[layer];
				}

				_pivotNorth = anchorNorth;
				_pivotEast = anchorEast;
			}

			Turn(windNorth, windEast);
			var step = time - _time;
			_time = time;
			if (!(step > 0 && step <= MaxStep))
			{
				step = 0;
			}

			for (var layer = 0; layer < Layers; layer++)
			{
				_along[layer] = Wrap(_along[layer] - LayerSpeed(layer) * step);
				_across[layer] = Wrap(_across[layer]);
			}
		}

		/// <summary>Texture position of a world point in a layer (not wrapped: the texture repeats every unit).</summary>
		public Vector2 Position(int layer, double north, double east)
		{
			var n = north - _pivotNorth;
			var e = east - _pivotEast;
			return new Vector2(
				(float)((e * _axisEast + n * _axisNorth) / AlongTile[layer] + _along[layer]),
				(float)((-e * _axisNorth + n * _axisEast) / AcrossTile[layer] + _across[layer]));
		}

		private void Turn(double windNorth, double windEast)
		{
			var speed = Math.Sqrt(windNorth * windNorth + windEast * windEast);
			if (speed > 0)
			{
				_axisNorth = windNorth / speed;
				_axisEast = windEast / speed;
			}
		}

		private static double Wrap(double value) => value - Math.Floor(value);
	}
}
