using System;
using FerrySim.Core.Contracts;

namespace FerrySim.Core.Sea
{
	/// <summary>An environment with waves, without altering the underlying current, wind or depth.</summary>
	public sealed class SeaEnvironment : IEnvironment, ISeaSurface
	{
		private readonly ISeaSurface _sea;

		public SeaEnvironment(IEnvironment inner, ISeaSurface sea)
		{
			Inner = inner ?? throw new ArgumentNullException(nameof(inner));
			_sea = sea ?? throw new ArgumentNullException(nameof(sea));
		}

		public IEnvironment Inner { get; }
		public bool IsCalm => _sea.IsCalm;
		public HorizontalVector SampleCurrent(double north, double east, double time) => Inner.SampleCurrent(north, east, time);
		public HorizontalVector SampleWind(double north, double east, double time) => Inner.SampleWind(north, east, time);
		public double SampleDepth(double north, double east, double time) => Inner.SampleDepth(north, east, time);
		public double Elevation(double north, double east, double time) => _sea.Elevation(north, east, time);
		public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation) =>
			_sea.SampleHull(north, east, heading, length, beam, time, out excitation);

		/// <summary>Recover the original environment so its existing fast paths remain available.</summary>
		public static IEnvironment Unwrap(IEnvironment environment)
		{
			while (environment is SeaEnvironment wrapper) environment = wrapper.Inner;
			return environment;
		}
	}
}
