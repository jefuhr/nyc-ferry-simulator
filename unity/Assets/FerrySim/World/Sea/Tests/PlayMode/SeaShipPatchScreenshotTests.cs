using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The own-ship patch on the GPU, 12 m/s over 15 km: from straight above it changes the water only inside its seam and
	/// leaves no crack (the diagnostic water mask is the same with and without it); a wake crossing it is drawn the same
	/// through it on calm water; the evidence frames before (clipmap only) and after, from the wheelhouse and the chase
	/// camera with the K-class for scale; and its added render cost in both views. Needs graphics: run without -nographics.
	/// </summary>
	public partial class SeaScreenshotTests
	{
		// The wheelhouse and chase poses of the earlier cost measurements (6.37 and 10.70 ms before the patch): the ship
		// under the wheelhouse camera, and 75 m ahead of and 24 m below the chase camera.
		private const double ShipNorth = -2250, ShipEast = -650;
		private const double WheelhouseNorth = -2150, WheelhouseEast = -600;

		[UnityTest]
		public IEnumerator ShipPatch_TopDown_ChangesTheWaterOnlyInsideItsSeam_AndLeavesNoCrack()
		{
			var breeze = Breeze(12);
			yield return Look(ShipNorth, ShipEast, 90, ShipNorth - 1, ShipEast);
			_clipmap.ClearOwnShip();
			yield return Sea(breeze);
			var off = Capture();
			_clipmap.SetOwnShip(ShipNorth, ShipEast);
			yield return Sea(breeze);
			Assert.That(_clipmap.ShipPatchDrawing, Is.True);
			var on = Capture();
			Save(off, "sea-ship-patch-topdown-off-12ms.png");
			Save(on, "sea-ship-patch-topdown-12ms.png");

			// Each pixel's point on the still water, by its distance from the ship.
			var ship = At(ShipNorth, ShipEast, 0);
			var up = (At(ShipNorth, ShipEast, 1) - ship).normalized;
			var plane = new Plane(up, ship);
			var pa = off.GetPixels32();
			var pb = on.GetPixels32();
			long inside = 0, insideChanged = 0, outside = 0, outsideChanged = 0;
			for (var y = 0; y < Height; y++)
			{
				for (var x = 0; x < Width; x++)
				{
					var ray = _camera.ViewportPointToRay(new Vector3((x + 0.5f) / Width, (y + 0.5f) / Height, 0f));
					if (!plane.Raycast(ray, out var enter)) continue;
					var distance = (ray.GetPoint(enter) - ship).magnitude;
					var p = pa[y * Width + x];
					var q = pb[y * Width + x];
					var changed = Math.Abs(p.r - q.r) + Math.Abs(p.g - q.g) + Math.Abs(p.b - q.b) > 15;
					if (distance < SeaShipPatch.ExactRadius - 2)
					{
						inside++;
						if (changed) insideChanged++;
					}
					else if (distance > SeaShipPatch.SeamRadius + 3)
					{
						outside++;
						if (changed) outsideChanged++;
					}
				}
			}

			var insideFraction = (double)insideChanged / Math.Max(1, inside);
			var outsideFraction = (double)outsideChanged / Math.Max(1, outside);
			Debug.Log(string.Format(CultureInfo.InvariantCulture, "Own-ship patch from above: {0:P2} of {1} pixels changed inside the exact region, {2:P3} of {3} beyond the seam",
				insideFraction, inside, outsideFraction, outside));
			// Inside, the heights differ by centimetres and the fragment shader adds the filtered waves' slopes either way, so
			// the change there is recorded, not asserted.
			Assert.That(inside, Is.GreaterThan(10000), "the patch is in the shot");
			Assert.That(outsideFraction, Is.LessThan(0.002), "beyond its seam the patch changes nothing");

			// The diagnostic mask (green where water draws): no crack or hole at the seam or anywhere in the patch.
			_material.SetFloat("_FoamDiagnostic", 1f);
			try
			{
				_clipmap.ClearOwnShip();
				yield return Sea(breeze);
				var maskOff = Water(Capture());
				_clipmap.SetOwnShip(ShipNorth, ShipEast);
				yield return Sea(breeze);
				var maskOn = Water(Capture());
				Debug.Log($"Own-ship patch from above, diagnostic water mask: {maskOff} water pixels without the patch, {maskOn} with it");
				Assert.That(maskOff, Is.GreaterThan((long)Width * Height * 9 / 10), "the frame is water");
				Assert.That(Math.Abs(maskOn - maskOff), Is.LessThanOrEqualTo(8), "no pixel loses its water to a crack (a crack would be a line of hundreds)");
			}
			finally
			{
				_material.SetFloat("_FoamDiagnostic", 0f);
				_clipmap.ClearOwnShip();
			}
		}

		[UnityTest]
		public IEnumerator ShipPatch_CarriesAWakeAcrossItsSeam_AsTheClipmapDoes()
		{
			// Calm water (1e-4 of the synthetic sea) and a wake texture with a bright foam and height stripe running through
			// the patch and out across its seam: with the patch the frame matches the clipmap alone, so the patch reads the
			// same wake; without the wake it differs, so the wake is in the shot.
			var stripe = new Texture2D(64, 64, TextureFormat.RGBAFloat, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
			_temporary.Add(stripe);
			var texels = new Color[64 * 64];
			for (var v = 0; v < 64; v++)
			{
				for (var u = 0; u < 64; u++)
				{
					var across = Mathf.Abs(u - 32 - 0.4f * (v - 32));
					var strength = Mathf.Clamp01(1f - across / 4f);
					texels[v * 64 + u] = new Color(0.3f * strength, strength, 0f, 0f);
				}
			}

			stripe.SetPixels(texels);
			stripe.Apply();
			var calm = new SyntheticSea(1e-4) { Time = _simTime };
			yield return Look(ShipNorth + 60, ShipEast + 25, 30, ShipNorth, ShipEast);
			try
			{
				SeaWakeHook.Set(stripe, ShipNorth - 64, ShipEast - 64, 128, 128);
				_clipmap.ClearOwnShip();
				yield return Sea(calm);
				var clipmapOnly = Capture();
				_clipmap.SetOwnShip(ShipNorth, ShipEast);
				yield return Sea(calm);
				Assert.That(_clipmap.ShipPatchDrawing, Is.True);
				var withPatch = Capture();
				Save(withPatch, "sea-ship-patch-wake.png");
				SeaWakeHook.Clear();
				yield return Sea(calm);
				var noWake = Capture();
				var patchChanged = ChangedFraction(clipmapOnly, withPatch, 0, Height);
				var wakeShown = ChangedFraction(noWake, withPatch, 0, Height);
				Debug.Log(string.Format(CultureInfo.InvariantCulture, "Wake across the own-ship patch: the patch changes {0:P3} of the frame; the wake changes {1:P2}", patchChanged, wakeShown));
				Assert.That(wakeShown, Is.GreaterThan(0.02), "the wake is in the shot");
				Assert.That(patchChanged, Is.LessThan(Math.Min(0.01, wakeShown / 4)), "the patch draws the wake as the clipmap does");
			}
			finally
			{
				SeaWakeHook.Clear();
				_clipmap.ClearOwnShip();
			}
		}

		[UnityTest]
		public IEnumerator Evidence_ShipPatch_At12ms_WheelhouseAndChase_WithTheFerry_BeforeAndAfter()
		{
			var breeze = Breeze(12);
			var prefab = Resources.Load<GameObject>("FerrySimVessels/k-class/LOD0");
			Assert.That(prefab, Is.Not.Null, "the K-class model is in Resources for scale");
			var ferry = UnityEngine.Object.Instantiate(prefab, _waterRoot.transform);
			foreach (var child in ferry.GetComponentsInChildren<Transform>(true)) child.gameObject.layer = 0;
			try
			{
				foreach (var (view, north, east, above, shipNorth, shipEast, lookNorth, lookEast) in new[]
				{
					("chase", ShipNorth + 67.0, ShipEast + 34.0, 24.0, ShipNorth, ShipEast, ShipNorth, ShipEast),
					("wheelhouse", WheelhouseNorth, WheelhouseEast, 5.0, WheelhouseNorth, WheelhouseEast, -3500.0, -900.0),
				})
				{
					yield return Look(north, east, above, lookNorth, lookEast);
					ferry.SetActive(view == "chase");
					if (view == "chase")
					{
						// Placed after the camera settles, heading away from the camera; keel about 2 m below the still water.
						var water = At(shipNorth, shipEast, 0);
						ferry.transform.position = water;
						ferry.transform.rotation = Quaternion.LookRotation(water - At(north, east, 0), (At(shipNorth, shipEast, 1) - water).normalized);
						var keel = float.MaxValue;
						foreach (var r in ferry.GetComponentsInChildren<Renderer>()) keel = Mathf.Min(keel, r.bounds.min.y);
						if (keel < float.MaxValue) ferry.transform.position += Vector3.up * (water.y - 2f - keel);
					}

					_clipmap.ClearOwnShip();
					yield return Sea(breeze);
					var before = Capture();
					Save(before, $"sea-ship-patch-{view}-12ms-before.png");
					_clipmap.SetOwnShip(shipNorth, shipEast);
					yield return Sea(breeze);
					Assert.That(_clipmap.ShipPatchDrawing, Is.True, view);
					var after = Capture();
					Save(after, $"sea-ship-patch-{view}-12ms.png");
					AssertWaterBelowHorizon(after);
					Debug.Log(string.Format(CultureInfo.InvariantCulture, "Own-ship patch evidence, {0}: the patch changes {1:P2} of the frame", view, ChangedFraction(before, after, 0, Height)));
				}
			}
			finally
			{
				_clipmap.ClearOwnShip();
				UnityEngine.Object.Destroy(ferry);
			}
		}

		[UnityTest]
		public IEnumerator Performance_ShipPatch_AddedRenderCost_WheelhouseAndChase()
		{
			// 1920x1080, 12 m/s over 15 km, the poses of the earlier cost measurements: render with and without the patch,
			// alternating, twice. Render = Camera.Render plus a 1-pixel GPU readback, median of 60 frames.
			var target = new RenderTexture(Width * 3 / 2, Height * 3 / 2, 24) { name = "SeaShipPatchPerformanceTarget" };
			_temporary.Add(target);
			var previous = _camera.targetTexture;
			var breeze = Breeze(12);
			var results = new List<(string Name, List<double> Render, double Update)>();
			try
			{
				_camera.targetTexture = target;
				foreach (var repeat in new[] { 1, 2 })
				foreach (var (view, north, east, above, lookNorth, lookEast, shipNorth, shipEast) in new[]
				{
					("wheelhouse", WheelhouseNorth, WheelhouseEast, 5.0, -3500.0, -900.0, WheelhouseNorth, WheelhouseEast),
					("chase", ShipNorth + 67.0, ShipEast + 34.0, 24.0, ShipNorth, ShipEast, ShipNorth, ShipEast),
				})
				foreach (var patch in new[] { false, true })
				{
					yield return Look(north, east, above, lookNorth, lookEast);
					if (patch) _clipmap.SetOwnShip(shipNorth, shipEast);
					else _clipmap.ClearOwnShip();
					yield return Sea(breeze);
					Assert.That(_clipmap.ShipPatchDrawing, Is.EqualTo(patch));
					for (var i = 0; i < 20; i++)
					{
						_simTime += 1.0 / 60.0;
						yield return null;
					}

					var renders = new List<double>();
					var updates = 0.0;
					var stopwatch = new System.Diagnostics.Stopwatch();
					for (var i = 0; i < 60; i++)
					{
						_simTime += 1.0 / 60.0;
						yield return null;
						updates += _clipmap.LastUpdateMilliseconds;
						stopwatch.Restart();
						_camera.Render();
						UnityEngine.Rendering.AsyncGPUReadback.Request(target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
						stopwatch.Stop();
						renders.Add(stopwatch.Elapsed.TotalMilliseconds);
					}

					results.Add(($"{view}, {(patch ? "own-ship patch" : "clipmap only")}, run {repeat}", renders, updates / 60));
				}
			}
			finally
			{
				_camera.targetTexture = previous;
				_clipmap.ClearOwnShip();
			}

			var report = new System.Text.StringBuilder("{\n\t\"context\": \"Unity editor, batchmode PlayMode, URP, 1920x1080, 12 m/s over 15 km; render = Camera.Render plus a 1-pixel GPU readback; update = SeaClipmap.UpdateSea main-thread mean.\",\n\t\"cases\": [\n");
			for (var i = 0; i < results.Count; i++)
			{
				report.AppendFormat(CultureInfo.InvariantCulture, "\t\t{{ \"name\": \"{0}\", \"render_ms\": {1}, \"update_ms\": {2:F4} }}{3}\n",
					results[i].Name, Json(results[i].Render), results[i].Update, i < results.Count - 1 ? "," : "");
				Debug.Log($"Own-ship patch performance, {results[i].Name}: render {Summary(results[i].Render)}, update {results[i].Update:F3} ms");
			}

			report.Append("\t]\n}\n");
			System.IO.File.WriteAllText(System.IO.Path.Combine(ArtifactDirectory, "sea-ship-patch-performance.json"), report.ToString());
		}

		/// <summary>Pixels the diagnostic render marks as water (green, with or without red foam).</summary>
		private static long Water(Texture2D texture)
		{
			long water = 0;
			foreach (var c in texture.GetPixels32())
			{
				if (c.g > 128 && c.b < 64) water++;
			}

			return water;
		}
	}
}
