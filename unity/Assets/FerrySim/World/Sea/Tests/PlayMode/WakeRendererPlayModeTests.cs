using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FerrySim.Core.Sea;
using FerrySim.Core.Traffic;
using FerrySim.HarborWater;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The wake renderer on the GPU: its target read back against the core's <see cref="TrafficWakeField"/> (ADR 0006: within
	/// 5 cm) and against <see cref="WakeShaderMirror"/>, which also pins the target's orientation (u east, v north); no managed
	/// allocation over 300 frames with 24 sources; and the main-thread and GPU cost with 24 sources, written to
	/// artifacts/unity/wake-performance.json. Needs graphics: run without -nographics.
	/// </summary>
	// Failure modes: the target flipped or transposed (graphicsUVStartsAtTop); the shader drifting from the mirror; half-float
	// storage; per-frame allocation in the vertex upload, the property arrays or the command buffer; the pass too slow.
	public class WakeRendererPlayModeTests
	{
		private GameObject _host;
		private WakeRenderer _wakes;

		private static string ArtifactDirectory => Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..")), "artifacts", "unity");

		[SetUp]
		public void SetUp()
		{
			_host = new GameObject("wake renderer test");
			_wakes = _host.AddComponent<WakeRenderer>();
		}

		[TearDown]
		public void TearDown()
		{
			WaterDiagnostics.Off = WaterDiagnostics.Pieces.None;
			if (_host != null) UnityEngine.Object.DestroyImmediate(_host);
			SeaWakeHook.Clear();
		}

		/// <summary>Five straight vessels around the target, one of them a 150 m ship, all north-east-asymmetric.</summary>
		private static TrafficWakeField Harbor(double at) =>
			new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(
				WakeTraffic.Through(366000001, 120, 60, 12.5, 0.6, at, 26),
				WakeTraffic.Through(366000002, 100, -150, 4.1, 2.0, at, 25),
				WakeTraffic.Through(366000003, -200, 100, 6.2, 4.0, at, 150),
				WakeTraffic.Through(366000004, -60, 220, 3.0, 5.5, at, 10),
				WakeTraffic.Through(366000005, 230, 240, 8.0, 3.3, at, 60))), 0, -1);

		private static float[] ReadHeights(RenderTexture target, out float[] foam)
		{
			var request = AsyncGPUReadback.Request(target);
			request.WaitForCompletion();
			Assert.That(request.hasError, Is.False, "readback failed");
			var data = request.GetData<ushort>();
			var channels = target.format == RenderTextureFormat.RGHalf ? 2 : 4;
			const int n = WakeRenderer.Resolution;
			Assert.That(data.Length, Is.EqualTo(n * n * channels));
			var heights = new float[n * n];
			foam = new float[n * n];
			for (var i = 0; i < n * n; i++)
			{
				heights[i] = Mathf.HalfToFloat(data[i * channels]);
				foam[i] = Mathf.HalfToFloat(data[i * channels + 1]);
			}

			return heights;
		}

		[UnityTest]
		public IEnumerator WakeSwitch_DrawsNoWakes_OnlyWhenTheBenchmarkAsks()
		{
			const double time = 600.0;
			_wakes.Configure(Harbor(time), 26, 8, 1.5);
			WaterDiagnostics.Off = WaterDiagnostics.Pieces.Wake;
			_wakes.Render(time, true, 0, 0, 8, 13.2, -7.9);
			Assert.That(_wakes.Drawing, Is.False, "wake off: no sources, no target");
			Assert.That(SeaWakeHook.Active, Is.False, "and nothing handed to the water");
			WaterDiagnostics.Off = WaterDiagnostics.Pieces.None;
			_wakes.Render(time + 0.1, true, 0, 0, 8, 13.2, -7.9);
			Assert.That(_wakes.Drawing, Is.True);
			Assert.That(SeaWakeHook.Active, Is.True);
			yield return null;
		}

		[UnityTest]
		public IEnumerator Target_MatchesTheCoreAndTheMirror_NorthUp()
		{
			const double time = 600.0;
			const double cameraNorth = 13.2, cameraEast = -7.9;
			var field = Harbor(time);
			_wakes.Configure(field, 26, 8, 1.5);
			_wakes.Render(time - 4, false, 0, 0, 0, cameraNorth, cameraEast);
			_wakes.Render(time, false, 0, 0, 0, cameraNorth, cameraEast);
			Assert.That(_wakes.Drawing, Is.True);
			Assert.That(_wakes.Sources.Count, Is.EqualTo(5));
			Assert.That(SeaWakeHook.Texture, Is.SameAs(_wakes.Target), "the hook holds the target");
			yield return null;

			var heights = ReadHeights(_wakes.Target, out var foam);
			const int n = WakeRenderer.Resolution;
			double worstCore = 0, worstMirror = 0, worstFlipped = 0, peak = 0;
			var compared = 0;
			for (var row = 0; row < n; row += 2)
			{
				var north = -0.5 * WakeRenderer.Size + (row + 0.5) * WakeRenderer.Texel;
				for (var column = 0; column < n; column += 2)
				{
					var east = -0.5 * WakeRenderer.Size + (column + 0.5) * WakeRenderer.Texel;
					var gpu = heights[row * n + column];
					// The target fades to zero just inside its edge (1 within EdgeFadeStart, beyond the sea's full-amplitude square).
					var fade = WakeShaderMirror.EdgeFade((float)north, (float)east);
					var core = fade * field.Elevation(_wakes.CenterNorth + north, _wakes.CenterEast + east, time);
					var mirror = fade * WakeShaderMirror.Sample(_wakes.Sources, (float)north, (float)east).x;
					worstCore = Math.Max(worstCore, Math.Abs(gpu - core));
					worstMirror = Math.Max(worstMirror, Math.Abs(gpu - mirror));
					worstFlipped = Math.Max(worstFlipped, Math.Abs(heights[(n - 1 - row) * n + column] - core));
					peak = Math.Max(peak, Math.Abs(core));
					compared++;
				}
			}

			var foamy = foam.Count(f => f > 0.05f);
			Debug.Log($"Wake target ({_wakes.Target.format}, {SystemInfo.graphicsDeviceType}, uv starts at top {SystemInfo.graphicsUVStartsAtTop}): " +
				$"{compared} texels, core peak {peak:F3} m; worst |gpu - core| {worstCore * 1000:F2} mm, |gpu - mirror| {worstMirror * 1000:F2} mm; " +
				$"rows flipped {worstFlipped * 1000:F0} mm; {foamy} texels with foam, foam max {foam.Max():F2}");
			Assert.That(peak, Is.GreaterThan(0.1), "the fixture has wakes");
			Assert.That(worstCore, Is.LessThan(0.05), "within 5 cm of the core (ADR 0006)");
			Assert.That(worstMirror, Is.LessThan(0.01), "the shader is the mirror");
			Assert.That(foamy, Is.GreaterThan(500), "foam behind the sterns");
			Assert.That(foam.Max(), Is.LessThanOrEqualTo(1.01f));
		}

		[UnityTest]
		public IEnumerator Render_24Sources_AllocatesNothingOver300Frames()
		{
			const double start = 600.0;
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Crowd(40, 0, 0, 700, start + 5))), 0, -1);
			_wakes.Configure(field, 26, 8, 1.5);
			// Warm up: resources, every ring, a knot shift.
			for (var i = 0; i < 40; i++)
			{
				var t = start - 10 + i * 0.25;
				_wakes.Render(t, true, 10 * (t - start), 0, 10, 0, 0);
			}

			Assert.That(_wakes.Sources.Count, Is.EqualTo(WakeSources.MaxSources));
			var recorder = Recorder.Get("GC.Alloc");
			recorder.enabled = false;
			recorder.FilterToCurrentThread();
			var samples = 0;
			int control;
			try
			{
				var chars = new char[16];
				recorder.enabled = true;
				var allocated = new string(chars);
				recorder.enabled = false;
				control = recorder.sampleBlockCount;
				GC.KeepAlive(allocated);
				Assert.That(control, Is.EqualTo(1), "GC.Alloc must see the deliberate string allocation");
				for (var frame = 0; frame < 300; frame++)
				{
					var t = start + frame / 60.0;
					recorder.enabled = true;
					_wakes.Render(t, true, 10 * (t - start), 0, 10, 2 * frame / 60.0, 0);
					recorder.enabled = false;
					samples += recorder.sampleBlockCount;
					yield return null;
				}
			}
			finally
			{
				recorder.enabled = false;
				recorder.CollectFromAllThreads();
			}

			Debug.Log($"Wake renderer, 24 sources, 300 frames: GC.Alloc samples {samples} (positive control {control})");
			Assert.That(samples, Is.Zero);
		}

		// The worst case: 24 sources crowded in the target. The limit is 1.9 ms, provisional until the harbor benchmark against
		// main says what waves and wakes do to the frame tail (it was 1.5 ms with a 384-texel, 600 m target). Measured on the
		// mamdani Mac mini (Metal), render and wait less readback: 1.75 to 2.0 ms with 544 texels over 850 m, of which about
		// 0.47 ms is the floor (the pieces rasterised with the fragment returning at once) and about 0.9 ms the wake heights.
		// The target cannot shrink: it must cover the square the sea draws at full amplitude (SeaClipmapLayout.FadeStart plus
		// its snap and fade), and its texel is tied to the core's band limit (KelvinWake.DrawnTexel), which keeps the drawn wake
		// within 5 cm of the core between texels.
		[UnityTest]
		public IEnumerator Cost_With24Sources()
		{
			const double start = 600.0;
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Crowd(40, 0, 0, 700, start + 5))), 0, -1);
			_wakes.Configure(field, 26, 8, 1.5);
			for (var i = 0; i < 40; i++)
			{
				var t = start - 10 + i * 0.25;
				_wakes.Render(t, true, 10 * (t - start), 0, 10, 0, 0);
			}

			Assert.That(_wakes.Sources.Count, Is.EqualTo(WakeSources.MaxSources));
			var main = new List<double>();
			var gpu = new List<double>();
			var watch = new Stopwatch();
			for (var frame = 0; frame < 180; frame++)
			{
				var t = start + frame / 60.0;
				// GPU: the pass waited on, after the previous frame's work has drained.
				AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
				watch.Restart();
				_wakes.Render(t, true, 10 * (t - start), 0, 10, 0, 0);
				AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
				watch.Stop();
				main.Add(_wakes.LastMilliseconds);
				gpu.Add(watch.Elapsed.TotalMilliseconds);
				yield return null;
			}

			// Baseline: the same readback with no pass, so the pass's own cost can be told apart from the round trip.
			var roundTrip = new List<double>();
			for (var frame = 0; frame < 60; frame++)
			{
				AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
				watch.Restart();
				AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
				watch.Stop();
				roundTrip.Add(watch.Elapsed.TotalMilliseconds);
				yield return null;
			}

			Directory.CreateDirectory(ArtifactDirectory);
			var report = new StringBuilder();
			report.Append("{\n");
			report.AppendFormat(CultureInfo.InvariantCulture, "\t\"machine\": \"{0}\",\n", (SystemInfo.deviceModel + ", " + SystemInfo.processorType + ", " + SystemInfo.graphicsDeviceName + " (" + SystemInfo.graphicsDeviceType + ")").Replace("\"", "'"));
			report.AppendFormat(CultureInfo.InvariantCulture, "\t\"unity\": \"{0}\",\n", Application.unityVersion);
			report.Append("\t\"context\": \"Unity editor, batchmode PlayMode test. 24 wake sources (own ship and 23 of 40 traffic vessels within 700 m), ")
				.Append(WakeRenderer.Resolution).Append(" x ").Append(WakeRenderer.Resolution).Append(' ').Append(_wakes.Target.format)
				.Append(" target. main = WakeRenderer.Render main-thread time (ranking, tracks, uploads, command buffer). render_and_wait = Render plus a 1-texel GPU readback waited on; readback_only = the readback alone.\",\n");
			report.AppendFormat(CultureInfo.InvariantCulture, "\t\"main_ms\": {0},\n", Json(main));
			report.AppendFormat(CultureInfo.InvariantCulture, "\t\"render_and_wait_ms\": {0},\n", Json(gpu));
			report.AppendFormat(CultureInfo.InvariantCulture, "\t\"readback_only_ms\": {0}\n", Json(roundTrip));
			report.Append("}\n");
			File.WriteAllText(Path.Combine(ArtifactDirectory, "wake-performance.json"), report.ToString());
			Debug.Log($"Wake renderer cost, 24 sources: main {Summary(main)}; render and wait {Summary(gpu)}; readback only {Summary(roundTrip)}");
			Assert.That(main.Average(), Is.LessThan(1.0), "the main-thread work stays under a millisecond");
			Assert.That(gpu.Average() - roundTrip.Average(), Is.LessThan(1.9), "the pass with 24 crowded sources stays under 1.9 ms (provisional)");
		}

		// The pass on the core's harbor-scale cost fixture (WakeTraffic.Harbor485), for the frame-tail discussion: the camera at
		// the Battery, in the East River off East 34th Street and in the Narrows (WGS84 points in the world frame), each at its
		// busiest minute (most traffic sources on average) and a typical one (the median minute), the own ship sailing through
		// the camera's point at 12.5 m/s. Which minutes those are is worked out on the CPU from the sources the renderer would
		// pick each second; then 180 frames are measured as in Cost_With24Sources. The fixture is synthetic: its grid reaches
		// 7 km south of the origin, so the Narrows (10.4 km south) has no traffic in it.
		[UnityTest]
		public IEnumerator Cost_OnTheHarbor485Fixture_AtThreePlaces()
		{
			var field = new TrafficWakeField(new TrafficReplay(WakeTraffic.Pack(WakeTraffic.Harbor485())), 0, -1);
			var places = new[]
			{
				("the Battery", 40.7000, -74.0170),
				("the East River off East 34th Street", 40.7430, -73.9690),
				("the Narrows", 40.6066, -74.0447),
			};
			const double first = 43100, last = 43760, speed = 12.5;
			var report = new StringBuilder();
			report.Append("{\n\t\"machine\": \"").Append((SystemInfo.deviceModel + ", " + SystemInfo.processorType + ", " + SystemInfo.graphicsDeviceName + " (" + SystemInfo.graphicsDeviceType + ")").Replace("\"", "'")).Append("\",\n");
			report.Append("\t\"context\": \"Harbor485 fixture, own ship at 12.5 m/s through the camera point; pass_ms = render and wait less readback, mean over 180 frames; sources = own ship plus traffic.\",\n\t\"places\": [\n");
			var lines = new List<string>();
			var worstPass = 0.0;
			var watch = new Stopwatch();
			for (var p = 0; p < places.Length; p++)
			{
				var (name, latitude, longitude) = places[p];
				FerrySim.Core.Contracts.Geodesy.LocalTangentPlane.World.ToNed(new FerrySim.Core.Contracts.Geodesy.GeodeticPosition(latitude, longitude), 0.0,
					out var north, out var east, out _);

				// Traffic sources the renderer would pick, each second, minute by minute.
				var scan = new WakeSources();
				scan.Configure(field, 26, 8, 1.5);
				var centreNorth = Math.Round(north / WakeRenderer.Texel) * WakeRenderer.Texel;
				var centreEast = Math.Round(east / WakeRenderer.Texel) * WakeRenderer.Texel;
				var minutes = new List<(double Start, double Mean)>();
				for (var start = first; start + 60 <= last + 1e-9; start += 60)
				{
					var sum = 0.0;
					for (var t = start; t < start + 60; t += 1)
					{
						scan.Update(t, false, 0, 0, 0, north, east, centreNorth, centreEast);
						sum += scan.Count;
					}

					minutes.Add((start, sum / 60));
				}

				var byMean = minutes.OrderBy(m => m.Mean).ToList();
				var chosen = new[] { ("busiest", byMean[byMean.Count - 1]), ("typical", byMean[byMean.Count / 2]) };
				for (var c = 0; c < chosen.Length; c++)
				{
					var (kind, minute) = chosen[c];
					var middle = minute.Start + 30;
					_wakes.Configure(field, 26, 8, 1.5);
					// The own ship's track: 70 s of frames up to the measured ones, the camera riding with it.
					for (var t = middle - 70; t < middle; t += 0.25)
					{
						var own = north + speed * (t - middle);
						_wakes.Render(t, true, own, east, speed, own, east);
					}

					var gpu = new List<double>();
					var sources = new List<double>();
					for (var frame = 0; frame < 180; frame++)
					{
						var t = middle + frame / 60.0;
						var own = north + speed * (t - middle);
						AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
						watch.Restart();
						_wakes.Render(t, true, own, east, speed, own, east);
						AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
						watch.Stop();
						gpu.Add(watch.Elapsed.TotalMilliseconds);
						sources.Add(_wakes.Sources.Count);
						yield return null;
					}

					var roundTrip = new List<double>();
					for (var frame = 0; frame < 60; frame++)
					{
						AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
						watch.Restart();
						AsyncGPUReadback.Request(_wakes.Target, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
						watch.Stop();
						roundTrip.Add(watch.Elapsed.TotalMilliseconds);
						yield return null;
					}

					var pass = gpu.Average() - roundTrip.Average();
					worstPass = Math.Max(worstPass, pass);
					var line = string.Format(CultureInfo.InvariantCulture,
						"{0}, {1} minute (pack {2:F0} to {3:F0} s, {4:F1} traffic sources on average over it): camera at ({5:F0}, {6:F0}) m, " +
						"sources drawn {7:F1} mean, {8:F0} max (own ship included); pass {9:F3} ms (render and wait {10}; readback only {11})",
						name, kind, minute.Start, minute.Start + 60, minute.Mean, north, east, sources.Average(), sources.Max(), pass, Summary(gpu), Summary(roundTrip));
					lines.Add(line);
					Debug.Log("Wake pass on Harbor485: " + line);
					report.AppendFormat(CultureInfo.InvariantCulture,
						"\t\t{{\"place\": \"{0}\", \"minute\": \"{1}\", \"pack_start_s\": {2:F0}, \"traffic_sources_minute_mean\": {3:F2}, \"north_m\": {4:F1}, \"east_m\": {5:F1}, " +
						"\"sources_mean\": {6:F2}, \"sources_max\": {7:F0}, \"pass_ms\": {8:F4}, \"render_and_wait_ms\": {9}, \"readback_only_ms\": {10}}}{11}\n",
						name, kind, minute.Start, minute.Mean, north, east, sources.Average(), sources.Max(), pass, Json(gpu), Json(roundTrip),
						p == places.Length - 1 && c == chosen.Length - 1 ? "" : ",");
				}
			}

			report.Append("\t]\n}\n");
			Directory.CreateDirectory(ArtifactDirectory);
			File.WriteAllText(Path.Combine(ArtifactDirectory, "wake-harbor485.json"), report.ToString());
			TestContext.WriteLine(string.Join("\n", lines));
			Assert.That(worstPass, Is.LessThan(1.9), "the pass stays within the provisional 24-source limit");
		}

		// The member the water reads to decide whether to draw: on while a wake is drawn, off (and the hook cleared) when none is.
		[UnityTest]
		public IEnumerator SourceCount_FollowsTheActiveWakes()
		{
			_wakes.Configure(null, 26, 8, 1.5);
			Assert.That(_wakes.SourceCount, Is.Zero);
			_wakes.Render(600, true, 0, 0, 10, 0, 0);
			_wakes.Render(604, true, 40, 0, 10, 0, 0);
			Assert.That(_wakes.Drawing, Is.True);
			Assert.That(_wakes.SourceCount, Is.EqualTo(1), "the own ship, moving, with no traffic");
			Assert.That(SeaWakeHook.Active, Is.True);
			yield return null;
			// Stopped, the wake already made stays until it ages out (review finding 3: the core keeps it), then there is none.
			_wakes.Render(605, true, 40, 0, 0, 0, 0);
			Assert.That(_wakes.Drawing, Is.True);
			Assert.That(_wakes.SourceCount, Is.EqualTo(1), "stopped: the wake made while moving stays");
			Assert.That(SeaWakeHook.Active, Is.True);
			_wakes.Render(604 + KelvinWake.AgeLimit + 1, true, 40, 0, 0, 0, 0);
			Assert.That(_wakes.Drawing, Is.False);
			Assert.That(_wakes.SourceCount, Is.Zero, "stopped and aged out: no wake");
			Assert.That(SeaWakeHook.Active, Is.False);
			_wakes.Configure(Harbor(600), 26, 8, 1.5);
			_wakes.Render(600, false, 0, 0, 0, 0, 0);
			Assert.That(_wakes.SourceCount, Is.EqualTo(5), "five traffic wakes, no own ship");
			Assert.That(SeaWakeHook.Active, Is.True);
		}

		// The foam reads as a wake, not painted lines: the turbulent band behind the stern widens and thins with age, and the edge
		// foam along the wedge breaks into patches.
		[UnityTest]
		public IEnumerator Foam_CentreBandWidensAndFades_EdgeFoamBreaksUp()
		{
			const double time = 600.0;
			const double speed = 10.0;
			_wakes.Configure(null, 26, 8, 1.5);
			for (var t = time - 70; t <= time + 1e-9; t += 0.25)
			{
				_wakes.Render(t, true, speed * (t - time) + 150, 0, speed, 0, 0);
			}

			yield return null;
			ReadHeights(_wakes.Target, out var foam);
			float At(double north, double east)
			{
				const int n = WakeRenderer.Resolution;
				var row = (int)Math.Floor((north - _wakes.CenterNorth + 0.5 * WakeRenderer.Size) / WakeRenderer.Texel);
				var column = (int)Math.Floor((east - _wakes.CenterEast + 0.5 * WakeRenderer.Size) / WakeRenderer.Texel);
				return row < 0 || row >= n || column < 0 || column >= n ? 0f : foam[row * n + column];
			}

			// Across the track 30 m and 200 m astern (3 s and 20 s old): the band's half width (farthest texel with foam, inside the
			// wedge's inner half) and its peak.
			void Band(double astern, out double width, out double peak)
			{
				width = 0;
				peak = 0;
				for (var east = -60.0; east <= 60.0; east += 0.25)
				{
					var value = At(150 - astern, east);
					if (Math.Abs(east) < 0.5 * astern * Math.Tan(KelvinWake.HalfAngle))
					{
						peak = Math.Max(peak, value);
						if (value > 0.05f) width = Math.Max(width, Math.Abs(east));
					}
				}
			}

			Band(30, out var nearWidth, out var nearPeak);
			Band(200, out var farWidth, out var farPeak);

			// Along each cusp line from 50 m to 150 m astern (5 s to 15 s old): how much of it is bare between patches.
			var samples = 0;
			var bare = 0;
			var white = 0;
			var peak = 0f;
			for (var side = -1; side <= 1; side += 2)
			{
				for (var astern = 50.0; astern <= 150.0; astern += 1.0)
				{
					var value = At(150 - astern, side * astern * Math.Tan(KelvinWake.HalfAngle));
					peak = Math.Max(peak, value);
				}
			}

			for (var side = -1; side <= 1; side += 2)
			{
				for (var astern = 50.0; astern <= 150.0; astern += 1.0)
				{
					var value = At(150 - astern, side * astern * Math.Tan(KelvinWake.HalfAngle));
					samples++;
					if (value < 0.2f * peak) bare++;
					if (value > 0.5f * peak) white++;
				}
			}

			Debug.Log($"Wake foam: centre band half width {nearWidth:F1} m at 30 m astern, {farWidth:F1} m at 200 m; peak foam {nearPeak:F3} and {farPeak:F3}; " +
				$"cusp lines peak {peak:F2}, {bare} of {samples} samples bare, {white} white");
			Assert.That(farWidth, Is.GreaterThan(1.5 * nearWidth), "the band widens with age");
			Assert.That(nearPeak, Is.GreaterThan(0.6), "white behind the stern");
			Assert.That(farPeak, Is.LessThan(0.7 * nearPeak), "the band thins as it widens");
			Assert.That(farWidth, Is.GreaterThan(0.0), "and is still there 20 s on");
			Assert.That(peak, Is.GreaterThan(0.2f), "there is edge foam");
			Assert.That((double)bare / samples, Is.GreaterThan(0.25), "the edge foam breaks up");
			Assert.That((double)white / samples, Is.GreaterThan(0.05), "into patches, not a haze");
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
	}
}
