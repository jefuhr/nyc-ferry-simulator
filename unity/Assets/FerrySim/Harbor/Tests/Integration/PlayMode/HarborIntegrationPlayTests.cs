using System;
using System.Collections;
using System.Linq;
using FerrySim.Core.Env;
using FerrySim.Core.World;
using FerrySim.Sim;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace FerrySim.Harbor.Tests.Integration.PlayMode
{
	/// <summary>
	/// End to end on the checked-in harbor scene with the real services and data. Failure modes: a start that replaces the
	/// run without water, navigation or traffic bound; a refused face started anyway or refused without a shown reason; a run
	/// stepping without water under the hull; barges, aids or the day's traffic absent; a vessel leaving covered water
	/// that keeps stepping, or stops without the HUD saying why.
	/// </summary>
	public class HarborIntegrationPlayTests
	{
		[UnityTearDown]
		public IEnumerator UnloadHarborScene() => HarborSceneFixture.Unload();

		[UnityTest, Category("HarborRealData")]
		public IEnumerator HarborScene_Pier11AndStGeorge_WaterNavigationTraffic_AndACoverageHold()
		{
			HarborSceneFixture.RequireData();
			yield return HarborSceneFixture.Load(consoleScreens: false);
			var bootstrap = HarborSceneFixture.Bootstrap();
			var services = (HarborIntegrationServices)bootstrap.Services;
			var runner = bootstrap.Runner;
			runner.RecordRuns = false;
			var catalog = services.HarborCatalog;
			Assert.That(catalog.Landings.Count, Is.EqualTo(25));
			Assert.That(catalog.Days.Count, Is.EqualTo(28));
			Assert.That(services.Navigation, Is.Not.Null);
			Assert.That(services.Navigation.Barges.Count, Is.EqualTo(29), "one rigid barge per structure, resident before any run");
			Assert.That(services.Navigation.Aids.Count, Is.EqualTo(437), "the drawn aids; the eight boundary aids stay undrawn");
			Assert.That(services.Traffic, Is.Not.Null);
			Assert.That(services.Water.Current, Is.Null, "before the first run the water is the datum alone");
			Assert.That(services.Patches.Count, Is.Zero);
			Assert.That(runner.IsRunActive, Is.False);

			// St. George: listed, refused through the picker, with the reason shown.
			var ui = bootstrap.WheelhouseUI;
			yield return null;
			var picker = ui.View.Picker;
			ui.View.PickerVisible = true;
			picker.Landings.SelectedIndex = HarborSceneFixture.LandingIndex(catalog, HarborSceneFixture.StGeorgeStopId);
			Assert.That(picker.Choice.StopId, Is.EqualTo(HarborSceneFixture.StGeorgeStopId));
			Assert.That(picker.TryStartRun(), Is.False);
			Assert.That(picker.Problem, Does.Contain("St. George").And.Contain("waiting for a crew answer on the landing side"));
			Assert.That(picker.ProblemLabel.text, Is.EqualTo(picker.Problem), "the refusal is shown inline");
			Assert.That(runner.IsRunActive, Is.False, "a refused face never starts");
			Assert.That(services.Navigation.SelectedStopId, Is.EqualTo(HarborSceneFixture.StGeorgeStopId), "the picker's selection labels the stop");

			// Pier 11 on a traffic day at its busiest minute, through the catalog and the atomic launcher.
			var choice = new ScenarioChoice(HarborSceneFixture.Pier11StopId, HarborSceneFixture.TrafficDay, HarborSceneFixture.BusiestLocalMinute, catalog.Vessels[0].Id, traffic: true);
			Assert.That(catalog.TryCreate(choice, out var settings, out var problem), Is.True, problem);
			Assert.That(bootstrap.TryStart(settings, out problem), Is.True, problem);
			ui.View.PickerVisible = false;
			Assert.That(runner.IsRunActive, Is.True);
			Assert.That(runner.HarborRuntime, Is.Not.Null);
			Assert.That(runner.HarborRuntime.Digest, Is.EqualTo(services.Pack.Digest), "the runner's own copy of the runtime pack is the scene's");
			Assert.That(runner.HarborRuntime.EnvironmentDepthDigest, Is.EqualTo(runner.RunEnvironment.Pack.Depth.Digest));
			Assert.That(services.RunsBound, Is.EqualTo(1));
			Assert.That(services.Water.Current, Is.Not.Null, "the run's water was bound on RunStarted");
			Assert.That(services.Water.Current.Environment, Is.SameAs(runner.RunEnvironment));
			Assert.That(services.Patches.Count, Is.EqualTo(runner.RunEnvironment.Pack.Depth.Grids.Count), "one visual patch per depth grid");
			Assert.That(runner.TrafficEnabled, Is.True);
			Assert.That(services.Traffic.RosterCount, Is.GreaterThan(0), "the day's roster");
			yield return HarborSceneFixture.WaitReady(bootstrap, "pier-11");

			// The run steps on the run's water with water under the hull.
			var started = Time.realtimeSinceStartupAsDouble;
			while (runner.Driver.StepCount < 50)
			{
				Assert.That(Time.realtimeSinceStartupAsDouble - started, Is.LessThan(30), "the run did not step after the initial view");
				yield return null;
			}

			Assert.That(runner.Hold, Is.EqualTo(RunHold.None));
			Assert.That(runner.Environment.DepthMisses, Is.Zero, "water under the hull at every step");
			Assert.That(runner.Environment.TimeHolds, Is.Zero);
			var state = runner.State;
			var water = services.WaterSurface.EllipsoidalHeight(state.North, state.East, runner.RenderTime);
			Assert.That(double.IsFinite(water), Is.True);
			Assert.That(water, Is.EqualTo(services.Water.Current.EllipsoidalHeight(state.North, state.East, runner.RenderTime)), "the forwarder is the run's water");
			Assert.That(water - services.Water.Datum.Height(state.North, state.East), Is.EqualTo(runner.Environment.WaterLevelNavd88).Within(1e-3), "datum plus the run's local tide");
			var under = 0;
			foreach (var patch in services.Patches)
			{
				if (patch != null && patch.NodeCount > 0 && patch.Frame.OriginEcef.x != 0)
				{
					under++;
				}
			}

			Assert.That(under, Is.EqualTo(services.Patches.Count), "every patch baked its nodes");
			Assert.That(services.Traffic.ActiveCount, Is.GreaterThan(0), "traffic present on a traffic day");
			Assert.That(services.Navigation.Barges[0].Anchor, Is.Not.Null);

			// Leaving covered water at the outermost southern edge, selected from the loaded pack:
			// the run holds and the HUD says why. This must not target an old extent or an inactive tile hole.
			var depth = runner.RunEnvironment.Pack.Depth;
			var (southEdge, edgeEast) = SouthernWaterEdge(depth, services.Pack.Geoid);
			const double startInside = 100;
			var edge = HarborSceneFixture.FixtureStart("Coverage edge fixture", southEdge + startInside, edgeEast, 180, "2025-07-16T16:00:00Z", false, 15);
			Assert.That(depth.GridAt(edge.StartPosition.North, edge.StartPosition.East), Is.GreaterThanOrEqualTo(0), "fixture starts in active coverage");
			Assert.That(depth.GridAt(southEdge - 1, edgeEast), Is.EqualTo(-1), "the target is beyond the active grid extent");
			TestContext.WriteLine($"Coverage exit fixture: south edge={southEdge:R}, start inside={startInside:R}, east={edgeEast:R}");
			Assert.That(bootstrap.TryStart(edge, out problem), Is.True, problem);
			Assert.That(services.RunsBound, Is.EqualTo(2), "a new run binds new water before placement");
			Assert.That(runner.Hold, Is.EqualTo(RunHold.None));
			yield return HarborSceneFixture.WaitReady(bootstrap, "coverage-edge");
			started = Time.realtimeSinceStartupAsDouble;
			while (runner.Hold == RunHold.None)
			{
				Assert.That(Time.realtimeSinceStartupAsDouble - started, Is.LessThan(60), "the vessel never left covered water");
				yield return null;
			}

			Assert.That(runner.Hold, Is.EqualTo(RunHold.OutsideCoveredWater));
			Assert.That(runner.State.North, Is.LessThan(southEdge + 0.5), "held at the edge of the depth grids");
			var held = runner.Driver.StepCount;
			yield return new WaitForSecondsRealtime(0.25f);
			Assert.That(runner.Driver.StepCount, Is.EqualTo(held), "nothing continues on fallback data");
			Assert.That(bootstrap.ShownHold, Is.EqualTo(RunHold.OutsideCoveredWater));
			Assert.That(bootstrap.Status, Is.EqualTo(HarborBootstrap.HoldStatus(RunHold.OutsideCoveredWater)));
			var label = ui.Document.rootVisualElement.Q<Label>("harbor-status");
			Assert.That(label.text, Does.Contain("Run held").And.Contain("left the water"));
			Assert.That(label.resolvedStyle.display, Is.Not.EqualTo(DisplayStyle.None));

			// Ending the held run clears Hold but must not place its uncovered pose on the scene's strict datum.
			var lastDrawn = runner.transform.position;
			runner.EndRun();
			Assert.That(runner.Hold, Is.EqualTo(RunHold.None));
			Assert.DoesNotThrow(() => runner.ApplyRenderPose());
			yield return null;
			Assert.That(runner.transform.position, Is.EqualTo(lastDrawn));

			// A new start resumes.
			Assert.That(catalog.TryCreate(choice, out settings, out problem), Is.True, problem);
			Assert.That(bootstrap.TryStart(settings, out problem), Is.True, problem);
			Assert.That(runner.Hold, Is.EqualTo(RunHold.None));
			yield return null;
			Assert.That(bootstrap.ShownHold, Is.EqualTo(RunHold.None));
			Assert.That(bootstrap.Status, Is.Not.EqualTo(HarborBootstrap.HoldStatus(RunHold.OutsideCoveredWater)));
			Assert.That(services.RunsBound, Is.EqualTo(3));

			// An inactive tile inside the bounding rectangle is not covered water either. Inject just
			// its real depth sample, not a voyage into an unsurveyed/land tile, into the restarted run.
			yield return HarborSceneFixture.WaitReady(bootstrap, "inactive-tile-depth-miss");
			var (holeNorth, holeEast) = InteriorInactiveTileCentre(depth);
			Assert.That(depth.Sample(holeNorth, holeEast, out _), Is.EqualTo(BedSample.Outside));
			var activeEnvironment = runner.RunEnvironment.PackRun;
			var misses = activeEnvironment.Coverage.DepthMisses;
			Assert.That(activeEnvironment.SampleDepth(holeNorth, holeEast, runner.State.Time), Is.EqualTo(depth.OutsideDepth));
			Assert.That(activeEnvironment.Coverage.DepthMisses, Is.EqualTo(misses + 1));
			started = Time.realtimeSinceStartupAsDouble;
			while (runner.Hold == RunHold.None)
			{
				Assert.That(Time.realtimeSinceStartupAsDouble - started, Is.LessThan(30), "an inactive tile depth miss must hold the run");
				yield return null;
			}
			Assert.That(runner.Hold, Is.EqualTo(RunHold.OutsideCoveredWater));
			TestContext.WriteLine("An inactive tile inside the extent triggered the same OutsideCoveredWater hold.");
		}

		private static (double South, double East) SouthernWaterEdge(DepthSet depth, HarborGeoidLattice geoid)
		{
			var south = depth.Grids.Min(g => g.OriginNorth);
			var bestBed = double.PositiveInfinity;
			var bestEast = double.NaN;
			foreach (var grid in depth.Grids.Where(g => g.OriginNorth == south))
			foreach (var fraction in new[] { 0.25, 0.5, 0.75 })
			{
				var east = grid.OriginEast + fraction * (grid.EndEast - grid.OriginEast);
				// The whole short in-coverage strip must have measured/merged bed samples, not the
				// OutsideDepth fallback. Select well-watered simulation space away from tile corners.
				var shallowestBed = double.NegativeInfinity;
				for (var offset = 0; offset <= 125; offset += 5)
				for (var across = -25; across <= 25; across += 5)
				{
					if (depth.Sample(south + offset, east + across, out var bed) != BedSample.Known ||
						!geoid.TrySample(south + offset, east + across, out _))
						shallowestBed = double.PositiveInfinity;
					else
						shallowestBed = Math.Max(shallowestBed, bed);
				}
				if (shallowestBed < -5 && shallowestBed < bestBed && depth.GridAt(south - 1, east) == -1)
				{
					bestBed = shallowestBed;
					bestEast = east;
				}
			}
			Assert.That(double.IsFinite(bestEast), Is.True, "loaded harbor needs a known-water strip at the outer southern edge");
			return (south, bestEast);
		}

		private static (double North, double East) InteriorInactiveTileCentre(DepthSet depth)
		{
			// Active harbor tiles share a regular square grid. Take its dimensions and bounds
			// from the pack and find an interior missing tile, not an exterior boundary tile.
			var minNorth = depth.Grids.Min(g => g.OriginNorth);
			var maxNorth = depth.Grids.Max(g => g.EndNorth);
			var minEast = depth.Grids.Min(g => g.OriginEast);
			var maxEast = depth.Grids.Max(g => g.EndEast);
			var tileNorth = depth.Grids[0].EndNorth - depth.Grids[0].OriginNorth;
			var tileEast = depth.Grids[0].EndEast - depth.Grids[0].OriginEast;
			for (var north = minNorth + 1.5 * tileNorth; north < maxNorth - tileNorth; north += tileNorth)
			for (var east = minEast + 1.5 * tileEast; east < maxEast - tileEast; east += tileEast)
				if (depth.GridAt(north, east) == -1) return (north, east);
			throw new AssertionException("The harbor fixture has no inactive interior tile to test.");
		}
	}
}
