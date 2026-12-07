using System;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.HarborWater.Tests
{
	/// <summary>
	/// The benchmark-only water diagnostics (<see cref="WaterDiagnostics"/>). Failure modes: a switch that is on without the
	/// argument (the shipping player must draw exactly as before), a misspelt piece silently measuring nothing, a marker
	/// summary that divides by the wrong frame count, and a roughness switch that touches a material it was not given.
	/// </summary>
	public class WaterDiagnosticsTests
	{
		[TearDown]
		public void TearDown() => WaterDiagnostics.Off = WaterDiagnostics.Pieces.None;

		[Test]
		public void WithoutTheArgument_NothingIsOff_AndNothingIsRecorded()
		{
			var args = new[] { "player", "-ferrysim-profile", "1", "-ferrysim-traffic", "1" };
			Assert.That(WaterDiagnostics.ParseOff(args), Is.EqualTo(WaterDiagnostics.Pieces.None));
			Assert.That(WaterDiagnostics.ParseMarkersPath(args), Is.Null);
			Assert.That(WaterDiagnostics.Off, Is.EqualTo(WaterDiagnostics.Pieces.None), "the default in every player and test");
		}

		[TestCase("clipmap", WaterDiagnostics.Pieces.Clipmap)]
		[TestCase("ship-patch", WaterDiagnostics.Pieces.ShipPatch)]
		[TestCase("wake", WaterDiagnostics.Pieces.Wake)]
		[TestCase("roughness", WaterDiagnostics.Pieces.Roughness)]
		[TestCase("patch-tide", WaterDiagnostics.Pieces.PatchTide)]
		[TestCase("wake,ship-patch", WaterDiagnostics.Pieces.Wake | WaterDiagnostics.Pieces.ShipPatch)]
		[TestCase(" clipmap , roughness ", WaterDiagnostics.Pieces.Clipmap | WaterDiagnostics.Pieces.Roughness)]
		[TestCase("none", WaterDiagnostics.Pieces.None)]
		public void Off_NamesThePiecesToSwitchOff(string value, WaterDiagnostics.Pieces expected)
		{
			Assert.That(WaterDiagnostics.ParseOff(new[] { "player", WaterDiagnostics.OffArgument, value }), Is.EqualTo(expected));
		}

		[Test]
		public void Off_RefusesAnUnknownPieceOrAMissingValue()
		{
			Assert.Throws<ArgumentException>(() => WaterDiagnostics.ParseOff(new[] { WaterDiagnostics.OffArgument, "clipmap,wakes" }));
			Assert.Throws<ArgumentException>(() => WaterDiagnostics.ParseOff(new[] { WaterDiagnostics.OffArgument }));
			Assert.Throws<ArgumentException>(() => WaterDiagnostics.ParseOff(new[] { WaterDiagnostics.OffArgument, "-ferrysim-traffic" }));
			Assert.Throws<ArgumentException>(() => WaterDiagnostics.ParseMarkersPath(new[] { WaterDiagnostics.MarkersArgument }));
			Assert.That(WaterDiagnostics.ParseMarkersPath(new[] { WaterDiagnostics.MarkersArgument, "/tmp/m.json" }), Is.EqualTo("/tmp/m.json"));
		}

		[Test]
		public void IsOff_ReadsTheCurrentSwitches()
		{
			Assert.That(WaterDiagnostics.IsOff(WaterDiagnostics.Pieces.Wake), Is.False);
			WaterDiagnostics.Off = WaterDiagnostics.Pieces.Wake | WaterDiagnostics.Pieces.Clipmap;
			Assert.That(WaterDiagnostics.IsOff(WaterDiagnostics.Pieces.Wake), Is.True);
			Assert.That(WaterDiagnostics.IsOff(WaterDiagnostics.Pieces.Clipmap), Is.True);
			Assert.That(WaterDiagnostics.IsOff(WaterDiagnostics.Pieces.ShipPatch), Is.False);
		}

		[Test]
		public void MarkerTotals_MeanIsPerFrameSinceBinding_IncludingFramesWithoutTheMarker()
		{
			var totals = new MarkerTotals("FerrySim.Sea.Clipmap");
			totals.Add(2_000_000, 1);
			totals.Add(0, 0);
			totals.Add(4_000_000, 2);
			totals.Add(30_000_000, 1);
			Assert.That(totals.Frames, Is.EqualTo(4));
			Assert.That(totals.MeanMilliseconds, Is.EqualTo(9.0).Within(1e-9));
			Assert.That(totals.MaxMilliseconds, Is.EqualTo(30.0).Within(1e-9));
			Assert.That(totals.Calls, Is.EqualTo(4));
			Assert.That(totals.FramesOver(3.0), Is.EqualTo(2));
			Assert.That(totals.Quantile(0.5), Is.InRange(2.0, 4.0 + MarkerTotals.BucketMilliseconds));
		}

		[Test]
		public void MarkerTiers_BindThePiecesUnderStudyBeforeBroadRenderMarkers()
		{
			// The first run bound 256 broad render markers before any FerrySim one; the pieces must come first.
			Assert.That(WaterMarkerRecorder.Tier("FerrySim.HarborWater.PatchUpdate"), Is.EqualTo(0));
			Assert.That(WaterMarkerRecorder.Tier("FerrySim.Sea.Clipmap"), Is.EqualTo(0));
			Assert.That(WaterMarkerRecorder.Tier("FerrySim.Chartplotter.Something"), Is.EqualTo(1));
			var patchCallback = WaterMarkerRecorder.Tier("HarborWaterPatch.LateUpdate()");
			var render = WaterMarkerRecorder.Tier("Inl_UniversalRenderPipeline.RenderSingleCameraInternal: Main Camera");
			Assert.That(patchCallback, Is.GreaterThan(0));
			Assert.That(render, Is.GreaterThan(patchCallback));
			Assert.That(WaterMarkerRecorder.Tier("Loading.ReadObject"), Is.EqualTo(-1));
		}

		[Test]
		public void Roughness_IsZeroedOnlyWhenSwitchedOff_OnTheMaterialGiven()
		{
			var shader = Shader.Find("FerrySim/Water");
			Assert.That(shader, Is.Not.Null);
			var material = new Material(shader);
			try
			{
				material.SetFloat(WaterDiagnostics.WindRoughnessId, 1f);
				WaterDiagnostics.Apply(material);
				Assert.That(material.GetFloat(WaterDiagnostics.WindRoughnessId), Is.EqualTo(1f));
				WaterDiagnostics.Off = WaterDiagnostics.Pieces.Roughness;
				WaterDiagnostics.Apply(material);
				Assert.That(material.GetFloat(WaterDiagnostics.WindRoughnessId), Is.Zero);
				WaterDiagnostics.Apply(null);
			}
			finally
			{
				UnityEngine.Object.DestroyImmediate(material);
			}
		}
	}
}
