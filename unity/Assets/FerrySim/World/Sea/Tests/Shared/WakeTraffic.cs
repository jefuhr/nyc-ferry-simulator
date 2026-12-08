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

			/// <summary>Explicit reports in time order; null for the straight line above.</summary>
			public Report[] Track;
		}

		/// <summary>One position report: pack time (s), north and east (m), speed over the ground (m/s), course (rad from north).</summary>
		public readonly struct Report
		{
			public Report(double time, double north, double east, double speed, double course)
			{
				Time = time;
				North = north;
				East = east;
				Speed = speed;
				Course = course;
			}

			public double Time { get; }

			public double North { get; }

			public double East { get; }

			public double Speed { get; }

			public double Course { get; }
		}

		/// <summary>A moving vessel with the given hull and reports.</summary>
		public static Vessel Reported(int mmsi, double length, double beam, double draft, IList<Report> reports)
		{
			var track = new Report[reports.Count];
			reports.CopyTo(track, 0);
			return new Vessel { Mmsi = mmsi, Length = length, Beam = beam, Draft = draft, Track = track, Start = track[0].Time, Reports = track.Length };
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
				if (v.Track != null)
				{
					foreach (var report in v.Track)
					{
						index.Add(i);
						segment.Add(0);
						time.Add(report.Time);
						north.Add(report.North);
						east.Add(report.East);
						sog.Add((float)report.Speed);
						cog.Add((float)Angles.WrapTwoPi(report.Course));
						heading.Add((float)Angles.WrapTwoPi(report.Course));
					}

					list.Add(new TrafficVessel(i, v.Mmsi, "SYNTHETIC", 31, TrafficClass.TugTow, v.Length, v.Beam, v.Draft,
						v.Track[0].Time, v.Track[v.Track.Length - 1].Time, v.Track.Length, 1, v.Moving, false));
					continue;
				}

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
		/// The core's harbor-scale cost fixture (FerrySim.Core.Tests TrafficWakeCostTests.Harbor485, the same seed and draws): 485
		/// vessels on the Unity traffic fixture's grid (25 columns, 1300 m by 1400 m, from 7 km south and 9 km west of the world
		/// origin) at 0 to 10 m/s, plus a cluster of 20 at 6 to 13 m/s between 200 and 1800 m north of it, 15 to 75 m long,
		/// each straight, reported every 60 s from pack time 43100 to 43760 and passing its point at 43400.
		/// </summary>
		public static Vessel[] Harbor485()
		{
			var vessels = new Vessel[485];
			var random = new Random(3);
			for (var i = 0; i < vessels.Length; i++)
			{
				double n, e;
				if (i < 20)
				{
					n = 200 + random.NextDouble() * 1600;
					e = -800 + random.NextDouble() * 1600;
				}
				else
				{
					n = -7000 + i % 25 * 1300;
					e = -9000 + i / 25 * 1400;
				}

				var speed = i < 20 ? 6 + random.NextDouble() * 7 : random.NextDouble() * 10;
				var course = random.NextDouble() * 2 * Math.PI;
				var length = 15 + random.NextDouble() * 60;
				var reports = new List<Report>();
				for (var k = 0; k < 12; k++)
				{
					var t = k * 60.0;
					reports.Add(new Report(43100 + t, n - speed * 300 * Math.Cos(course) + speed * Math.Cos(course) * t,
						e - speed * 300 * Math.Sin(course) + speed * Math.Sin(course) * t, speed, course));
				}

				vessels[i] = Reported(366100000 + i, length, length / 3.5, 1.5 + length / 40, reports);
			}

			return vessels;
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
