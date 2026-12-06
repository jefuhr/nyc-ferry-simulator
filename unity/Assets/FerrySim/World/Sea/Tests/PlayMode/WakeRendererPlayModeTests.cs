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
					var core = field.Elevation(_wakes.CenterNorth + north, _wakes.CenterEast + east, time);
					var mirror = WakeShaderMirror.Sample(_wakes.Sources, (float)north, (float)east).x;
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
