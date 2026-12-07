using System;
using FerrySim.Core.Contracts;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Env;
using FerrySim.Core.Tests.Env;
using FerrySim.Core.Sea;
using NUnit.Framework;

namespace FerrySim.Core.Tests.Sea
{
	public class WindSeaTests
	{
		private static UniformEnvironment Wind(double speed) =>
			new UniformEnvironment(HorizontalVector.Zero, new HorizontalVector(speed, 0), 50);

		private static WindSea Sea(double speed, double fetch, double exposure = 0, double depth = 50) =>
			new WindSea(Wind(speed), new SeaField(fetch, exposure, depth));

		[TestCase(false)]
		[TestCase(true)]
		public void PackWithPermanentZeroWindIsCalmAndDoesNotSample(bool hasStation)
		{
			var winds = hasStation ? new[] { PackFixtures.Wind("w", 0, 0, t => HorizontalVector.Zero) } : Array.Empty<WindStation>();
			var pack = PackFixtures.Pack(PackFixtures.Depth(50, PackFixtures.FlatGrid("flat", 0, 0, 250, 2, 2, -50)),
				new[] { PackFixtures.SteadyCurrent("c", 0, 0, HorizontalVector.Zero) },
				new[] { PackFixtures.Gauge("g", 0, 0, t => 0) }, winds);
			var env = new DataEnvironment(pack, pack.EpochUtc.AddSeconds(pack.CoverageStart));
			var sea = new WindSea(env, new SeaField(10000, 0, 30));
			Assert.That(sea.IsCalm, Is.True);
			Assert.That(sea.Elevation(0, 0, 0), Is.Zero);
			sea.SampleHull(0, 0, 0, 26, 8, 0, out var sample);
			Assert.That(sample.Elevation, Is.Zero);
			Assert.That(env.Coverage.Samples, Is.Zero);
			Assert.That(env.Coverage.TimeHolds, Is.Zero);
			var swell = new WindSea(env, new SeaField(10000, 1, 30));
			Assert.That(swell.IsCalm, Is.False, "swell still exists without wind");
			Assert.That(swell.Elevation(0, 0, 0), Is.Not.Zero);
			Assert.That(env.Coverage.Samples, Is.Zero);
			var northOnly = new double[16]; northOnly[0] = 1;
			var sheltered = SeaField.FromArrays(0, 0, 250, 1, 1, new double[16], northOnly, new[] { 30.0 });
			Assert.That(new WindSea(env, sheltered).IsCalm, Is.True, "a north-only opening cannot admit southeast swell");
		}

		[Test]
		public void PackWindSea_ExcitationDoesNotCountHistoricalWindReads()
		{
			var pack = PackFixtures.Pack(PackFixtures.Depth(50, PackFixtures.FlatGrid("flat", 0, 0, 250, 2, 2, -50)),
				new[] { PackFixtures.SteadyCurrent("c", 0, 0, HorizontalVector.Zero) },
				new[] { PackFixtures.Gauge("g", 0, 0, t => 0) },
				new[] { PackFixtures.Wind("w", 0, 0, t => new HorizontalVector(10 + Math.Sin(t / 3000), 0)) });
			var env = new DataEnvironment(pack, pack.EpochUtc.AddSeconds(pack.CoverageStart));
			var sea = new WindSea(env, new SeaField(10000, 0, 30));
			Assert.That(sea.IsCalm, Is.False);
			var elevation = sea.Elevation(0, 0, 0);
			Assert.That(elevation, Is.Not.Zero);
			sea.SampleHull(0, 0, 0, 26, 8, 0, out _);
			sea.Elevation(0, 0, 1000000);
			Bits(sea.Elevation(0, 0, 0), elevation);
			Assert.That(env.Coverage.Samples, Is.Zero);
			Assert.That(env.Coverage.TimeHolds, Is.Zero);
			env.SampleWind(0, 0, -1);
			Assert.That(env.Coverage.Samples, Is.EqualTo(1));
			Assert.That(env.Coverage.TimeHolds, Is.EqualTo(1));
		}

		[Test]
		public void Field_BilinearSectorsAndImmutableCoverage()
		{
			var fetch = new double[4 * 16];
			for (var node = 0; node < 4; node++)
				for (var sector = 0; sector < 16; sector++)
					fetch[node * 16 + sector] = node * 100 + sector;
			var exposure = new[] { 0.0, 0.2, 0.4, 0.6 };
			var depth = new[] { 1.0, 2.0, 3.0, 4.0 };
			var field = SeaField.FromArrays(10, 20, 250, 2, 2, fetch, exposure, depth);
			fetch[0] = 100000;
			exposure[0] = 1;
			depth[0] = 50;
			Assert.That(field.TrySample(135, 145, 3, out var sample), Is.True);
			Assert.That(sample.Fetch, Is.EqualTo(153));
			Assert.That(sample.Exposure, Is.EqualTo(0.3).Within(1e-14));
			Assert.That(sample.Depth, Is.EqualTo(2.5));
			Assert.That(field.TrySample(10, 20, 0, out var origin), Is.True);
			Assert.That(origin.Fetch, Is.Zero);
			Assert.That(origin.Depth, Is.EqualTo(1));
			Assert.That(field.TrySample(9, 20, 0, out _), Is.False);
			Assert.That(new WindSea(Wind(10), field).Elevation(9, 20, 30), Is.Zero);
		}

		[Test]
		public void Pure_RegardlessOfCallOrderAndInstance()
		{
			var a = new WindSea(new ShiftingWind(), Field());
			var b = new WindSea(new ShiftingWind(), Field());
			var expected = a.Elevation(101, 202, 601.23);
			a.SampleHull(101, 202, 0.7, 26, 8, 601.23, out var hull);
			a.Elevation(-100, 5, -1200);
			a.SampleHull(200, 300, 2, 26, 8, 4000, out _);
			b.SampleHull(101, 202, 0.7, 26, 8, 601.23, out var other);
			Bits(hull.Elevation, other.Elevation);
			Bits(hull.SlopeForward, other.SlopeForward);
			Bits(hull.SlopeStarboard, other.SlopeStarboard);
			Bits(expected, a.Elevation(101, 202, 601.23));
			Bits(expected, b.Elevation(101, 202, 601.23));
		}

		[TestCase(false)]
		[TestCase(true)]
		public void EpochBoundary_IsContinuousDespiteWindShift(bool speedOnly)
		{
			var sea = new WindSea(speedOnly ? (IEnvironment)new SpeedShiftWind() : new ShiftingWind(), Field());
			var components = new WaveComponent[WindSea.ComponentCount];
			sea.SampleComponents(0, 0, -300, components);
			Assert.That(Wavelength(components[5]), Is.Not.EqualTo(Wavelength(components[17])), "the crossfade must actually change wavelength");
			foreach (var boundary in new[] { 0.0, 600.0, 1200.0 })
			{
				var before = sea.Elevation(101, 202, boundary - 0.01);
				var at = sea.Elevation(101, 202, boundary);
				var after = sea.Elevation(101, 202, boundary + 0.01);
				Assert.That(Math.Abs(before - at), Is.LessThan(0.03));
				Assert.That(Math.Abs(after - at), Is.LessThan(0.03));
			}
		}

		[Test]
		public void SignificantHeight_FetchWindExposureAndDepth()
		{
			var sheltered = Height(Sea(10, 500));
			var open = Height(Sea(10, 10000));
			Assert.That(sheltered, Is.Positive);
			Assert.That(open, Is.GreaterThan(sheltered));
			Assert.That(Height(Sea(15, 10000)), Is.GreaterThan(open));
			Assert.That(Height(Sea(0, 10000)), Is.Zero);
			Assert.That(Height(Sea(10, 0)), Is.Zero);
			Assert.That(Height(Sea(0, 0, 1)), Is.Positive);
			Assert.That(Height(Sea(20, 50000, 1, 0.2)), Is.LessThanOrEqualTo(0.1 + 1e-14));
			Assert.That(Sea(0, 10000).IsCalm, Is.True);
			Assert.That(Sea(10, 0).IsCalm, Is.True);
			Assert.That(Sea(0, 0, 1).IsCalm, Is.False);
			var components = new WaveComponent[WindSea.ComponentCount];
			Sea(10, 500).SampleComponents(0, 0, 0, components);
			Assert.That(PeakWavelength(components), Is.LessThan(8), "sheltered water concentrates energy in chop");
		}


		[TestCase(5, 2000)]
		[TestCase(5, 10000)]
		[TestCase(5, 40000)]
		[TestCase(8, 2000)]
		[TestCase(8, 10000)]
		[TestCase(8, 40000)]
		[TestCase(12, 2000)]
		[TestCase(12, 10000)]
		[TestCase(12, 40000)]
		[TestCase(16, 2000)]
		[TestCase(16, 10000)]
		[TestCase(16, 40000)]
		[TestCase(12, 15000)]
		public void Spectrum_PeakVarianceAndBreaking(double speed, double fetch)
		{
			Assert.That(WindSea.ComponentCount, Is.EqualTo(25));
			const double gravity = PhysicalConstants.Gravity;
			var x = gravity * fetch / (speed * speed);
			var period = 7.54 * speed / gravity * Math.Tanh(0.077 * Math.Pow(x, 0.25));
			var theoreticalPeak = gravity * period * period / (2 * Math.PI);
			var expectedHeight = 0.283 * speed * speed / gravity * Math.Tanh(0.0125 * Math.Pow(x, 0.42));
			var sea = Sea(speed, fetch);
			var components = new WaveComponent[WindSea.ComponentCount];
			sea.SampleComponents(0, 0, 0, components);
			var peak = PeakWavelength(components);
			var height = Height(sea);
			Assert.That(height, Is.EqualTo(expectedHeight).Within(1e-12));
			Assert.That(peak / Math.Max(3, theoreticalPeak), Is.InRange(0.75, 1.25));
			var maxSteepness = 0.0;
			var variance = 0.0;
			var nearPeak = 0.0;
			var longTail = 0.0;
			for (var i = 0; i < 12; i++)
			{
				var c = components[i];
				var wavelength = Wavelength(c);
				Assert.That(wavelength, Is.GreaterThanOrEqualTo(3 - 1e-12));
				if (i > 0) Assert.That(wavelength, Is.GreaterThanOrEqualTo(Wavelength(components[i - 1]) - 1e-12));
				maxSteepness = Math.Max(maxSteepness, 2 * c.Amplitude / wavelength);
				var energy = c.Amplitude * c.Amplitude;
				variance += energy;
				if (wavelength >= 0.65 * theoreticalPeak && wavelength <= 1.35 * theoreticalPeak) nearPeak += energy;
				if (wavelength > 1.5 * theoreticalPeak) longTail += energy;
			}
			Assert.That(maxSteepness, Is.LessThanOrEqualTo(1.0 / 7 + 1e-12));
			Assert.That(nearPeak / variance, Is.GreaterThan(0.5));
			Assert.That(longTail / variance, Is.LessThan(0.2));
			TestContext.Out.WriteLine($"U={speed:F0} F={fetch / 1000:F0} Hs={height:F3} Tp={period:F3} Lp={theoreticalPeak:F3} Hs/Lp={height / theoreticalPeak:F4} sampled peak={peak:F3} Hs/sample peak={height / peak:F4} max component H/L={maxSteepness:F4}");
			sea.SampleComponents(0, 0, 300, components);
			var midVariance = 0.0;
			foreach (var c in components)
			{
				midVariance += c.Amplitude * c.Amplitude / 2;
				if (c.Amplitude != 0) Assert.That(2 * c.Amplitude / Wavelength(c), Is.LessThanOrEqualTo(1.0 / 7 + 1e-12));
			}
			Assert.That(4 * Math.Sqrt(midVariance), Is.EqualTo(expectedHeight).Within(1e-12),
				"epoch crossfade preserves component variance for steady wind");
		}

		[Test]
		public void Spectrum_WaveVectorsAreSharedAndAmplitudesBilinearDespiteFetchVariation()
		{
			var fetch = new double[64];
			for (var i = 0; i < 64; i++) fetch[i] = i < 32 ? 2000 : 40000;
			var sea = new WindSea(new SpatialWind(), SeaField.FromArrays(0, 0, 250, 2, 2,
				fetch, new double[4], new[] { 50.0, 50, 50, 50 }));
			var a = new WaveComponent[WindSea.ComponentCount];
			var b = new WaveComponent[WindSea.ComponentCount];
			var mid = new WaveComponent[WindSea.ComponentCount];
			sea.SampleComponents(0, 0, 200, a);
			sea.SampleComponents(250, 0, 200, b);
			sea.SampleComponents(125, 125, 200, mid);
			Assert.That(PeakWavelength(b), Is.GreaterThan(PeakWavelength(a) * 2));
			for (var i = 0; i < 24; i++)
			{
				Bits(a[i].WaveNorth, b[i].WaveNorth);
				Bits(a[i].WaveEast, b[i].WaveEast);
				Bits(a[i].Phase, b[i].Phase);
				Assert.That(mid[i].Amplitude, Is.EqualTo((a[i].Amplitude + b[i].Amplitude) / 2).Within(1e-14));
			}
		}

		private static double Wavelength(WaveComponent component) =>
			2 * Math.PI / Math.Sqrt(component.WaveNorth * component.WaveNorth + component.WaveEast * component.WaveEast);

		private static double PeakWavelength(WaveComponent[] components)
		{
			var peak = 0;
			for (var i = 1; i < 12; i++)
				if (components[i].Amplitude > components[peak].Amplitude) peak = i;
			return Wavelength(components[peak]);
		}

		[Test]
		public void UpwindSectorControlsFetch()
		{
			var fetch = new double[4 * 16];
			for (var i = 0; i < 4; i++) fetch[i * 16 + 8] = 10000;
			var field = SeaField.FromArrays(0, 0, 250, 2, 2, fetch, new double[4], new[] { 50.0, 50, 50, 50 });
			Assert.That(Height(new WindSea(Wind(10), field)), Is.Positive);
			Assert.That(Height(new WindSea(Wind(-10), field)), Is.Zero);
		}

		[Test]
		public void PackTime_AlignsSeaAcrossScenarioStarts()
		{
			var pack = PackFixtures.Pack(PackFixtures.Depth(50, PackFixtures.FlatGrid("flat", 0, 0, 250, 2, 2, -50)),
				new[] { PackFixtures.SteadyCurrent("c", 0, 0, HorizontalVector.Zero) },
				new[] { PackFixtures.Gauge("g", 0, 0, t => 0) },
				new[] { PackFixtures.Wind("w", 0, 0, t => t < 0 ? new HorizontalVector(10, 0) : new HorizontalVector(0, 15)) });
			var a = new WindSea(new DataEnvironment(pack, PackFixtures.Epoch), Field());
			var b = new WindSea(new DataEnvironment(pack, PackFixtures.Epoch.AddSeconds(600)), Field());
			Bits(a.Elevation(100, 200, 625), b.Elevation(100, 200, 25));
			a.SampleHull(100, 200, 1, 26, 8, 625, out var x);
			b.SampleHull(100, 200, 1, 26, 8, 25, out var y);
			Bits(x.Elevation, y.Elevation);
			Bits(x.SlopeForward, y.SlopeForward);
			Bits(x.SlopeStarboard, y.SlopeStarboard);
		}

		[Test]
		public void SectorExposure_SwellArrivesFromSouthEast()
		{
			var exposure = new double[16];
			exposure[6] = 1;
			var field = SeaField.FromArrays(0, 0, 250, 1, 1, new double[16], exposure, new[] { 50.0 });
			var sea = new WindSea(Wind(0), field);
			var components = new WaveComponent[WindSea.ComponentCount];
			sea.SampleComponents(0, 0, 0, components);
			var swell = components[components.Length - 1];
			Assert.That(swell.Amplitude, Is.Positive);
			Assert.That(swell.WaveNorth, Is.Positive);
			Assert.That(swell.WaveEast, Is.Negative);
			Assert.That(swell.WaveNorth, Is.EqualTo(-swell.WaveEast).Within(1e-14));
		}

		[Test]
		public void HullFilter_RejectsShortChopAndRetainsLongWaves()
		{
			var shortWave = new WaveComponent(1, 2 * Math.PI / 3, 0, 0);
			var longWave = new WaveComponent(1, 0, 2 * Math.PI / 55, 0);
			Assert.That(Math.Abs(shortWave.SampleHull(0, 0, 0, 26, 8).Elevation),
				Is.LessThan(0.05));
			Assert.That(longWave.SampleHull(0, 0, 0, 26, 8).Elevation, Is.GreaterThan(0.96));
			Assert.That(shortWave.SampleHull(0, 0, 0, 0, 0).Elevation, Is.EqualTo(1));
		}

		[Test]
		public void HullSlopes_PositiveTowardCrest()
		{
			var k = 2 * Math.PI / 55;
			var ahead = new WaveComponent(1, k, 0, -Math.PI / 2).SampleHull(0, 0, 0, 26, 8);
			var starboard = new WaveComponent(1, 0, k, -Math.PI / 2).SampleHull(0, 0, 0, 26, 8);
			Assert.That(ahead.SlopeForward, Is.Positive);
			Assert.That(ahead.SlopeStarboard, Is.Zero);
			Assert.That(starboard.SlopeForward, Is.Zero);
			Assert.That(starboard.SlopeStarboard, Is.Positive);
			var rotated = new WaveComponent(1, k, 0, -Math.PI / 2).SampleHull(0, 0, Math.PI / 2, 26, 8);
			Assert.That(rotated.SlopeStarboard, Is.Negative);
		}

		[Test]
		public void Composite_SumsAllParts()
		{
			var a = Sea(10, 10000);
			var b = Sea(0, 0, 1);
			var composite = new CompositeSea(a, b);
			Assert.That(composite.Elevation(12, 23, 40), Is.EqualTo(a.Elevation(12, 23, 40) + b.Elevation(12, 23, 40)));
			a.SampleHull(12, 23, 1, 26, 8, 40, out var x);
			b.SampleHull(12, 23, 1, 26, 8, 40, out var y);
			composite.SampleHull(12, 23, 1, 26, 8, 40, out var z);
			Assert.That(z.Elevation, Is.EqualTo(x.Elevation + y.Elevation));
			Assert.That(z.SlopeForward, Is.EqualTo(x.SlopeForward + y.SlopeForward));
			Assert.That(z.SlopeStarboard, Is.EqualTo(x.SlopeStarboard + y.SlopeStarboard));
			Assert.That(new CompositeSea(Sea(0, 10000), Sea(10, 0)).IsCalm, Is.True);
		}

		private static SeaField Field() => new SeaField(10000, 0.5, 20);

		private static double Height(WindSea sea)
		{
			var components = new WaveComponent[WindSea.ComponentCount];
			sea.SampleComponents(0, 0, 0, components);
			var variance = 0.0;
			foreach (var component in components) variance += component.Amplitude * component.Amplitude / 2;
			return 4 * Math.Sqrt(variance);
		}

		private static void Bits(double actual, double expected) =>
			Assert.That(BitConverter.DoubleToInt64Bits(actual), Is.EqualTo(BitConverter.DoubleToInt64Bits(expected)));

		private sealed class SpatialWind : IEnvironment
		{
			public HorizontalVector SampleCurrent(double north, double east, double time) => HorizontalVector.Zero;
			public double SampleDepth(double north, double east, double time) => 50;
			public HorizontalVector SampleWind(double north, double east, double time) =>
				new HorizontalVector(12 + 0.01 * north, 0.01 * east);
		}

		private sealed class SpeedShiftWind : IEnvironment
		{
			public HorizontalVector SampleCurrent(double north, double east, double time) => HorizontalVector.Zero;
			public double SampleDepth(double north, double east, double time) => 50;
			public HorizontalVector SampleWind(double north, double east, double time) =>
				new HorizontalVector(time < -900 ? 5 : 16, 0);
		}

		private sealed class ShiftingWind : IEnvironment
		{
			public HorizontalVector SampleCurrent(double north, double east, double time) => HorizontalVector.Zero;
			public double SampleDepth(double north, double east, double time) => 50;
			public HorizontalVector SampleWind(double north, double east, double time) =>
				time < -300 ? new HorizontalVector(10, 0) : new HorizontalVector(0, 15);
		}
	}
}
