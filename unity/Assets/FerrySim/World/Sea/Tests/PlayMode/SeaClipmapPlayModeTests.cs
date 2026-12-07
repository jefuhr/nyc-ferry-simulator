using System;
using System.Collections;
using System.Collections.Generic;
using CesiumForUnity;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.HarborWater;
using FerrySim.World.HarborTiles;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.TestTools;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The real clipmap and patches under a Cesium georeference, far from the world origin. Failure modes: the clipmap off
	/// the still water, patch and clipmap world coordinates that disagree (seams), positions that move with a floating
	/// origin shift, allocation in the per-frame path, and a calm sea that still clips the patches.
	/// </summary>
	public class SeaClipmapPlayModeTests
	{
		internal const double CameraNorth = -17336.4;
		internal const double CameraEast = 9104.7;

		private GameObject _root;
		private CesiumGeoreference _geo;
		private HarborWaterService _water;
		private HarborWaterPatch _west;
		private HarborWaterPatch _east;
		private SeaClipmap _clipmap;

		[SetUp]
		public void SetUp()
		{
			_root = new GameObject("sea-playmode");
			_geo = _root.AddComponent<CesiumGeoreference>();
			var origin = LocalTangentPlane.World.ToGeodetic(CameraNorth, CameraEast);
			_geo.SetOriginLongitudeLatitudeHeight(origin.LongitudeDegrees, origin.LatitudeDegrees, -32);
			_water = SeaFixtures.Water(-19000, 7000, 16);
			_west = Patch("west", -190, 70, 40, 20);
			_east = Patch("east", -190, 90, 40, 20);
			var host = new GameObject("sea clipmap");
			host.transform.SetParent(_root.transform, false);
			_clipmap = host.AddComponent<SeaClipmap>();
			_clipmap.Configure(_water, new[] { _west, _east }, null);
			_clipmap.FollowsCamera = false;
		}

		[TearDown]
		public void TearDown()
		{
			WaterDiagnostics.Off = WaterDiagnostics.Pieces.None;
			UnityEngine.Object.Destroy(_root);
			SeaWakeHook.Clear();
			SeaShaderState.UploadOff();
		}

		private HarborWaterPatch Patch(string name, int firstNorth, int firstEast, int rows, int columns)
		{
			var host = new GameObject("water " + name);
			host.transform.SetParent(_root.transform, false);
			var patch = host.AddComponent<HarborWaterPatch>();
			patch.Configure(_water, firstNorth, firstEast, rows, columns, null);
			return patch;
		}

		private double3 Ecef(Transform transform, Vector3 local) =>
			_geo.TransformUnityPositionToEarthCenteredEarthFixed((double3)(float3)_geo.transform.InverseTransformPoint(transform.TransformPoint(local)));

		[UnityTest]
		public IEnumerator Clipmap_SitsOnTheStillWater_AndStaysPutThroughAnOriginShift()
		{
			var sea = new SyntheticSea(1e-6) { Time = 600 };
			_clipmap.Source = sea;
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			yield return null;
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.Drawing, Is.True);
			Assert.That(_clipmap.CenterNorth, Is.EqualTo(SeaClipmapLayout.Snap(CameraNorth)));

			var vertices = _clipmap.Mesh.vertices;
			var samples = new List<(Vector3 Local, double3 Expected)>();
			for (var i = 0; i < vertices.Length; i += 211)
			{
				var v = vertices[i];
				var rel = SeaSurfaceEvaluator.Relative(_clipmap.Frame.Axes, v.x, v.z);
				var local = new Vector3(v.x, v.y + SeaSurfaceEvaluator.StillHeight(_clipmap.State, rel), v.z);
				_clipmap.Frame.ToWorld(v.x, v.z, out var east, out var north);
				var expected = WaterFrame.Ecef(north, east, _water.EllipsoidalHeight(north, east, sea.Time));
				samples.Add((local, expected));
			}

			var worst = 0.0;
			foreach (var (local, expected) in samples)
			{
				worst = Math.Max(worst, math.distance(Ecef(_clipmap.transform, local), expected));
			}

			Debug.Log($"Clipmap still water vs datum plus tide: worst {worst * 1000:F2} mm over {samples.Count} vertices");
			Assert.That(worst, Is.LessThan(0.02), "the 2 cm still-water rule");

			// A floating-origin shift of 150 m moves the Unity frame, not the water.
			var driver = new GameObject("origin driver");
			driver.transform.SetParent(_root.transform, false);
			var anchor = driver.AddComponent<CesiumGlobeAnchor>();
			var shift = driver.AddComponent<HarborOriginShift>();
			anchor.positionGlobeFixed = WaterFrame.Ecef(CameraNorth + 150, CameraEast, -32);
			shift.Configure(_geo, anchor, 100);
			var patchBefore = Ecef(_west.transform, _west.Mesh.vertices[5]);
			var frameBefore = _west.RendererFrame;
			Assert.That(shift.Advance(), Is.True, "the origin moved");
			yield return null;
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.SnapCount, Is.Zero, "the camera did not move in the world, so the clipmap did not snap");
			var after = 0.0;
			foreach (var (local, expected) in samples)
			{
				after = Math.Max(after, math.distance(Ecef(_clipmap.transform, local), expected));
			}

			Assert.That(after, Is.LessThan(0.02));
			Assert.That(math.distance(Ecef(_west.transform, _west.Mesh.vertices[5]), patchBefore), Is.LessThan(0.002));
			Assert.That(_west.RendererFrame.OriginEast, Is.EqualTo(frameBefore.OriginEast), "shader coordinates do not depend on the Unity origin");
		}

		[UnityTest]
		public IEnumerator PatchesAndClipmap_UseTheSameWorldCoordinates_AcrossTheirEdges()
		{
			_clipmap.Source = new SyntheticSea(1e-6) { Time = 10 };
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			yield return null;
			Assert.That(_west.RendererFrame.MaxResidual, Is.LessThan(0.005), "a patch's object space is linear in world north/east");
			Assert.That(_east.RendererFrame.MaxResidual, Is.LessThan(0.005));

			// Shared edge nodes of the two patches (east = 9000 m) get the same world coordinates from both.
			var shared = 0;
			foreach (var a in _west.Mesh.vertices)
			{
				_west.RendererFrame.ToWorld(a.x, a.z, out var ea, out var na);
				if (Math.Abs(ea - 9000) > 0.5)
				{
					continue;
				}

				foreach (var b in _east.Mesh.vertices)
				{
					_east.RendererFrame.ToWorld(b.x, b.z, out var eb, out var nb);
					if (Math.Abs(eb - ea) < 0.5 && Math.Abs(nb - na) < 0.5)
					{
						Assert.That(Math.Sqrt((ea - eb) * (ea - eb) + (na - nb) * (na - nb)), Is.LessThan(0.001));
						Assert.That(Math.Abs(na - Math.Round(na / 100) * 100), Is.LessThan(0.005), "on the 100 m lattice");
						shared++;
					}
				}
			}

			Assert.That(shared, Is.EqualTo(41), "every node of the common edge");

			// The clipmap reads the same world coordinates at the same physical points as the patches.
			var worst = 0.0;
			foreach (var patch in new[] { _west, _east })
			{
				foreach (var v in patch.Mesh.vertices)
				{
					var ecef = patch.Frame.ToEcef(v);
					var local = _clipmap.Anchor.ToLocal(ecef);
					if (Math.Max(Math.Abs(local.x), Math.Abs(local.z)) > SeaClipmapLayout.HalfSize)
					{
						continue;
					}

					patch.RendererFrame.ToWorld(v.x, v.z, out var ep, out var np);
					_clipmap.Frame.ToWorld(local.x, local.z, out var ec, out var nc);
					worst = Math.Max(worst, Math.Sqrt((ep - ec) * (ep - ec) + (np - nc) * (np - nc)));
				}
			}

			Debug.Log($"Patch vs clipmap world coordinates at common points: worst {worst * 1000:F2} mm");
			Assert.That(worst, Is.LessThan(0.005));

			// Inside the clipmap square, every patch cell is one the clipmap draws.
			var state = _clipmap.State;
			for (var de = -560.0; de <= 560; de += 40)
			{
				for (var dn = -560.0; dn <= 560; dn += 40)
				{
					Assert.That(SeaSurfaceEvaluator.Covered(state, new Vector2((float)de, (float)dn)), Is.True, $"({de}, {dn})");
				}
			}
		}

		[UnityTest]
		public IEnumerator CalmOrMissingSea_HidesTheClipmap_AndLeavesThePatchesWhole()
		{
			_clipmap.Source = null;
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.Drawing, Is.False);
			Assert.That(_clipmap.GetComponent<MeshRenderer>().enabled, Is.False);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId).y, Is.Zero, "patches are not clipped");

			_clipmap.Source = new SyntheticSea(0) { Time = 5 };
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.Drawing, Is.False, "a calm sea draws no clipmap");

			_clipmap.Source = new SyntheticSea { Time = 5 };
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.Drawing, Is.True);
			Assert.That(_clipmap.GetComponent<MeshRenderer>().enabled, Is.True);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId).y, Is.EqualTo(1f));
			Assert.That(Shader.GetGlobalFloat(WaterRendererFrame.TimeId), Is.EqualTo(5f), "the water runs on the source's simulation time");

			_clipmap.enabled = false;
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId).y, Is.Zero, "disabling the clipmap unclips the patches");
			yield return null;
		}

		[UnityTest]
		public IEnumerator CalmSea_WithAWake_DrawsTheStillWaterAndTheWake()
		{
			// Calm air, a wake: the clipmap must carry the wake, with no waves and the patches clipped under it.
			_clipmap.Source = new SyntheticSea(0) { Time = 7 };
			SeaWakeHook.Set(Texture2D.blackTexture, CameraNorth - 200, CameraEast - 200, 400, 400);
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.Drawing, Is.True, "a wake on calm water needs the clipmap");
			Assert.That(_clipmap.GetComponent<MeshRenderer>().enabled, Is.True);
			Assert.That(_clipmap.State.Params.x, Is.Zero, "no wave components in calm air");
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId).y, Is.EqualTo(1f), "the patches are clipped under the clipmap");
			Assert.That(Shader.GetGlobalVector(SeaWakeHook.RectId).z, Is.GreaterThan(0f), "the wake rectangle is uploaded");
			Assert.That(Shader.GetGlobalFloat(WaterRendererFrame.TimeId), Is.EqualTo(7f), "the water runs on the source's simulation time");

			// Still water only: every vertex sits on the datum plus tide at the source's time.
			var vertices = _clipmap.Mesh.vertices;
			var worst = 0.0;
			for (var i = 0; i < vertices.Length; i += 211)
			{
				var v = vertices[i];
				var rel = SeaSurfaceEvaluator.Relative(_clipmap.Frame.Axes, v.x, v.z);
				Assert.That(SeaSurfaceEvaluator.Elevation(_clipmap.State, _clipmap.Frame.Axes, v.x, v.z, true), Is.Zero);
				var local = new Vector3(v.x, v.y + SeaSurfaceEvaluator.StillHeight(_clipmap.State, rel), v.z);
				_clipmap.Frame.ToWorld(v.x, v.z, out var east, out var north);
				worst = Math.Max(worst, math.distance(Ecef(_clipmap.transform, local), WaterFrame.Ecef(north, east, _water.EllipsoidalHeight(north, east, 7))));
			}

			Assert.That(worst, Is.LessThan(0.02), "still water under the wake");

			// The wake goes: calm again, the clipmap hides and the patches draw whole.
			SeaWakeHook.Clear();
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.Drawing, Is.False, "calm air and no wake draw no clipmap");
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId).y, Is.Zero);
			yield return null;
		}

		[UnityTest]
		public IEnumerator WakeWithoutASource_KeepsTheClipmapOff()
		{
			// With no source there is no simulation clock for the tide, so the clipmap cannot match the patches: it stays off.
			_clipmap.Source = null;
			SeaWakeHook.Set(Texture2D.blackTexture, CameraNorth - 200, CameraEast - 200, 400, 400);
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.Drawing, Is.False);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId).y, Is.Zero);
			yield return null;
		}

		[UnityTest]
		public IEnumerator ShipPatch_FollowsTheShip_DrawsInsteadOfTheClipmapUnderIt_AndIsGoneWithoutAShip()
		{
			var sea = new SyntheticSea { Time = 600 };
			_clipmap.Source = sea;
			const double shipNorth = CameraNorth + 41.3, shipEast = CameraEast - 17.8;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			Assert.That(_clipmap.Drawing, Is.True);
			Assert.That(_clipmap.ShipPatchDrawing, Is.True);
			Assert.That(_clipmap.ShipPatchRenderer.enabled, Is.True);
			Assert.That(_clipmap.ShipPatchRenderer.transform.parent, Is.SameAs(_clipmap.transform), "drawn in the clipmap's object space");
			Assert.That(_clipmap.ShipPatchRenderer.gameObject.layer, Is.EqualTo(WorldLayers.Water));
			SeaShipPatch.BuildDrawn(out var drawnVertices, out var drawnTriangles);
			Assert.That(_clipmap.ShipPatchMesh.vertexCount, Is.EqualTo(drawnVertices.Length), "the drawn mesh, corners dropped and ordered for the GPU");
			Assert.That(_clipmap.ShipPatchMesh.GetIndexCount(0), Is.EqualTo((uint)drawnTriangles.Length));
			var block = new MaterialPropertyBlock();
			_clipmap.ShipPatchRenderer.GetPropertyBlock(block);
			Assert.That(block.GetVector(WaterRendererFrame.FlagsId), Is.EqualTo(new Vector4(1, 0, 1, 1)), "a clipmap renderer, the own-ship patch");
			_clipmap.GetComponent<MeshRenderer>().GetPropertyBlock(block);
			Assert.That(block.GetVector(WaterRendererFrame.FlagsId), Is.EqualTo(new Vector4(1, 0, 1, 0)), "the clipmap itself");

			// The centre on the half-metre lattice nearest the ship in the clipmap's object space; the shader gets the ship.
			var rel = new Vector2((float)(shipEast - _clipmap.CenterEast), (float)(shipNorth - _clipmap.CenterNorth));
			var c = _clipmap.State.ClipInverse;
			var local = new Vector2(c.x * rel.x + c.y * rel.y, c.z * rel.x + c.w * rel.y);
			Assert.That(_clipmap.ShipPatchCentre, Is.EqualTo(SeaShipPatch.Centre(local)));
			var patch = Shader.GetGlobalVector(SeaShaderState.PatchId);
			Assert.That(patch.x, Is.EqualTo(_clipmap.ShipPatchCentre.x));
			Assert.That(patch.y, Is.EqualTo(_clipmap.ShipPatchCentre.y));
			Assert.That(patch.z, Is.EqualTo(rel.x).Within(1e-4f));
			Assert.That(patch.w, Is.EqualTo(rel.y).Within(1e-4f));
			Assert.That(Shader.GetGlobalVector(SeaShaderState.PatchShapeId), Is.EqualTo(SeaShipPatch.Shape));

			// The patch at the ship lands on the world point the ship is at.
			var centreWorld = Ecef(_clipmap.ShipPatchRenderer.transform, new Vector3(local.x, 0f, local.y));
			_clipmap.Frame.ToWorld(local.x, local.y, out var east, out var north);
			Assert.That(north, Is.EqualTo(shipNorth).Within(0.01));
			Assert.That(east, Is.EqualTo(shipEast).Within(0.01));
			Assert.That(math.distance(centreWorld, Ecef(_clipmap.transform, new Vector3(local.x, 0f, local.y))), Is.LessThan(1e-3));

			// No own ship (the slice, a free camera with no hull, before a run starts): no patch, in the shader too.
			_clipmap.UpdateSea(CameraNorth, CameraEast);
			Assert.That(_clipmap.ShipPatchDrawing, Is.False);
			Assert.That(_clipmap.ShipPatchRenderer.enabled, Is.False);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.PatchShapeId), Is.EqualTo(Vector4.zero));

			// A ship beyond the clipmap's full waves, or not a number: no patch.
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, CameraNorth + 390, CameraEast);
			Assert.That(_clipmap.ShipPatchDrawing, Is.False);
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, double.NaN, CameraEast);
			Assert.That(_clipmap.ShipPatchDrawing, Is.False);

			// Calm air and no wake: nothing draws, the patch neither.
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			Assert.That(_clipmap.ShipPatchDrawing, Is.True);
			_clipmap.Source = null;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			Assert.That(_clipmap.ShipPatchDrawing, Is.False);
			Assert.That(_clipmap.ShipPatchRenderer.enabled, Is.False);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.PatchShapeId), Is.EqualTo(Vector4.zero));

			// The camera-following path carries the own ship it is given, and stops when it is cleared.
			_clipmap.Source = sea;
			_clipmap.FollowsCamera = true;
			var cameraObject = new GameObject("patch camera");
			cameraObject.transform.SetParent(_root.transform, false);
			var camera = cameraObject.AddComponent<Camera>();
			camera.enabled = false;
			cameraObject.transform.position = _geo.transform.TransformPoint((Vector3)(float3)_geo.TransformEarthCenteredEarthFixedPositionToUnity(WaterFrame.Ecef(CameraNorth, CameraEast, 0)));
			_clipmap.ViewCamera = camera;
			_clipmap.SetOwnShip(shipNorth, shipEast);
			yield return null;
			Assert.That(_clipmap.ShipPatchDrawing, Is.True);
			_clipmap.ClearOwnShip();
			yield return null;
			Assert.That(_clipmap.ShipPatchDrawing, Is.False);
		}

		[UnityTest]
		public IEnumerator DiagnosticSwitches_TakeOutTheClipmapOrTheShipPatch_OnlyWhenTheBenchmarkAsks()
		{
			_clipmap.Source = new SyntheticSea { Time = 600 };
			const double shipNorth = CameraNorth + 41.3, shipEast = CameraEast - 17.8;
			WaterDiagnostics.Off = WaterDiagnostics.Pieces.ShipPatch;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			Assert.That(_clipmap.Drawing, Is.True);
			Assert.That(_clipmap.ShipPatchDrawing, Is.False, "ship-patch off: the clipmap draws under the hull");
			Assert.That(_clipmap.ShipPatchRenderer.enabled, Is.False);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.PatchShapeId), Is.EqualTo(Vector4.zero));

			WaterDiagnostics.Off = WaterDiagnostics.Pieces.Clipmap;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			Assert.That(_clipmap.Drawing, Is.False, "clipmap off: the patches draw as without a sea");
			Assert.That(_clipmap.ShipPatchDrawing, Is.False);
			Assert.That(_clipmap.GetComponent<MeshRenderer>().enabled, Is.False);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId).y, Is.Zero, "the patches' clip is off");

			WaterDiagnostics.Off = WaterDiagnostics.Pieces.None;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			Assert.That(_clipmap.Drawing, Is.True);
			Assert.That(_clipmap.ShipPatchDrawing, Is.True);
			yield return null;
		}

		[UnityTest]
		public IEnumerator ShipPatch_StaysPutThroughAnOriginShift()
		{
			_clipmap.Source = new SyntheticSea { Time = 600 };
			const double shipNorth = CameraNorth + 75.2, shipEast = CameraEast + 3.3;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			yield return null;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			var centre = _clipmap.ShipPatchCentre;
			var patch = Shader.GetGlobalVector(SeaShaderState.PatchId);
			var corner = new Vector3(centre.x + SeaShipPatch.HalfSize, 0f, centre.y - SeaShipPatch.HalfSize);
			var before = Ecef(_clipmap.ShipPatchRenderer.transform, corner);

			var driver = new GameObject("origin driver");
			driver.transform.SetParent(_root.transform, false);
			var anchor = driver.AddComponent<CesiumGlobeAnchor>();
			var shift = driver.AddComponent<HarborOriginShift>();
			anchor.positionGlobeFixed = WaterFrame.Ecef(CameraNorth + 150, CameraEast, -32);
			shift.Configure(_geo, anchor, 100);
			Assert.That(shift.Advance(), Is.True, "the origin moved");
			yield return null;
			_clipmap.UpdateSea(CameraNorth, CameraEast, true, shipNorth, shipEast);
			Assert.That(_clipmap.SnapCount, Is.Zero);
			Assert.That(_clipmap.ShipPatchCentre, Is.EqualTo(centre), "the patch's grid does not move with the Unity origin");
			Assert.That(Shader.GetGlobalVector(SeaShaderState.PatchId), Is.EqualTo(patch));
			Assert.That(math.distance(Ecef(_clipmap.ShipPatchRenderer.transform, corner), before), Is.LessThan(0.002), "the patch stays put in the world");
		}

		[UnityTest]
		public IEnumerator ShipPatchUpdates_DoNotAllocate_Over300Frames()
		{
			_time = 1000.0;
			_north = CameraNorth;
			var core = SeaFixtures.CoreSea(-19000, 7000, 16, 10, out _);
			_clipmap.Source = new WindSeaComponentSource(core, -19000, 7000, 250, () => _time);
			_withShip = true;
			try
			{
				Frames(20);
				CalibrateAllocationRecorder();
				var snapsBefore = _clipmap.SnapCount;
				var recorder = BeginAllocations();
				Frames(300);
				var allocations = EndAllocations(recorder);
				Debug.Log($"Sea clipmap with the own-ship patch: 300 frames, {_clipmap.SnapCount - snapsBefore} snaps, {allocations} GC.Alloc samples, last update {_clipmap.LastUpdateMilliseconds:F3} ms");
				Assert.That(_clipmap.SnapCount - snapsBefore, Is.GreaterThan(50));
				Assert.That(_clipmap.ShipPatchDrawing, Is.True);
				Assert.That(allocations, Is.Zero, "calibrated main-thread GC.Alloc samples");
			}
			finally
			{
				_withShip = false;
			}

			yield return null;
		}

		private double _time;
		private double _north;
		private bool _withShip;

		[UnityTest]
		public IEnumerator ClipmapUpdatesAndSourceUploads_DoNotAllocate_Over300Frames()
		{
			_time = 1000.0;
			_north = CameraNorth;
			var core = SeaFixtures.CoreSea(-19000, 7000, 16, 10, out _);
			_clipmap.Source = new WindSeaComponentSource(core, -19000, 7000, 250, () => _time);
			SeaWakeHook.Set(Texture2D.blackTexture, CameraNorth - 200, CameraEast - 200, 400, 400);
			try
			{
				Frames(20);
				CalibrateAllocationRecorder();
				var snapsBefore = _clipmap.SnapCount;
				var recorder = BeginAllocations();
				Frames(300);
				var allocations = EndAllocations(recorder);
				Debug.Log($"Sea clipmap: 300 frames, {_clipmap.SnapCount - snapsBefore} snaps, {allocations} GC.Alloc samples, last update {_clipmap.LastUpdateMilliseconds:F3} ms");
				Assert.That(_clipmap.SnapCount - snapsBefore, Is.GreaterThan(50), "the camera crossed many snap boundaries");
				Assert.That(_clipmap.Drawing, Is.True);
				Assert.That(allocations, Is.Zero, "calibrated main-thread GC.Alloc samples");
			}
			finally
			{
				SeaWakeHook.Clear();
			}

			yield return null;
		}

		// One frame of the per-frame path: the clipmap following a moving camera (crossing snaps), the source fill and the
		// uploads, and the patches' tide updates.
		private void Frames(int count)
		{
			for (var i = 0; i < count; i++)
			{
				_time += 1.0 / 60.0;
				_north += 3.1;
				var east = CameraEast + 0.7 * (_north - CameraNorth);
				if (_withShip)
				{
					// The ship 75 m ahead of a chase camera, turning slowly.
					_clipmap.UpdateSea(_north, east, true, _north + 75 * Math.Cos(i * 0.01), east + 75 * Math.Sin(i * 0.01));
				}
				else
				{
					_clipmap.UpdateSea(_north, east);
				}
				_west.UpdateWater(_time);
				_east.UpdateWater(_time);
			}
		}

		internal static Recorder BeginAllocations()
		{
			var recorder = Recorder.Get("GC.Alloc");
			recorder.enabled = false;
			recorder.FilterToCurrentThread();
			recorder.enabled = true;
			return recorder;
		}

		internal static int EndAllocations(Recorder recorder)
		{
			recorder.enabled = false;
			recorder.CollectFromAllThreads();
			return recorder.sampleBlockCount;
		}

		internal static void CalibrateAllocationRecorder()
		{
			var chars = new char[8];
			var recorder = BeginAllocations();
			var value = new string(chars);
			var count = EndAllocations(recorder);
			GC.KeepAlive(value);
			Assert.That(count, Is.EqualTo(1), "positive control: one deliberate string allocation");
		}
	}
}
