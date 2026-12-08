using System;
using FerrySim.Core.Contracts;
using FerrySim.Core.Dynamics;
using FerrySim.Core.Sea;
using NUnit.Framework;

namespace FerrySim.Core.Tests.Dynamics
{
	public class SeaDynamicsTests
	{
		private static UniformEnvironment Wind(double speed = 15) =>
			new UniformEnvironment(new HorizontalVector(0.3, -0.2), new HorizontalVector(speed, 0), 50);

		[TestCase("t-class.json")]
		[TestCase("k-class.json")]
		public void StrongSea_OnlyVerticalMotionChanges(string file)
		{
			var p = ManeuverRunner.Load(file);
			var environment = Wind();
			var a = ManeuverRunner.Create(p, environment);
			var b = ManeuverRunner.Create(p, new SeaEnvironment(environment, new WindSea(environment, new SeaField(30000, 1, 40))));
			var rollChanged = false;
			var pitchChanged = false;
			var downChanged = false;
			for (var i = 0; i < 60000; i++)
			{
				var controls = Script(i);
				a.Step(controls);
				b.Step(controls);
				var differences = BitIdentity.Differences(a, b);
				foreach (var difference in differences.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries))
				{
					var vertical = difference.StartsWith("down ") || difference.StartsWith("roll ") ||
						difference.StartsWith("pitch ") || difference.StartsWith("heave ");
					if (!vertical) Assert.Fail($"step {i}: {difference}");
				}
				rollChanged |= a.State.Roll != b.State.Roll;
				pitchChanged |= a.State.Pitch != b.State.Pitch;
				downChanged |= a.State.Down != b.State.Down;
			}
			Assert.That(rollChanged && pitchChanged && downChanged, Is.True);
		}

		[TestCase("t-class.json")]
		[TestCase("k-class.json")]
		public void CalmSea_IsIdenticalAndNeverSampled(string file)
		{
			var p = ManeuverRunner.Load(file);
			var environment = Wind();
			var a = ManeuverRunner.Create(p, environment);
			var b = ManeuverRunner.Create(p, new SeaEnvironment(environment, new CalmSea()));
			for (var i = 0; i < 60000; i++)
			{
				var controls = Script(i);
				a.Step(controls);
				b.Step(controls);
				var differences = BitIdentity.Differences(a, b);
				if (differences.Length != 0) Assert.Fail($"step {i}: {differences}");
			}
		}

		[Test]
		public void Step_WithSea_DoesNotAllocate()
		{
			var environment = Wind();
			var sea = new CompositeSea(new WindSea(environment, new SeaField(10000, 0.5, 30)), new WindSea(environment, new SeaField(3000, 0, 30)));
			var sim = ManeuverRunner.Create(ManeuverRunner.Load("t-class.json"), new SeaEnvironment(environment, sea));
			var inputs = new ControlInputs(0.8, -0.4, 0.5);
			ManeuverRunner.Run(sim, inputs, 5);
			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 10000; i++) sim.Step(inputs);
			Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
		}

		[Test]
		public void MotionResponse_UsesNedSigns()
		{
			var p = ManeuverRunner.Load("t-class.json");
			var calm = new MotionResponse(p);
			var sea = new MotionResponse(p);
			calm.Step(0.01, 55000, 0, 0, 0, 0);
			sea.Step(0.01, 55000, 0, 0, 0, 0, new WaveExcitation(0.3, 0.05, 0.04));
			Assert.That(sea.Heave, Is.LessThan(calm.Heave));
			Assert.That(sea.Pitch, Is.GreaterThan(calm.Pitch));
			Assert.That(sea.Roll, Is.LessThan(calm.Roll));
		}

		[TestCase(10, 0.0, 0, "head-on")]
		[TestCase(10, 90.0, 0, "beam-on")]
		[TestCase(8, 0.0, 0, "head-on")]
		[TestCase(8, 90.0, 0, "beam-on")]
		[TestCase(12, 0.0, 0, "head-on")]
		[TestCase(12, 90.0, 0, "beam-on")]
		[TestCase(12, 0.0, 20, "head-on")]
		public void Plausibility_HullInHarborChop(double speed, double headingDeg, double knots, string aspect)
		{
			// Fixed heading and prescribed track speed isolate encounter direction/frequency from
			// wind-induced yaw and drift. Use the real T-class oscillator and waterplane.
			// Constant sinkage is omitted here so the reported heave SD is only wave response.
			var p = ManeuverRunner.Load("t-class.json");
			var sea = new WindSea(Wind(-speed), new SeaField(10000, 0, 50));
			var response = new MotionResponse(p);
			var roll = new Moments(); var pitch = new Moments(); var heave = new Moments();
			for (var i = 0; i < 30000; i++)
			{
				sea.SampleHull(i * 0.01 * knots * (1852.0 / 3600), 0, Angles.ToRadians(headingDeg), p.Particulars.LengthWaterline.Value,
					p.Particulars.Beam.Value, i * 0.01, out var excitation);
				response.Step(0.01, p.Particulars.Displacement.Value, 0, 0, 0, 0, excitation);
				roll.Add(Angles.ToDegrees(response.Roll)); pitch.Add(Angles.ToDegrees(response.Pitch)); heave.Add(response.Heave);
			}
			TestContext.Out.WriteLine($"wind={speed} m/s, STW={knots} kn {aspect}: roll SD={roll.StdDev:F4} deg, pitch SD={pitch.StdDev:F4} deg, heave SD={heave.StdDev:F4} m");
			Assert.That(roll.StdDev, Is.InRange(0.01, 10));
			Assert.That(pitch.StdDev, Is.InRange(0.01, 10));
			Assert.That(heave.StdDev, Is.InRange(0.005, 1));
		}

		private static ControlInputs Script(int step) => new ControlInputs(
			step < 18000 ? 0.8 : step < 40000 ? -0.3 : 0.5,
			step < 30000 ? 0.5 : -0.2, step % 12000 < 6000 ? 0.6 : -0.4);

		private struct Moments
		{
			private double _sum, _squares;
			private int _count;
			public void Add(double value) { _sum += value; _squares += value * value; _count++; }
			public double StdDev => Math.Sqrt(_squares / _count - Math.Pow(_sum / _count, 2));
		}

		private sealed class CalmSea : ISeaSurface
		{
			public bool IsCalm => true;
			public double Elevation(double north, double east, double time) => throw new InvalidOperationException("Calm sea sampled");
			public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation) =>
				throw new InvalidOperationException("Calm sea sampled");
		}
	}
}
