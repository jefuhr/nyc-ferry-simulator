using System;
using System.Collections.Generic;
using System.Diagnostics;
using CesiumForUnity;
using FerrySim.HarborWater;
using FerrySim.World;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The near-field sea: one camera-following mesh (<see cref="SeaClipmapLayout"/>) under a <see cref="CesiumGlobeAnchor"/>,
	/// displaced in <c>FerrySim/Water</c> by the components an <see cref="ISeaComponentSource"/> supplies each frame.
	/// <para>
	/// The mesh centre snaps to an 8 m world grid around the camera; on each snap the anchor moves to the new centre with
	/// its axes along world east and north, and the still-water grid, the coverage mask and the per-renderer frame are
	/// rebuilt. Every frame the still water (datum plus the run's tide, the same gauge weights the 100 m patches bake) is
	/// sampled on the datum's own lattice nodes, the source fills the component table at the centre, and everything is
	/// uploaded as shader globals. The clipmap draws only the 100 m cells the harbor patches draw, and the patches skip
	/// their fragments inside its square, so the two never overlap or z-fight. A calm sea with a wake set on
	/// <see cref="SeaWakeHook"/> still draws: the still water plus the wake. With no source (no clock for the tide), or a
	/// calm sea and no wake, the clipmap hides itself and the patches draw everything exactly as before.
	/// </para>
	/// <para>
	/// Given the own ship's drawn position (<see cref="UpdateSea(double, double, bool, double, double)"/>), a child
	/// renderer draws the own-ship patch (<see cref="SeaShipPatch"/>) in the clipmap's object space with the same
	/// material: the water within 2 cm of the core around the hull. Inside its seam the clipmap's fragments give way to
	/// it. Without an own ship (the slice, a free camera with no hull, before a run starts) there is no patch.
	/// </para>
	/// Nothing here allocates per frame. Never supplies depth or contact geometry.
	/// </summary>
	[DisallowMultipleComponent]
	[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer), typeof(CesiumGlobeAnchor))]
	public sealed class SeaClipmap : MonoBehaviour
	{
		private static Vector3[] _layoutVertices;
		private static int[] _layoutTriangles;
		private static Vector3[] _patchVertices;
		private static int[] _patchTriangles;

		[SerializeField] private Camera viewCamera;

		private readonly SeaComponentTable _table = new SeaComponentTable();
		private readonly SeaDetailFrame _detail = new SeaDetailFrame();
		private readonly SeaShaderState _state = new SeaShaderState();
		private static readonly Unity.Profiling.ProfilerMarker UpdateMarker = new Unity.Profiling.ProfilerMarker("FerrySim.Sea.Clipmap");
		private readonly Stopwatch _watch = new Stopwatch();
		private readonly double[] _stillDatum = new double[SeaShaderState.StillGridSize * SeaShaderState.StillGridSize];
		private double[] _stillWeights = Array.Empty<double>();
		private double[] _levels = Array.Empty<double>();
		private HarborWaterService _water;
		private IReadOnlyList<HarborWaterPatch> _patches;
		private CesiumGeoreference _georeference;
		private CesiumGlobeAnchor _anchor;
		private MeshRenderer _renderer;
		private MaterialPropertyBlock _block;
		private MaterialPropertyBlock _patchBlock;
		private MeshRenderer _patchRenderer;
		private Mesh _mesh;
		private Mesh _patchMesh;
		private bool _anchored;
		private long _stillRow = long.MinValue;
		private long _stillColumn = long.MinValue;
		private int _stillStep = 1;

		/// <summary>The source of the sea; null draws nothing (the patches stay as they were).</summary>
		public ISeaComponentSource Source { get; set; }

		/// <summary>
		/// The own ship's drawn reference point (world north/east) that <c>LateUpdate</c> passes to
		/// <see cref="UpdateSea(double, double, bool, double, double)"/>; see <see cref="SetOwnShip"/>.
		/// </summary>
		public bool HasOwnShip { get; private set; }

		public double OwnShipNorth { get; private set; }

		public double OwnShipEast { get; private set; }

		/// <summary>Whether <c>LateUpdate</c> follows the view camera. Tests turn it off and call <see cref="UpdateSea"/> directly.</summary>
		public bool FollowsCamera { get; set; } = true;

		/// <summary>The camera the clipmap follows; defaults to <see cref="Camera.main"/>.</summary>
		public Camera ViewCamera
		{
			get => viewCamera;
			set => viewCamera = value;
		}

		/// <summary>World north/east of the mesh centre: the camera's position snapped to the 8 m grid. Also the sea anchor.</summary>
		public double CenterNorth { get; private set; }

		public double CenterEast { get; private set; }

		/// <summary>The current object-space to world north/east mapping (origin = centre).</summary>
		public WaterRendererFrame Frame { get; private set; }

		/// <summary>The anchor's ECEF frame at the current centre.</summary>
		public WaterFrame Anchor { get; private set; }

		public SeaComponentTable Table => _table;

		public SeaShaderState State => _state;

		public Mesh Mesh => _mesh;

		/// <summary>The own-ship patch's mesh (<see cref="SeaShipPatch.BuildDrawn"/>), drawn moved to <see cref="ShipPatchCentre"/>.</summary>
		public Mesh ShipPatchMesh => _patchMesh;

		/// <summary>The own-ship patch's renderer, a child of the clipmap; enabled while <see cref="ShipPatchDrawing"/>.</summary>
		public MeshRenderer ShipPatchRenderer => _patchRenderer;

		/// <summary>True when the last update drew the own-ship patch.</summary>
		public bool ShipPatchDrawing { get; private set; }

		/// <summary>The own-ship patch's centre in the clipmap's object space (x east, y north), on its half-metre lattice.</summary>
		public Vector2 ShipPatchCentre { get; private set; }

		/// <summary>True when the last update drew waves (a source with at least one component).</summary>
		public bool Drawing { get; private set; }

		/// <summary>How many times the centre has moved.</summary>
		public int SnapCount { get; private set; }

		/// <summary>Main-thread cost of the last <see cref="UpdateSea"/>, milliseconds.</summary>
		public double LastUpdateMilliseconds { get; private set; }

		/// <summary>
		/// Binds the run's water and visual patches and the shared water material. Call again for each new run. The patches
		/// decide which 100 m cells the clipmap draws; without them the service's datum coverage does.
		/// </summary>
		public void Configure(HarborWaterService water, IReadOnlyList<HarborWaterPatch> patches, Material material, ISeaComponentSource source = null)
		{
			_water = water ?? throw new ArgumentNullException(nameof(water));
			_georeference = GetComponentInParent<CesiumGeoreference>();
			if (_georeference == null)
			{
				throw new InvalidOperationException("SeaClipmap must be parented below a CesiumGeoreference.");
			}

			_patches = patches;
			Source = source;
			_anchor = GetComponent<CesiumGlobeAnchor>();
			_anchor.detectTransformChanges = false;
			_anchor.adjustOrientationForGlobeWhenMoving = false;
			_renderer = GetComponent<MeshRenderer>();
			_renderer.sharedMaterial = material;
			WaterDiagnostics.Apply(material);
			_renderer.shadowCastingMode = ShadowCastingMode.Off;
			_renderer.receiveShadows = false;
			_renderer.lightProbeUsage = LightProbeUsage.Off;
			_renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
			gameObject.layer = WorldLayers.Water;
			_block ??= new MaterialPropertyBlock();
			if (_mesh == null)
			{
				BuildMesh();
			}

			ConfigureShipPatch(material);

			_levels = new double[water.GaugeCount];
			_stillWeights = new double[_stillDatum.Length * water.GaugeCount];
			_stillRow = long.MinValue;
			_stillColumn = long.MinValue;
			_anchored = false;
			Drawing = false;
			ShipPatchDrawing = false;
			_renderer.enabled = false;
			_patchRenderer.enabled = false;
		}

		/// <summary>
		/// Moves the clipmap to a camera position (world north/east) and refreshes the sea for this frame, with no own-ship
		/// patch. Normally called from <c>LateUpdate</c> with the view camera's position.
		/// </summary>
		public void UpdateSea(double cameraNorth, double cameraEast) => UpdateSea(cameraNorth, cameraEast, false, 0, 0);

		/// <summary>
		/// As <see cref="UpdateSea(double, double)"/>, and, when <paramref name="ownShip"/>, draws the own-ship patch around
		/// the hull's drawn reference point (world north/east): pass it whenever an own hull is drawn, live or replayed.
		/// </summary>
		public void UpdateSea(double cameraNorth, double cameraEast, bool ownShip, double shipNorth, double shipEast)
		{
			if (_water == null)
			{
				return;
			}

			_watch.Restart();
			using var marker = UpdateMarker.Auto();
			var north = SeaClipmapLayout.Snap(cameraNorth);
			var east = SeaClipmapLayout.Snap(cameraEast);
			if (!_anchored || north != CenterNorth || east != CenterEast)
			{
				Reanchor(north, east);
			}

			// The benchmark's diagnostic switch takes the clipmap out as if there were no sea.
			var source = WaterDiagnostics.IsOff(WaterDiagnostics.Pieces.Clipmap) ? null : Source;
			if (source != null)
			{
				source.Fill(CenterNorth, CenterEast, _table);
			}
			else
			{
				_table.Reset(CenterNorth, CenterEast, 0);
			}

			// Waves, or a wake on calm water. The source supplies the simulation time, so without one there is nothing to draw.
			Drawing = source != null && (_table.Count > 0 || SeaWakeHook.Active);
			if (Drawing)
			{
				_state.PackWaves(_table);
				_detail.Update(_table.AnchorNorth, _table.AnchorEast, _table.WindNorth, _table.WindEast, _table.Time);
				_state.PackWind(_table, _detail);
				UpdateStillWater(_table.Time);
				_state.Clip = new Vector4((float)SeaClipmapLayout.HalfSize, 1f, 0f, 0f);
				PlaceShipPatch(ownShip && !WaterDiagnostics.IsOff(WaterDiagnostics.Pieces.ShipPatch), shipNorth, shipEast);
				_state.Upload();
				SeaWakeHook.Upload(CenterNorth, CenterEast);
				WaterRendererFrame.SetSimulationTime(_table.Time);
			}
			else
			{
				ShipPatchDrawing = false;
				SeaShaderState.UploadOff();
			}

			_renderer.enabled = Drawing;
			_patchRenderer.enabled = ShipPatchDrawing;
			_watch.Stop();
			LastUpdateMilliseconds = _watch.Elapsed.TotalMilliseconds;
		}

		/// <summary>World north/east of a point given in the georeference's Unity space (horizontal part of its world NED offset).</summary>
		public static void WorldNorthEast(double3 ecef, out double north, out double east)
		{
			var offset = ecef - WorldAxes.OriginEcef;
			north = math.dot(offset, WorldAxes.North);
			east = math.dot(offset, WorldAxes.East);
		}

		private static readonly WaterFrame WorldAxes = WaterFrame.AtNorthEast(0, 0);

		private void LateUpdate()
		{
			if (_water == null || _georeference == null || !FollowsCamera)
			{
				return;
			}

			var view = viewCamera != null ? viewCamera : Camera.main;
			if (view == null)
			{
				return;
			}

			var local = _georeference.transform.InverseTransformPoint(view.transform.position);
			var ecef = _georeference.TransformUnityPositionToEarthCenteredEarthFixed((double3)(float3)local);
			WorldNorthEast(ecef, out var north, out var east);
			UpdateSea(north, east, HasOwnShip, OwnShipNorth, OwnShipEast);
		}

		/// <summary>Gives <c>LateUpdate</c> the own ship's drawn reference point (world north/east), so it draws the own-ship patch.</summary>
		public void SetOwnShip(double north, double east)
		{
			HasOwnShip = true;
			OwnShipNorth = north;
			OwnShipEast = east;
		}

		/// <summary>No own ship for <c>LateUpdate</c>: no own-ship patch.</summary>
		public void ClearOwnShip() => HasOwnShip = false;

		private void OnDisable()
		{
			Drawing = false;
			ShipPatchDrawing = false;
			if (_renderer != null)
			{
				_renderer.enabled = false;
			}

			if (_patchRenderer != null)
			{
				_patchRenderer.enabled = false;
			}

			SeaShaderState.UploadOff();
		}

		private void OnDestroy()
		{
			DestroySafely(_mesh);
			DestroySafely(_patchMesh);
		}

		private static void DestroySafely(UnityEngine.Object target)
		{
			if (target != null)
			{
				if (Application.isPlaying)
				{
					Destroy(target);
				}
				else
				{
					DestroyImmediate(target);
				}
			}
		}

		private void BuildMesh()
		{
			if (_layoutVertices == null)
			{
				SeaClipmapLayout.Build(out _layoutVertices, out _layoutTriangles);
			}

			var normals = new Vector3[_layoutVertices.Length];
			for (var i = 0; i < normals.Length; i++)
			{
				normals[i] = Vector3.up;
			}

			_mesh = new Mesh { name = "Sea clipmap", indexFormat = _layoutVertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
			_mesh.SetVertices(_layoutVertices);
			_mesh.SetNormals(normals);
			_mesh.SetTriangles(_layoutTriangles, 0);

			// The shader lifts the mesh to the still water (about 32 m below the ellipsoid here) and adds the waves.
			var half = (float)SeaClipmapLayout.HalfSize + 8f;
			_mesh.bounds = new Bounds(new Vector3(0f, -20f, 0f), new Vector3(2f * half, 200f, 2f * half));
			GetComponent<MeshFilter>().sharedMesh = _mesh;
		}

		private void ConfigureShipPatch(Material material)
		{
			if (_patchRenderer == null)
			{
				var host = new GameObject("Own-ship sea patch");
				host.transform.SetParent(transform, false);
				_patchRenderer = host.AddComponent<MeshRenderer>();
				var filter = host.AddComponent<MeshFilter>();
				if (_patchVertices == null)
				{
					SeaShipPatch.BuildDrawn(out _patchVertices, out _patchTriangles);
				}

				var normals = new Vector3[_patchVertices.Length];
				for (var i = 0; i < normals.Length; i++)
				{
					normals[i] = Vector3.up;
				}

				_patchMesh = new Mesh { name = "Own-ship sea patch", indexFormat = _patchVertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
				_patchMesh.SetVertices(_patchVertices);
				_patchMesh.SetNormals(normals);
				_patchMesh.SetTriangles(_patchTriangles, 0);

				// The shader moves the grid to its centre anywhere the clipmap has full waves.
				var half = (float)SeaClipmapLayout.FadeStart + 8f;
				_patchMesh.bounds = new Bounds(new Vector3(0f, -20f, 0f), new Vector3(2f * half, 200f, 2f * half));
				filter.sharedMesh = _patchMesh;
			}

			_patchRenderer.gameObject.layer = WorldLayers.Water;
			_patchRenderer.sharedMaterial = material;
			_patchRenderer.shadowCastingMode = ShadowCastingMode.Off;
			_patchRenderer.receiveShadows = false;
			_patchRenderer.lightProbeUsage = LightProbeUsage.Off;
			_patchRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
			_patchBlock ??= new MaterialPropertyBlock();
		}

		/// <summary>
		/// Places the own-ship patch for this frame: its centre on the half-metre lattice nearest the ship in the clipmap's
		/// object space, and the ship's world offset from the anchor for the shader's blend and seam. No patch without a
		/// ship, or where it would reach past the clipmap's full waves.
		/// </summary>
		private void PlaceShipPatch(bool ownShip, double shipNorth, double shipEast)
		{
			ShipPatchDrawing = false;
			_state.PatchShape = Vector4.zero;
			if (!ownShip || double.IsNaN(shipNorth + shipEast) || double.IsInfinity(shipNorth + shipEast))
			{
				return;
			}

			var relEast = shipEast - CenterEast;
			var relNorth = shipNorth - CenterNorth;
			if (Math.Abs(relEast) > SeaClipmapLayout.HalfSize || Math.Abs(relNorth) > SeaClipmapLayout.HalfSize)
			{
				return;
			}

			var inverse = _state.ClipInverse;
			var local = new Vector2((float)(inverse.x * relEast + inverse.y * relNorth), (float)(inverse.z * relEast + inverse.w * relNorth));
			var centre = SeaShipPatch.Centre(local);
			if (!SeaShipPatch.Fits(centre))
			{
				return;
			}

			ShipPatchCentre = centre;
			_state.Patch = new Vector4(centre.x, centre.y, (float)relEast, (float)relNorth);
			_state.PatchShape = SeaShipPatch.Shape;
			ShipPatchDrawing = true;
		}

		/// <summary>
		/// The clipmap's frame at a centre: the anchor (on the ellipsoid, axes along world east and north), the mapping of
		/// object x/z to world east/north measured at the still-water <paramref name="height"/>, and its inverse for the
		/// patches' clip test (world offset from the centre to object x/z).
		/// </summary>
		public static void ComputeFrame(double north, double east, double height, out WaterFrame anchor, out WaterRendererFrame frame, out Vector4 clipInverse)
		{
			anchor = WaterFrame.AlignedAtNorthEast(north, east);
			const double step = 50.0;
			var eastPlus = anchor.ToLocal(WaterFrame.Ecef(north, east + step, height));
			var eastMinus = anchor.ToLocal(WaterFrame.Ecef(north, east - step, height));
			var northPlus = anchor.ToLocal(WaterFrame.Ecef(north + step, east, height));
			var northMinus = anchor.ToLocal(WaterFrame.Ecef(north - step, east, height));
			var xPerEast = (eastPlus.x - eastMinus.x) / (2 * step);
			var zPerEast = (eastPlus.z - eastMinus.z) / (2 * step);
			var xPerNorth = (northPlus.x - northMinus.x) / (2 * step);
			var zPerNorth = (northPlus.z - northMinus.z) / (2 * step);
			var det = xPerEast * zPerNorth - xPerNorth * zPerEast;
			frame = new WaterRendererFrame(east, north, zPerNorth / det, -xPerNorth / det, -zPerEast / det, xPerEast / det);
			clipInverse = new Vector4((float)xPerEast, (float)xPerNorth, (float)zPerEast, (float)zPerNorth);
		}

		private void Reanchor(double north, double east)
		{
			if (_anchored)
			{
				SnapCount++;
			}

			_anchored = true;
			CenterNorth = north;
			CenterEast = east;
			var height = _water.Datum.TrySample(north, east, out var datum) ? datum : _stillDatum[0];
			ComputeFrame(north, east, height, out var anchor, out var frame, out var clipInverse);
			Anchor = anchor;
			Frame = frame;
			_state.ClipInverse = clipInverse;
			_anchor.localToGlobeFixedMatrix = Anchor.LocalToEcef;
			Frame.Apply(_renderer, _block, clipUnderSea: false, clipmap: true);
			Frame.Apply(_patchRenderer, _patchBlock, clipUnderSea: false, clipmap: true, shipPatch: true);

			UpdateCoverage(north, east);
			PlaceStillGrid(north, east);
		}

		private void UpdateCoverage(double north, double east)
		{
			var cell = SeaShaderState.CoverageCellSize;
			var firstNorth = (long)Math.Floor((north - SeaComponentTable.RequiredHalfSpan) / cell);
			var firstEast = (long)Math.Floor((east - SeaComponentTable.RequiredHalfSpan) / cell);
			const int cells = SeaShaderState.CoverageCells;
			for (var row = 0; row < cells; row++)
			{
				for (var column = 0; column < cells; column++)
				{
					var n = (int)(firstNorth + row);
					var e = (int)(firstEast + column);
					var covered = false;
					if (_patches != null)
					{
						for (var p = 0; p < _patches.Count && !covered; p++)
						{
							var patch = _patches[p];
							covered = patch != null && patch.CoversCell(n, e);
						}
					}
					else
					{
						covered = _water.CellCovered(n * cell, e * cell, cell);
					}

					var i = row * cells + column;
					var packed = _state.Coverage[i >> 2];
					packed[i & 3] = covered ? 1f : 0f;
					_state.Coverage[i >> 2] = packed;
				}
			}

			_state.CoverageGrid = new Vector4((float)(firstEast * cell - east), (float)(firstNorth * cell - north), (float)(1.0 / cell), cells);
		}

		private void PlaceStillGrid(double north, double east)
		{
			// Nodes on the datum's own lattice, so the shader's bilinear read reproduces the datum exactly.
			var lattice = _water.Datum.Lattice;
			const int size = SeaShaderState.StillGridSize;
			var span = 2 * SeaComponentTable.RequiredHalfSpan;
			_stillStep = Math.Max(1, (int)Math.Ceiling(span / ((size - 2) * lattice.CellSize)));
			var spacing = _stillStep * lattice.CellSize;
			var row0 = (long)Math.Floor((north - SeaComponentTable.RequiredHalfSpan - lattice.OriginNorth) / spacing) * _stillStep;
			var column0 = (long)Math.Floor((east - SeaComponentTable.RequiredHalfSpan - lattice.OriginEast) / spacing) * _stillStep;
			var originNorth = lattice.OriginNorth + row0 * lattice.CellSize;
			var originEast = lattice.OriginEast + column0 * lattice.CellSize;
			_state.StillGrid = new Vector4((float)(originEast - east), (float)(originNorth - north), (float)(1.0 / spacing), size - 1);
			if (row0 == _stillRow && column0 == _stillColumn)
			{
				return;
			}

			_stillRow = row0;
			_stillColumn = column0;
			for (var row = 0; row < size; row++)
			{
				for (var column = 0; column < size; column++)
				{
					var latticeRow = (int)Math.Max(0, Math.Min(lattice.Rows - 1, row0 + row * _stillStep));
					var latticeColumn = (int)Math.Max(0, Math.Min(lattice.Columns - 1, column0 + column * _stillStep));
					var i = row * size + column;
					_stillDatum[i] = lattice.Node(latticeRow, latticeColumn);
					_water.GaugeWeights(originNorth + row * spacing, originEast + column * spacing, _stillWeights, i * _water.GaugeCount);
				}
			}
		}

		private void UpdateStillWater(double time)
		{
			_water.SampleGaugeLevels(time, _levels);
			var gauges = _water.GaugeCount;
			for (var i = 0; i < _stillDatum.Length; i++)
			{
				var tide = 0.0;
				for (var gauge = 0; gauge < gauges; gauge++)
				{
					tide += _stillWeights[i * gauges + gauge] * _levels[gauge];
				}

				var packed = _state.Still[i >> 2];
				packed[i & 3] = (float)(_stillDatum[i] + tide);
				_state.Still[i >> 2] = packed;
			}
		}
	}
}
