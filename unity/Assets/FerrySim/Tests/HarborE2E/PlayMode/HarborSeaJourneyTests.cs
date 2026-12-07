using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CesiumForUnity;
using FerrySim.Core.Contracts;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Serialization;
using FerrySim.Core.Traffic;
using FerrySim.Core.World;
using FerrySim.Harbor;
using FerrySim.HarborWater;
using FerrySim.Sim;
using FerrySim.World;
using FerrySim.World.Sea;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
#if UNITY_EDITOR
using UnityEditor.SceneManagement;
#endif
using Object = UnityEngine.Object;

namespace FerrySim.HarborE2E.Tests
{
	/// <summary>Verified fixture sea, actual harbor scene, runner, placement, renderer and recorder.</summary>
	public sealed class HarborSeaJourneyTests
	{
		private const string ScenePath = "Assets/FerrySim/Harbor/Scenes/Harbor.unity";
		private const string Day = "2025-07-16";
		private const int RemovedMmsi = 366100000;
		private const int CrossingMmsi = 366100001;
		private const double North = -7900, East = -3500;
		private HarborBootstrap _bootstrap;
		private float _timeScale = 1;

		[UnityTearDown]
		public IEnumerator Unload()
		{
			if (_bootstrap != null) _bootstrap.Runner.EndRun();
			Time.timeScale = _timeScale;
			var scene = SceneManager.GetSceneByPath(ScenePath);
			if (scene.IsValid() && scene.isLoaded) yield return SceneManager.UnloadSceneAsync(scene);
		}

		[UnityTest, Category("HarborRealData")]
		public IEnumerator SeaAndTraffic_RealRunnerOneMinuteThenReplayAndCalmSwitch()
		{
			var repo = SimPaths.RepoRoot;
			var root = Path.Combine(repo, "data/processed");
			var originalRuntime = Path.Combine(root, "harbor/runtime");
			if (!Directory.Exists(originalRuntime)) Assert.Ignore("The harbor runtime is not copied.");
#if UNITY_EDITOR
			yield return EditorSceneManager.LoadSceneAsyncInPlayMode(ScenePath, new LoadSceneParameters(LoadSceneMode.Additive));
#else
			Assert.Fail("This test loads the checked-in editor scene.");
			yield break;
#endif
			yield return null;
			_bootstrap = Object.FindFirstObjectByType<HarborBootstrap>();
			Assert.That(_bootstrap, Is.Not.Null);
			Assert.That(_bootstrap.Problem, Is.Null);
			var services = (HarborIntegrationServices)_bootstrap.Services;
			_timeScale = Time.timeScale;
			Time.timeScale = 0; // only the explicit AdvanceFrame calls drive the scripted clock
			var runner = _bootstrap.Runner;
			var geometry = runner.WorldGeometry;
			var camera = _bootstrap.CameraRig.GetComponent<Camera>();
			var originalPacks = runner.EnvironmentPacks;
			var pack = originalPacks.LoadHarborDay("harbor/" + Day);
			var output = Path.Combine(repo, "artifacts/sea-runtime-part2/e2e", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(output);
			var fixtureRoot = Path.Combine(output, "fixture");
			var runtimeFolder = Path.Combine(fixtureRoot, "harbor/runtime");
			Directory.CreateDirectory(runtimeFolder);
			foreach (var file in Directory.GetFiles(originalRuntime))
				File.Copy(file, Path.Combine(runtimeFolder, Path.GetFileName(file)));
			// To exercise the rebuilt real sea later, opt in to its raw verified bytes rather than the uniform fixture.
			var real = System.Environment.GetEnvironmentVariable("FERRYSIM_SEA_E2E_REAL") == "1";
			if (real)
			{
				var source = Path.Combine(root, "harbor/sea");
				Assert.That(Directory.Exists(source), Is.True, "requested real sea pack");
				Directory.CreateDirectory(Path.Combine(fixtureRoot, "harbor/sea"));
				foreach (var file in Directory.GetFiles(source))
					File.Copy(file, Path.Combine(fixtureRoot, "harbor/sea", Path.GetFileName(file)));
			}
			else WriteSea(fixtureRoot, services.Pack, repo);
			var start = pack.EpochUtc.AddHours(12);
			WriteTraffic(fixtureRoot, pack.EpochUtc, 43200);
			var packs = new EnvironmentPacks(root);
			packs.BindHarborRuntime(runtimeFolder, services.Pack, geometry);
			runner.EnvironmentPacks = packs;
			runner.TrafficPacks = new TrafficPacks(fixtureRoot);
			runner.RecordingDirectory = Path.Combine(output, "recording");
			runner.RecordRuns = true;
			runner.MaxStepsPerFrame = 100;
			var geo = LocalTangentPlane.World.ToGeodetic(North, East);
			var settings = new ScenarioSettings
			{
				name = "sea journey synthetic traffic, " + (real ? "real sea" : "fixture sea"),
				startLatitude = geo.LatitudeDegrees, startLongitude = geo.LongitudeDegrees,
				startHeadingDegrees = 0, startSpeedKnots = 8,
				scenarioStartUtc = EnvironmentPacks.Iso(start),
				environment = new ScenarioEnvironment { pack = "harbor/" + Day },
				traffic = new ScenarioTraffic { day = Day, leaveOut = ScenarioTraffic.ByMmsi, leaveOutMmsi = RemovedMmsi }
			};
			var controls = new Script();
			runner.InitializeHarbor(settings, runtimeFolder, (json, path) => geometry, controls);
			runner.Pause();
			var readyDeadline = Time.realtimeSinceStartupAsDouble + 90;
			while (_bootstrap.ViewState != HarborViewState.Ready)
			{
				Assert.That(_bootstrap.Problem, Is.Null);
				Assert.That(Time.realtimeSinceStartupAsDouble, Is.LessThan(readyDeadline));
				yield return null;
			}
			runner.Pause();
			Assert.That(runner.Driver.StepCount, Is.Zero);
			Assert.That(services.SeaView, Is.Not.Null);
			Assert.That(services.Traffic.Sea, Is.SameAs(runner.RunEnvironment.ObserverSea));
			var removed = runner.Traffic.RemovedVessel;
			var crossing = runner.Traffic.Pack.Vessel(CrossingMmsi).Index;
			Assert.That(runner.RunEnvironment.ObserverWakeField.MakesWake(removed), Is.False);
			var sawOwn = false; var sawTraffic = false;
			double maxPointError = 0, maxBeyondAverage = 0, squaredPointError = 0, squaredMeanError = 0;
			var samples = 0;
			var anchor = runner.GetComponent<CesiumGlobeAnchor>();
			_bootstrap.CameraRig.CurrentMode = CameraRig.Mode.Wheelhouse;
			for (var frame = 0; frame < 120; frame++)
			{
				runner.Resume();
				Assert.That(runner.AdvanceFrame(.5).Steps, Is.EqualTo(50), "every scripted frame advances fifty fixed steps");
				runner.ApplyRenderPose();
				runner.Pause();
				yield return null;
				var view = services.SeaView;
				view.UpdateFrame();
				Assert.That(view.Clipmap.Drawing, Is.True);
				for (var i = 0; i < view.Wakes.Sources.Count; i++)
				{
					var vessel = view.Wakes.Sources.VesselAt(i);
					Assert.That(vessel, Is.Not.EqualTo(removed), "left-out AIS vessel never contributes a drawn wake");
					sawOwn |= vessel == WakeSources.OwnShip;
					sawTraffic |= vessel == crossing;
				}
				var pose = runner.RenderPose;
				var still = services.Water.EllipsoidalHeight(pose.North, pose.East, runner.RenderTime);
				var actual = anchor.longitudeLatitudeHeight.z - still;
				Assert.That(actual, Is.EqualTo(-pose.Down).Within(.01), "placement applies the vertical state once");
				var clip = view.Clipmap;
				var relative = new Vector2((float)(pose.East - clip.CenterEast), (float)(pose.North - clip.CenterNorth));
				var cheb = Mathf.Max(Mathf.Abs(relative.x), Mathf.Abs(relative.y));
				Assert.That(SeaSurfaceEvaluator.Covered(clip.State, relative), Is.True);
				var drawn = SeaSurfaceEvaluator.Height(clip.State, relative, cheb, SeaClipmapLayout.FilterSpacing(cheb));
				drawn += WakeShaderMirror.Sample(view.Wakes.Sources, (float)(pose.North - view.Wakes.CenterNorth),
					(float)(pose.East - view.Wakes.CenterEast)).x * SeaSurfaceEvaluator.Fade(clip.State, cheb);
				var particulars = runner.Parameters.Particulars;
				runner.RunEnvironment.ObserverSea.SampleHull(pose.North, pose.East, pose.Heading, particulars.LengthWaterline.Value,
					particulars.Beam.Value, runner.RenderTime, out var mean);
				var pointError = Math.Abs(actual - drawn);
				var beyond = Math.Max(0, pointError - Math.Abs(drawn - mean.Elevation));
				maxPointError = Math.Max(maxPointError, pointError);
				maxBeyondAverage = Math.Max(maxBeyondAverage, beyond);
				squaredPointError += pointError * pointError;
				squaredMeanError += (actual - mean.Elevation) * (actual - mean.Elevation);
				samples++;
				if (frame == 59)
				{
					Capture(camera, Path.Combine(output, "wheelhouse.png"));
					_bootstrap.CameraRig.CurrentMode = CameraRig.Mode.Chase;
					yield return null;
				}
			}
			Assert.That(runner.Driver.StepCount, Is.EqualTo(6000));
			Assert.That(runner.Hold, Is.EqualTo(RunHold.None));
			Assert.That(sawOwn && sawTraffic, Is.True, "own and traffic wakes both drawn");
			Assert.That(maxBeyondAverage, Is.LessThan(.5), "oscillator/sinkage residual beyond hull averaging stays plausible");
			var timing = $"Waterline ({samples} frames, CPU mirror of actual shader state): RMS point {Math.Sqrt(squaredPointError / samples):F4} m; max point {maxPointError:F4} m; RMS hull mean {Math.Sqrt(squaredMeanError / samples):F4} m; max beyond averaging {maxBeyondAverage:F4} m";
			TestContext.WriteLine(timing);
			File.WriteAllText(Path.Combine(output, "waterline.txt"), timing + "\n");
			Capture(camera, Path.Combine(output, "chase.png"));

			// Calibrate the recorder on this thread, then measure the complete authored wiring update.
			var chars = new char[8];
			var recorder = Recorder.Get("GC.Alloc");
			recorder.enabled = false;
			recorder.FilterToCurrentThread();
			recorder.enabled = true;
			var positive = new string(chars);
			recorder.enabled = false;
			var calibration = recorder.sampleBlockCount;
			GC.KeepAlive(positive);
			Assert.That(calibration, Is.EqualTo(1));
			for (var i = 0; i < 10; i++) services.SeaView.UpdateFrame();
			recorder.enabled = true;
			for (var i = 0; i < 300; i++) services.SeaView.UpdateFrame();
			recorder.enabled = false;
			var allocations = recorder.sampleBlockCount;
			recorder.CollectFromAllThreads();
			Assert.That(allocations, Is.Zero, "300 whole wiring/renderer updates");
			var frozenTime = Shader.GetGlobalFloat(WaterRendererFrame.TimeId);
			yield return null;
			Assert.That(Shader.GetGlobalFloat(WaterRendererFrame.TimeId), Is.EqualTo(frozenTime), "water stops when the sim is paused");

			runner.EndRun();
			Assert.That(runner.RecordingError, Is.Null);
			var recorded = RecordedRun.Load(runner.LastRecordingPath);
			Assert.That(recorded.SeaModel, Is.EqualTo(RunEnvironment.WakeModelVersion));
			Assert.That(recorded.StepCount, Is.EqualTo(6000));
			var replay = ReplayPlayer.Verify(recorded, runner.Parameters, new VesselDynamicsFactory(),
				geometry: geometry, packs: packs, trafficPacks: runner.TrafficPacks);
			File.WriteAllText(Path.Combine(output, "replay.txt"), replay.ToString() + "\n");
			Assert.That(replay.Matches, Is.True, replay.ToString());

			// Sea still draws the own wake with no traffic. Removing the sea entirely clears the view and globals.
			runner.RecordRuns = false;
			settings.traffic = new ScenarioTraffic();
			runner.InitializeHarbor(settings, runtimeFolder, (json, path) => geometry, controls);
			for (var i = 0; i < 20; i++)
			{
				runner.Resume(); runner.AdvanceFrame(.5); runner.ApplyRenderPose(); runner.Pause();
				yield return null;
			}
			Assert.That(services.SeaView.Wakes.Sources.Traffic, Is.Null);
			Assert.That(services.SeaView.Wakes.Sources.Count, Is.GreaterThan(0));
			Assert.That(services.SeaView.Wakes.Sources.VesselAt(0), Is.EqualTo(WakeSources.OwnShip));
			var previous = services.SeaView;
			runner.EnvironmentPacks = originalPacks;
			// Use an empty sibling runtime folder even if the real pack has since been installed.
			var calmRuntime = Path.Combine(output, "calm/harbor/runtime");
			Directory.CreateDirectory(calmRuntime);
			originalPacks.BindHarborRuntime(calmRuntime, services.Pack, geometry);
			runner.InitializeHarbor(settings, calmRuntime, (json, path) => geometry, controls);
			runner.Pause();
			Assert.That(services.SeaView, Is.Null);
			Assert.That(services.Traffic.Sea, Is.Null);
			Assert.That(SeaWakeHook.Active, Is.False);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.ClipId), Is.EqualTo(Vector4.zero));
			Assert.That(Shader.GetGlobalVector(SeaWakeHook.RectId), Is.EqualTo(Vector4.zero));
			yield return null;
			Assert.That(previous == null, Is.True, "retired clipmap and wake resources are destroyed");
			TestContext.WriteLine(output);
		}

		[UnityTest, Category("HarborRealData")]
		public IEnumerator OwnShipPatch_FollowsTheDrawnHull_LiveInBothViews_AfterTheRunEnds_AndInAReplay()
		{
			// The real scene, runner and sea view on the verified fixture sea: the own-ship patch is drawn under the hull's
			// reference point (centre within the snap of a quarter metre) in the wheelhouse and chase views, its drawn waves at
			// the k-class waterline's corners stay within 2 cm of the core's wind sea (CPU mirror of the uploaded state),
			// it stays at the last pose after the run ends, and it follows the replayed hull. No run, no patch.
			var repo = SimPaths.RepoRoot;
			var root = Path.Combine(repo, "data/processed");
			var originalRuntime = Path.Combine(root, "harbor/runtime");
			if (!Directory.Exists(originalRuntime)) Assert.Ignore("The harbor runtime is not copied.");
#if UNITY_EDITOR
			yield return EditorSceneManager.LoadSceneAsyncInPlayMode(ScenePath, new LoadSceneParameters(LoadSceneMode.Additive));
#else
			Assert.Fail("This test loads the checked-in editor scene.");
			yield break;
#endif
			yield return null;
			_bootstrap = Object.FindFirstObjectByType<HarborBootstrap>();
			Assert.That(_bootstrap, Is.Not.Null);
			Assert.That(_bootstrap.Problem, Is.Null);
			var services = (HarborIntegrationServices)_bootstrap.Services;
			Assert.That(services.SeaView, Is.Null, "no run, no sea view");
			Assert.That(Shader.GetGlobalVector(SeaShaderState.PatchShapeId), Is.EqualTo(Vector4.zero), "no run, no own-ship patch");
			_timeScale = Time.timeScale;
			Time.timeScale = 0;
			var runner = _bootstrap.Runner;
			var geometry = runner.WorldGeometry;
			var output = Path.Combine(repo, "artifacts/sea-ship-patch/e2e", Guid.NewGuid().ToString("N"));
			var fixtureRoot = Path.Combine(output, "fixture");
			var runtimeFolder = Path.Combine(fixtureRoot, "harbor/runtime");
			Directory.CreateDirectory(runtimeFolder);
			foreach (var file in Directory.GetFiles(originalRuntime))
				File.Copy(file, Path.Combine(runtimeFolder, Path.GetFileName(file)));
			WriteSea(fixtureRoot, services.Pack, repo);
			var pack = runner.EnvironmentPacks.LoadHarborDay("harbor/" + Day);
			var packs = new EnvironmentPacks(root);
			packs.BindHarborRuntime(runtimeFolder, services.Pack, geometry);
			runner.EnvironmentPacks = packs;
			runner.RecordingDirectory = Path.Combine(output, "recording");
			runner.RecordRuns = true;
			runner.MaxStepsPerFrame = 100;
			var geo = LocalTangentPlane.World.ToGeodetic(North, East);
			var settings = new ScenarioSettings
			{
				name = "own-ship patch, fixture sea",
				startLatitude = geo.LatitudeDegrees, startLongitude = geo.LongitudeDegrees,
				startHeadingDegrees = 0, startSpeedKnots = 8,
				scenarioStartUtc = EnvironmentPacks.Iso(pack.EpochUtc.AddHours(12)),
				environment = new ScenarioEnvironment { pack = "harbor/" + Day },
				traffic = new ScenarioTraffic()
			};
			runner.InitializeHarbor(settings, runtimeFolder, (json, path) => geometry, new Script());
			runner.Pause();
			var readyDeadline = Time.realtimeSinceStartupAsDouble + 90;
			while (_bootstrap.ViewState != HarborViewState.Ready)
			{
				Assert.That(_bootstrap.Problem, Is.Null);
				Assert.That(Time.realtimeSinceStartupAsDouble, Is.LessThan(readyDeadline));
				yield return null;
			}

			runner.Pause();
			Assert.That(services.SeaView, Is.Not.Null);
			var worst = 0.0;
			var checks = 0;
			void Check(string phase)
			{
				var view = services.SeaView;
				view.UpdateFrame();
				var clip = view.Clipmap;
				Assert.That(clip.Drawing, Is.True, phase);
				Assert.That(clip.ShipPatchDrawing && clip.ShipPatchRenderer.enabled, Is.True, phase + ": the own-ship patch draws");
				var pose = runner.RenderPose;
				var ship = new Vector2((float)(pose.East - clip.CenterEast), (float)(pose.North - clip.CenterNorth));
				var local = Local(clip.State.ClipInverse, ship);
				Assert.That(Mathf.Abs(clip.ShipPatchCentre.x - local.x), Is.LessThanOrEqualTo(SeaShipPatch.Spacing / 2 + 1e-3f), phase);
				Assert.That(Mathf.Abs(clip.ShipPatchCentre.y - local.y), Is.LessThanOrEqualTo(SeaShipPatch.Spacing / 2 + 1e-3f), phase);
				var particulars = runner.Parameters.Particulars;
				var forward = new Vector2((float)Math.Sin(pose.Heading), (float)Math.Cos(pose.Heading));
				var starboard = new Vector2(forward.y, -forward.x);
				foreach (var sx in new[] { -0.5f, 0f, 0.5f })
				foreach (var sy in new[] { -0.5f, 0.5f })
				{
					var point = ship + forward * (float)(sx * particulars.LengthWaterline.Value) + starboard * (float)(sy * particulars.Beam.Value);
					var drawn = PatchDrawn(clip, ship, Local(clip.State.ClipInverse, point));
					var core = runner.RunEnvironment.ObserverWindSea.Elevation(clip.CenterNorth + point.y, clip.CenterEast + point.x, runner.RenderTime);
					worst = Math.Max(worst, Math.Abs(drawn - core));
					checks++;
				}
			}

			foreach (var mode in new[] { CameraRig.Mode.Wheelhouse, CameraRig.Mode.Chase })
			{
				_bootstrap.CameraRig.CurrentMode = mode;
				for (var frame = 0; frame < 20; frame++)
				{
					runner.Resume();
					runner.AdvanceFrame(.5);
					runner.ApplyRenderPose();
					runner.Pause();
					yield return null;
					Check("live, " + mode);
				}

				Capture(_bootstrap.CameraRig.GetComponent<Camera>(), Path.Combine(output, "live-" + mode.ToString().ToLowerInvariant() + ".png"));
			}

			runner.EndRun();
			Assert.That(runner.RecordingError, Is.Null);
			yield return null;
			Check("after the run ends");
			var recording = runner.LastRecordingPath;
			runner.RecordRuns = false;
			runner.InitializeReplay(RecordedRun.Load(recording));
			Assert.That(runner.IsReplaying, Is.True);
			Assert.That(services.SeaView, Is.Not.Null, "the replay has its sea view");
			var start = runner.RenderPose;
			for (var frame = 0; frame < 20; frame++)
			{
				runner.Resume();
				runner.AdvanceFrame(.5);
				runner.ApplyRenderPose();
				runner.Pause();
				yield return null;
				Check("replay");
			}

			var moved = Math.Sqrt(Math.Pow(runner.RenderPose.North - start.North, 2) + Math.Pow(runner.RenderPose.East - start.East, 2));
			Assert.That(moved, Is.GreaterThan(20), "the replayed hull moved and the patch followed it");
			var line = string.Format(CultureInfo.InvariantCulture, "Own-ship patch at the waterline corners and midships, {0} checks: worst drawn - core {1:F2} cm", checks, worst * 100);
			TestContext.WriteLine(line);
			File.WriteAllText(Path.Combine(output, "ship-patch.txt"), line + "\n");
			Assert.That(worst, Is.LessThan(0.02));
			TestContext.WriteLine(output);
		}

		private static Vector2 Local(Vector4 inverse, Vector2 rel) =>
			new Vector2(inverse.x * rel.x + inverse.y * rel.y, inverse.z * rel.x + inverse.w * rel.y);

		/// <summary>The own-ship patch's drawn waves at a clipmap object-space point: its vertices' (mirror), linear in the triangle.</summary>
		private static double PatchDrawn(SeaClipmap clip, Vector2 ship, Vector2 local)
		{
			var offset = local - clip.ShipPatchCentre;
			var gx = (offset.x + SeaShipPatch.HalfSize) / SeaShipPatch.Spacing;
			var gz = (offset.y + SeaShipPatch.HalfSize) / SeaShipPatch.Spacing;
			var i = Mathf.FloorToInt(gx);
			var j = Mathf.FloorToInt(gz);
			float Vertex(int di, int dj)
			{
				var at = clip.ShipPatchCentre + new Vector2(-SeaShipPatch.HalfSize + (i + di) * SeaShipPatch.Spacing, -SeaShipPatch.HalfSize + (j + dj) * SeaShipPatch.Spacing);
				Assert.That(SeaSurfaceEvaluator.PatchVertexWave(clip.State, clip.Frame.Axes, ship, at, out var height, out _), Is.True);
				return height;
			}

			var fx = gx - i;
			var fz = gz - j;
			float sw = Vertex(0, 0), se = Vertex(1, 0), nw = Vertex(0, 1), ne = Vertex(1, 1);
			return fz >= fx ? sw + fz * (nw - sw) + fx * (ne - nw) : sw + fx * (se - sw) + fz * (ne - se);
		}

		private sealed class Script : IControlInputSource
		{
			public ControlInputs ControlsForStep(long step) => new ControlInputs(.2, .2, step < 3000 ? .015 : -.015);
		}

		private static void WriteSea(string root, HarborRuntimePack runtime, string repo)
		{
			var folder = Path.Combine(root, "harbor/sea");
			Directory.CreateDirectory(folder);
			var names = new[] { "fetch.bin", "exposure.bin", "depth_cap.bin" };
			var lattice = runtime.Geoid;
			using (var fetch = new BinaryWriter(File.Create(Path.Combine(folder, names[0]))))
			using (var exposure = new BinaryWriter(File.Create(Path.Combine(folder, names[1]))))
			using (var depth = new BinaryWriter(File.Create(Path.Combine(folder, names[2]))))
				for (var row = 0; row < lattice.Rows; row++)
					for (var col = 0; col < lattice.Columns; col++)
					{
						var active = lattice.CellActive(row, col) || lattice.CellActive(row - 1, col) ||
							lattice.CellActive(row, col - 1) || lattice.CellActive(row - 1, col - 1);
						for (var sector = 0; sector < 16; sector++) fetch.Write((ushort)(active ? 40000 : 65535));
						exposure.Write(active ? 1f : -1f);
						exposure.Write((ushort)(active ? 65535 : 0));
						depth.Write(active ? 25f : -1f);
					}
			var manifest = File.ReadAllText(Path.Combine(repo, "core/dotnet/FerrySim.Core.Tests/Sea/PythonFixture/manifest.json"));
			void Replace(string key, string value) => manifest = Regex.Replace(manifest,
				"\"" + Regex.Escape(key) + "\":(?:\"[^\"]*\"|-?[0-9.]+)", "\"" + key + "\":" + value);
			string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
			Replace("origin_north_m", Number(lattice.OriginNorth)); Replace("origin_east_m", Number(lattice.OriginEast));
			Replace("rows", Number(lattice.Rows)); Replace("cols", Number(lattice.Columns));
			Replace("runtime_digest", "\"" + runtime.Digest + "\"");
			Replace("environment_depth_digest", "\"" + runtime.EnvironmentDepthDigest + "\"");
			var bytes = new byte[3][];
			for (var i = 0; i < 3; i++)
			{
				bytes[i] = File.ReadAllBytes(Path.Combine(folder, names[i]));
				Replace(names[i], "\"" + EnvironmentPackDigests.Sha256Hex(bytes[i]) + "\"");
			}
			var manifestBytes = Encoding.UTF8.GetBytes(manifest);
			File.WriteAllBytes(Path.Combine(folder, "manifest.json"), manifestBytes);
			File.WriteAllBytes(Path.Combine(folder, "DIGEST"), EnvironmentPackDigests.DigestFileBytes(EnvironmentPackDigests.FieldDigest(manifestBytes, names, bytes)));
		}

		private static void WriteTraffic(string root, DateTimeOffset epoch, double start)
		{
			var vessels = new List<TrafficVessel>();
			var indexes = new List<int>(); var segments = new List<int>();
			var times = new List<double>(); var north = new List<double>(); var east = new List<double>();
			var speeds = new List<float>(); var headings = new List<float>();
			for (var v = 0; v < 2; v++)
			{
				for (var k = 0; k < 21; k++)
				{
					var t = -600 + 60 * k;
					indexes.Add(v); segments.Add(0); times.Add(start + t);
					north.Add(North + 100 + 20 * v + 6 * t); east.Add(East + 12 * v);
					speeds.Add(6); headings.Add(0);
				}
				vessels.Add(new TrafficVessel(v, RemovedMmsi + v, "SYNTHETIC", 31, TrafficClass.TugTow, 45, 12, 2,
					start - 600, start + 600, 21, 1, true, false));
			}
			var pack = new TrafficPack(Day, epoch, -3600, 90000, vessels, new TrafficReports(indexes.ToArray(), segments.ToArray(),
				times.ToArray(), north.ToArray(), east.ToArray(), speeds.ToArray(), headings.ToArray(), headings.ToArray()), "");
			TrafficPackWriter.Write(pack, Path.Combine(root, "harbor/traffic", Day));
		}

		private static void Capture(Camera camera, string path)
		{
			var target = RenderTexture.GetTemporary(1280, 720, 24);
			var previous = RenderTexture.active;
			var previousTarget = camera.targetTexture;
			var texture = new Texture2D(1280, 720, TextureFormat.RGB24, false);
			try
			{
				camera.targetTexture = target;
				camera.Render();
				RenderTexture.active = target;
				texture.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0);
				texture.Apply();
				File.WriteAllBytes(path, texture.EncodeToPNG());
			}
			finally
			{
				camera.targetTexture = previousTarget; RenderTexture.active = previous;
				RenderTexture.ReleaseTemporary(target); Object.Destroy(texture);
			}
		}
	}
}
