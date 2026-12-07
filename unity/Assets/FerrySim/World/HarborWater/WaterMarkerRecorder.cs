using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;

namespace FerrySim.HarborWater
{
	/// <summary>
	/// Benchmark-only: sums named profiler markers over every frame (not only slow ones) and writes their per-frame means,
	/// maxima and histograms when the player quits. Started by <see cref="WaterDiagnostics"/> only when the player is given
	/// <see cref="WaterDiagnostics.MarkersArgument"/>; marker discovery allocates, so it runs at a few set frames only.
	/// Values are the previous completed frame's sums; overlapping markers must not be added.
	/// </summary>
	public sealed class WaterMarkerRecorder : MonoBehaviour
	{
		/// <summary>Markers bound by exact name.</summary>
		public static readonly string[] Exact =
		{
			"Main Thread", "Render Thread", "PlayerLoop", "Update.ScriptRunBehaviourUpdate", "PreLateUpdate.ScriptRunBehaviourLateUpdate",
			"PostLateUpdate.FinishFrameRendering", "PostLateUpdate.UpdateAllRenderers", "FixedUpdate.PhysicsFixedUpdate",
			"FixedBehaviourUpdate", "BehaviourUpdate", "LateBehaviourUpdate", "Physics.Simulate", "Physics.SyncTransforms",
			"Gfx.WaitForPresentOnGfxThread", "Gfx.PresentFrame", "GfxDeviceMetal.WaitForLastPresent", "Gfx.WaitForRenderThread",
			"Gfx.WaitForGfxCommandsFromMainThread", "Gfx.ProcessCommands", "WaitForTargetFPS", "GC.Collect", "GC.Alloc",
			"PreLateUpdate.UIElementsUpdatePanels", "PostLateUpdate.UIElementsRepaintPanels", "UIElements.UpdateRenderData",
			"RadarController.Refresh", "FerrySim.Chartplotter.Refresh", "FerrySim.Chartplotter.StaticChart",
			"FerrySim.Chartplotter.TargetLayer", "FerrySim.Traffic.Place", "FerrySim.Sim.RunnerUpdate", "Cesium3DTileset.Update()",
			"FerrySim.Sea.Clipmap", "FerrySim.Sea.Wake", "FerrySim.HarborWater.PatchUpdate", "Camera.Render",
			"RenderPipelineManager.DoRenderLoop_Internal()", "Inl_UniversalRenderPipeline.RenderSingleCameraInternal",
			"CullScriptable", "Culling", "Shadows.RenderShadowMap", "RenderLoop.ScheduleDraw", "Batch.DrawInstanced",
		};

		/// <summary>
		/// Markers bound when their name contains one of these (script callbacks, render passes of the pieces), in priority
		/// order: each tier is bound before the next, so a broad tier cannot crowd out the pieces under study.
		/// </summary>
		public static readonly string[] Containing =
		{
			"FerrySim.", "SeaClipmap", "WakeRenderer", "HarborWaterPatch", "HarborSeaView", "TrafficView", "Radar", "Chartplotter",
			"Navigation", "Water", "Wake", "DrawOpaque", "DrawTransparent", "Inl_", "Shadow",
		};

		private const int MaxMarkers = 384;
		private static readonly int[] DiscoveryFrames = { 1, 300, 3000, 10000 };
		private readonly List<ProfilerRecorder> _recorders = new List<ProfilerRecorder>();
		private readonly List<MarkerTotals> _totals = new List<MarkerTotals>();
		private readonly List<string> _units = new List<string>();
		private readonly HashSet<string> _bound = new HashSet<string>();
		private readonly MarkerTotals _interval = new MarkerTotals("FrameInterval (unscaledDeltaTime)");
		private string _path;
		private int _frames;
		private bool _written;

		public static WaterMarkerRecorder Start(string path)
		{
			var host = new GameObject("FerrySim water marker recorder") { hideFlags = HideFlags.HideAndDontSave };
			DontDestroyOnLoad(host);
			var recorder = host.AddComponent<WaterMarkerRecorder>();
			recorder._path = path;
			return recorder;
		}

		private void Update()
		{
			_frames++;
			if (Array.IndexOf(DiscoveryFrames, _frames) >= 0)
			{
				Discover();
			}

			if (_frames > 1)
			{
				_interval.Add((long)(Time.unscaledDeltaTime * 1e9), 1);
			}

			for (var i = 0; i < _recorders.Count; i++)
			{
				var recorder = _recorders[i];
				if (recorder.Count > 0)
				{
					var sample = recorder.GetSample(0);
					_totals[i].Add(sample.Value, sample.Count);
				}
				else
				{
					_totals[i].Add(0, 0);
				}
			}
		}

		private void Discover()
		{
			var handles = new List<ProfilerRecorderHandle>();
			ProfilerRecorderHandle.GetAvailable(handles);
			for (var tier = 0; tier <= Containing.Length; tier++)
			{
				foreach (var handle in handles)
				{
					var description = ProfilerRecorderHandle.GetDescription(handle);
					if (_recorders.Count < MaxMarkers && !_bound.Contains(description.Name) && Tier(description.Name) == tier)
					{
						Bind(handle, description);
					}
				}
			}
		}

		private void Bind(ProfilerRecorderHandle handle, ProfilerRecorderDescription description)
		{
			var name = description.Name;
			var options = ProfilerRecorderOptions.Default | ProfilerRecorderOptions.StartImmediately;
			if (!AllThreads(name))
			{
				options |= ProfilerRecorderOptions.CollectOnlyOnCurrentThread;
			}

			var recorder = new ProfilerRecorder(handle, 1, options);
			if (!recorder.Valid)
			{
				recorder.Dispose();
				return;
			}

			_bound.Add(name);
			_recorders.Add(recorder);
			_totals.Add(new MarkerTotals(name));
			_units.Add(description.UnitType.ToString());
		}

		/// <summary>0 for an exact name, 1 + the index of the first <see cref="Containing"/> part it holds, or -1 for none.</summary>
		public static int Tier(string name)
		{
			if (Array.IndexOf(Exact, name) >= 0)
			{
				return 0;
			}

			for (var i = 0; i < Containing.Length; i++)
			{
				if (name.IndexOf(Containing[i], StringComparison.Ordinal) >= 0)
				{
					return i + 1;
				}
			}

			return -1;
		}

		private static bool AllThreads(string name) =>
			name == "Main Thread" || name == "Render Thread" || name.StartsWith("Gfx.", StringComparison.Ordinal);

		private void OnApplicationQuit() => Write();

		private void OnDestroy()
		{
			Write();
			foreach (var recorder in _recorders)
			{
				recorder.Dispose();
			}

			_recorders.Clear();
		}

		private void Write()
		{
			if (_written || string.IsNullOrEmpty(_path))
			{
				return;
			}

			_written = true;
			var json = new StringBuilder();
			json.Append("{\n\t\"schema\": \"ferrysim-water-markers/1\",\n");
			json.AppendFormat(CultureInfo.InvariantCulture, "\t\"frames\": {0},\n\t\"development_build\": {1},\n\t\"water_off\": \"{2}\",\n",
				_frames, Debug.isDebugBuild ? "true" : "false", WaterDiagnostics.Off);
			json.Append("\t\"note\": \"Previous completed-frame sums, read in Update; time markers in ms (nanosecond units), others raw. Mean is per frame since the marker was bound, frames without the marker counted as zero. Overlapping markers must not be added.\",\n");
			json.Append("\t\"markers\": [\n");
			Append(json, _interval, "Time");
			for (var i = 0; i < _totals.Count; i++)
			{
				json.Append(",\n");
				Append(json, _totals[i], _units[i]);
			}

			json.Append("\n\t]\n}\n");
			try
			{
				var directory = Path.GetDirectoryName(_path);
				if (!string.IsNullOrEmpty(directory))
				{
					Directory.CreateDirectory(directory);
				}

				File.WriteAllText(_path, json.ToString());
			}
			catch (Exception e)
			{
				Debug.LogError("FerrySim water marker recorder could not write " + _path + ": " + e.Message);
			}
		}

		private static void Append(StringBuilder json, MarkerTotals totals, string unit)
		{
			json.AppendFormat(CultureInfo.InvariantCulture,
				"\t\t{{ \"name\": \"{0}\", \"unit\": \"{1}\", \"frames\": {2}, \"calls\": {3}, \"mean\": {4:R}, \"p50\": {5:R}, \"p95\": {6:R}, \"p99\": {7:R}, \"max\": {8:R}, \"frames_over_1ms\": {9} }}",
				totals.Name.Replace("\\", "\\\\").Replace("\"", "\\\""), unit, totals.Frames, totals.Calls, totals.MeanMilliseconds,
				totals.Quantile(0.5), totals.Quantile(0.95), totals.Quantile(0.99), totals.MaxMilliseconds, totals.FramesOver(1.0));
		}
	}
}
