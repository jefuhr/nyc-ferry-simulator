namespace FerrySim.Core.Contracts
{
	/// <summary>
	/// Waves and wakes on top of the still water: wind sea, swell and the wakes of other vessels.
	/// An <see cref="IEnvironment"/> may also implement this; the dynamics then let the sea drive the
	/// heave, roll and pitch layer. The sea never acts on surge, sway or yaw, so a run's track, speed
	/// and heading are bit-identical with and without it (ADR 0006).
	/// <para>
	/// <c>time</c> is the same clock as <see cref="IEnvironment"/>. Every member is a pure function of
	/// its arguments: the same inputs give the same bits in any call order and from any instance built
	/// from the same data. Members allocate nothing and return finite values everywhere, zero outside
	/// their data coverage.
	/// </para>
	/// </summary>
	public interface ISeaSurface
	{
		/// <summary>
		/// True when the surface is flat everywhere and always. The dynamics then take the calm path,
		/// which is byte for byte the path used when the environment has no sea at all.
		/// </summary>
		bool IsCalm { get; }

		/// <summary>
		/// Height of the surface above the still water (datum plus tide) at a point, metres, positive up.
		/// This is what the drawn water shows.
		/// </summary>
		double Elevation(double north, double east, double time);

		/// <summary>
		/// The sea averaged over a hull's waterplane, taken as a rectangle of <paramref name="length"/>
		/// by <paramref name="beam"/> metres centred on the point and aligned with
		/// <paramref name="heading"/> (radians clockwise from true north). Waves much shorter than the
		/// hull average out.
		/// </summary>
		void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation);
	}

	/// <summary>What the sea does to one hull at one instant, in the hull's own axes.</summary>
	public readonly struct WaveExcitation
	{
		public WaveExcitation(double elevation, double slopeForward, double slopeStarboard)
		{
			Elevation = elevation;
			SlopeForward = slopeForward;
			SlopeStarboard = slopeStarboard;
		}

		/// <summary>Mean surface height over the waterplane above still water, metres, positive up.</summary>
		public double Elevation { get; }

		/// <summary>
		/// Mean surface rise per metre toward the bow, dimensionless. Positive lifts the bow, so it adds
		/// to the pitch target (pitch is positive bow up).
		/// </summary>
		public double SlopeForward { get; }

		/// <summary>
		/// Mean surface rise per metre toward starboard, dimensionless. Positive lifts the starboard
		/// side, so it subtracts from the roll target (roll is positive starboard side down).
		/// </summary>
		public double SlopeStarboard { get; }
	}
}
