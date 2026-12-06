using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CesiumForUnity;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.HarborWater;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
#if UNITY_EDITOR
using UnityEditor.SceneManagement;
#endif

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// Draws harbor water patches and the sea clipmap in the Lower East River scene (loaded additively, its own water
	/// hidden) over the open Upper Bay south of the Battery, and saves artifacts/unity/sea-calm.png, sea-windy.png and
	/// sea-patch-seam.png. Checks: water fills the lower frame; with an almost calm sea the clipmap draws the same picture
	/// as the patches alone (no seam at its edge, the look of today); a windy sea has more luminance variance near the
	/// camera and the same water beyond the clipmap; two adjacent patches draw the same pixels as one patch over both; a paused
	/// simulation draws identical frames. Then measures the clipmap's main-thread and render cost into
	/// artifacts/unity/sea-performance.json. Needs graphics: run without -nographics.
	/// </summary>
	public class SeaScreenshotTests
	{
		private const string ScenePath = "Assets/FerrySim/World/Scenes/LowerEastRiver.unity";
		private const int Width = 1280;
		private const int Height = 720;

		private Scene _scene;
		private Camera _camera;
		private CameraRig _rig;
		private WorldFrame _frame;
		private GameObject _waterRoot;
		private HarborWaterService _water;
		private HarborWaterPatch _west;
		private HarborWaterPatch _east;
		private HarborWaterPatch _merged;
		private SeaClipmap _clipmap;
		private double _simTime;
		private WindSeaComponentSource _windy;
		private readonly List<UnityEngine.Object> _temporary = new List<UnityEngine.Object>();

		private static string ArtifactDirectory => Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..")), "artifacts", "unity");

		[UnitySetUp]
		public IEnumerator SetUp()
		{
#if UNITY_EDITOR
			var load = EditorSceneManager.LoadSceneAsyncInPlayMode(ScenePath, new LoadSceneParameters(LoadSceneMode.Additive));
			yield return load;
#else
			Assert.Fail("Sea screenshot tests load the scene through the editor.");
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

			// The slice's own NAVD88 offset and water level, so the bay water sits where the slice water did.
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
			_waterRoot = new GameObject("sea test water") { layer = WorldLayers.Water };
			_waterRoot.transform.SetParent(georeference.transform, false);
			_west = Patch("west", -30, 20, material);
			_east = Patch("east", -10, 20, material);
			_merged = Patch("merged", -30, 40, material);
			_merged.GetComponent<MeshRenderer>().enabled = false;
			var host = new GameObject("sea clipmap");
			host.transform.SetParent(_waterRoot.transform, false);
			_clipmap = host.AddComponent<SeaClipmap>();
			_clipmap.Configure(_water, new[] { _west, _east }, material);
			_clipmap.ViewCamera = _camera;
			_windy = new WindSeaComponentSource(SeaFixtures.UniformCoreSea(12, 6000, 0.6, 12), 0, 0, 250, () => _simTime);
			_simTime = 30;
		}

		[UnityTearDown]
		public IEnumerator TearDown()
		{
			foreach (var item in _temporary)
			{
				if (item != null) UnityEngine.Object.Destroy(item);
			}

			_temporary.Clear();
			if (_waterRoot != null) UnityEngine.Object.Destroy(_waterRoot);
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

		private HarborWaterPatch Patch(string name, int firstEast, int columns, Material material)
		{
			var host = new GameObject("water " + name) { layer = WorldLayers.Water };
			host.transform.SetParent(_waterRoot.transform, false);
			var patch = host.AddComponent<HarborWaterPatch>();
			patch.Configure(_water, -60, firstEast, 40, columns, material);
			return patch;
		}

		/// <summary>Unity position of a world point at a height above the still water.</summary>
		private Vector3 At(double north, double east, double above)
		{
			var position = LocalTangentPlane.World.ToGeodetic(north, east);
			var height = _water.EllipsoidalHeight(north, east, _simTime) + above;
			return _frame.transform.TransformPoint(WorldFrame.LocalFromGeodetic(position.LatitudeDegrees, position.LongitudeDegrees, height));
		}

		private IEnumerator Look(double north, double east, double above, double targetNorth, double targetEast)
		{
			_rig.CurrentMode = CameraRig.Mode.FreeFly;
			_rig.FreeFly.SetPoseLookingAt(At(north, east, above), At(targetNorth, targetEast, 0));
			for (var i = 0; i < 4; i++)
			{
				yield return null;
			}
		}

		private IEnumerator Sea(ISeaComponentSource source)
		{
			_clipmap.Source = source;
			WaterRendererFrame.SetSimulationTime(_simTime);
			yield return null;
			yield return null;
		}

		[UnityTest]
		public IEnumerator CalmAndWindy_FromTheWater()
		{
			yield return Look(-2150, -600, 5, -3500, -900);
			yield return Sea(null);
			var calm = Capture();
			Save(calm, "sea-calm.png");
			AssertWaterBelowHorizon(calm);

			// An almost calm sea turns the clipmap on: it must look like the patches alone, edge included.
			yield return Sea(new SyntheticSea(1e-4) { Time = _simTime });
			Assert.That(_clipmap.Drawing, Is.True);
			var nearlyCalm = Capture();
			var changed = ChangedFraction(calm, nearlyCalm, 0, Height);
			Debug.Log($"Clipmap vs patches alone in a calm sea: {changed:P2} of pixels differ");
			Assert.That(changed, Is.LessThan(0.01), "the clipmap and its edge draw the same water as the patches");

			yield return Sea(_windy);
			var windy = Capture();
			Save(windy, "sea-windy.png");
			AssertWaterBelowHorizon(windy);
			var calmVariance = LuminanceVariance(calm, 0, Height / 3);
			var windyVariance = LuminanceVariance(windy, 0, Height / 3);
			Debug.Log($"Luminance variance in the lower third: calm {calmVariance:F5}, windy {windyVariance:F5}");
			Assert.That(windyVariance, Is.GreaterThan(calmVariance), "waves and foam near the camera");

			// Paused: engine time runs, simulation time does not, so frames are identical.
			var first = Capture();
			for (var i = 0; i < 6; i++)
			{
				yield return null;
			}

			var second = Capture();
			Assert.That(first.GetPixels32().SequenceEqual(second.GetPixels32()), Is.True, "a paused simulation draws identical frames");
			_simTime += 0.5;
			yield return Sea(_windy);
			var moved = Capture();
			Assert.That(ChangedFraction(second, moved, 0, Height / 3), Is.GreaterThan(0.01), "the sea moves with simulation time");
		}

		[UnityTest]
		public IEnumerator FarWater_BeyondTheClipmap_IsUnchangedByTheSea()
		{
			// From 250 m up the frame spans the clipmap (under the camera) and far patch water out to the horizon.
			yield return Look(-2150, -600, 250, -3650, -600);
			yield return Sea(null);
			var calm = Capture();
			yield return Sea(_windy);
			Assert.That(_clipmap.Drawing, Is.True);
			var windy = Capture();
			var edge = Row(-2150 - 700, -600);
			var horizon = Row(-2150 - 3600, -600);
			var farChange = MeanAbsoluteDifference(calm, windy, edge, horizon);
			var nearChange = ChangedFraction(calm, windy, 0, edge - 20);
			Debug.Log($"From 250 m: far water rows {edge}-{horizon} mean difference calm vs windy {farChange * 255:F2} / 255; near rows 0-{edge - 20}: {nearChange:P1} of pixels changed");
			Assert.That(horizon - edge, Is.GreaterThan(30), "the far band is tall enough to judge");
			Assert.That(farChange, Is.LessThan(2.0 / 255.0), "water beyond the clipmap is the patches' flat water");
			Assert.That(nearChange, Is.GreaterThan(0.05), "the clipmap draws waves under the camera");
		}

		[UnityTest]
		public IEnumerator PatchBoundary_HasNoSeam()
		{
			// Looking west across the boundary between the two patches (east = -1000 m), 700 m out: beyond the clipmap.
			yield return Look(-3000, -300, 40, -3000, -1300);
			yield return Sea(_windy);
			Assert.That(_clipmap.Drawing, Is.True, "the clipmap draws the near field in this view");
			var split = Capture();
			Save(split, "sea-patch-seam.png");
			AssertWaterBelowHorizon(split);
			var boundaryRow = Row(-3000, -1000);
			Assert.That(boundaryRow, Is.InRange(8, Height - 8), "the boundary is in frame");

			_west.GetComponent<MeshRenderer>().enabled = false;
			_east.GetComponent<MeshRenderer>().enabled = false;
			_merged.GetComponent<MeshRenderer>().enabled = true;
			yield return null;
			var whole = Capture();
			var overall = ChangedFraction(split, whole, 0, Height);
			var atBoundary = ChangedFraction(split, whole, boundaryRow - 8, boundaryRow + 8);
			Debug.Log($"Two patches vs one: {overall:P3} of pixels differ overall, {atBoundary:P3} within 8 rows of the boundary (row {boundaryRow})");
			Assert.That(overall, Is.LessThan(0.005), "adjacent patches draw the same water as one patch");
			Assert.That(atBoundary, Is.LessThan(0.01), "no seam along the boundary");
		}

		[UnityTest]
		public IEnumerator Performance_ClipmapMainThreadAndRenderCost()
		{
			yield return Look(-2150, -600, 5, -3500, -900);
			var target = new RenderTexture(Width * 3 / 2, Height * 3 / 2, 24) { name = "SeaPerformanceTarget" };
			_temporary.Add(target);
			var previous = _camera.targetTexture;
			var results = new List<(string Name, List<double> Render, List<double> Update)>();
			try
			{
				_camera.targetTexture = target;
				foreach (var (name, source) in new (string, ISeaComponentSource)[] { ("calm, patches only", null), ("windy, clipmap", _windy), ("calm, patches only (repeat)", null), ("windy, clipmap (repeat)", _windy) })
				{
					yield return Sea(source);
					for (var i = 0; i < 20; i++)
					{
						_simTime += 1.0 / 60.0;
						yield return null;
					}

					var renders = new List<double>();
					var updates = new List<double>();
					var stopwatch = new Stopwatch();
					for (var i = 0; i < 60; i++)
					{
						_simTime += 1.0 / 60.0;
						yield return null;
						updates.Add(_clipmap.LastUpdateMilliseconds);
						stopwatch.Restart();
						_camera.Render();
						AsyncGPUReadback.Request(target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
						stopwatch.Stop();
						renders.Add(stopwatch.Elapsed.TotalMilliseconds);
					}

					results.Add((name, renders, updates));
				}
			}
			finally
			{
				_camera.targetTexture = previous;
			}

			var report = new StringBuilder();
			report.Append("{\n");
			report.AppendFormat(CultureInfo.InvariantCulture, "\t\"machine\": \"{0}\",\n", (SystemInfo.deviceModel + ", " + SystemInfo.processorType + ", " + SystemInfo.graphicsDeviceName + " (" + SystemInfo.graphicsDeviceType + ")").Replace("\"", "'"));
			report.AppendFormat(CultureInfo.InvariantCulture, "\t\"unity\": \"{0}\",\n", Application.unityVersion);
			report.Append("\t\"context\": \"Unity editor, batchmode PlayMode test, URP, ").Append(Width * 3 / 2).Append('x').Append(Height * 3 / 2)
				.Append(" render target. Render = one Camera.Render plus a 1-pixel GPU readback (GPU waited on). Update = SeaClipmap.UpdateSea main-thread time (fill, pack, still water, upload).\",\n");
			report.Append("\t\"cases\": [\n");
			for (var i = 0; i < results.Count; i++)
			{
				var (name, render, update) = results[i];
				report.AppendFormat(CultureInfo.InvariantCulture, "\t\t{{ \"name\": \"{0}\", \"render_ms\": {1}, \"clipmap_update_ms\": {2} }}{3}\n", name, Json(render), Json(update), i < results.Count - 1 ? "," : "");
				Debug.Log($"Sea performance, {name}: render {Summary(render)}; clipmap update {Summary(update)}");
			}

			report.Append("\t]\n}\n");
			File.WriteAllText(Path.Combine(ArtifactDirectory, "sea-performance.json"), report.ToString());
			var windyUpdate = results[1].Update.Concat(results[3].Update).ToList();
			Assert.That(windyUpdate.Average(), Is.GreaterThan(0.0));
			Assert.That(windyUpdate.Average(), Is.LessThan(1.0), "the clipmap's main-thread work stays well under a millisecond");
		}

		private static string Json(List<double> samples)
		{
			var sorted = samples.OrderBy(x => x).ToList();
			return string.Format(CultureInfo.InvariantCulture, "{{ \"mean\": {0:F3}, \"median\": {1:F3}, \"p95\": {2:F3}, \"max\": {3:F3}, \"samples\": {4} }}",
				sorted.Average(), sorted[sorted.Count / 2], sorted[(int)Math.Min(sorted.Count - 1, Math.Ceiling(0.95 * sorted.Count) - 1)], sorted[sorted.Count - 1], sorted.Count);
		}

		private static string Summary(List<double> samples)
		{
			var sorted = samples.OrderBy(x => x).ToList();
			return string.Format(CultureInfo.InvariantCulture, "mean {0:F3} ms, median {1:F3}, p95 {2:F3}, max {3:F3}", sorted.Average(), sorted[sorted.Count / 2],
				sorted[(int)Math.Min(sorted.Count - 1, Math.Ceiling(0.95 * sorted.Count) - 1)], sorted[sorted.Count - 1]);
		}

		/// <summary>Screen row (from the bottom) where a world point on the still water projects.</summary>
		private int Row(double north, double east)
		{
			var viewport = _camera.WorldToViewportPoint(At(north, east, 0));
			Assert.That(viewport.z, Is.GreaterThan(0f), "point is in front of the camera");
			return Mathf.RoundToInt(viewport.y * Height);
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

		/// <summary>The lower third of the frame is water: hiding the water renderers changes most of it.</summary>
		private void AssertWaterBelowHorizon(Texture2D with)
		{
			var renderers = _waterRoot.GetComponentsInChildren<MeshRenderer>().Where(r => r.enabled).ToList();
			renderers.ForEach(r => r.enabled = false);
			Texture2D without;
			try
			{
				without = Capture();
			}
			finally
			{
				renderers.ForEach(r => r.enabled = true);
			}

			var changed = ChangedFraction(with, without, 0, Height / 3);
			Assert.That(changed, Is.GreaterThan(0.5), $"water does not cover the lower third of the frame ({changed:P0})");
		}

		/// <summary>Fraction of pixels in rows [from, to) whose channel sum differs by more than 15 of 255 per channel set.</summary>
		private static double ChangedFraction(Texture2D a, Texture2D b, int from, int to)
		{
			var pa = a.GetPixels32();
			var pb = b.GetPixels32();
			from = Math.Max(0, from);
			to = Math.Min(Height, to);
			var changed = 0;
			for (var y = from; y < to; y++)
			{
				for (var x = 0; x < Width; x++)
				{
					var p = pa[y * Width + x];
					var q = pb[y * Width + x];
					if (Math.Abs(p.r - q.r) + Math.Abs(p.g - q.g) + Math.Abs(p.b - q.b) > 15)
					{
						changed++;
					}
				}
			}

			return (double)changed / Math.Max(1, (to - from) * Width);
		}

		private static double MeanAbsoluteDifference(Texture2D a, Texture2D b, int from, int to)
		{
			var pa = a.GetPixels32();
			var pb = b.GetPixels32();
			double sum = 0;
			for (var y = from; y < to; y++)
			{
				for (var x = 0; x < Width; x++)
				{
					sum += Math.Abs(Luminance(pa[y * Width + x]) - Luminance(pb[y * Width + x]));
				}
			}

			return sum / Math.Max(1, (to - from) * Width);
		}

		private static double LuminanceVariance(Texture2D texture, int from, int to)
		{
			var pixels = texture.GetPixels32();
			double sum = 0;
			double squares = 0;
			var count = 0;
			for (var y = from; y < to; y++)
			{
				for (var x = 0; x < Width; x++)
				{
					var l = Luminance(pixels[y * Width + x]);
					sum += l;
					squares += l * l;
					count++;
				}
			}

			var mean = sum / count;
			return squares / count - mean * mean;
		}

		private static double Luminance(Color32 c) => (0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b) / 255.0;
	}
}
