using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using CesiumForUnity;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.Core.Sea;
using FerrySim.Core.Traffic;
using FerrySim.HarborWater;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
#if UNITY_EDITOR
using UnityEditor.SceneManagement;
#endif

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The own ship, a T-class hull, running north at 10 m/s through calm water in the Lower East River scene (loaded
	/// additively, its own water hidden, harbor water and the sea clipmap over the open Upper Bay), with a traffic vessel
	/// crossing astern of it heading east. The hull moves with the own ship's track as the wakes are drawn. Saves
	/// artifacts/unity/wake-crossing.png and wake-crossing-none.png (the same frame with no wake), and checks the pixels: the
	/// hull is in the shot, foam and waves astern of it, nothing ahead of it. The clipmap needs a sea to draw, so the wind sea
	/// is almost calm (1e-4 of the synthetic sea). Needs graphics: run without -nographics.
	/// </summary>
	public class WakeCrossingScreenshotTests
	{
		private const string ScenePath = "Assets/FerrySim/World/Scenes/LowerEastRiver.unity";
		private const int Width = 1280;
		private const int Height = 720;
		private const double Speed = 10.0;
		private const double Time = 600.0;
		private const double HullNorth = -2400.0;
		private const double HullEast = -600.0;

		private Scene _scene;
		private Camera _camera;
		private CameraRig _rig;
		private WorldFrame _frame;
		private GameObject _root;
		private HarborWaterService _water;
		private SeaClipmap _clipmap;
		private WakeRenderer _wakes;
		private GameObject _hull;
		private readonly List<UnityEngine.Object> _temporary = new List<UnityEngine.Object>();

		private static string ArtifactDirectory => Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..")), "artifacts", "unity");

		[UnitySetUp]
		public IEnumerator SetUp()
		{
#if UNITY_EDITOR
			var load = EditorSceneManager.LoadSceneAsyncInPlayMode(ScenePath, new LoadSceneParameters(LoadSceneMode.Additive));
			yield return load;
#else
			Assert.Fail("The wake screenshot test loads the scene through the editor.");
#endif
			_scene = SceneManager.GetSceneByPath(ScenePath);
			yield return null;
			var georeference = Find<CesiumGeoreference>();
			_frame = Find<WorldFrame>();
			_rig = Find<CameraRig>();
			_camera = _rig.GetComponent<Camera>();
			_camera.aspect = (float)Width / Height;
			var slice = Find<WaterSurface>();
			slice.GetComponent<MeshRenderer>().enabled = false;
			Find<SunController>().SetLocalTime(2026, 6, 15, 12.5);
			Directory.CreateDirectory(ArtifactDirectory);
			double datum;
			try
			{
				datum = slice.GeoidHeight(0, 0);
			}
			catch (Exception)
			{
				datum = -32.0;
			}

			_water = SeaFixtures.Water(-6250, -3250, 18, datum, slice.WaterLevelNavd88, 0.0);
			var material = slice.GetComponent<MeshRenderer>().sharedMaterial;
			_root = new GameObject("wake test water") { layer = WorldLayers.Water };
			_root.transform.SetParent(georeference.transform, false);
			var patchHost = new GameObject("water patch") { layer = WorldLayers.Water };
			patchHost.transform.SetParent(_root.transform, false);
			var patch = patchHost.AddComponent<HarborWaterPatch>();
			patch.Configure(_water, -60, -30, 40, 40, material);
			var clipmapHost = new GameObject("sea clipmap");
			clipmapHost.transform.SetParent(_root.transform, false);
			_clipmap = clipmapHost.AddComponent<SeaClipmap>();
			_clipmap.Configure(_water, new[] { patch }, material);
			_clipmap.ViewCamera = _camera;
			_clipmap.Source = new SyntheticSea(1e-4) { Time = Time };
			WaterRendererFrame.SetSimulationTime(Time);
			var wakeHost = new GameObject("wakes");
			wakeHost.transform.SetParent(_root.transform, false);
			_wakes = wakeHost.AddComponent<WakeRenderer>();
			var model = Resources.Load<GameObject>("FerrySimVessels/t-class/LOD0");
			Assert.That(model, Is.Not.Null, "the T-class model (Vessels/Resources)");
			_hull = UnityEngine.Object.Instantiate(model, _root.transform, true);
			_hull.name = "own ship";
		}

		[UnityTearDown]
		public IEnumerator TearDown()
		{
			foreach (var item in _temporary)
			{
				if (item != null) UnityEngine.Object.Destroy(item);
			}

			_temporary.Clear();
			if (_root != null) UnityEngine.Object.Destroy(_root);
			SeaWakeHook.Clear();
			SeaShaderState.UploadOff();
			if (_scene.IsValid() && _scene.isLoaded)
			{
				yield return SceneManager.UnloadSceneAsync(_scene);
			}
		}

		private T Find<T>() where T : Component
		{
			foreach (var root in _scene.GetRootGameObjects())
			{
				var found = root.GetComponentInChildren<T>(true);
				if (found != null) return found;
			}

			Assert.Fail($"{typeof(T).Name} not found in {ScenePath}");
			return null;
		}

		private Vector3 At(double north, double east, double above)
		{
			var position = LocalTangentPlane.World.ToGeodetic(north, east);
			var height = _water.EllipsoidalHeight(north, east, Time) + above;
			return _frame.transform.TransformPoint(WorldFrame.LocalFromGeodetic(position.LatitudeDegrees, position.LongitudeDegrees, height));
		}

		/// <summary>Pixel (from the bottom left) where a world point on the still water projects.</summary>
		private Vector2Int Pixel(double north, double east)
		{
			var viewport = _camera.WorldToViewportPoint(At(north, east, 0));
			Assert.That(viewport.z, Is.GreaterThan(0f), "point is in front of the camera");
			return new Vector2Int(Mathf.RoundToInt(viewport.x * Width), Mathf.RoundToInt(viewport.y * Height));
		}

		[UnityTest]
		public IEnumerator OwnShipRunningNorth_FoamAstern_NoneAhead()
		{
			// A traffic vessel heading east 140 m astern of the own ship, 150 m east of its track now: its wake crosses the own wake.
			var traffic = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(
				WakeTraffic.Through(366000001, HullNorth - 140, HullEast + 150, 8, Math.PI / 2, Time, 40))), 0, -1);
			_wakes.Configure(traffic, 26, 8, 1.5);

			// The camera 160 m astern and 120 m up, looking at the water just ahead of the hull.
			const double cameraNorth = HullNorth - 160, cameraEast = HullEast;
			_rig.CurrentMode = CameraRig.Mode.FreeFly;
			_rig.FreeFly.SetPoseLookingAt(At(cameraNorth, cameraEast, 120), At(HullNorth + 20, HullEast, 0));
			for (var i = 0; i < 4; i++)
			{
				yield return null;
			}

			// The last 70 s of the run, so the own track is full; the hull moves with it.
			for (var t = Time - 70; t <= Time + 1e-9; t += 0.25)
			{
				var north = HullNorth - Speed * (Time - t);
				PlaceHull(north, HullEast);
				_wakes.Render(t, true, north, HullEast, Speed, cameraNorth, cameraEast);
			}

			Assert.That(_wakes.Drawing, Is.True);
			Assert.That(_wakes.Sources.Count, Is.EqualTo(2), "the own ship and the crossing vessel");
			yield return null;
			Assert.That(_clipmap.Drawing, Is.True, "the clipmap draws (and carries the wake)");
			var with = Capture();
			Save(with, "wake-crossing.png");
			SeaWakeHook.Clear();
			yield return null;
			var without = Capture();
			Save(without, "wake-crossing-none.png");
			_hull.SetActive(false);
			yield return null;
			var bare = Capture();
			_hull.SetActive(true);

			// The hull: its own 30 m by 12 m box differs from the same frame without it.
			var hullBox = Box(HullNorth - 15, HullNorth + 15, HullEast - 6, HullEast + 6);
			var hullChanged = Changed(without, bare, hullBox, out _);
			Debug.Log($"Wake crossing: hull box {hullBox} changed {hullChanged:P1} with the hull shown");
			Assert.That(hullChanged, Is.GreaterThan(0.3), "the hull is in the shot");

			// Astern: the wedge from 30 m to 140 m behind the hull. Ahead: 25 m to 120 m ahead, 40 m either side of the track.
			var astern = Box(HullNorth - 140, HullNorth - 30, HullEast - 30, HullEast + 30);
			var ahead = Box(HullNorth + 25, HullNorth + 120, HullEast - 40, HullEast + 40);
			var asternChanged = Changed(with, without, astern, out var asternBrighter);
			var aheadChanged = Changed(with, without, ahead, out var aheadBrighter);
			Debug.Log($"Wake crossing: astern box {astern} changed {asternChanged:P2}, brighter {asternBrighter:P2}; ahead box {ahead} changed {aheadChanged:P3}, brighter {aheadBrighter:P3}");
			Assert.That(asternChanged, Is.GreaterThan(0.05), "waves and foam astern of the hull");
			Assert.That(asternBrighter, Is.GreaterThan(0.02), "foam astern of the hull");
			Assert.That(aheadChanged, Is.LessThan(0.002), "nothing ahead of the hull");
		}

		/// <summary>
		/// The own ship's foam from 14 m up, 35 m off its quarter: the turbulent band and the cusp line just astern, where the wake
		/// target's texel size shows. Saves artifacts/unity/wake-closeup-{resolution}.png and checks the band is in the shot.
		/// </summary>
		[UnityTest]
		public IEnumerator CloseUp_FoamBandAndCuspLine()
		{
			// Only the own ship: the one traffic vessel is far out of range.
			var traffic = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(
				WakeTraffic.Through(366000002, HullNorth + 5000, HullEast + 5000, 8, 0, Time, 40))), 0, -1);
			_wakes.Configure(traffic, 26, 8, 1.5);
			const double cameraNorth = HullNorth - 30, cameraEast = HullEast + 35;
			_rig.CurrentMode = CameraRig.Mode.FreeFly;
			_rig.FreeFly.SetPoseLookingAt(At(cameraNorth, cameraEast, 14), At(HullNorth - 45, HullEast, 0));
			for (var i = 0; i < 4; i++)
			{
				yield return null;
			}

			for (var t = Time - 70; t <= Time + 1e-9; t += 0.25)
			{
				var north = HullNorth - Speed * (Time - t);
				PlaceHull(north, HullEast);
				_wakes.Render(t, true, north, HullEast, Speed, cameraNorth, cameraEast);
			}

			Assert.That(_wakes.Sources.Count, Is.EqualTo(1), "the own ship only");
			yield return null;
			var with = Capture();
			Save(with, $"wake-closeup-{WakeRenderer.Resolution}.png");
			SeaWakeHook.Clear();
			yield return null;
			var without = Capture();

			// The band from 25 m to 70 m astern, 6 m either side of the track.
			var band = Box(HullNorth - 70, HullNorth - 25, HullEast - 6, HullEast + 6);
			var changed = Changed(with, without, band, out var brighter);
			Debug.Log($"Wake close-up ({WakeRenderer.Resolution} texels, {WakeRenderer.Texel:F2} m each): band box {band} changed {changed:P1}, brighter {brighter:P1}");
			Assert.That(brighter, Is.GreaterThan(0.2), "the foam band is in the shot");
		}

		/// <summary>Puts the hull's waterline origin on the water at (north, east), bow to the north.</summary>
		private void PlaceHull(double north, double east)
		{
			var here = At(north, east, 0);
			var forward = (At(north + 10, east, 0) - here).normalized;
			var up = (At(north, east, 10) - here).normalized;
			_hull.transform.SetPositionAndRotation(here, Quaternion.LookRotation(forward, up));
		}

		/// <summary>Screen rectangle (from the bottom left) around the projections of a world north/east box's corners.</summary>
		private RectInt Box(double south, double north, double west, double east)
		{
			var corners = new[] { Pixel(south, west), Pixel(south, east), Pixel(north, west), Pixel(north, east) };
			int xMin = Width, yMin = Height, xMax = 0, yMax = 0;
			foreach (var c in corners)
			{
				xMin = Math.Min(xMin, c.x);
				yMin = Math.Min(yMin, c.y);
				xMax = Math.Max(xMax, c.x);
				yMax = Math.Max(yMax, c.y);
			}

			xMin = Math.Max(0, xMin);
			yMin = Math.Max(0, yMin);
			xMax = Math.Min(Width, xMax);
			yMax = Math.Min(Height, yMax);
			Assert.That(xMax - xMin, Is.GreaterThan(10), "the box is in frame");
			Assert.That(yMax - yMin, Is.GreaterThan(10), "the box is in frame");
			return new RectInt(xMin, yMin, xMax - xMin, yMax - yMin);
		}

		/// <summary>Fraction of the box's pixels that differ by more than 15 of 255 summed over channels, and that got brighter by that much.</summary>
		private static double Changed(Texture2D a, Texture2D b, RectInt box, out double brighter)
		{
			var pa = a.GetPixels32();
			var pb = b.GetPixels32();
			var changed = 0;
			var lighter = 0;
			for (var y = box.yMin; y < box.yMax; y++)
			{
				for (var x = box.xMin; x < box.xMax; x++)
				{
					var p = pa[y * Width + x];
					var q = pb[y * Width + x];
					var difference = (p.r - q.r) + (p.g - q.g) + (p.b - q.b);
					if (Math.Abs(p.r - q.r) + Math.Abs(p.g - q.g) + Math.Abs(p.b - q.b) > 15) changed++;
					if (difference > 15) lighter++;
				}
			}

			var count = Math.Max(1, box.width * box.height);
			brighter = (double)lighter / count;
			return (double)changed / count;
		}

		private Texture2D Capture()
		{
			var target = RenderTexture.GetTemporary(Width, Height, 24);
			var previousTarget = _camera.targetTexture;
			var previousActive = RenderTexture.active;
			try
			{
				_camera.targetTexture = target;
				_camera.Render();
				RenderTexture.active = target;
				var texture = new Texture2D(Width, Height, TextureFormat.RGB24, false);
				_temporary.Add(texture);
				texture.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
				texture.Apply();
				return texture;
			}
			finally
			{
				_camera.targetTexture = previousTarget;
				RenderTexture.active = previousActive;
				RenderTexture.ReleaseTemporary(target);
			}
		}

		private static void Save(Texture2D texture, string name)
		{
			var path = Path.Combine(ArtifactDirectory, name);
			File.WriteAllBytes(path, texture.EncodeToPNG());
			Debug.Log("Wrote " + path);
		}
	}
}
