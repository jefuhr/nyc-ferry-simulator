using System;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// Failure modes: whitecaps at a fixed slope nothing reaches (none at any wind) or everywhere; foam in calm air or light
	/// air; a coverage model whose Gaussian and independence shortcuts drift from the real components; roughness that
	/// changes the calm picture; roughness that swims when the clipmap re-anchors or the wind turns; a wind estimate that
	/// silently drifts from the core's spectrum; crest sharpening that moves the drawn elevation.
	/// </summary>
	public class SeaWindTests
	{
		private const double AnchorNorth = -2150;
		private const double AnchorEast = -600;

		private static WindSeaComponentSource Source(double speed, bool withEnvironment, double time = 3456.7)
		{
			var wind = HorizontalVector.FromSpeedToward(speed, 0.8);
			var environment = new UniformEnvironment(HorizontalVector.Zero, wind, 50);
			var sea = new WindSea(environment, new SeaField(15000, 0, 20));
			return new WindSeaComponentSource(sea, withEnvironment ? environment : null, 0, 0, 250, () => time);
		}

		[Test]
		public void WhitecapCoverage_FollowsMonahanAndOMuircheartaigh_AndIsZeroInLightAir()
		{
			// W = 3.84e-6 U^3.41 (Monahan and O'Muircheartaigh 1980), zero below about 4 m/s.
			Assert.That(SeaWind.WhitecapCoverage(12), Is.EqualTo(3.84e-6 * Math.Pow(12, 3.41)).Within(1e-9));
			Assert.That(SeaWind.WhitecapCoverage(12), Is.InRange(0.017, 0.020));
			Assert.That(SeaWind.WhitecapCoverage(16), Is.GreaterThan(SeaWind.WhitecapCoverage(12)));
			Assert.That(SeaWind.WhitecapCoverage(0), Is.Zero);
			Assert.That(SeaWind.WhitecapCoverage(3), Is.Zero);
			Assert.That(SeaWind.WhitecapCoverage(3.9), Is.Zero);
		}

		[Test]
		public void DetailRoughness_IsZeroInCalmAir_AndFillsTheCoxMunkSlopesTheWavesLeave()
		{
			Assert.That(SeaWind.DetailSlopeVariance(0, 0), Is.Zero, "calm air leaves today's calm picture alone");
			Assert.That(SeaWind.DetailSlopeVariance(12, 0.01), Is.EqualTo(5.12e-3 * 12 - 0.01).Within(1e-12));
			Assert.That(SeaWind.DetailSlopeVariance(5, 1.0), Is.Zero, "never negative");
			var previous = 0.0;
			foreach (var speed in new[] { 2.0, 5, 8, 12, 16 })
			{
				var table = new SeaComponentTable();
				Source(speed, true).Fill(AnchorNorth, AnchorEast, table);
				var detail = SeaWind.DetailSlopeVariance(speed, SeaWind.ResolvedSlopeVariance(table));
				Debug.Log($"{speed} m/s: resolved slope variance {SeaWind.ResolvedSlopeVariance(table):F4}, detail {detail:F4}");
				Assert.That(detail, Is.GreaterThan(previous), $"{speed} m/s rougher than the lighter wind");
				previous = detail;
			}
		}

		[Test]
		public void FoamLevel_GivesTheWhitecapCoverage_AndNoneInLightAir()
		{
			foreach (var speed in new[] { 5.0, 8, 12, 16 })
			{
				var table = new SeaComponentTable();
				Source(speed, true).Fill(AnchorNorth, AnchorEast, table);
				var calibration = new SeaFoamCalibration();
				calibration.Update(table, speed);
				var target = SeaWind.WhitecapCoverage(speed);
				Assert.That(calibration.Deviation, Is.EqualTo(Math.Sqrt(SeaWind.ResolvedSlopeVariance(table))).Within(1e-12));
				Assert.That(calibration.Coverage(calibration.Level, SeaFoamCalibration.Spread(true)), Is.EqualTo(target).Within(0.01 * target), $"{speed} m/s");
				Assert.That(calibration.Coverage(calibration.CleanLevel, SeaFoamCalibration.Spread(false)), Is.EqualTo(target).Within(0.01 * target), $"{speed} m/s, breakup off");
				Debug.Log($"{speed} m/s: crest deviation {calibration.Deviation:F3}, level {calibration.Level:F2} (breakup off {calibration.CleanLevel:F2}) deviations for {target:P2}");
			}

			var light = new SeaComponentTable();
			Source(3, true).Fill(AnchorNorth, AnchorEast, light);
			var none = new SeaFoamCalibration();
			none.Update(light, 3);
			Assert.That(none.Level, Is.GreaterThanOrEqualTo(SeaWind.NoFoam), "no foam below about 4 m/s");
			Assert.That(none.CleanLevel, Is.GreaterThanOrEqualTo(SeaWind.NoFoam));
		}

		[Test]
		public void FoamLevel_MatchesTheRealComponents_SampledInSpace()
		{
			// The calibration draws random phases. Check it against the core's own components at many surface points:
			// the crest now and 0.6 s and 1.2 s ago, the same breakup and streak terms the shader adds, foam counted the
			// way the shader shows it.
			foreach (var speed in new[] { 5.0, 8, 12, 16 })
			{
				var table = new SeaComponentTable();
				Source(speed, true).Fill(AnchorNorth, AnchorEast, table);
				var calibration = new SeaFoamCalibration();
				calibration.Update(table, speed);
				var target = SeaWind.WhitecapCoverage(speed);
				var random = new System.Random(17);
				var foam = 0;
				const int samples = 60000;
				for (var s = 0; s < samples; s++)
				{
					var north = AnchorNorth + (random.NextDouble() - 0.5) * 400;
					var east = AnchorEast + (random.NextDouble() - 0.5) * 400;
					var breakup = Gaussian(random);
					var streak = Gaussian(random);
					var now = Crest(table, north, east, 0);
					var first = Crest(table, north, east, SeaWind.PastDelayFirst);
					var second = Crest(table, north, east, SeaWind.PastDelaySecond);
					if (SeaWind.FoamIntensity(now, first, second, calibration.Level, calibration.Deviation, breakup, streak) > SeaWind.VisibleFoam)
					{
						foam++;
					}
				}

				var measured = foam / (double)samples;
				Debug.Log($"{speed} m/s: target coverage {target:P2}, sampled {measured:P2}");
				Assert.That(measured, Is.InRange(0.75 * target, 1.33 * target), $"{speed} m/s");
			}
		}

		[Test]
		public void CrestSharpening_TiltsNormalsOnly_AndStaysFiniteOnTheSteepestCrests()
		{
			var table = new SeaComponentTable();
			Source(16, true).Fill(AnchorNorth, AnchorEast, table);
			var deviation = Math.Sqrt(SeaWind.ResolvedSlopeVariance(table));
			var sharpening = SeaWind.Sharpening(deviation);
			Assert.That(1 - sharpening * 2.33 * deviation, Is.EqualTo(0.4).Within(1e-9), "the 1 % steepest crests look 2.5 times steeper");
			Assert.That(SeaWind.Sharpening(0), Is.Zero);
			var state = new SeaShaderState();
			state.PackWaves(table);
			var before = SeaSurfaceEvaluator.Elevation(state, new Vector4(1, 0, 0, 1), 3, 4, true);
			state.PackWind(table, new SeaDetailFrame());
			Assert.That(SeaSurfaceEvaluator.Elevation(state, new Vector4(1, 0, 0, 1), 3, 4, true), Is.EqualTo(before), "the drawn elevation is untouched");
		}

		[Test]
		public void Wind_ComesFromTheEnvironment_OrIsReadOffTheSpectrum()
		{
			// The wind-swell/2 wavelength grid is laid out around the peak wavelength for the wind at a 10 km reference
			// fetch; reading the wind back from it depends on that layout, so this test pins the model version.
			Assert.That(WindSea.ModelVersion, Is.EqualTo("wind-swell/2"), "the wind estimate follows the wind-swell/2 spectrum; recheck it");
			foreach (var speed in new[] { 5.0, 8, 12, 16 })
			{
				var exact = new SeaComponentTable();
				Source(speed, true).Fill(AnchorNorth, AnchorEast, exact);
				Assert.That(exact.HasWind, Is.True);
				Assert.That(Math.Sqrt(exact.WindNorth * exact.WindNorth + exact.WindEast * exact.WindEast), Is.EqualTo(speed).Within(1e-9));
				Assert.That(Math.Atan2(exact.WindEast, exact.WindNorth), Is.EqualTo(0.8).Within(1e-9));

				var estimated = new SeaComponentTable();
				Source(speed, false).Fill(AnchorNorth, AnchorEast, estimated);
				var magnitude = Math.Sqrt(estimated.WindNorth * estimated.WindNorth + estimated.WindEast * estimated.WindEast);
				var direction = Math.Atan2(estimated.WindEast, estimated.WindNorth);
				Debug.Log($"{speed} m/s: estimated {magnitude:F2} m/s toward {direction * 180 / Math.PI:F1} deg");
				Assert.That(estimated.HasWind, Is.True);
				Assert.That(magnitude, Is.EqualTo(speed).Within(0.1 * speed), $"{speed} m/s");
				Assert.That(direction, Is.EqualTo(0.8).Within(10 * Math.PI / 180), $"{speed} m/s");
			}

			var calm = new SeaComponentTable();
			Source(0, false).Fill(AnchorNorth, AnchorEast, calm);
			Assert.That(calm.WindNorth, Is.Zero);
			Assert.That(calm.WindEast, Is.Zero);
		}

		[Test]
		public void DetailFrame_IsFixedInTheWorld_ThroughReanchoring_AndOnlyMovesWithSimulationTime()
		{
			var frame = new SeaDetailFrame();
			frame.Update(AnchorNorth, AnchorEast, 0, 10, 100.0);
			var points = new[] { (AnchorNorth, AnchorEast), (AnchorNorth + 37.5, AnchorEast - 210.25), (AnchorNorth - 400, AnchorEast + 300) };
			var before = new Vector2[points.Length];
			for (var i = 0; i < points.Length; i++) before[i] = frame.Position(0, points[i].Item1, points[i].Item2);

			// The clipmap snaps 8 m: the frame re-pivots and every world point keeps its texture position (modulo whole tiles:
			// the offsets wrap into the unit square, and the texture repeats).
			frame.Update(AnchorNorth + 8, AnchorEast - 16, 0, 10, 100.0);
			for (var i = 0; i < points.Length; i++)
			{
				Assert.That(Wrapped(frame.Position(0, points[i].Item1, points[i].Item2) - before[i]), Is.LessThan(1e-4f), "re-anchoring moves nothing");
			}

			// Paused: nothing moves.
			frame.Update(AnchorNorth + 8, AnchorEast - 16, 0, 10, 100.0);
			Assert.That(Wrapped(frame.Position(0, points[1].Item1, points[1].Item2) - before[1]), Is.LessThan(1e-4f));

			// Running: the pattern drifts downwind (east here) at the layer's speed.
			frame.Update(AnchorNorth + 8, AnchorEast - 16, 0, 10, 101.0);
			var drift = WrappedDifference(frame.Position(0, points[1].Item1, points[1].Item2) - before[1]);
			Assert.That(drift.x, Is.EqualTo(-SeaDetailFrame.LayerSpeed(0)).Within(1e-4), "one second of downwind drift");
			Assert.That(drift.y, Is.EqualTo(0).Within(1e-4));

			// A time jump (a seek) does not fling the pattern.
			var settled = frame.Position(0, points[1].Item1, points[1].Item2);
			frame.Update(AnchorNorth + 8, AnchorEast - 16, 0, 10, 5000.0);
			Assert.That(Wrapped(frame.Position(0, points[1].Item1, points[1].Item2) - settled), Is.LessThan(1e-4f));

			// The wind turns: the pattern turns about the clipmap centre, so the water near the camera does not slide.
			var centre = frame.Position(0, AnchorNorth + 8, AnchorEast - 16);
			frame.Update(AnchorNorth + 8, AnchorEast - 16, 10 * Math.Sin(0.05), 10 * Math.Cos(0.05), 5000.0);
			Assert.That(Wrapped(frame.Position(0, AnchorNorth + 8, AnchorEast - 16) - centre), Is.LessThan(1e-4f));
		}

		[Test]
		public void DetailFrame_OffsetsStayInTheUnitSquare_ForTheShader()
		{
			var frame = new SeaDetailFrame();
			frame.Update(-17336, 9104, 3, 11, 0);
			for (var t = 0.0; t < 200; t += 0.5)
			{
				frame.Update(-17336, 9104, 3, 11, t);
			}

			foreach (var value in new[] { frame.OffsetsA.x, frame.OffsetsA.y, frame.OffsetsA.z, frame.OffsetsA.w, frame.OffsetsB.x, frame.OffsetsB.y })
			{
				Assert.That(value, Is.InRange(0f, 1f));
			}
		}

		/// <summary>A texture-space difference with whole tiles removed (the detail textures repeat every unit).</summary>
		private static Vector2 WrappedDifference(Vector2 d) => new Vector2(d.x - Mathf.Round(d.x), d.y - Mathf.Round(d.y));

		private static float Wrapped(Vector2 d) => WrappedDifference(d).magnitude;

		/// <summary>Crest measure (sum of A k cos) of the table's components at a point, <paramref name="delay"/> seconds ago.</summary>
		private static double Crest(SeaComponentTable table, double north, double east, double delay)
		{
			var crest = 0.0;
			for (var i = 0; i < table.Count; i++)
			{
				var wave = table.Wave(i);
				var k = 2 * Math.PI / wave.Wavelength;
				var a = table.AmplitudeAt(i, north, east) * table.EpochWeight(i);
				crest += a * k * Math.Cos(wave.WaveNorth * (north - table.AnchorNorth) + wave.WaveEast * (east - table.AnchorEast) + wave.Phase + wave.AngularFrequency * delay);
			}

			return crest;
		}

		private static double Gaussian(System.Random random) =>
			Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
	}
}
