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
	public partial class SeaScreenshotTests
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
		private Material _material;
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
			// A copy of the water material, so tests can change its properties without touching the asset.
			var material = new Material(slice.GetComponent<MeshRenderer>().sharedMaterial) { name = "sea test water" };
			_temporary.Add(material);
			_material = material;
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
			LogSeaState("sea-windy.png: 12 m/s wind, 6 km fetch, exposure 0.6, depth 12 m", SeaFixtures.UniformCoreSea(12, 6000, 0.6, 12), _windy);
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
		public IEnumerator RealWindSea_12MetresPerSecond_Over15KilometresOfFetch()
		{
			// What the core model produces for a fresh breeze over open water: no tuning, printed with its significant height.
			var sea = SeaFixtures.UniformCoreSea(12, 15000, 0, 20);
			var source = new WindSeaComponentSource(sea, 0, 0, 250, () => _simTime);
			yield return Look(-2150, -600, 5, -3500, -900);
			yield return Sea(null);
			var calm = Capture();
			yield return Sea(source);
			Assert.That(_clipmap.Drawing, Is.True);
			var windy = Capture();
			Save(windy, "sea-windy-12ms-15km.png");
			AssertWaterBelowHorizon(windy);
			LogSeaState("sea-windy-12ms-15km.png: 12 m/s wind, 15 km fetch, exposure 0, depth 20 m", sea, source);
			var calmVariance = LuminanceVariance(calm, 0, Height / 3);
			var windyVariance = LuminanceVariance(windy, 0, Height / 3);
			Debug.Log($"12 m/s over 15 km: luminance variance in the lower third calm {calmVariance:F5}, windy {windyVariance:F5}; foam {FoamFraction(windy, 0, Height / 3):P2} of the lower third");
			Assert.That(windyVariance, Is.GreaterThan(calmVariance));
		}

		[UnityTest]
		public IEnumerator Whitecaps_From40Metres_AreBrokenUpInShadingOnly()
		{
			// The camera of the patch-boundary shot. Before: whitecaps from crest steepness alone; after: the threshold broken up
			// by world-space noise. Displacement is unchanged (the shader mirror tests cover it), so only the foam may move.
			yield return Look(-3000, -300, 40, -3000, -1300);
			yield return Sea(_windy);

			// Foam is what a capture with foam switched off does not have, so sky glints never count as whitecaps.
			var crestStart = _material.GetFloat("_FoamCrestStart");
			var crestEnd = _material.GetFloat("_FoamCrestEnd");
			_material.SetFloat("_FoamCrestStart", 50f);
			_material.SetFloat("_FoamCrestEnd", 51f);
			yield return null;
			var noFoam = Capture();
			_material.SetFloat("_FoamCrestStart", crestStart);
			_material.SetFloat("_FoamCrestEnd", crestEnd);

			_material.SetFloat("_FoamBreakup", 0f);
			yield return null;
			var before = Capture();
			Save(before, "sea-whitecaps-before.png");
			_material.SetFloat("_FoamBreakup", 1f);
			yield return null;
			var after = Capture();
			Save(after, "sea-whitecaps-after.png");

			// The lower 30 % of the frame: whitecaps big enough to see, well short of the horizon.
			var rows = Height * 3 / 10;
			var foamBefore = FoamMask(before, noFoam, rows);
			var foamAfter = FoamMask(after, noFoam, rows);
			var coverBefore = foamBefore.Count / (double)(rows * Width);
			var coverAfter = foamAfter.Count / (double)(rows * Width);
			var latticeBefore = LatticePeak(foamBefore, rows);
			var latticeAfter = LatticePeak(foamAfter, rows);
			Debug.Log($"Whitecaps from 40 m, lower {rows} rows: foam {coverBefore:P2} before, {coverAfter:P2} after; lattice peak (strongest repeat of the foam pattern 16 px or more away, per 48-row band) {latticeBefore:F3} before, {latticeAfter:F3} after");
			Assert.That(coverBefore, Is.GreaterThan(0.002), "there are whitecaps to break up");
			Assert.That(coverAfter, Is.InRange(0.6 * coverBefore, 1.6 * coverBefore), "breaking up the pattern keeps about as much foam");
			Assert.That(latticeAfter, Is.LessThan(0.85 * latticeBefore), "whitecaps repeat on a lattice less");
		}

		[UnityTest]
		public IEnumerator WakeOnCalmWater_FoamAstern_RestUnchanged()
		{
			// Calm air: no wind sea at all. An own ship has run north at 8 m/s for 70 s; the camera is 160 m astern, 120 m up.
			const double hullNorth = -3000, hullEast = -500, speed = 8;
			_simTime = 200;
			var calm = new SyntheticSea(0) { Time = _simTime };
			yield return Look(hullNorth - 160, hullEast, 120, hullNorth + 20, hullEast);
			yield return Sea(calm);
			Assert.That(_clipmap.Drawing, Is.False, "calm air and no wake: patches only");
			var none = Capture();
			Save(none, "sea-wake-calm-none.png");

			var host = new GameObject("wakes");
			host.transform.SetParent(_waterRoot.transform, false);
			var wakes = host.AddComponent<WakeRenderer>();
			wakes.Configure(null, 26, 8, 1.5);
			for (var t = _simTime - 70; t <= _simTime + 1e-9; t += 0.25)
			{
				wakes.Render(t, true, hullNorth - speed * (_simTime - t), hullEast, speed, hullNorth - 160, hullEast);
			}

			Assert.That(wakes.Drawing, Is.True);
			yield return Sea(calm);
			Assert.That(_clipmap.Drawing, Is.True, "a wake on calm water turns the clipmap on");
			var with = Capture();
			Save(with, "sea-wake-calm.png");

			// Classify each pixel by where its ray meets the still water: inside the Kelvin wedge astern (half angle 19.5 deg, plus
			// 25 m for the hull and the wedge's soft edge), or outside it.
			var origin = At(hullNorth, hullEast, 0);
			var up = (At(hullNorth, hullEast, 1) - origin).normalized;
			var north = (At(hullNorth + 100, hullEast, 0) - origin).normalized;
			var east = (At(hullNorth, hullEast + 100, 0) - origin).normalized;
			var plane = new Plane(up, origin);
			var pa = with.GetPixels32();
			var pb = none.GetPixels32();
			int inside = 0, insideBrighter = 0, outside = 0, outsideChanged = 0;
			for (var y = 0; y < Height; y += 2)
			{
				for (var x = 0; x < Width; x += 2)
				{
					var ray = _camera.ViewportPointToRay(new Vector3((x + 0.5f) / Width, (y + 0.5f) / Height, 0));
					if (!plane.Raycast(ray, out var distance) || distance > 2000f)
					{
						continue;
					}

					var offset = ray.GetPoint(distance) - origin;
					var behind = -Vector3.Dot(offset, north);
					var lateral = Mathf.Abs(Vector3.Dot(offset, east));
					var p = pa[y * Width + x];
					var q = pb[y * Width + x];
					var changed = Math.Abs(p.r - q.r) + Math.Abs(p.g - q.g) + Math.Abs(p.b - q.b) > 15;
					if (behind > -15f && lateral <= Mathf.Tan(19.5f * Mathf.Deg2Rad) * Mathf.Max(behind, 0f) + 25f)
					{
						inside++;
						if ((p.r - q.r) + (p.g - q.g) + (p.b - q.b) > 15) insideBrighter++;
					}
					else
					{
						outside++;
						if (changed) outsideChanged++;
					}
				}
			}

			var brighter = (double)insideBrighter / Math.Max(1, inside);
			var leaked = (double)outsideChanged / Math.Max(1, outside);
			Debug.Log($"Wake on calm water: {inside} wedge pixels, {brighter:P2} brighter (foam); {outside} other water pixels, {leaked:P3} changed");
			Assert.That(inside, Is.GreaterThan(5000), "the wedge is in frame");
			Assert.That(outside, Is.GreaterThan(5000), "water outside the wedge is in frame");
			Assert.That(brighter, Is.GreaterThan(0.02), "foam astern");
			Assert.That(leaked, Is.LessThan(0.003), "the rest of the water looks as it did with patches only");
		}

		[UnityTest]
		public IEnumerator FarWater_BeyondTheClipmap_IsUnchangedByTheSea()
		{
			// From 250 m up the frame spans the clipmap (under the camera) and far patch water out to the horizon. No wave
			// geometry or per-wave shading passes the clipmap: both frames are drawn without the wind's roughness, which
			// does reach the far water (ADR 0006: tide surface plus shaded ripples) and has its own tests.
			_material.SetFloat("_WindRoughness", 0f);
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
			_material.SetFloat("_WindRoughness", 1f);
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

		/// <summary>Logs a sea's significant height (4 standard deviations of the core's elevation) and the drawn components' bands.</summary>
		private void LogSeaState(string what, FerrySim.Core.Contracts.ISeaSurface sea, ISeaComponentSource source)
		{
			double sum = 0, squares = 0;
			var count = 0;
			for (var t = 0; t < 8; t++)
			{
				for (var i = 0; i < 24; i++)
				{
					for (var j = 0; j < 24; j++)
					{
						var h = sea.Elevation(-2150 + 17.3 * i, -600 + 17.3 * j, _simTime + 37.1 * t);
						sum += h;
						squares += h * h;
						count++;
					}
				}
			}

			var mean = sum / count;
			var hs = 4 * Math.Sqrt(Math.Max(0, squares / count - mean * mean));
			var table = new SeaComponentTable();
			source.Fill(-2152, -600, table);
			double shortVariance = 0, longVariance = 0, swellVariance = 0, steepness = 0;
			for (var i = 0; i < table.Count; i++)
			{
				var wave = table.Wave(i);
				var a = table.AmplitudeAt(i, -2152, -600) * table.EpochWeight(i);
				var variance = a * a / 2;
				if (wave.Wavelength <= 10.5) shortVariance += variance;
				else if (wave.Wavelength <= 55.5) longVariance += variance;
				else swellVariance += variance;
				steepness = Math.Max(steepness, 2 * a * 2 * Math.PI / wave.Wavelength);
			}

			Debug.Log(string.Format(CultureInfo.InvariantCulture,
				"{0}: Hs {1:F2} m (sampled); bands Hs short 3-10 m {2:F2}, long 15-55 m {3:F2}, swell {4:F2}; {5} components; steepest component H/L {6:F3}",
				what, hs, 4 * Math.Sqrt(shortVariance), 4 * Math.Sqrt(longVariance), 4 * Math.Sqrt(swellVariance), table.Count, steepness / (2 * Math.PI)));
		}

		/// <summary>Fraction of pixels in rows [from, to) that are foam: bright and nearly grey.</summary>
		private static double FoamFraction(Texture2D texture, int from, int to)
		{
			var pixels = texture.GetPixels32();
			var foam = 0;
			for (var y = from; y < to; y++)
			{
				for (var x = 0; x < Width; x++)
				{
					if (IsFoam(pixels[y * Width + x])) foam++;
				}
			}

			return (double)foam / Math.Max(1, (to - from) * Width);
		}

		private static bool IsFoam(Color32 c) => Luminance(c) > 0.72 && Math.Max(c.r, Math.Max(c.g, c.b)) - Math.Min(c.r, Math.Min(c.g, c.b)) < 40;

		/// <summary>Pixels (y * Width + x) in the lower rows that are clearly brighter than in the same frame drawn without foam.</summary>
		private static HashSet<int> FoamMask(Texture2D with, Texture2D without, int rows)
		{
			var pa = with.GetPixels32();
			var pb = without.GetPixels32();
			var mask = new HashSet<int>();
			for (var y = 0; y < rows; y++)
			{
				for (var x = 0; x < Width; x++)
				{
					var i = y * Width + x;
					if (Luminance(pa[i]) - Luminance(pb[i]) > 0.1) mask.Add(i);
				}
			}

			return mask;
		}

		/// <summary>
		/// How strongly a foam mask repeats itself: in each 48-row band, the largest share of foam pixels that find another
		/// foam pixel at one offset of 16 to 80 px across and 0 to 32 px up (past a single whitecap), averaged over bands with
		/// foam. A lattice of whitecaps puts its neighbours at fixed offsets; scattered whitecaps do not.
		/// </summary>
		private static double LatticePeak(HashSet<int> mask, int rows)
		{
			const int band = 48;
			double total = 0;
			var counted = 0;
			for (var y0 = 0; y0 + band <= rows; y0 += band)
			{
				var points = mask.Where(i => i / Width >= y0 && i / Width < y0 + band).ToList();
				if (points.Count < 60) continue;
				var best = 0;
				for (var dy = 0; dy <= 32; dy += 2)
				{
					for (var dx = -80; dx <= 80; dx += 2)
					{
						if (Math.Abs(dx) < 16 || (dy == 0 && dx < 0)) continue;
						var pairs = 0;
						foreach (var i in points)
						{
							var x = i % Width + dx;
							var y = i / Width + dy;
							if (x >= 0 && x < Width && y < Height && mask.Contains(y * Width + x)) pairs++;
						}

						best = Math.Max(best, pairs);
					}
				}

				total += best / (double)points.Count;
				counted++;
			}

			return counted == 0 ? 0 : total / counted;
		}

		private static double Luminance(Color32 c) => (0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b) / 255.0;
	}
}
