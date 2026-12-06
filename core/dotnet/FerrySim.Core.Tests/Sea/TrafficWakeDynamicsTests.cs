using System;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using FerrySim.Core.Tests.Dynamics;
using FerrySim.Core.Tests.Traffic;
using FerrySim.Core.Traffic;
using NUnit.Framework;

namespace FerrySim.Core.Tests.Sea
{
	public class TrafficWakeDynamicsTests
	{
		[TestCase("t-class.json")]
		[TestCase("k-class.json")]
		public void CrossingAsternOfAFastVessel_RollsAndPitches_TrackUnchanged(string file)
		{
			// A 40 m vessel at 13 m/s eastbound along north = 200 m, passing the own ship's line (east = 0) at simulation
			// time 5 s. The own ship starts at rest heading north and crosses its wake astern of it.
			const double epochOffset = 1000;
			var fast = TrafficFixtures.Straight(366000001, 900, 200, -13 * 105, 13, Math.PI / 2, 8);
			fast.Class = TrafficClass.FerryPassenger;
			fast.Length = 40;
			fast.Beam = 11;
			fast.Draft = 2.2;
			var field = new TrafficWakeField(new TrafficReplay(TrafficFixtures.Pack(fast)), epochOffset, -1);
			var p = ManeuverRunner.Load(file);
			var environment = new UniformEnvironment(HorizontalVector.Zero, HorizontalVector.Zero, 50);
			var calm = ManeuverRunner.Create(p, environment);
			var wake = ManeuverRunner.Create(p, new SeaEnvironment(environment, field));
			var controls = new ControlInputs(0.9, 0.9, 0.0);
			double maxRoll = 0, maxPitch = 0, maxDown = 0;
			for (var i = 0; i < 12000; i++)
			{
				calm.Step(controls);
				wake.Step(controls);
				foreach (var difference in BitIdentity.Differences(calm, wake).Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries))
				{
					var vertical = difference.StartsWith("down ") || difference.StartsWith("roll ") ||
						difference.StartsWith("pitch ") || difference.StartsWith("heave ");
					if (!vertical) Assert.Fail($"step {i}: {difference}");
				}

				maxRoll = Math.Max(maxRoll, Math.Abs(wake.State.Roll - calm.State.Roll));
				maxPitch = Math.Max(maxPitch, Math.Abs(wake.State.Pitch - calm.State.Pitch));
				maxDown = Math.Max(maxDown, Math.Abs(wake.State.Down - calm.State.Down));
			}

			TestContext.Out.WriteLine($"{file}: own ship at north {calm.State.North:F0} m; wake response roll {Angles.ToDegrees(maxRoll):F3} deg, pitch {Angles.ToDegrees(maxPitch):F3} deg, heave {maxDown:F3} m");
			Assert.That(calm.State.North, Is.GreaterThan(400), "the own ship crossed the wake line");
			Assert.That(Angles.ToDegrees(maxRoll), Is.GreaterThan(0.05));
			Assert.That(Angles.ToDegrees(maxPitch), Is.GreaterThan(0.05));
			Assert.That(maxDown, Is.GreaterThan(0.005));
		}
	}
}
