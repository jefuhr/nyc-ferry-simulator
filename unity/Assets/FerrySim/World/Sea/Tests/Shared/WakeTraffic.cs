using System;
using System.Collections.Generic;
using FerrySim.Core.Contracts;
using FerrySim.Core.Traffic;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>Synthetic traffic for the wake tests: vessels on straight lines, every report valid. Not AIS data.</summary>
	public static class WakeTraffic
	{
		public static readonly DateTimeOffset Epoch = new DateTimeOffset(2025, 7, 14, 4, 0, 0, TimeSpan.Zero);

		public sealed class Vessel
		{
			public int Mmsi;
			public double North, East, Speed, Course, Length = 40, Beam = 10, Draft = 2;
			public bool Moving = true;
			public double Start;
			public int Reports = 30;
		}

		public static TrafficPack Pack(params Vessel[] vessels)
		{
			var sorted = new List<Vessel>(vessels);
			sorted.Sort((a, b) => a.Mmsi.CompareTo(b.Mmsi));
			var list = new List<TrafficVessel>();
			var index = new List<int>();
			var segment = new List<int>();
			var time = new List<double>();
			var north = new List<double>();
			var east = new List<double>();
			var sog = new List<float>();
			var cog = new List<float>();
			var heading = new List<float>();
			for (var i = 0; i < sorted.Count; i++)
			{
				var v = sorted[i];
				for (var k = 0; k < v.Reports; k++)
				{
					var t = k * 60.0;
					index.Add(i);
					segment.Add(0);
					time.Add(v.Start + t);
					north.Add(v.North + v.Speed * Math.Cos(v.Course) * t);
					east.Add(v.East + v.Speed * Math.Sin(v.Course) * t);
					sog.Add((float)v.Speed);
					cog.Add((float)Angles.WrapTwoPi(v.Course));
					heading.Add((float)Angles.WrapTwoPi(v.Course));
				}

				list.Add(new TrafficVessel(i, v.Mmsi, "SYNTHETIC", 31, TrafficClass.TugTow, v.Length, v.Beam, v.Draft,
					v.Start, v.Start + (v.Reports - 1) * 60.0, v.Reports, 1, v.Moving, false));
			}

			var reports = new TrafficReports(index.ToArray(), segment.ToArray(), time.ToArray(), north.ToArray(), east.ToArray(), sog.ToArray(), cog.ToArray(), heading.ToArray());
			return new TrafficPack("2025-07-14", Epoch, -3600.0, 90000.0, list, reports, new string('0', 64));
		}

		/// <summary>A vessel that is at (<paramref name="north"/>, <paramref name="east"/>) at pack time <paramref name="at"/>, course in rad from north.</summary>
		public static Vessel Through(int mmsi, double north, double east, double speed, double course, double at = 600, double length = 40)
		{
			return new Vessel
			{
				Mmsi = mmsi, Speed = speed, Course = course, Length = length, Beam = length / 4, Draft = 1 + length / 30,
				North = north - speed * Math.Cos(course) * at, East = east - speed * Math.Sin(course) * at,
			};
		}

		/// <summary>
		/// <paramref name="count"/> vessels at 4 to 10 m/s, 20 to 110 m long, on mixed courses, that are within
		/// <paramref name="radius"/> m of (<paramref name="north"/>, <paramref name="east"/>) at pack time <paramref name="at"/>.
		/// </summary>
		public static Vessel[] Crowd(int count, double north, double east, double radius, double at)
		{
			var vessels = new Vessel[count];
			for (var i = 0; i < count; i++)
			{
				var distance = radius * (0.15 + 0.85 * ((i * 0.618034) % 1.0));
				var bearing = i * 2.39996;
				vessels[i] = Through(366100000 + i, north + distance * Math.Cos(bearing), east + distance * Math.Sin(bearing), 4 + i % 7, i * 1.1, at, 20 + (i * 37) % 90);
			}

			return vessels;
		}
	}
}
