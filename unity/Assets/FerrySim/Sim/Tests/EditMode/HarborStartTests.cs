using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using FerrySim.Core.Contracts;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Env;
using FerrySim.Core.Sea;
using FerrySim.Core.Serialization;
using FerrySim.Core.Traffic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Profiling;

namespace FerrySim.Sim.Tests
{
	/// <summary>Failure modes: duplicate resident data, retained retired packs, partial binds, changed candidates and late coverage holds.</summary>
	public class HarborStartTests
	{
		private string _root;
		private string _runtime;
		private string _day;
		private GameObject _object;
		private VesselSimulationRunner _runner;
		private ScenarioSettings _settings;
		private static readonly ConstantControls Controls = new ConstantControls(ControlInputs.Neutral);
		[SetUp]
		public void Setup()
		{
			_root = Path.Combine(Path.GetTempPath(), "harbor-start-" + Guid.NewGuid().ToString("N"));
			_runtime = Path.Combine(_root, "harbor/runtime");
			Directory.CreateDirectory(_runtime);
			var source = Path.Combine(TestSupport.RepoRoot, "core/dotnet/FerrySim.Core.Tests/World/Fixtures");
			foreach (var file in Directory.GetFiles(source))
			{
				File.Copy(file, Path.Combine(_runtime, Path.GetFileName(file)));
			}

			var pack = SyntheticPacks.Pack(SyntheticPacks.SummerDate);
			var depth = new DepthSet("harbor", "NAVD88", pack.Depth.OutsideDepth, pack.Depth.Grids, pack.Depth.Sources, "");
			var harbor = new EnvironmentPack("harbor", pack.Date, pack.EpochUtc, pack.CoverageStart, pack.CoverageEnd, depth, pack.CurrentStations, pack.WaterLevelStations, pack.WindStations, pack.Notes, "");
			_day = EnvironmentPackWriter.Write(harbor, Path.Combine(_root, "harbor/env"));
			var digest = File.ReadAllText(Path.Combine(_root, "harbor/env/depth/DIGEST")).Trim();
			var manifestPath = Path.Combine(_runtime, "manifest.json");
			var runtimeManifest = File.ReadAllText(manifestPath).Replace(new string ('0', 64), digest);
			// The old small runtime fixture predates the sea contract's explicit coordinate-frame link.
			if (!runtimeManifest.Contains("\"coordinate_frame\""))
				runtimeManifest = runtimeManifest.Insert(1, "\"coordinate_frame\":\"" + SeaPack.CoordinateFrame + "\",");
			File.WriteAllText(manifestPath, runtimeManifest);
			RehashRuntime();
			var position = LocalTangentPlane.World.ToGeodetic(100, 100);
			_settings = new ScenarioSettings
			{
				startLatitude = position.LatitudeDegrees,
				startLongitude = position.LongitudeDegrees,
				scenarioStartUtc = EnvironmentPacks.Iso(pack.EpochUtc),
				environment = new ScenarioEnvironment
				{
					pack = "harbor/" + pack.Date
				},
			};
			_object = new GameObject("harbor-atomic-start");
			_runner = _object.AddComponent<VesselSimulationRunner>();
			_runner.EnvironmentPacks = new EnvironmentPacks(_root);
			_runner.RecordRuns = false;
			_runner.Initialize(new ScenarioSettings(), Controls);
			_runner.AdvanceFrame(0.02);
		}

		[TearDown]
		public void Cleanup()
		{
			UnityEngine.Object.DestroyImmediate(_object);
			Directory.Delete(_root, true);
		}

		[TestCase("contacts")]
		[TestCase("day")]
		[TestCase("runtime")]
		[TestCase("factory")]
		[TestCase("traffic")]
		[TestCase("gate")]
		[TestCase("depth-link")]
		public void FailedCandidate_LeavesTheCurrentRunAndBindingsIntact(string failure)
		{
			var id = _runner.RunId;
			var driver = _runner.Driver;
			var env = _runner.RunEnvironment;
			var geometry = _runner.WorldGeometry;
			var path = failure == "day" ? Path.Combine(_day, "currents.csv") : Path.Combine(_runtime, failure == "contacts" ? "contacts.json" : "aids.json");
			if (failure == "day" || failure == "runtime")
			{
				File.AppendAllText(path, " ");
			}

			if (failure == "factory")
			{
				_runner.Factory = new FailingFactory();
			}

			if (failure == "traffic")
			{
				path = Path.Combine(WriteTraffic(), TrafficPackJson.ReportsFile);
				File.AppendAllText(path, " ");
			}

			if (failure == "depth-link")
			{
				path = Path.Combine(_runtime, "manifest.json");
				var depthDigest = File.ReadAllText(Path.Combine(_root, "harbor/env/depth/DIGEST")).Trim();
				File.WriteAllText(path, File.ReadAllText(path).Replace(depthDigest, new string ('a', 64)));
				RehashRuntime();
			}

			var error = Assert.Catch(() => _runner.InitializeHarbor(_settings, _runtime, (json, file) => failure == "contacts" ? throw new FormatException(file + ": fixture refusal") : EmptyWorldGeometry.Instance, Controls, validateStart: (candidate, vessel, state) =>
			{
				if (failure == "gate")
				{
					throw new InvalidOperationException("fixture start-gate refusal");
				}
			}));
			if (failure != "factory" && failure != "gate")
			{
				Assert.That(error.Message, Does.Contain(failure == "runtime" ? Path.Combine(_runtime, "DIGEST") : path));
			}

			Assert.That(_runner.RunId, Is.EqualTo(id));
			Assert.That(_runner.Driver, Is.SameAs(driver));
			Assert.That(_runner.RunEnvironment, Is.SameAs(env));
			Assert.That(_runner.WorldGeometry, Is.SameAs(geometry));
			Assert.That(_runner.AdvanceFrame(0.02).Steps, Is.EqualTo(2));
		}

		[Test]
		public void FirstHarborStartSkipsRetiredRunCollection_ThenSwitchCollects()
		{
			var host = new GameObject("fresh harbor start");
			try
			{
				var fresh = host.AddComponent<VesselSimulationRunner>();
				fresh.EnvironmentPacks = _runner.EnvironmentPacks;
				fresh.RecordRuns = false;
				fresh.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
				Assert.That(fresh.HarborLoadTimings.CollectionMilliseconds, Is.Zero, "a fresh runner has no retired run to collect");
				fresh.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
				Assert.That(fresh.HarborLoadTimings.CollectionMilliseconds, Is.GreaterThan(0), "switch collection is measured inside the transition");
			}
			finally { UnityEngine.Object.DestroyImmediate(host); }
		}

		[Test]
		public void PreviewedDay_IsTheAtomicStartsSnapshot_WithoutReadingOrDecodingItAgain()
		{
			var preview = _runner.EnvironmentPacks.LoadHarborDay(_settings.environment.pack);
			var repeated = _runner.EnvironmentPacks.LoadHarborDay(_settings.environment.pack);
			Assert.That(repeated, Is.SameAs(preview), "field changes reuse one verified preview snapshot");
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			Assert.That(_runner.RunEnvironment.Pack, Is.SameAs(preview));
			Assert.That(_runner.RunEnvironment.Pack.Digest, Is.EqualTo(preview.Digest));
			Assert.That(_runner.HarborLoadTimings.Day.TotalMilliseconds, Is.Zero, "a reused day has no read/hash/decode phase");
		}

		[Test]
		public void FreshAndPreviewedStarts_RecordAndReplayIdenticalStateAndTrafficDigests()
		{
			WriteTraffic();
			_runner.RecordRuns = true;
			_runner.RecordingDirectory = Path.Combine(_root, "recordings");
			RecordedRun Record()
			{
				_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
				for (var frame = 0; frame < 100; frame++) _runner.AdvanceFrame(.02);
				_runner.EndRun();
				Assert.That(_runner.RecordingError, Is.Null);
				return RecordedRun.Load(_runner.LastRecordingPath);
			}

			var fresh = Record();
			_runner.EnvironmentPacks = new EnvironmentPacks(_root);
			_runner.EnvironmentPacks.LoadHarborDay(_settings.environment.pack);
			var previewed = Record();
			Assert.That(previewed.StateDigest, Is.EqualTo(fresh.StateDigest));
			Assert.That(previewed.TrafficEvents.Digest, Is.EqualTo(fresh.TrafficEvents.Digest));
			Assert.That(previewed.Header[RunEnvironment.DigestKey], Is.EqualTo(fresh.Header[RunEnvironment.DigestKey]));
			foreach (var run in new[] { fresh, previewed })
			{
				var replay = ReplayPlayer.Verify(run, _runner.Parameters, new VesselDynamicsFactory(),
					packs: _runner.EnvironmentPacks, trafficPacks: _runner.TrafficPacks);
				Assert.That(replay.Matches, Is.True, replay.ToString());
			}
			TestContext.WriteLine("state " + fresh.StateDigest + ", traffic " + fresh.TrafficEvents.Digest);
		}

		[Test]
		public void SwitchingDaysAndTraffic_ReleasesThePreviousRunPacks()
		{
			WriteTraffic();
			var retired = StartAndCaptureRetiredData();
			var pack = SyntheticPacks.Pack(SyntheticPacks.WinterDate);
			var depth = new DepthSet("harbor", "NAVD88", pack.Depth.OutsideDepth, pack.Depth.Grids, pack.Depth.Sources, "");
			var harbor = new EnvironmentPack("harbor", pack.Date, pack.EpochUtc, pack.CoverageStart, pack.CoverageEnd, depth,
				pack.CurrentStations, pack.WaterLevelStations, pack.WindStations, pack.Notes, "");
			EnvironmentPackWriter.Write(harbor, Path.Combine(_root, "harbor/env"));
			_settings.environment.pack = "harbor/" + pack.Date;
			_settings.scenarioStartUtc = EnvironmentPacks.Iso(pack.EpochUtc);
			_settings.traffic = new ScenarioTraffic();
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
			foreach (var reference in retired)
			{
				Assert.That(reference.IsAlive, Is.False, "the runner, observers and one-day cache must release retired data");
			}
			Assert.That(_runner.RunEnvironment.Pack.Date, Is.EqualTo(pack.Date));
			Assert.That(_runner.AdvanceFrame(.02).Steps, Is.EqualTo(2));
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private WeakReference[] StartAndCaptureRetiredData()
		{
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			return new[] { new WeakReference(_runner.RunEnvironment), new WeakReference(_runner.RunEnvironment.Pack),
				new WeakReference(_runner.Traffic), new WeakReference(_runner.Traffic.Pack), new WeakReference(_runner.TrafficMonitor) };
		}

		[Test]
		public void SuccessfulStart_BindsTheBundleAndKeepsObserverCountersSeparate()
		{
			var id = _runner.RunId;
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			Assert.That(_runner.RunId, Is.Not.EqualTo(id));
			Assert.That(_runner.HarborRuntime.Stops.Count, Is.EqualTo(1));
			Assert.That(_runner.RunEnvironment.Observer, Is.Not.SameAs(_runner.RunEnvironment.Simulation));
			var before = _runner.RunEnvironment.PackRun.Coverage;
			_runner.RunEnvironment.WaterLevel(1e9, 1e9, 1e9);
			Assert.That(_runner.RunEnvironment.PackRun.Coverage.TimeHolds, Is.EqualTo(before.TimeHolds));
			Assert.That(_runner.RunEnvironment.PackRun.Coverage.DepthMisses, Is.EqualTo(before.DepthMisses));
		}

		[TestCase(0)]
		[TestCase(900)]
		[TestCase(-3600)]
		public void HarborSea_MovesOnlyVerticalMotionWithoutChangingPhysicsCoverage(int secondsAfterMidnight)
		{
			// Midnight is the picker's earliest start. Also exercise a start at the actual
			// coverage edge, where the sea's historical wind knots necessarily hold.
			_settings.scenarioStartUtc = EnvironmentPacks.Iso(_settings.StartUtc.AddSeconds(secondsAfterMidnight));
			var states = new VesselState[6000];
			var controls = new ScriptedControls(step => new ControlInputs(0, 0, step < 3000 ? .2 : -.2));
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, controls);
			Assert.That(_runner.RunEnvironment.Simulation, Is.Not.InstanceOf<ISeaSurface>());
			Assert.That(_runner.RunEnvironment.ObserverSea, Is.Null);
			for (var i = 0; i < states.Length; i++)
			{
				Assert.That(_runner.AdvanceFrame(.01).Steps, Is.EqualTo(1));
				states[i] = _runner.State;
			}
			var calmCoverage = _runner.RunEnvironment.PackRun.Coverage;
			Assert.That(_runner.Hold, Is.EqualTo(RunHold.None));
			WriteSea();
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, controls);
			var environment = _runner.RunEnvironment;
			Assert.That(environment.Simulation, Is.InstanceOf<ISeaSurface>());
			Assert.That(((ISeaSurface)environment.Simulation).IsCalm, Is.False);
			Assert.That(environment.ObserverWindSea, Is.Not.Null);
			Assert.That(environment.ObserverSea, Is.Not.SameAs(environment.Simulation));
			Assert.That(environment.ObserverSea.IsCalm, Is.False);
			Bits(((ISeaSurface)environment.Simulation).Elevation(100, 100, 17), environment.ObserverSea.Elevation(100, 100, 17));
			var changed = false;
			for (var i = 0; i < states.Length; i++)
			{
				Assert.That(_runner.AdvanceFrame(.01).Steps, Is.EqualTo(1));
				var a = states[i];
				var b = _runner.State;
				Bits(a.North, b.North); Bits(a.East, b.East); Bits(a.Heading, b.Heading);
				Bits(a.Surge, b.Surge); Bits(a.Sway, b.Sway); Bits(a.YawRate, b.YawRate);
				changed |= a.Roll != b.Roll || a.Pitch != b.Pitch;
			}
			Assert.That(changed, Is.True);
			// Looking far outside wind time coverage at render time must not hold physics.
			environment.ObserverSea.Elevation(100, 100, -1e6);
			var seaCoverage = environment.PackRun.Coverage;
			Assert.That(_runner.Hold, Is.EqualTo(RunHold.None));
			Assert.That(seaCoverage.Samples, Is.EqualTo(calmCoverage.Samples));
			Assert.That(seaCoverage.DepthSamples, Is.EqualTo(calmCoverage.DepthSamples));
			Assert.That(seaCoverage.DepthMisses, Is.EqualTo(calmCoverage.DepthMisses));
			Assert.That(seaCoverage.TimeHolds, Is.EqualTo(calmCoverage.TimeHolds));
			Assert.That(seaCoverage.DepthMisses, Is.Zero);
			Assert.That(seaCoverage.TimeHolds, Is.Zero);
		}

		[TestCase("sea_model", "unsupported/99")]
		[TestCase("sea_sha256", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
		public void RecordedSeaRefusesConflictingHeaderInEitherOrder(string key, string wrong)
		{
			WriteSea();
			_runner.RecordRuns = true;
			_runner.RecordingDirectory = Path.Combine(_root, "recordings");
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			for (var frame = 0; frame < 10; frame++) _runner.AdvanceFrame(.02);
			_runner.EndRun();
			var valid = RecordedRun.Load(_runner.LastRecordingPath);
			var text = File.ReadAllText(valid.TelemetryPath);
			var header = "# " + key + ": " + valid.Header[key];
			var conflict = "# " + key + ": " + wrong;
			foreach (var replacement in new[] { conflict + "\n" + header, header + "\n" + conflict })
			{
				var path = Path.Combine(_runner.RecordingDirectory, Guid.NewGuid().ToString("N") + ".csv");
				File.WriteAllText(path, text.Replace(header, replacement));
				Assert.That(() => RecordedRun.Load(path), Throws.TypeOf<FormatException>().With.Message.Contains(key));
			}
		}

		[Test]
		public void HarborSea_RecordedAndReplayedAndOldRecordingStaysCalm()
		{
			_runner.RecordRuns = true;
			_runner.RecordingDirectory = Path.Combine(_root, "recordings");
			RecordedRun Record()
			{
				_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
				for (var frame = 0; frame < 100; frame++) _runner.AdvanceFrame(.02);
				_runner.EndRun();
				Assert.That(_runner.RecordingError, Is.Null);
				return RecordedRun.Load(_runner.LastRecordingPath);
			}
			var legacy = Record();
			Assert.That(legacy.Header.ContainsKey("sea_model"), Is.False);
			Assert.That(legacy.Header.ContainsKey("sea_sha256"), Is.False);
			var digest = WriteSea();
			var waves = Record();
			Assert.That(waves.Header["sea_model"], Is.EqualTo("wind-swell/2"));
			Assert.That(waves.Header["sea_sha256"], Is.EqualTo(digest));
			Assert.That(waves.StateDigest, Is.Not.EqualTo(legacy.StateDigest));
			foreach (var recording in new[] { legacy, waves })
			{
				var replay = ReplayPlayer.Verify(recording, _runner.Parameters, new VesselDynamicsFactory(), packs: _runner.EnvironmentPacks);
				Assert.That(replay.Matches, Is.True, replay.ToString());
				Assert.That(replay.ReplayedDigest, Is.EqualTo(recording.StateDigest));
				_runner.InitializeReplay(recording);
				Assert.That(_runner.RunEnvironment.ObserverSea != null, Is.EqualTo(recording == waves));
				for (var frame = 0; frame <= recording.StepCount && !_runner.ReplayCompleted; frame++) _runner.AdvanceFrame(.02);
				Assert.That(_runner.ReplayCompleted, Is.True);
				Assert.That(_runner.ReplayResult.Matches, Is.True, _runner.ReplayResult.ToString());
			}
			PreserveSeaFixture("wind-only");
			RefusesObsoleteModel(waves, "wind-swell/1");
			var different = WriteSea(10);
			Assert.That(different, Is.Not.EqualTo(digest));
			var refused = ReplayPlayer.Verify(waves, _runner.Parameters, new VesselDynamicsFactory(), packs: _runner.EnvironmentPacks);
			Assert.That(refused.Matches, Is.False);
			Assert.That(refused.ToString(), Does.Contain(digest).And.Contain(different));
			var id = _runner.RunId;
			var error = Assert.Throws<InvalidOperationException>(() => _runner.InitializeReplay(waves));
			Assert.That(error.Message, Does.Contain(digest).And.Contain(different));
			Assert.That(_runner.RunId, Is.EqualTo(id));
		}

		[Test]
		public void CorruptSeaPack_RefusesCandidateBeforeReplacingCurrentRun()
		{
			WriteSea();
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			var id = _runner.RunId;
			var environment = _runner.RunEnvironment;
			var file = Path.Combine(_root, "harbor/sea/fetch.bin");
			var bytes = File.ReadAllBytes(file);
			bytes[0] ^= 1;
			File.WriteAllBytes(file, bytes);
			Assert.That(() => _runner.InitializeHarbor(_settings, _runtime, (json, path) => EmptyWorldGeometry.Instance, Controls),
				Throws.InstanceOf<SeaPackException>().With.Message.Contains(file));
			Assert.That(_runner.RunId, Is.EqualTo(id));
			Assert.That(_runner.RunEnvironment, Is.SameAs(environment));
			Assert.That(_runner.AdvanceFrame(.02).Steps, Is.EqualTo(2));
		}

		[Test]
		public void ValidSeaPackLinkedToDifferentRuntime_RefusesCandidateBeforeReplacingCurrentRun()
		{
			WriteSea(runtimeDigest: new string('a', 64));
			var id = _runner.RunId;
			var environment = _runner.RunEnvironment;
			var error = Assert.Throws<SeaPackException>(() =>
				_runner.InitializeHarbor(_settings, _runtime, (json, path) => EmptyWorldGeometry.Instance, Controls));
			Assert.That(error.File, Is.EqualTo(Path.Combine(_root, "harbor/sea/manifest.json")));
			Assert.That(error.Message, Does.Contain("digest mismatch"));
			Assert.That(_runner.RunId, Is.EqualTo(id));
			Assert.That(_runner.RunEnvironment, Is.SameAs(environment));
			Assert.That(_runner.AdvanceFrame(.02).Steps, Is.EqualTo(2));
		}

		[Test]
		public void TrafficWakes_RecordCompositeAndReplayLegacyWindOnlyAndCalm()
		{
			WriteMovingTraffic(2);
			_runner.RecordRuns = true;
			_runner.RecordingDirectory = Path.Combine(_root, "wake-recordings");
			RecordedRun Record()
			{
				_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
				for (var i = 0; i < 100; i++) Assert.That(_runner.AdvanceFrame(.1).Steps, Is.EqualTo(10));
				_runner.EndRun();
				Assert.That(_runner.RecordingError, Is.Null);
				return RecordedRun.Load(_runner.LastRecordingPath);
			}
			var calm = Record();
			Assert.That(calm.SeaModel, Is.Null);
			Assert.That(_runner.RunEnvironment.ObserverWakeField, Is.Null, "without a sea pack, even traffic wakes are calm");
			var digest = WriteSea();
			var waves = Record();
			Assert.That(waves.SeaModel, Is.EqualTo("wind-swell-wake/3"));
			Assert.That(waves.SeaDigest, Is.EqualTo(digest));
			Assert.That(waves.TrafficRemovedMmsi, Is.EqualTo(366100000));
			var field = _runner.RunEnvironment.ObserverWakeField;
			Assert.That(field, Is.Not.Null);
			Assert.That(field.MakesWake(_runner.Traffic.RemovedVessel), Is.False);
			Assert.That(field.MakesWake(1), Is.True);

			// The current wind-only model also allows traffic without wake excitation.
			// Record that composition (no extra surfaces) with the same traffic log.
			var pack = _runner.EnvironmentPacks.Load(_settings.environment.pack);
			var runtime = HarborRuntimePackJson.Load(_runtime);
			var seaPack = SeaPackJson.Load(Path.Combine(_root, "harbor/sea"));
			var environment = RunEnvironment.ForPack(pack, _settings.StartUtc, null, seaPack.CreateField(runtime), digest);
			var vessel = _runner.Parameters;
			var initial = _settings.InitialState(environment.Observer);
			var factory = new VesselDynamicsFactory();
			var simulation = factory.Create(vessel, environment.StartRun(), initial);
			var traffic = _settings.CreateTraffic(_runner.TrafficPacks);
			var monitor = traffic.StartRun(HullOutline.FromContact(vessel), TrafficAlarmLimits.Default);
			var header = RunRecorder.BuildHeader(_settings, vessel, simulation, factory.GetType().FullName, initial, environment, 10);
			header.AddRange(RunRecorder.TrafficHeader(traffic));
			var driver = new FixedStepDriver(simulation, Controls);
			string path;
			using (var recorder = RunRecorder.Create(_runner.RecordingDirectory, "legacy-wind", 10, header, traffic, monitor, controlSource: Controls))
			{
				driver.AddObserver(recorder);
				driver.AddObserver(new TrafficStepObserver(monitor) { Recorder = recorder });
				for (var step = 0; step < waves.StepCount; step++) driver.StepOnce();
				recorder.Finish(driver.StepCount, driver.CurrentState, simulation.Telemetry);
				path = recorder.TelemetryPath;
			}
			var oldWind = RecordedRun.Load(path);
			Assert.That(oldWind.SeaModel, Is.EqualTo(WindSea.ModelVersion));
			Assert.That(oldWind.HasTraffic, Is.True);
			Assert.That(waves.StateDigest, Is.Not.EqualTo(oldWind.StateDigest), "traffic wakes must excite the vessel, not merely label a recording");
			foreach (var run in new[] { calm, oldWind, waves })
			{
				var result = ReplayPlayer.Verify(run, vessel, factory, packs: _runner.EnvironmentPacks, trafficPacks: _runner.TrafficPacks);
				Assert.That(result.Matches, Is.True, result.ToString());
				_runner.InitializeReplay(run);
				Assert.That(_runner.RunEnvironment.ObserverWakeField != null, Is.EqualTo(run == waves));
				for (var frame = 0; frame < 1000 && !_runner.ReplayCompleted; frame++) _runner.AdvanceFrame(.1);
				Assert.That(_runner.ReplayCompleted, Is.True);
				Assert.That(_runner.ReplayResult.Matches, Is.True, _runner.ReplayResult.ToString());
			}
			PreserveSeaFixture("wind-wakes");
			RefusesObsoleteModel(waves, "wind-swell-wake/1");
			RefusesObsoleteModel(waves, "wind-swell-wake/2");
			RefusesObsoleteModel(oldWind, "wind-swell/1");
		}

		private void RefusesObsoleteModel(RecordedRun recording, string oldModel)
		{
			Assert.That(oldModel, Is.Not.EqualTo(recording.SeaModel), "the obsolete-model fixture must actually change identity");
			var path = Path.Combine(Path.GetDirectoryName(recording.TelemetryPath), Guid.NewGuid().ToString("N") + "-obsolete.csv");
			var lines = File.ReadAllLines(recording.TelemetryPath);
			var index = Array.IndexOf(lines, "# sea_model: " + recording.SeaModel);
			Assert.That(index, Is.GreaterThanOrEqualTo(0), "the recorded model header must be present");
			lines[index] = "# sea_model: " + oldModel;
			File.WriteAllLines(path, lines);
			var obsolete = RecordedRun.Load(path);
			Assert.That(obsolete.SeaModel, Is.EqualTo(oldModel));
			Assert.That(obsolete.SeaModel, Is.Not.EqualTo(recording.SeaModel));
			Assert.That(obsolete.SeaDigest, Is.EqualTo(recording.SeaDigest));
			var result = ReplayPlayer.Verify(obsolete, _runner.Parameters, new VesselDynamicsFactory(),
				packs: _runner.EnvironmentPacks, trafficPacks: _runner.TrafficPacks);
			Assert.That(result.Matches, Is.False);
			Assert.That(result.RowsCompared, Is.Zero, "refuse the model before simulating any rows");
			Assert.That(result.ToString(), Does.Contain("unsupported sea model").And.Contain(oldModel));
			var id = _runner.RunId;
			var error = Assert.Throws<InvalidOperationException>(() => _runner.InitializeReplay(obsolete));
			Assert.That(error.Message, Does.Contain("unsupported sea model").And.Contain(oldModel));
			Assert.That(_runner.RunId, Is.EqualTo(id), "a refused replay must not replace the current run");
			TestContext.WriteLine($"Refused {oldModel}; current models: {WindSea.ModelVersion}, {RunEnvironment.WakeModelVersion}.");
		}

		// Optional evidence output for rerunning model-version fixtures. Ordinary tests
		// still use and clean up their independent temporary pack/recording directories.
		private void PreserveSeaFixture(string name)
		{
			var output = System.Environment.GetEnvironmentVariable("FERRYSIM_SEA_FIXTURE_OUTPUT");
			if (string.IsNullOrEmpty(output)) return;
			var destination = Path.Combine(output, name);
			foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories))
			{
				var target = Path.Combine(destination, Path.GetRelativePath(_root, file));
				Directory.CreateDirectory(Path.GetDirectoryName(target));
				File.Copy(file, target, true);
			}
		}

		[Test]
		public void Busy485Traffic_PhysicsStepCostWithWindAndWakesVersusCalm()
		{
			WriteMovingTraffic(485);
			var pack = _runner.EnvironmentPacks.Load(_settings.environment.pack);
			var traffic = _settings.CreateTraffic(_runner.TrafficPacks);
			var p = TestSupport.LoadTClass();
			var calm = RunEnvironment.ForPack(pack, _settings.StartUtc);
			var field = new SeaField(40000, 1, 25);
			var physicsWake = TrafficWakeField.ForRun(traffic);
			Assert.Throws<ArgumentException>(() => RunEnvironment.ForPack(pack, _settings.StartUtc, null, field, new string('a', 64),
				physicsWake, physicsWake), "the observer and physics must not share mutable knot caches");
			var waves = RunEnvironment.ForPack(pack, _settings.StartUtc, null, field, new string('a', 64),
				physicsWake, TrafficWakeField.ForRun(traffic));
			var start = _settings.InitialState(calm.Observer);
			var factory = new VesselDynamicsFactory();
			var a = factory.Create(p, calm.StartRun(), start);
			var b = factory.Create(p, waves.StartRun(), start);
			var control = new ControlInputs(.05, .05, .1);
			for (var i = 0; i < 500; i++) { a.Step(control); b.Step(control); }
			var watch = System.Diagnostics.Stopwatch.StartNew();
			for (var i = 0; i < 6000; i++) a.Step(control);
			var calmUs = watch.Elapsed.TotalMilliseconds * 1000 / 6000;
			watch.Restart();
			for (var i = 0; i < 6000; i++) b.Step(control);
			var waveUs = watch.Elapsed.TotalMilliseconds * 1000 / 6000;
			Bits(a.State.North, b.State.North); Bits(a.State.East, b.State.East);
			Bits(a.State.Surge, b.State.Surge); Bits(a.State.Sway, b.State.Sway);
			Bits(a.State.YawRate, b.State.YawRate); Bits(a.State.Heading, b.State.Heading);
			Assert.That(a.State.Down, Is.Not.EqualTo(b.State.Down));
			TestContext.WriteLine($"485 moving vessels: direct core Step calm {calmUs:F2} us; wind+traffic wakes {waveUs:F2} us; 6000 steps each");
		}

		private void WriteMovingTraffic(int count)
		{
			var epoch = _settings.StartUtc;
			var vessels = new System.Collections.Generic.List<TrafficVessel>();
			var index = new System.Collections.Generic.List<int>();
			var segment = new System.Collections.Generic.List<int>();
			var times = new System.Collections.Generic.List<double>();
			var north = new System.Collections.Generic.List<double>();
			var east = new System.Collections.Generic.List<double>();
			var speed = new System.Collections.Generic.List<float>();
			var course = new System.Collections.Generic.List<float>();
			for (var v = 0; v < count; v++)
			{
				var n = v < 20 ? 170 + 12 * v : -7000 + v % 25 * 1300;
				var e = v < 20 ? 100 + 3 * v : -9000 + v / 25 * 1400;
				for (var k = 0; k < 21; k++)
				{
					var t = -600 + 60 * k;
					index.Add(v); segment.Add(0); times.Add(t); north.Add(n + 6 * t); east.Add(e);
					speed.Add(6); course.Add(0);
				}
				vessels.Add(new TrafficVessel(v, 366100000 + v, "SYNTHETIC", 31, TrafficClass.TugTow,
					40, 10, 2, -600, 600, 21, 1, true, false));
			}
			var pack = new TrafficPack(SyntheticPacks.SummerDate, epoch, -3600, 90000, vessels,
				new TrafficReports(index.ToArray(), segment.ToArray(), times.ToArray(), north.ToArray(), east.ToArray(),
					speed.ToArray(), course.ToArray(), course.ToArray()), string.Empty);
			TrafficPackWriter.Write(pack, Path.Combine(_root, "harbor/traffic", pack.Date));
			_runner.TrafficPacks = new TrafficPacks(_root);
			_settings.traffic = new ScenarioTraffic { day = pack.Date, leaveOut = ScenarioTraffic.ByMmsi, leaveOutMmsi = 366100000 };
		}

		private static void Bits(double a, double b) =>
			Assert.That(BitConverter.DoubleToInt64Bits(b), Is.EqualTo(BitConverter.DoubleToInt64Bits(a)));

		// The Python-generated manifest supplies the exact schema constants. Replace only fixture
		// linkage, lattice dimensions and binary hashes; build arrays for the small runtime fixture.
		private string WriteSea(float cap = 12, string runtimeDigest = null)
		{
			var runtime = HarborRuntimePackJson.Load(_runtime);
			var lattice = runtime.Geoid;
			var folder = Path.Combine(_root, "harbor/sea");
			Directory.CreateDirectory(folder);
			var names = new[] { "fetch.bin", "exposure.bin", "depth_cap.bin" };
			var fixture = Path.Combine(TestSupport.RepoRoot, "core/dotnet/FerrySim.Core.Tests/Sea/PythonFixture");
			var manifest = File.ReadAllText(Path.Combine(fixture, "manifest.json"));
			using (var fetch = new BinaryWriter(File.Create(Path.Combine(folder, names[0]))))
			using (var exposure = new BinaryWriter(File.Create(Path.Combine(folder, names[1]))))
			using (var depth = new BinaryWriter(File.Create(Path.Combine(folder, names[2]))))
			{
				for (var row = 0; row < lattice.Rows; row++)
					for (var col = 0; col < lattice.Columns; col++)
					{
						var active = lattice.CellActive(row, col) || lattice.CellActive(row - 1, col) ||
							lattice.CellActive(row, col - 1) || lattice.CellActive(row - 1, col - 1);
						for (var sector = 0; sector < 16; sector++) fetch.Write((ushort)(active ? 40000 : 65535));
						exposure.Write(active ? 1f : -1f);
						exposure.Write((ushort)(active ? 65535 : 0));
						depth.Write(active ? cap : -1f);
					}
			}
			string Replace(string key, string value) => System.Text.RegularExpressions.Regex.Replace(manifest,
				"\"" + key + "\":(?:\"[^\"]*\"|[0-9]+)", "\"" + key + "\":" + value);
			manifest = Replace("rows", lattice.Rows.ToString(System.Globalization.CultureInfo.InvariantCulture));
			manifest = Replace("cols", lattice.Columns.ToString(System.Globalization.CultureInfo.InvariantCulture));
			manifest = Replace("runtime_digest", "\"" + (runtimeDigest ?? runtime.Digest) + "\"");
			manifest = Replace("environment_depth_digest", "\"" + runtime.EnvironmentDepthDigest + "\"");
			var files = new byte[names.Length][];
			for (var i = 0; i < names.Length; i++)
			{
				files[i] = File.ReadAllBytes(Path.Combine(folder, names[i]));
				manifest = Replace(names[i], "\"" + EnvironmentPackDigests.Sha256Hex(files[i]) + "\"");
			}
			var manifestBytes = Encoding.UTF8.GetBytes(manifest);
			File.WriteAllBytes(Path.Combine(folder, "manifest.json"), manifestBytes);
			var digest = EnvironmentPackDigests.FieldDigest(manifestBytes, names, files);
			File.WriteAllBytes(Path.Combine(folder, "DIGEST"), EnvironmentPackDigests.DigestFileBytes(digest));
			return digest;
		}

		[TestCase(false)]
		[TestCase(true)]
		public void UnequalSuppliedHarborVessel_DoesNotClaimTheFileDigest(bool sameId)
		{
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			var supplied = sameId ? TestSupport.LoadTClass() : VesselParametersJson.Load(SimPaths.Resolve("vessels/k-class.json"));
			if (sameId) supplied.Particulars.MaxDraft.Value += .1;
			_runner.RecordRuns = true;
			_runner.RecordingDirectory = Path.Combine(_root, "recordings");
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls, supplied);
			Assert.That(_runner.Parameters, Is.SameAs(supplied));
			Assert.That(_runner.AdvanceFrame(.02).Steps, Is.EqualTo(2));
			_runner.EndRun();
			Assert.That(RecordedRun.Load(_runner.LastRecordingPath).Header.ContainsKey(RunRecorder.VesselDigestKey), Is.False);
		}

		[Test]
		public void SuccessfulStart_NotifiesBindingsBeforeItsFirstPlacement()
		{
			RunEnvironment bound = null;
			_runner.RunStarted += () => bound = _runner.RunEnvironment;
			_runner.BeforePlacement += () => Assert.That(bound, Is.SameAs(_runner.RunEnvironment));
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			_runner.AdvanceFrame(.025);
			Assert.That(_runner.RenderTime, Is.EqualTo(.015).Within(1e-12));
		}

		[Test]
		public void HarborStepping_WithTrafficTimingAndCoverageObserver_AllocatesNothing()
		{
			WriteTraffic();
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			for (var i = 0; i < 100; i++)
			{
				_runner.AdvanceFrame(.01);
			}

			var chars = new char[8];
			var recorder = Recorder.Get("GC.Alloc");
			recorder.enabled = false;
			recorder.FilterToCurrentThread();
			recorder.enabled = true;
			var control = new string (chars);
			recorder.enabled = false;
			var calibration = recorder.sampleBlockCount;
			GC.KeepAlive(control);
			Assert.That(calibration, Is.EqualTo(1));
			recorder.enabled = true;
			for (var i = 0; i < 1000; i++)
			{
				_runner.AdvanceFrame(.01);
			}

			recorder.enabled = false;
			var allocations = recorder.sampleBlockCount;
			recorder.CollectFromAllThreads();
			Assert.That(_runner.Hold, Is.EqualTo(RunHold.None));
			Assert.That(_runner.Driver.StepCount, Is.EqualTo(1100));
			Assert.That(_runner.TrafficStepMilliseconds, Is.GreaterThan(0));
			Assert.That(_runner.TrafficStepP95Milliseconds, Is.GreaterThan(0));
			Assert.That(allocations, Is.Zero, "calibrated GC.Alloc includes physics, coverage readout, actual traffic monitor and its rolling timing window");
		}

		[TestCase(false, 0)]
		[TestCase(true, 1)]
		public void HeldOutsideCoveredWater_KeepsTheLastDrawnPosition(bool time, int placements)
		{
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			_runner.Driver.AddObserver(new MissObserver(_runner.RunEnvironment.PackRun, time));
			_runner.AdvanceFrame(0.1);
			Assert.That(_runner.Hold, Is.EqualTo(time ? RunHold.BeyondDayData : RunHold.OutsideCoveredWater));
			var placed = 0;
			_runner.BeforePlacement += () => placed++;
			_runner.ApplyRenderPose();
			// Past covered water the harbor datum refuses the held pose, so the vessel is not placed again; a day-end hold still is.
			Assert.That(placed, Is.EqualTo(placements));
			Assert.That(_runner.RenderPose.North, Is.EqualTo(_runner.State.North), "the render pose still follows the held state");
		}

		[TestCase(false, RunHold.OutsideCoveredWater)]
		[TestCase(true, RunHold.BeyondDayData)]
		public void FirstIncreasedCounter_HoldsWithinFrame_UntilANewStart(bool time, RunHold expected)
		{
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			_runner.Driver.AddObserver(new MissObserver(_runner.RunEnvironment.PackRun, time));
			_runner.AdvanceFrame(0.1);
			// The fault is injected after the runner's observer, so it is seen at the next completed step.
			Assert.That(_runner.Driver.StepCount, Is.InRange(1L, 2L));
			Assert.That(_runner.Hold, Is.EqualTo(expected));
			var held = _runner.Driver.StepCount;
			_runner.Resume();
			_runner.AdvanceFrame(0.1);
			Assert.That(_runner.Driver.StepCount, Is.EqualTo(held));
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			Assert.That(_runner.Hold, Is.EqualTo(RunHold.None));
			Assert.That(_runner.AdvanceFrame(0.02).Steps, Is.EqualTo(2));
			_runner.EndRun();
			Assert.That(_runner.Hold, Is.EqualTo(RunHold.None));
		}

		[Test]
		public void EndingACoverageHeldRun_DoesNotPlaceAgainBeforeANewStart()
		{
			_runner.InitializeHarbor(_settings, _runtime, (json, file) => EmptyWorldGeometry.Instance, Controls);
			_runner.Driver.AddObserver(new MissObserver(_runner.RunEnvironment.PackRun, false));
			_runner.AdvanceFrame(.1);
			Assert.That(_runner.Hold, Is.EqualTo(RunHold.OutsideCoveredWater));
			var placed = 0;
			_runner.BeforePlacement += () => placed++;
			_runner.EndRun();
			Assert.That(_runner.Hold, Is.EqualTo(RunHold.None));
			_runner.ApplyRenderPose();
			Assert.That(placed, Is.Zero, "ended runs retain the last safe drawn position");
		}

		private string WriteTraffic()
		{
			var date = SyntheticPacks.SummerDate;
			var pack = new TrafficPack(date, _settings.StartUtc, -3600, 90000, new[] { new TrafficVessel(0, 123456789, "SYNTHETIC", 52, TrafficClass.TugTow, 30, 10, 3, 0, 120, 2, 1, false, false) }, new TrafficReports(new[] { 0, 0 }, new[] { 0, 0 }, new double[] { 0, 120 }, new double[] { 500, 500 }, new double[] { 500, 500 }, new float[] { 0, 0 }, new float[] { 0, 0 }, new float[] { 0, 0 }), string.Empty);
			_runner.TrafficPacks = new TrafficPacks(_root);
			_settings.traffic = new ScenarioTraffic
			{
				day = date,
				leaveOut = ScenarioTraffic.Off
			};
			return TrafficPackWriter.Write(pack, Path.Combine(_root, "harbor/traffic", date));
		}

		private sealed class MissObserver : IStepObserver
		{
			private readonly DataEnvironment _env;
			private readonly bool _time;
			public MissObserver(DataEnvironment env, bool time)
			{
				_env = env;
				_time = time;
			}

			public void BeforeStep(long step, in VesselState state, in VesselTelemetry telemetry, in ControlInputs controls)
			{
			}

			public void AfterStep(long stepCount, in VesselState state, in VesselTelemetry telemetry)
			{
				if (_time)
				{
					_env.SampleCurrent(100, 100, 1e9);
				}
				else
				{
					_env.SampleDepth(1e9, 1e9, state.Time);
				}
			}
		}

		private sealed class FailingFactory : ISimulationFactory
		{
			public ISimulation Create(VesselParameters vessel, IEnvironment environment, in VesselState initial) => throw new InvalidOperationException("fixture factory failure");
			public ISimulation Create(VesselParameters vessel, IEnvironment environment, IWorldGeometry geometry, in VesselState initial) => throw new InvalidOperationException("fixture factory failure");
		}

		private void RehashRuntime()
		{
			using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			void Add(string name)
			{
				sha.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
				sha.AppendData(File.ReadAllBytes(Path.Combine(_runtime, name)));
				sha.AppendData(new byte[] { 0 });
			}

			Add("manifest.json");
			foreach (var name in HarborRuntimePackJson.Files)
			{
				Add(name);
			}

			File.WriteAllText(Path.Combine(_runtime, "DIGEST"), BitConverter.ToString(sha.GetHashAndReset()).Replace("-", "").ToLowerInvariant() + "\n");
		}
	}
}
