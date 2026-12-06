using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// The wind's look: whitecap coverage from a top-down diagnostic render against Monahan and O'Muircheartaigh's relation,
	/// the small-scale roughness below the 3 m model floor (grows with wind, calm unchanged, fixed in the world through a
	/// clipmap snap), the reflection it roughens, and the evidence frames: wheelhouse height at 5, 8, 12 and 16 m/s over
	/// 15 km of fetch, calm, a chase view with a ferry for scale, dusk and fog. Failure modes: no foam at any wind (a slope
	/// threshold nothing reaches) or foam everywhere; foam in light air; a roughness pattern that swims when the clipmap
	/// snaps; roughness or reflection changes on a calm sea.
	/// </summary>
	public partial class SeaScreenshotTests
	{
		private static readonly double[] Winds = { 5, 8, 12, 16 };

		private WindSeaComponentSource Breeze(double speed) =>
			new WindSeaComponentSource(SeaFixtures.UniformCoreSea(speed, 15000, 0, 20), 0, 0, 250, () => _simTime);

		[UnityTest]
		public IEnumerator Whitecaps_TopDown_CoverFollowsTheWind_WithinAFactorOfTwo_AndNoneInLightAir()
		{
			// A top-down diagnostic render: the water shader writes green for water and red where crest foam shows (its
			// intensity above one half). Monahan and O'Muircheartaigh (1980): W = 3.84e-6 U^3.41, about 2 % at 12 m/s.
			_material.SetFloat("_FoamDiagnostic", 1f);
			var results = new StringBuilder2();
			var measured = new List<(double Speed, double Coverage, long Water)>();
			try
			{
				foreach (var speed in new[] { 3.0, 5, 8, 12, 16 })
				{
					var source = Breeze(speed);
					long foam = 0, water = 0;
					foreach (var (north, east) in new[] { (-2150.0, -600.0), (-2450.0, -350.0) })
					{
						yield return Look(north, east, 120, north - 1, east);
						for (var t = 0; t < 3; t++)
						{
							_simTime = 30 + 41.3 * t;
							yield return Sea(source);
							var frame = Capture();
							var pixels = frame.GetPixels32();
							foreach (var c in pixels)
							{
								if (c.g > 128 && c.b < 64)
								{
									water++;
									if (c.r > 128) foam++;
								}
							}

							if (t == 0 && north == -2150.0) Save(frame, string.Format(CultureInfo.InvariantCulture, "sea-whitecaps-topdown-{0:00}ms.png", speed));
						}
					}

					var coverage = (double)foam / Math.Max(1, water);
					results.Add(speed, coverage, 3.84e-6 * Math.Pow(speed, 3.41), water);
					measured.Add((speed, coverage, water));
				}
			}
			finally
			{
				_material.SetFloat("_FoamDiagnostic", 0f);
				Debug.Log("Whitecap cover, top-down diagnostic: " + results);
			}

			foreach (var (speed, coverage, water) in measured)
			{
				var expected = 3.84e-6 * Math.Pow(speed, 3.41);
				Assert.That(water, Is.GreaterThan(6L * Width * Height * 9 / 10), "the top-down frames are water");
				if (speed < 4)
				{
					Assert.That(coverage, Is.LessThan(1e-5), $"{speed} m/s: no whitecaps below about 4 m/s");
				}
				else
				{
					Assert.That(coverage, Is.InRange(expected / 2, expected * 2), $"{speed} m/s: within a factor of two of {expected:P2}");
				}
			}
		}

		[UnityTest]
		public IEnumerator Wind_RoughensTheWater_GrowingWithTheWind_AndLeavesCalmAlone()
		{
			yield return Look(-2150, -600, 5, -3500, -900);
			yield return Sea(null);
			Assert.That(Shader.GetGlobalVector(SeaShaderState.WindId), Is.EqualTo(Vector4.zero), "no sea, no wind");
			var none = Capture();
			yield return Sea(Breeze(0));
			Assert.That(Shader.GetGlobalVector(SeaShaderState.WindId), Is.EqualTo(Vector4.zero), "calm air uploads no wind");
			var calm = Capture();
			Save(calm, "sea-wind-calm.png");
			Assert.That(MeanAbsoluteDifference(none, calm, 0, Height), Is.Zero, "a calm sea draws today's calm picture");

			// Near the camera the roughness is drawn detail; far away it is statistical: less mirror-like sky.
			var along = new Vector2(-1350f, -300f).normalized;
			var farFrom = Row(-2150 + along.x * 900, -600 + along.y * 900);
			var farTo = Row(-2150 + along.x * 4000, -600 + along.y * 4000);
			var calmFar = MeanLuminance(calm, farFrom, farTo);
			var ratios = new List<double>();
			var fars = new List<double>();
			foreach (var speed in Winds)
			{
				yield return Sea(Breeze(speed));
				var rough = Capture();
				Save(rough, string.Format(CultureInfo.InvariantCulture, "sea-wind-{0:00}ms.png", speed));
				_material.SetFloat("_WindRoughness", 0f);
				yield return null;
				var smooth = Capture();
				_material.SetFloat("_WindRoughness", 1f);
				yield return null;
				var ratio = FineDetail(rough, 0, Height / 4) / FineDetail(smooth, 0, Height / 4);
				var far = MeanLuminance(rough, farFrom, farTo);
				Debug.Log(string.Format(CultureInfo.InvariantCulture,
					"{0} m/s: near-field fine detail with roughness / without {1:F3}; far water (rows {2}-{3}) mean luminance {4:F4} (calm {5:F4})",
					speed, ratio, farFrom, farTo, far, calmFar));
				ratios.Add(ratio);
				fars.Add(far);
			}

			for (var i = 0; i < Winds.Length; i++)
			{
				Assert.That(ratios[i], Is.GreaterThan(i == 0 ? 1.0 : ratios[i - 1]), $"{Winds[i]} m/s: the near water is rougher than in lighter wind");
				Assert.That(fars[i], Is.LessThan(i == 0 ? calmFar : fars[i - 1]), $"{Winds[i]} m/s: the far water mirrors less of the bright horizon sky than in lighter wind");
			}
		}

		[UnityTest]
		public IEnumerator Roughness_IsFixedInTheWorld_ThroughAClipmapSnap()
		{
			// Wind but almost no waves: what the near frame shows is the roughness. Paused, the clipmap re-anchors 16 m
			// north and 8 m west; the roughness must not move.
			var source = new WindOnlySource(() => _simTime);
			yield return Look(-2150, -600, 5, -3500, -900);
			yield return Sea(null);
			var calm = Capture();
			_clipmap.FollowsCamera = false;
			_clipmap.Source = source;
			_clipmap.UpdateSea(-2150, -600);
			yield return null;
			var before = Capture();
			_clipmap.UpdateSea(-2150 + 16, -600 - 8);
			yield return null;
			var after = Capture();
			_clipmap.FollowsCamera = true;
			var visible = ChangedFraction(calm, before, 0, Height / 4);
			var moved = MeanAbsoluteDifference(before, after, 0, Height / 4);
			Debug.Log($"Roughness through a clipmap snap: {visible:P1} of near pixels differ from calm; mean difference across the snap {moved * 255:F3} / 255");
			Assert.That(visible, Is.GreaterThan(0.2), "the roughness shows near the camera");
			Assert.That(moved, Is.LessThan(0.5 / 255), "the roughness stays put when the clipmap re-anchors");
		}

		[UnityTest]
		public IEnumerator Roughness_HasNoBrightnessStep_AcrossTheClipmapFade()
		{
			// From 60 m up looking north across the 400-560 m fade: inside it the waves shade the water, outside the same
			// slopes are statistical roughness. The water's brightness relative to calm must not step between a band just
			// inside the fade and a band just outside it.
			yield return Look(-2150, -600, 60, -3650, -600);
			yield return Sea(null);
			var calm = Capture();
			yield return Sea(Breeze(12));
			var windy = Capture();
			Save(windy, "sea-wind-fade-12ms.png");
			var centreNorth = SeaClipmapLayout.Snap(-2150);
			var inside = BandRatio(windy, calm, Row(centreNorth - 330, -600), Row(centreNorth - 400, -600));
			var outside = BandRatio(windy, calm, Row(centreNorth - 570, -600), Row(centreNorth - 640, -600));
			Debug.Log(string.Format(CultureInfo.InvariantCulture, "Across the fade at 12 m/s: windy / calm luminance {0:F4} at 330-400 m, {1:F4} at 570-640 m", inside, outside));
			Assert.That(Math.Abs(inside - outside), Is.LessThan(0.03), "no brightness step across the fade");
		}

		/// <summary>Mean luminance of the middle fifth of columns in rows [from, to) of one frame over another's.</summary>
		private static double BandRatio(Texture2D a, Texture2D b, int from, int to)
		{
			var pa = a.GetPixels32();
			var pb = b.GetPixels32();
			double sa = 0, sb = 0;
			for (var y = Math.Max(0, from); y < Math.Min(to, Height); y++)
			{
				for (var x = Width * 2 / 5; x < Width * 3 / 5; x++)
				{
					sa += Luminance(pa[y * Width + x]);
					sb += Luminance(pb[y * Width + x]);
				}
			}

			Assert.That(to - from, Is.GreaterThan(8), "the band is tall enough to judge");
			return sa / Math.Max(1e-9, sb);
		}

		[UnityTest]
		public IEnumerator Evidence_ChaseViewWithAFerry_DuskAndFog()
		{
			var sun = Find<SunController>();
			var breeze = Breeze(12);
			GameObject ferry = null;
			var prefab = Resources.Load<GameObject>("FerrySimVessels/k-class/LOD0");
			if (prefab != null)
			{
				ferry = UnityEngine.Object.Instantiate(prefab, _waterRoot.transform);
				ferry.transform.position = At(-2250, -650, 0);
				ferry.transform.rotation = Quaternion.LookRotation(At(-2350, -700, 0) - At(-2250, -650, 0), Vector3.up);
			}

			try
			{
				yield return Look(-2250 + 48, -650 + 22, 13, -2300, -680);
				yield return Sea(breeze);
				var chase = Capture();
				Save(chase, "sea-wind-chase-12ms.png");
				AssertWaterBelowHorizon(chase);
				if (ferry != null) ferry.SetActive(false);

				yield return Look(-2150, -600, 5, -3500, -900);
				sun.SetLocalTime(2026, 6, 15, 20.75);
				yield return Sea(breeze);
				Save(Capture(), "sea-wind-dusk-12ms.png");
				yield return Sea(Breeze(0));
				Save(Capture(), "sea-wind-dusk-calm.png");

				sun.SetLocalTime(2026, 6, 15, 12.5);
				sun.VisibilityMetres = 1500;
				sun.Apply();
				yield return Sea(breeze);
				Save(Capture(), "sea-wind-fog-12ms.png");
			}
			finally
			{
				sun.VisibilityMetres = 0;
				sun.SetLocalTime(2026, 6, 15, 12.5);
				if (ferry != null) UnityEngine.Object.Destroy(ferry);
			}

			Assert.That(prefab, Is.Not.Null, "the K-class model is in Resources for scale");
		}

		/// <summary>Mean absolute luminance step between neighbouring pixels in rows [from, to): the frame's finest detail.</summary>
		private static double FineDetail(Texture2D texture, int from, int to)
		{
			var pixels = texture.GetPixels32();
			double sum = 0;
			var count = 0;
			for (var y = Math.Max(0, from); y < Math.Min(to, Height - 1); y++)
			{
				for (var x = 0; x < Width - 1; x++)
				{
					var l = Luminance(pixels[y * Width + x]);
					sum += Math.Abs(l - Luminance(pixels[y * Width + x + 1])) + Math.Abs(l - Luminance(pixels[(y + 1) * Width + x]));
					count++;
				}
			}

			return sum / Math.Max(1, count);
		}

		private static double MeanLuminance(Texture2D texture, int from, int to)
		{
			var pixels = texture.GetPixels32();
			double sum = 0;
			var count = 0;
			for (var y = Math.Max(0, from); y < Math.Min(to, Height); y++)
			{
				for (var x = 0; x < Width; x++)
				{
					sum += Luminance(pixels[y * Width + x]);
					count++;
				}
			}

			return sum / Math.Max(1, count);
		}

		private sealed class StringBuilder2
		{
			private readonly System.Text.StringBuilder _text = new System.Text.StringBuilder();

			public void Add(double speed, double coverage, double expected, long water) =>
				_text.AppendFormat(CultureInfo.InvariantCulture, "{0} m/s measured {1:P3} (Monahan {2:P3}, {3} water pixels); ", speed, coverage, expected, water);

			public override string ToString() => _text.ToString();
		}

		/// <summary>A 12 m/s wind over a sea of one negligible wave: the clipmap draws, and the roughness is all that shows.</summary>
		private sealed class WindOnlySource : ISeaComponentSource
		{
			private readonly Func<double> _time;

			public WindOnlySource(Func<double> time) => _time = time;

			public void Fill(double anchorNorth, double anchorEast, SeaComponentTable table)
			{
				table.Reset(anchorNorth, anchorEast, _time());
				var k = 2 * Math.PI / 40.0;
				var index = table.AddAbsolute(k * Math.Cos(0.8), k * Math.Sin(0.8), Math.Sqrt(9.81 * k), 0.3);
				table.SetUniformAmplitude(index, 1e-5);
				table.SetWind(12 * Math.Cos(0.8), 12 * Math.Sin(0.8));
			}
		}
	}
}
