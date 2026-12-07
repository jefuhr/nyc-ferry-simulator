using System;
using System.Collections.Generic;
using CesiumForUnity;
using FerrySim.Sim;
using Unity.Mathematics;
using UnityEngine;

namespace FerrySim.HarborWater
{
	/// <summary>A curved water patch on the common 100 m world lattice, anchored once and updated from the runner's render time.</summary>
	[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer), typeof(CesiumGlobeAnchor))]
	public sealed class HarborWaterPatch : MonoBehaviour
	{

		/// <summary>Common world lattice spacing in metres.</summary>
		public const double Spacing = 100.0;
		private HarborWaterService _service;
		private VesselSimulationRunner _runner;
		private WaterNode[] _nodes;
		private double[] _weights;
		private double[] _levels;
		private Vector3[] _vertices;
		private static readonly Unity.Profiling.ProfilerMarker UpdateMarker = new Unity.Profiling.ProfilerMarker("FerrySim.HarborWater.PatchUpdate");
		private Mesh _mesh;
		private bool _updated;
		private bool[] _covered;
		private MaterialPropertyBlock _block;
		private int _firstNorth, _firstEast, _rows, _columns;

		/// <summary>Double-precision anchor and basis used to bake the patch.</summary>
		public WaterFrame Frame { get; private set; }

		/// <summary>The component-owned dynamic mesh, or null before configuration.</summary>
		public Mesh Mesh => _mesh;

		/// <summary>Number of unique corner nodes in this patch.</summary>
		public int NodeCount => _nodes?.Length ?? 0;

		/// <summary>
		/// How this patch's object space maps to world north/east, fitted over its baked nodes. The shader reads ripples
		/// (and, in the sea clipmap, waves) in these shared world coordinates, so adjacent patches line up.
		/// </summary>
		public WaterRendererFrame RendererFrame { get; private set; }

		/// <summary>First common-lattice row (north index) and column (east index), and the patch size in cells.</summary>
		public int FirstNorth => _firstNorth;

		public int FirstEast => _firstEast;

		public int Rows => _rows;

		public int Columns => _columns;

		/// <summary>Whether this patch draws the 100 m common-lattice cell with the given north and east indices.</summary>
		public bool CoversCell(int northIndex, int eastIndex)
		{
			var row = northIndex - _firstNorth;
			var column = eastIndex - _firstEast;
			return _covered != null && row >= 0 && row < _rows && column >= 0 && column < _columns && _covered[row * _columns + column];
		}

		/// <summary>Builds a patch using integer common-lattice coordinates, or rebinds its baked mesh when the datum and gauge layout match by value.</summary>
		public void Configure(HarborWaterService service, int firstNorth, int firstEast, int rows, int columns, Material material, VesselSimulationRunner runner = null)
		{
			if (service == null || rows < 1 || columns < 1 || rows > 40 || columns > 40)
			{
				throw new ArgumentException("A water patch needs a service and between 1 and 40 cells per side.");
			}

			if (GetComponentInParent<CesiumGeoreference>() == null)
			{
				throw new InvalidOperationException("HarborWaterPatch must be parented below a CesiumGeoreference.");
			}

			if (_mesh != null && firstNorth == _firstNorth && firstEast == _firstEast && rows == _rows && columns == _columns && SameLayout(service))
			{
				_service = service;
				_runner = runner;
				GetComponent<MeshRenderer>().sharedMaterial = material;
				ApplyRendererFrame();
				UpdateWater(0);
				return;
			}

			_service = service;
			_runner = runner;
			_firstNorth = firstNorth;
			_firstEast = firstEast;
			_rows = rows;
			_columns = columns;
			var north = firstNorth * Spacing;
			var east = firstEast * Spacing;
			Frame = WaterFrame.AtNorthEast(north + rows * Spacing * .5, east + columns * Spacing * .5);
			var anchor = GetComponent<CesiumGlobeAnchor>();
			anchor.detectTransformChanges = false;
			anchor.adjustOrientationForGlobeWhenMoving = false;
			anchor.positionGlobeFixed = Frame.OriginEcef;
			anchor.rotationEastUpNorth = quaternion.identity;
			var positions = new List<(double North, double East)>();
			var indices = new Dictionary<(int Row, int Column), int>();
			var triangles = new List<int>();
			var covered = new bool[rows * columns];
			int Node(int row, int column)
			{
				if (!indices.TryGetValue((row, column), out var index))
				{
					index = positions.Count;
					indices.Add((row, column), index);
					positions.Add((north + row * Spacing, east + column * Spacing));
				}

				return index;
			}

			for (var row = 0; row < rows; row++)
			{
				for (var column = 0; column < columns; column++)
				{
					if (!service.CellCovered(north + row * Spacing, east + column * Spacing, Spacing))
					{
						continue;
					}

					covered[row * columns + column] = true;
					var a = Node(row, column);
					var b = Node(row, column + 1);
					var c = Node(row + 1, column);
					var d = Node(row + 1, column + 1);
					triangles.Add(a);
					triangles.Add(c);
					triangles.Add(b);
					triangles.Add(b);
					triangles.Add(c);
					triangles.Add(d);
				}
			}

			_nodes = new WaterNode[positions.Count];
			_vertices = new Vector3[positions.Count];
			_weights = new double[positions.Count * service.GaugeCount];
			_levels = new double[service.GaugeCount];
			var normals = new Vector3[positions.Count];
			for (var i = 0; i < positions.Count; i++)
			{
				_nodes[i] = service.BakeNode(positions[i].North, positions[i].East, Frame, _weights, i * service.GaugeCount);
				var up = _nodes[i].Up;
				normals[i] = new Vector3((float)up.x, (float)up.y, (float)up.z);
			}

			_covered = covered;
			RendererFrame = positions.Count >= 3
				? WaterRendererFrame.Fit(positions.Count, i => _nodes[i].BasePosition.x, i => _nodes[i].BasePosition.z, i => positions[i].East, i => positions[i].North)
				: new WaterRendererFrame(east + columns * Spacing * .5, north + rows * Spacing * .5, 1, 0, 0, 1);

			if (_mesh != null)
			{
				ReleaseMesh();
			}

			_mesh = new Mesh
			{
				name = "Harbor water 100 m lattice"
			};
			_mesh.MarkDynamic();
			_updated = false;
			UpdateWater(0);
			_mesh.SetNormals(normals);
			_mesh.SetTriangles(triangles, 0);
			_mesh.bounds = new Bounds(Vector3.zero, new Vector3((float)(columns * Spacing + 10), 200, (float)(rows * Spacing + 10)));
			GetComponent<MeshFilter>().sharedMesh = _mesh;
			GetComponent<MeshRenderer>().sharedMaterial = material;
			ApplyRendererFrame();
		}

		private void ApplyRendererFrame()
		{
			_block ??= new MaterialPropertyBlock();
			RendererFrame.Apply(GetComponent<MeshRenderer>(), _block, clipUnderSea: true, clipmap: false);
		}

		private bool SameLayout(HarborWaterService service)
		{
			// Only geometry and normalized weights are reused. Samples and the scenario's time offset come from
			// the new service; equal gauge counts or shared object references alone do not prove a matching layout,
			// and neither do equal gauges under a different tide domain.
			var a = _service.Datum.Lattice;
			var b = service.Datum.Lattice;
			if (a.OriginNorth != b.OriginNorth || a.OriginEast != b.OriginEast || a.CellSize != b.CellSize || a.Rows != b.Rows || a.Columns != b.Columns)
			{
				return false;
			}
			for (var row = 0; row < a.Rows; row++)
			{
				for (var column = 0; column < a.Columns; column++)
				{
					if (a.Node(row, column) != b.Node(row, column) || a.CellActive(row, column) != b.CellActive(row, column)) return false;
				}
			}
			var before = _service.Environment.Pack.WaterLevelStations;
			var after = service.Environment.Pack.WaterLevelStations;
			if (before.Count != after.Count) return false;
			for (var i = 0; i < before.Count; i++)
			{
				if (before[i].Id != after[i].Id || before[i].North != after[i].North || before[i].East != after[i].East ||
					before[i].Latitude != after[i].Latitude || before[i].Longitude != after[i].Longitude) return false;
			}
			// The southern tide domain changes the weights as much as the gauges do.
			return HarborWaterService.SameDomain(_service.Environment.Pack.WaterLevelBlend, service.Environment.Pack.WaterLevelBlend);
		}

		/// <summary>
		/// Updates baked vertices and submits them without per-frame allocations or geodesy. With the benchmark's
		/// <see cref="WaterDiagnostics.Pieces.PatchTide"/> switch off, a patch that has been drawn once holds its heights.
		/// </summary>
		public void UpdateWater(double time)
		{
			if (_service == null || _mesh == null)
			{
				return;
			}

			if (_updated && WaterDiagnostics.IsOff(WaterDiagnostics.Pieces.PatchTide))
			{
				return;
			}

			using (UpdateMarker.Auto())
			{
				_service.SampleGaugeLevels(time, _levels);
				_service.UpdateNodes(_nodes, _weights, _levels, _vertices);
				_mesh.SetVertices(_vertices);
				_updated = true;
			}
		}

		private void LateUpdate()
		{
			if (_runner != null && _runner.IsInitialized)
			{
				UpdateWater(_runner.RenderTime);
				WaterRendererFrame.SetSimulationTime(_runner.RenderTime);
			}
		}

		private void ReleaseMesh()
		{
			if (Application.isPlaying)
			{
				Destroy(_mesh);
			}
			else
			{
				DestroyImmediate(_mesh);
			}
		}

		private void OnDestroy()
		{
			if (_mesh != null)
			{
				ReleaseMesh();
			}
		}
	}
}
