using System;
using System.Collections.Generic;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The wake height the water reads, modelled on the CPU from one frame of <see cref="WakeSources"/>: the pieces the renderer
	/// draws (<see cref="WakeSources.Pieces(Vector3[], Vector2[], double, bool)"/>, with the rectangle windows the vertex shader
	/// works out, here its float mirror), each texel shaded once per source by a piece covering its centre
	/// (<see cref="WakeShaderMirror.Source(Vector4[], Vector4[], Vector4, int, float, float, int, int)"/> over the piece's window)
	/// and faded toward the target's edge (<see cref="WakeShaderMirror.EdgeFade"/>), added into a half-float target in slot
	/// order; and the water's read of it (FerrySimSea.hlsl's SeaWake): zero outside the target, else bilinear between texel
	/// centres, clamped at the edges. Texels are worked out when first read.
	/// </summary>
	public sealed class DrawnWake
	{
		private const int N = WakeRenderer.Resolution;

		private readonly WakeSources _sources;
		private readonly Vector3[] _vertices = new Vector3[WakeSources.MaxPieces * 4];
		private readonly Vector2[] _windows = new Vector2[WakeSources.MaxPieces * 4];
		private readonly bool[] _drawn = new bool[WakeSources.MaxPieces];
		private readonly float[] _minX = new float[WakeSources.MaxPieces];
		private readonly float[] _maxX = new float[WakeSources.MaxPieces];
		private readonly float[] _minY = new float[WakeSources.MaxPieces];
		private readonly float[] _maxY = new float[WakeSources.MaxPieces];
		private readonly Dictionary<int, float> _texels = new Dictionary<int, float>();

		public DrawnWake(WakeSources sources)
		{
			_sources = sources ?? throw new ArgumentNullException(nameof(sources));
			sources.Pieces(_vertices, _windows, 0.5 * WakeRenderer.Size, true);
			for (var piece = 0; piece < WakeSources.MaxPieces; piece++)
			{
				var v = piece * 4;
				var slot = piece / WakeSources.PiecesPerSource;
				_drawn[piece] = slot < sources.Count && !(_vertices[v] == _vertices[v + 2] && _vertices[v + 1] == _vertices[v + 3]);
				if (!_drawn[piece])
				{
					continue;
				}

				if (_windows[v].x == WakeSources.ShaderWindow)
				{
					WakeShaderMirror.SegmentWindow(sources.PointData, (int)sources.SourceData[slot].x, slot, piece % WakeSources.PiecesPerSource,
						_windows[v].y, out var lo, out var hi);
					_windows[v] = new Vector2(lo, hi);
				}

				_minX[piece] = _minY[piece] = float.MaxValue;
				_maxX[piece] = _maxY[piece] = float.MinValue;
				for (var k = 0; k < 4; k++)
				{
					_minX[piece] = Mathf.Min(_minX[piece], _vertices[v + k].x);
					_maxX[piece] = Mathf.Max(_maxX[piece], _vertices[v + k].x);
					_minY[piece] = Mathf.Min(_minY[piece], _vertices[v + k].y);
					_maxY[piece] = Mathf.Max(_maxY[piece], _vertices[v + k].y);
				}
			}
		}

		/// <summary>Pieces drawn this frame.</summary>
		public int PiecesDrawn
		{
			get
			{
				var count = 0;
				foreach (var drawn in _drawn) if (drawn) count++;
				return count;
			}
		}

		/// <summary>North and east of a texel's centre relative to the target centre, m.</summary>
		public static float CentreNorth(int row) => (float)(-0.5 * WakeRenderer.Size + (row + 0.5) * WakeRenderer.Texel);

		public static float CentreEast(int column) => (float)(-0.5 * WakeRenderer.Size + (column + 0.5) * WakeRenderer.Texel);

		/// <summary>The height a texel stores (row north, column east, from the south-west corner), m.</summary>
		public float Texel(int row, int column)
		{
			var key = row * N + column;
			if (_texels.TryGetValue(key, out var stored))
			{
				return stored;
			}

			var north = CentreNorth(row);
			var east = CentreEast(column);
			var fade = WakeShaderMirror.EdgeFade(north, east);
			var sum = 0f;
			for (var slot = 0; slot < _sources.Count; slot++)
			{
				for (var piece = slot * WakeSources.PiecesPerSource; piece < (slot + 1) * WakeSources.PiecesPerSource; piece++)
				{
					if (!_drawn[piece] || east < _minX[piece] || east > _maxX[piece] || north < _minY[piece] || north > _maxY[piece] || !Inside(piece * 4, east, north))
					{
						continue;
					}

					var window = _windows[piece * 4];
					var value = WakeShaderMirror.Source(_sources.PointData, _sources.AlongData, _sources.SourceData[slot], slot, north, east,
						(int)window.x, (int)window.y);
					sum = Half(sum + value.x * fade);
					break;
				}
			}

			_texels[key] = sum;
			return sum;
		}

		/// <summary>The height the water reads at a world point, m.</summary>
		public float At(double north, double east)
		{
			var u = (east - (_sources.CenterEast - 0.5 * WakeRenderer.Size)) / WakeRenderer.Size;
			var v = (north - (_sources.CenterNorth - 0.5 * WakeRenderer.Size)) / WakeRenderer.Size;
			if (u < 0 || v < 0 || u > 1 || v > 1)
			{
				return 0f;
			}

			var x = u * N - 0.5;
			var y = v * N - 0.5;
			var column = (int)Math.Floor(x);
			var row = (int)Math.Floor(y);
			var fx = (float)(x - column);
			var fy = (float)(y - row);
			int c0 = Clamp(column), c1 = Clamp(column + 1), r0 = Clamp(row), r1 = Clamp(row + 1);
			var low = Mathf.Lerp(Texel(r0, c0), Texel(r0, c1), fx);
			var high = Mathf.Lerp(Texel(r1, c0), Texel(r1, c1), fx);
			return Mathf.Lerp(low, high, fy);
		}

		/// <summary>A float rounded to the nearest half float (11 significant bits), as an RGHalf target stores it.</summary>
		public static float Half(float value)
		{
			var bits = BitConverter.SingleToInt32Bits(value);
			bits += 0xFFF + ((bits >> 13) & 1);
			return BitConverter.Int32BitsToSingle(bits & ~0x1FFF);
		}

		private static int Clamp(int index) => index < 0 ? 0 : index >= N ? N - 1 : index;

		private bool Inside(int v, float x, float y)
		{
			var positive = 0;
			var negative = 0;
			for (var k = 0; k < 4; k++)
			{
				var a = _vertices[v + k];
				var b = _vertices[v + (k + 1) % 4];
				var cross = (b.x - a.x) * (y - a.y) - (b.y - a.y) * (x - a.x);
				if (cross > 0) positive++;
				else if (cross < 0) negative++;
			}

			return (positive == 0 || negative == 0) && positive + negative > 0;
		}
	}
}
