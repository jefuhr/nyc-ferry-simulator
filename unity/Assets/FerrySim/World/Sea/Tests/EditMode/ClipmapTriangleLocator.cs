using System;
using System.Collections.Generic;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>Finds the real clipmap mesh's triangle under a point and interpolates linearly inside it, as the rasterizer does.</summary>
	internal sealed class ClipmapTriangleLocator
	{
		private const float Cell = 2f;
		private readonly Vector3[] _vertices;
		private readonly int[] _triangles;
		private readonly Dictionary<(int, int), List<int>> _cells = new Dictionary<(int, int), List<int>>();

		public ClipmapTriangleLocator(Vector3[] vertices, int[] triangles, float radius)
		{
			_vertices = vertices;
			_triangles = triangles;
			for (var t = 0; t < triangles.Length; t += 3)
			{
				var a = vertices[triangles[t]];
				var b = vertices[triangles[t + 1]];
				var c = vertices[triangles[t + 2]];
				var minX = Mathf.Min(a.x, Mathf.Min(b.x, c.x));
				var maxX = Mathf.Max(a.x, Mathf.Max(b.x, c.x));
				var minZ = Mathf.Min(a.z, Mathf.Min(b.z, c.z));
				var maxZ = Mathf.Max(a.z, Mathf.Max(b.z, c.z));
				if (Mathf.Max(Mathf.Abs(minX), Mathf.Abs(maxX), Mathf.Abs(minZ), Mathf.Abs(maxZ)) > radius + 16) continue;
				for (var x = Mathf.FloorToInt(minX / Cell); x <= Mathf.FloorToInt(maxX / Cell); x++)
				for (var z = Mathf.FloorToInt(minZ / Cell); z <= Mathf.FloorToInt(maxZ / Cell); z++)
				{
					if (!_cells.TryGetValue((x, z), out var list)) _cells[(x, z)] = list = new List<int>();
					list.Add(t);
				}
			}
		}

		public double Interpolate(Vector2 p, float[] heights)
		{
			if (_cells.TryGetValue((Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell)), out var list))
			{
				foreach (var t in list)
				{
					var a = _vertices[_triangles[t]];
					var b = _vertices[_triangles[t + 1]];
					var c = _vertices[_triangles[t + 2]];
					double x1 = a.x, y1 = a.z, x2 = b.x, y2 = b.z, x3 = c.x, y3 = c.z;
					var det = (y2 - y3) * (x1 - x3) + (x3 - x2) * (y1 - y3);
					var l1 = ((y2 - y3) * (p.x - x3) + (x3 - x2) * (p.y - y3)) / det;
					var l2 = ((y3 - y1) * (p.x - x3) + (x1 - x3) * (p.y - y3)) / det;
					var l3 = 1 - l1 - l2;
					if (l1 >= -1e-6 && l2 >= -1e-6 && l3 >= -1e-6)
					{
						return l1 * heights[_triangles[t]] + l2 * heights[_triangles[t + 1]] + l3 * heights[_triangles[t + 2]];
					}
				}
			}

			throw new InvalidOperationException($"No clipmap triangle under ({p.x}, {p.y}).");
		}
	}
}
