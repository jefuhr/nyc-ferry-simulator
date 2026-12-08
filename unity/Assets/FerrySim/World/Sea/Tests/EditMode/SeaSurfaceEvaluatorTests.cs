using System;
using NUnit.Framework;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// Failure modes: float phases far from the world origin, the anchor's phase not wrapped in doubles, amplitudes read
	/// from the wrong grid node or axis, the epoch blend applied twice or not at all, the shader mirror drifting from the
	/// reference sum, the fade not reaching zero at the clipmap edge, and the level-of-detail filter cutting waves the
	/// mesh can draw.
	/// </summary>
	public class SeaSurfaceEvaluatorTests
	{
		private static readonly Vector4 Identity = new Vector4(1, 0, 0, 1);

		// Far from the world origin, south-east of it, like the Lower Bay.
		private const double AnchorNorth = -17336;
		private const double AnchorEast = 9104;

		[Test]
		public void Mirror_EqualsTheReferenceSumOfCosines_WithinOneMillimetre()
		{
			var sea = new SyntheticSea { Time = 4321.25 };
			var table = new SeaComponentTable();
			sea.Fill(AnchorNorth, AnchorEast, table);
			Assert.That(table.Count, Is.EqualTo(17));
			Assert.That(table.GridCoversRequiredSpan, Is.True);
			var state = new SeaShaderState();
			state.PackWaves(table);

			var worst = 0.0;
			foreach (var (x, z) in NearField(13))
			{
				var mirror = SeaSurfaceEvaluator.Elevation(state, Identity, (float)x, (float)z, filtered: false);
				var reference = table.ReferenceElevation(AnchorNorth + z, AnchorEast + x);
				worst = Math.Max(worst, Math.Abs(mirror - reference));
			}

			Debug.Log($"Sea mirror vs reference sum of cosines: worst {worst * 1000:F3} mm");
			Assert.That(worst, Is.LessThan(0.001));
		}

		[Test]
		public void UnfilteredSum_StaysWithinTwoCentimetresOfTheSyntheticSea_IncludingInterpolationAndTheEpochBlend()
		{
			// The packed components summed at a point with no level-of-detail filter: what the own-ship patch evaluates at
			// its vertices. The clipmap filters with distance and claims no such parity (SeaDrawnParityTests).
			var sea = new SyntheticSea();
			var table = new SeaComponentTable();
			var state = new SeaShaderState();

			// Start, middle and end of an epoch's blend; a time far into the day.
			foreach (var time in new[] { 1800.0, 2100.0, 2399.9, 61234.5 })
			{
				sea.Time = time;
				sea.Fill(AnchorNorth, AnchorEast, table);
				state.PackWaves(table);
				var worst = 0.0;
				var largest = 0.0;
				foreach (var (x, z) in NearField(29))
				{
					var drawn = SeaSurfaceEvaluator.Elevation(state, Identity, (float)x, (float)z, filtered: false);
					var expected = sea.Elevation(AnchorNorth + z, AnchorEast + x, time);
					worst = Math.Max(worst, Math.Abs(drawn - expected));
					largest = Math.Max(largest, Math.Abs(expected));
				}

				Debug.Log($"Synthetic sea at t = {time}: worst {worst * 1000:F2} mm, largest elevation {largest:F2} m");
				Assert.That(largest, Is.GreaterThan(0.3), "the sea is not trivially flat");
				Assert.That(worst, Is.LessThan(0.02), $"t = {time}");
			}

			Assert.That(table.BlendWeight, Is.InRange(0.0, 1.0));
		}

		[Test]
		public void UnfilteredSum_StaysWithinTwoCentimetresOfTheCoreWindSea_WithSpatiallyVaryingAmplitude()
		{
			// No level-of-detail filter, as the own-ship patch evaluates; the drawn clipmap is judged in SeaDrawnParityTests.
			// The core sea lattice covers the whole near field; fetch, exposure and depth change at every node.
			var core = SeaFixtures.CoreSea(AnchorNorth - 2000, AnchorEast - 2000, 16, 11, out _);
			var time = 3456.7;
			var source = new WindSeaComponentSource(core, AnchorNorth - 2000, AnchorEast - 2000, 250, () => time);
			var table = new SeaComponentTable();
			var state = new SeaShaderState();
			foreach (var t in new[] { 3456.7, 3599.0, 3600.0, 3900.0 })
			{
				time = t;
				source.Fill(AnchorNorth, AnchorEast, table);
				Assert.That(source.WaveVectorMismatches, Is.Zero, "a uniform wind gives the same wave vectors everywhere");
				Assert.That(table.GridCoversRequiredSpan, Is.True);
				state.PackWaves(table);
				var worst = 0.0;
				var largest = 0.0;
				foreach (var (x, z) in NearField(29))
				{
					var drawn = SeaSurfaceEvaluator.Elevation(state, Identity, (float)x, (float)z, filtered: false);
					var expected = core.Elevation(AnchorNorth + z, AnchorEast + x, t);
					worst = Math.Max(worst, Math.Abs(drawn - expected));
					largest = Math.Max(largest, Math.Abs(expected));
				}

				Debug.Log($"Core wind sea at t = {t}: {table.Count} components, worst {worst * 1000:F2} mm, largest elevation {largest:F2} m");
				Assert.That(largest, Is.GreaterThan(0.1), "the core sea is not trivially flat");
				Assert.That(worst, Is.LessThan(0.02), $"t = {t}");
			}
		}

		[Test]
		public void Phase_IsMovedToTheAnchorInDoubles()
		{
			var table = new SeaComponentTable();
			table.Reset(AnchorNorth, AnchorEast, 0);
			var k = 2 * Math.PI / 3.3;
			var index = table.AddAbsolute(k * 0.6, k * 0.8, 0, 12345.678);
			table.SetUniformAmplitude(index, 0.25);
			Assert.That(table.Wave(index).Phase, Is.InRange(0.0, 2 * Math.PI));
			foreach (var (north, east) in new[] { (AnchorNorth, AnchorEast), (AnchorNorth + 311.5, AnchorEast - 77.25) })
			{
				var exact = 0.25 * Math.Cos(k * 0.6 * north + k * 0.8 * east + 12345.678);
				Assert.That(table.ReferenceElevation(north, east), Is.EqualTo(exact).Within(1e-9));
			}
		}

		[Test]
		public void Fade_IsOneInTheNearField_AndZeroAtTheClipmapEdge()
		{
			var state = new SeaShaderState();
			var table = new SeaComponentTable();
			new SyntheticSea { Time = 10 }.Fill(AnchorNorth, AnchorEast, table);
			state.PackWaves(table);
			Assert.That(SeaSurfaceEvaluator.Fade(state, (float)SeaClipmapLayout.FadeStart), Is.EqualTo(1f));
			Assert.That(SeaSurfaceEvaluator.Fade(state, (float)SeaClipmapLayout.FadeEnd), Is.EqualTo(0f));
			for (var x = -SeaClipmapLayout.HalfSize; x <= SeaClipmapLayout.HalfSize; x += 8)
			{
				Assert.That(SeaSurfaceEvaluator.Elevation(state, Identity, (float)x, (float)SeaClipmapLayout.HalfSize, true), Is.Zero, "edge vertices stay on the still water");
				Assert.That(SeaSurfaceEvaluator.Elevation(state, Identity, (float)SeaClipmapLayout.HalfSize, (float)x, true), Is.Zero);
			}
		}

		[Test]
		public void LevelOfDetail_KeepsWavesTheMeshCanDraw_AndRemovesOnlyShorterOnes()
		{
			var wave = new Vector4((float)(2 * Math.PI / 12.0), 0, 0, 1);
			Assert.That(SeaSurfaceEvaluator.Lod(wave, 0f), Is.EqualTo(1f), "no filter when the footprint is zero");
			Assert.That(SeaSurfaceEvaluator.Lod(wave, 3f), Is.EqualTo(1f).Within(1e-5), "four vertex spacings per wavelength draw fully");
			Assert.That(SeaSurfaceEvaluator.Lod(wave, 4.5f), Is.InRange(0.01f, 0.99f), "in between, it fades");
			Assert.That(SeaSurfaceEvaluator.Lod(wave, 6f), Is.EqualTo(0f).Within(1e-5), "two or fewer would alias");

			// The filter never assumes a finer spacing than the ring really has.
			for (var c = 0f; c <= (float)SeaClipmapLayout.HalfSize; c += 0.5f)
			{
				var ring = SeaClipmapLayout.RingAt(c);
				Assert.That(SeaClipmapLayout.FilterSpacing(c), Is.GreaterThanOrEqualTo((float)SeaClipmapLayout.RingSpacing[ring]), $"at {c} m");
			}
		}

		[Test]
		public void CalmTable_DrawsNothing()
		{
			var table = new SeaComponentTable();
			new SyntheticSea(0) { Time = 50 }.Fill(AnchorNorth, AnchorEast, table);
			var state = new SeaShaderState();
			state.PackWaves(table);
			Assert.That(state.Count, Is.Zero);
			Assert.That(SeaSurfaceEvaluator.Elevation(state, Identity, 3f, 4f, false), Is.Zero);
		}

		/// <summary>Points on an n by n lattice over the square where the fade is 1, plus odd offsets inside cells.</summary>
		internal static System.Collections.Generic.IEnumerable<(double X, double Z)> NearField(int n)
		{
			var half = SeaClipmapLayout.FadeStart;
			for (var i = 0; i < n; i++)
			{
				for (var j = 0; j < n; j++)
				{
					yield return (-half + 2 * half * i / (n - 1), -half + 2 * half * j / (n - 1));
					yield return (-half + 2 * half * (i + 0.37) / n, -half + 2 * half * (j + 0.61) / n);
				}
			}
		}
	}
}
