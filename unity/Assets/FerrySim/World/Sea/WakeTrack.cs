using System;
using FerrySim.Core.Sea;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// A fixed-size ring of one wake source's track points, newest first: pack time (s), north and east (m) and speed over the
	/// ground (m/s). Holds <see cref="Capacity"/> points, as many knots as <see cref="TrafficWakeField"/> keeps; pushing onto a
	/// full ring drops the oldest. Allocates only at construction.
	/// </summary>
	public sealed class WakeTrack
	{
		public const int Capacity = TrafficWakeField.KnotCount;

		private readonly double[] _time = new double[Capacity];
		private readonly double[] _north = new double[Capacity];
		private readonly double[] _east = new double[Capacity];
		private readonly double[] _speed = new double[Capacity];
		private int _newest = -1;

		/// <summary>Points held, 0 to <see cref="Capacity"/>.</summary>
		public int Count { get; private set; }

		/// <summary>The newest point's time, or NaN when the ring is empty.</summary>
		public double NewestTime => Count > 0 ? _time[_newest] : double.NaN;

		public void Clear()
		{
			Count = 0;
			_newest = -1;
		}

		/// <summary>Adds a point as the newest.</summary>
		public void Push(double time, double north, double east, double speed)
		{
			_newest = (_newest + 1) % Capacity;
			_time[_newest] = time;
			_north[_newest] = north;
			_east[_newest] = east;
			_speed[_newest] = speed;
			if (Count < Capacity)
			{
				Count++;
			}
		}

		/// <summary>The point <paramref name="age"/> places back from the newest (0 is the newest).</summary>
		public void Get(int age, out double time, out double north, out double east, out double speed)
		{
			if ((uint)age >= (uint)Count)
			{
				throw new ArgumentOutOfRangeException(nameof(age));
			}

			var i = (_newest - age + Capacity) % Capacity;
			time = _time[i];
			north = _north[i];
			east = _east[i];
			speed = _speed[i];
		}
	}
}
