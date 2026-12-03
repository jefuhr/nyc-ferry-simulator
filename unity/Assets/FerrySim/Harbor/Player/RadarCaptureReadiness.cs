using System;
using System.Globalization;
using FerrySim.Console;
using FerrySim.Core.Radar;
using FerrySim.UI.Displays;
using Newtonsoft.Json.Linq;

namespace FerrySim.Harbor.Player
{
	/// <summary>Counts distinct swept spokes after opening, rather than assuming 2.5 s suffices on a slow player.</summary>
	public sealed class RadarCaptureReadiness
	{
		// An Astoria 0.75 NM picture must contain more than a handful of nearby echoes. This is a smoke floor,
		// not a feature-identification test: the real landmark assertions belong to harbor E2E.
		public const int MinimumEchoBins = 1000;
		private readonly bool[] _seen;
		private int _lastFrame = -1;
		public RadarCaptureReadiness(int spokes) { _seen = new bool[spokes]; }
		public int ObservedSpokes { get; private set; }
		public bool Complete => ObservedSpokes == _seen.Length;
		public void Observe(int frame, int firstSpoke, int count, bool cleared)
		{
			if (frame == _lastFrame) return;
			_lastFrame = frame;
			if (cleared) { Array.Clear(_seen, 0, _seen.Length); ObservedSpokes = 0; }
			for (var i = 0; i < count; i++)
			{
				var spoke = (firstSpoke + i) % _seen.Length;
				if (_seen[spoke]) continue;
				_seen[spoke] = true;
				ObservedSpokes++;
			}
		}
		public static bool ContentReady(bool fullSweep, int echoBins, int vertices, int targets) =>
			fullSweep && echoBins >= MinimumEchoBins && vertices > 0 && targets > 0;
	}

	/// <summary>Observe the actual mounted pictures and their rendered readouts, not the flat overlay flags or raw telemetry.</summary>
	public sealed class MountedConsoleEvidence
	{
		private ConsoleScreens _screens;
		private RadarEngine _engine;
		private RadarCaptureReadiness _sweep;
		private int _lastFrame = -1, _lastEchoFrame = -100;
		private int _echoBins, _vertices, _targets, _renders;
		private double? _portFirst, _starboardFirst, _portChanged, _starboardChanged;
		private bool _mounted;
		public bool HasEngineBaseline => _portFirst.HasValue && _starboardFirst.HasValue;
		public bool Ready(bool trafficRequired) => _mounted && _sweep != null && _sweep.Complete &&
			_echoBins >= RadarCaptureReadiness.MinimumEchoBins && _vertices > 0 &&
			(!trafficRequired || _targets > 0) && _renders > 0 && _portChanged.HasValue && _starboardChanged.HasValue;

		/// <summary>Call after a completed render frame; no texture readback or report allocation on the benchmark frame path.</summary>
		public void Observe(HarborDisplays displays, int completedFrame)
		{
			_mounted = displays != null && displays.MountedScreensVisible;
			if (!_mounted || completedFrame == _lastFrame) return;
			var screens = displays.Screens;
			var engine = screens.Radar.Engine;
			if (!ReferenceEquals(_screens, screens) || !ReferenceEquals(_engine, engine))
			{
				_screens = screens;
				_engine = engine;
				_sweep = new RadarCaptureReadiness(engine.Configuration.Spokes);
				_echoBins = _vertices = _targets = _renders = 0;
				_lastEchoFrame = completedFrame - 100;
				_portFirst = _starboardFirst = _portChanged = _starboardChanged = null;
			}
			_lastFrame = completedFrame;
			_sweep.Observe(completedFrame, engine.LastFirstSpoke, engine.LastSpokeCount, engine.Cleared);
			if (!_sweep.Complete) _echoBins = 0;
			// Once the sweep is complete, scan on completion and occasionally thereafter, never every frame.
			else if (completedFrame - _lastEchoFrame >= 60)
			{
				_echoBins = HarborDisplays.CountEchoBins(engine);
				_lastEchoFrame = completedFrame;
			}
			var chart = screens.Plotter;
			_vertices = chart.Canvas.LastVertices; _targets = chart.Targets.TargetsDrawn; _renders = chart.Canvas.RenderCount;
			ObserveEngine(screens.PortEngine, ref _portFirst, ref _portChanged);
			ObserveEngine(screens.StarboardEngine, ref _starboardFirst, ref _starboardChanged);
		}

		private static void ObserveEngine(EngineMonitorView view, ref double? first, ref double? changed)
		{
			if (view == null) return;
			var elements = view.Elements;
			for (var i = 0; i < elements.Count; i++)
			{
				if (!(elements[i] is DialView dial) || !dial.OnPage || !dial.NeedleVisible ||
					dial.Spec.ChannelName != "engine.{side}.speed") continue;
				if (!double.TryParse(dial.ReadoutText, NumberStyles.Float, CultureInfo.InvariantCulture, out var rpm) ||
					double.IsNaN(rpm) || double.IsInfinity(rpm)) return;
				if (!first.HasValue) first = rpm;
				else if (rpm != first.Value) changed = rpm;
				return;
			}
		}

		public JObject Report(bool trafficRequired) => new JObject
		{
			["passed"] = Ready(trafficRequired), ["mounted"] = _mounted,
			["radar_swept_spokes"] = _sweep?.ObservedSpokes ?? 0,
			["radar_required_spokes"] = _screens?.Radar?.Engine.Configuration.Spokes ?? 0,
			["radar_echo_bins"] = _echoBins, ["radar_minimum_echo_bins"] = RadarCaptureReadiness.MinimumEchoBins,
			["chart_vertices"] = _vertices, ["chart_targets_drawn"] = _targets, ["chart_static_renders"] = _renders,
			["port_initial_rpm"] = _portFirst, ["port_changed_rpm"] = _portChanged,
			["starboard_initial_rpm"] = _starboardFirst, ["starboard_changed_rpm"] = _starboardChanged,
			["radar_refreshes"] = _screens?.RefreshCount("radar") ?? 0,
			["plotter_refreshes"] = _screens?.RefreshCount("plotter") ?? 0,
			["port_engine_refreshes"] = _screens?.RefreshCount("engine-port") ?? 0,
			["starboard_engine_refreshes"] = _screens?.RefreshCount("engine-starboard") ?? 0
		};
	}
}
