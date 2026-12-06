using System;
using FerrySim.Core.Contracts;

namespace FerrySim.Core.Sea
{
	/// <summary>Fixed-order, allocation-free sum of immutable sea surfaces.</summary>
	public sealed class CompositeSea : ISeaSurface
	{
		private readonly ISeaSurface[] _parts;

		public CompositeSea(params ISeaSurface[] parts)
		{
			if (parts == null) throw new ArgumentNullException(nameof(parts));
			_parts = (ISeaSurface[])parts.Clone();
			IsCalm = true;
			foreach (var part in _parts)
			{
				if (part == null) throw new ArgumentException("Sea parts cannot be null.", nameof(parts));
				IsCalm &= part.IsCalm;
			}
		}

		public bool IsCalm { get; }

		public double Elevation(double north, double east, double time)
		{
			var elevation = 0.0;
			foreach (var part in _parts)
				if (!part.IsCalm) elevation += part.Elevation(north, east, time);
			return elevation;
		}

		public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation)
		{
			var height = 0.0; var forward = 0.0; var starboard = 0.0;
			foreach (var part in _parts)
			{
				if (part.IsCalm) continue;
				part.SampleHull(north, east, heading, length, beam, time, out var sample);
				height += sample.Elevation; forward += sample.SlopeForward; starboard += sample.SlopeStarboard;
			}
			excitation = new WaveExcitation(height, forward, starboard);
		}
	}
}
