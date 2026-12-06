using System;
using FerrySim.Core.Sea;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// The wakes to draw in one frame and their tracks, packed for <c>FerrySim/WakeRibbon</c>. Slot 0 is the own ship whenever
	/// it moves at or above <see cref="KelvinWake.SpeedCutoff"/>, with or without traffic; the rest are the traffic vessels
	/// within <see cref="Range"/> of the camera, ranked by speed × length / distance, at most <see cref="MaxSources"/> in all.
	/// <para>
	/// A traffic track is the same polyline <see cref="TrafficWakeField"/> uses (its present position, then the replay at the
	/// knots, newest first, until the first absence), kept in a <see cref="WakeTrack"/> ring per slot: a ring that stays with
	/// its vessel samples only the new knot when the window moves on, else it is filled again. Positions, ages, speeds and the
	/// chord sums along the track are computed in doubles in the core's order, so they equal <see cref="TrafficWakeField.Track"/>
	/// bit for bit. The own ship's ring takes its drawn position each time pack time passes a knot (simulation time with no
	/// traffic); its wake is only drawn, never felt (ADR 0006).
	/// </para>
	/// Everything is allocated at construction; <see cref="Update"/> allocates nothing.
	/// </summary>
	public sealed class WakeSources
	{
		/// <summary>Most wakes drawn at once, own ship included.</summary>
		public const int MaxSources = 24;

		/// <summary>Points per source in the shader arrays: the present position and the knots.</summary>
		public const int Points = TrafficWakeField.TrackPoints;

		/// <summary>Farthest a traffic vessel may be from the camera to be drawn, m.</summary>
		public const double Range = 1500.0;

		/// <summary><see cref="VesselAt"/> for the own ship's slot.</summary>
		public const int OwnShip = -1;

		// Margin around a source's quad beyond the wedge and the stern foam, m.
		private const double QuadSlack = 2.0;

		private readonly WakeTrack _own = new WakeTrack();
		private readonly WakeTrack[] _rings = new WakeTrack[MaxSources];
		private readonly int[] _ringVessel = new int[MaxSources];
		private readonly int[] _ringStamp = new int[MaxSources];
		private readonly int[] _topVessel = new int[MaxSources];
		private readonly double[] _topScore = new double[MaxSources];
		private readonly int[] _topRing = new int[MaxSources];
		private readonly double[] _knotTime = new double[WakeTrack.Capacity];
		private readonly double[] _knotNorth = new double[WakeTrack.Capacity];
		private readonly double[] _knotEast = new double[WakeTrack.Capacity];
		private readonly double[] _knotSpeed = new double[WakeTrack.Capacity];

		private readonly int[] _slotVessel = new int[MaxSources];
		private readonly int[] _slotPoints = new int[MaxSources];
		private readonly double[] _slotLength = new double[MaxSources];
		private readonly double[] _slotBeam = new double[MaxSources];
		private readonly double[] _slotSize = new double[MaxSources];
		private readonly double[] _north = new double[MaxSources * Points];
		private readonly double[] _east = new double[MaxSources * Points];
		private readonly double[] _age = new double[MaxSources * Points];
		private readonly double[] _speed = new double[MaxSources * Points];
		private readonly double[] _along = new double[MaxSources * Points];

		private TrafficWakeField _field;
		private double _ownLength, _ownBeam, _ownSize;
		private int _stamp;

		public WakeSources()
		{
			for (var i = 0; i < MaxSources; i++)
			{
				_rings[i] = new WakeTrack();
				_ringVessel[i] = -1;
			}
		}

		/// <summary>Per point: north and east relative to the target centre (m), age (s) and speed (m/s).</summary>
		public Vector4[] PointData { get; } = new Vector4[MaxSources * Points];

		/// <summary>Per point: distance astern along the track's chords (m) in x.</summary>
		public Vector4[] AlongData { get; } = new Vector4[MaxSources * Points];

		/// <summary>Per source: point count (0 for an unused slot), hull length (m), <see cref="KelvinWake.SizeScale"/> (m), beam (m).</summary>
		public Vector4[] SourceData { get; } = new Vector4[MaxSources];

		/// <summary>Sources this frame, own ship first when it is drawn.</summary>
		public int Count { get; private set; }

		/// <summary>The target centre the shader arrays are relative to, world north and east, m.</summary>
		public double CenterNorth { get; private set; }

		public double CenterEast { get; private set; }

		public TrafficWakeField Traffic => _field;

		/// <summary>
		/// Binds the run's traffic wakes (null for none) and the own ship's hull. Call again for each run; the tracks start over.
		/// </summary>
		public void Configure(TrafficWakeField traffic, double ownLength, double ownBeam, double ownDraft)
		{
			_field = traffic;
			_ownLength = ownLength;
			_ownBeam = ownBeam;
			_ownSize = KelvinWake.SizeScale(ownLength, ownBeam, ownDraft);
			_own.Clear();
			for (var i = 0; i < MaxSources; i++)
			{
				_rings[i].Clear();
				_ringVessel[i] = -1;
			}

			Count = 0;
			ClearData(0);
		}

		/// <summary>The pack index of the vessel in a slot, or <see cref="OwnShip"/>.</summary>
		public int VesselAt(int slot) => _slotVessel[CheckSlot(slot)];

		/// <summary>Points of the track in a slot.</summary>
		public int PointCount(int slot) => _slotPoints[CheckSlot(slot)];

		/// <summary>A track point of a slot, in doubles: world north and east (m), age (s), speed (m/s), distance astern (m).</summary>
		public void Point(int slot, int index, out double north, out double east, out double age, out double speed, out double along)
		{
			if ((uint)index >= (uint)PointCount(slot))
			{
				throw new ArgumentOutOfRangeException(nameof(index));
			}

			var i = slot * Points + index;
			north = _north[i];
			east = _east[i];
			age = _age[i];
			speed = _speed[i];
			along = _along[i];
		}

		/// <summary>
		/// Chooses and packs this frame's sources at simulation time <paramref name="time"/>. The own ship is given by its drawn
		/// position and speed over the ground (<paramref name="ownValid"/> false: no own ship, its track starts over); the camera
		/// limits the traffic; the shader data is relative to the target centre.
		/// </summary>
		public void Update(double time, bool ownValid, double ownNorth, double ownEast, double ownSpeed,
			double cameraNorth, double cameraEast, double centerNorth, double centerEast)
		{
			CenterNorth = centerNorth;
			CenterEast = centerEast;
			Count = 0;
			var field = _field;
			var packTime = field != null ? field.PackTime(time) : time;
			if (double.IsNaN(packTime) || double.IsInfinity(packTime))
			{
				ClearData(0);
				return;
			}

			UpdateOwn(packTime, ownValid, ownNorth, ownEast, ownSpeed);
			if (field != null && !field.IsCalm)
			{
				UpdateTraffic(field, packTime, cameraNorth, cameraEast);
			}

			ClearData(Count);
		}

		/// <summary>
		/// Writes four vertices per slot (x east, y north, relative to the centre, m): each source's quad, the box around its track
		/// widened by the wedge and stern foam, clamped to a little beyond the target's <paramref name="halfSize"/>. A source
		/// outside the target and an unused slot get a degenerate quad at the centre.
		/// </summary>
		public void Quads(Vector3[] vertices, double halfSize)
		{
			if (vertices == null || vertices.Length < MaxSources * 4)
			{
				throw new ArgumentException("Quads need " + MaxSources * 4 + " vertices.", nameof(vertices));
			}

			var limit = halfSize * 1.01;
			for (var slot = 0; slot < MaxSources; slot++)
			{
				var v = slot * 4;
				var n = slot < Count ? _slotPoints[slot] : 0;
				if (n < 2)
				{
					vertices[v] = vertices[v + 1] = vertices[v + 2] = vertices[v + 3] = Vector3.zero;
					continue;
				}

				var first = slot * Points;
				double minNorth = double.PositiveInfinity, maxNorth = double.NegativeInfinity;
				double minEast = double.PositiveInfinity, maxEast = double.NegativeInfinity;
				for (var i = first; i < first + n; i++)
				{
					minNorth = Math.Min(minNorth, _north[i]);
					maxNorth = Math.Max(maxNorth, _north[i]);
					minEast = Math.Min(minEast, _east[i]);
					maxEast = Math.Max(maxEast, _east[i]);
				}

				// The wedge (whose wake may come from up to the seam width past the oldest point), its narrowest edge, the stern foam.
				var margin = (_along[first + n - 1] + TrafficWakeField.SeamWidth) * KelvinWake.TanOuter + KelvinWake.EdgeMinimum +
					TrafficWakeField.SeamWidth + _slotBeam[slot] + QuadSlack;
				var south = Math.Max(minNorth - margin - CenterNorth, -limit);
				var north = Math.Min(maxNorth + margin - CenterNorth, limit);
				var west = Math.Max(minEast - margin - CenterEast, -limit);
				var east = Math.Min(maxEast + margin - CenterEast, limit);
				if (!(south < north) || !(west < east))
				{
					vertices[v] = vertices[v + 1] = vertices[v + 2] = vertices[v + 3] = Vector3.zero;
					continue;
				}

				vertices[v] = new Vector3((float)west, (float)south, 0f);
				vertices[v + 1] = new Vector3((float)west, (float)north, 0f);
				vertices[v + 2] = new Vector3((float)east, (float)north, 0f);
				vertices[v + 3] = new Vector3((float)east, (float)south, 0f);
			}
		}

		private void UpdateOwn(double packTime, bool valid, double north, double east, double speed)
		{
			if (!valid || double.IsNaN(north + east + speed) || double.IsInfinity(north + east + speed))
			{
				_own.Clear();
				return;
			}

			if (_own.Count > 0 && (packTime < _own.NewestTime || packTime - _own.NewestTime > TrafficWakeField.AgeLimit + TrafficWakeField.KnotSeconds))
			{
				_own.Clear();
			}

			if (_own.Count == 0 || TrafficWakeField.KnotTime(packTime) > TrafficWakeField.KnotTime(_own.NewestTime))
			{
				_own.Push(packTime, north, east, speed);
			}

			if (!(speed >= KelvinWake.SpeedCutoff) || !(_ownSize > 0))
			{
				return;
			}

			Pack(Count, OwnShip, _own, packTime, north, east, speed, _ownLength, _ownBeam, _ownSize);
			if (_slotPoints[Count] >= 2)
			{
				Count++;
			}
		}

		private void UpdateTraffic(TrafficWakeField field, double packTime, double cameraNorth, double cameraEast)
		{
			var replay = field.Replay;
			var capacity = MaxSources - Count;
			var ranked = 0;
			var range2 = Range * Range;
			for (var v = 0; v < field.Count; v++)
			{
				if (!field.MakesWake(v) || !replay.TrySample(v, packTime, out var sample))
				{
					continue;
				}

				var speed = sample.SpeedOverGround;
				var dn = sample.North - cameraNorth;
				var de = sample.East - cameraEast;
				var distance2 = dn * dn + de * de;
				if (!(speed >= KelvinWake.SpeedCutoff) || !(distance2 <= range2))
				{
					continue;
				}

				var score = speed * field.Length(v) / Math.Max(Math.Sqrt(distance2), 1.0);
				if (ranked == capacity && !(score > _topScore[ranked - 1]))
				{
					continue;
				}

				// Insertion into the sorted top list: the earlier vessel stays ahead of an equal score.
				var at = ranked < capacity ? ranked++ : ranked - 1;
				while (at > 0 && score > _topScore[at - 1])
				{
					_topScore[at] = _topScore[at - 1];
					_topVessel[at] = _topVessel[at - 1];
					at--;
				}

				_topScore[at] = score;
				_topVessel[at] = v;
			}

			// Keep each ranked vessel's ring if it had one; give the others the rings nobody kept.
			_stamp++;
			for (var i = 0; i < ranked; i++)
			{
				_topRing[i] = -1;
				for (var r = 0; r < MaxSources; r++)
				{
					if (_ringVessel[r] == _topVessel[i])
					{
						_topRing[i] = r;
						_ringStamp[r] = _stamp;
						break;
					}
				}
			}

			for (var i = 0; i < ranked; i++)
			{
				if (_topRing[i] >= 0)
				{
					continue;
				}

				for (var r = 0; r < MaxSources; r++)
				{
					if (_ringStamp[r] != _stamp)
					{
						_ringStamp[r] = _stamp;
						_ringVessel[r] = _topVessel[i];
						_rings[r].Clear();
						_topRing[i] = r;
						break;
					}
				}
			}

			for (var i = 0; i < ranked; i++)
			{
				var vessel = _topVessel[i];
				var ring = _rings[_topRing[i]];
				Knots(field, vessel, packTime, ring);
				replay.TrySample(vessel, packTime, out var head);
				Pack(Count, vessel, ring, packTime, head.North, head.East, head.SpeedOverGround, field.Length(vessel),
					replay.Pack.Vessels[vessel].Hull.Beam, field.SizeScale(vessel));
				if (_slotPoints[Count] >= 2)
				{
					Count++;
				}
			}
		}

		/// <summary>Brings a vessel's ring to the knot window of <paramref name="packTime"/>, as <see cref="TrafficWakeField"/> fills its own.</summary>
		private void Knots(TrafficWakeField field, int vessel, double packTime, WakeTrack ring)
		{
			var window = TrafficWakeField.KnotTime(packTime);
			var replay = field.Replay;
			if (ring.Count > 0 && ring.NewestTime == window)
			{
				return;
			}

			if (ring.Count > 0 && ring.NewestTime == window - TrafficWakeField.KnotSeconds)
			{
				if (replay.TrySample(vessel, window, out var knot))
				{
					ring.Push(window, knot.North, knot.East, knot.SpeedOverGround);
				}
				else
				{
					ring.Clear();
				}

				return;
			}

			ring.Clear();
			var n = 0;
			for (var j = 0; j < TrafficWakeField.KnotCount; j++)
			{
				var time = window - j * TrafficWakeField.KnotSeconds;
				if (!replay.TrySample(vessel, time, out var knot))
				{
					break;
				}

				_knotTime[n] = time;
				_knotNorth[n] = knot.North;
				_knotEast[n] = knot.East;
				_knotSpeed[n] = knot.SpeedOverGround;
				n++;
			}

			for (var j = n - 1; j >= 0; j--)
			{
				ring.Push(_knotTime[j], _knotNorth[j], _knotEast[j], _knotSpeed[j]);
			}
		}

		/// <summary>Packs a source's polyline (present position, then the ring newest first) into a slot, doubles and shader data.</summary>
		private void Pack(int slot, int vessel, WakeTrack ring, double packTime, double north, double east, double speed,
			double length, double beam, double size)
		{
			var first = slot * Points;
			_slotVessel[slot] = vessel;
			_slotLength[slot] = length;
			_slotBeam[slot] = beam;
			_slotSize[slot] = size;
			Set(first, north, east, 0.0, speed, 0.0);
			var chord = 0.0;
			var arc = 0.0;
			double lastNorth = 0.0, lastEast = 0.0;
			var n = Math.Min(ring.Count, Points - 1);
			for (var j = 0; j < n; j++)
			{
				ring.Get(j, out var time, out var pointNorth, out var pointEast, out var pointSpeed);
				if (j == 0)
				{
					chord = Distance(north, east, pointNorth, pointEast);
				}
				else
				{
					arc += Distance(lastNorth, lastEast, pointNorth, pointEast);
				}

				lastNorth = pointNorth;
				lastEast = pointEast;
				Set(first + j + 1, pointNorth, pointEast, packTime - time, pointSpeed, chord + arc);
			}

			_slotPoints[slot] = n + 1;
			SourceData[slot] = new Vector4(n + 1, (float)length, (float)size, (float)beam);
		}

		private void Set(int i, double north, double east, double age, double speed, double along)
		{
			_north[i] = north;
			_east[i] = east;
			_age[i] = age;
			_speed[i] = speed;
			_along[i] = along;
			PointData[i] = new Vector4((float)(north - CenterNorth), (float)(east - CenterEast), (float)age, (float)speed);
			AlongData[i] = new Vector4((float)along, 0f, 0f, 0f);
		}

		/// <summary>Marks the slots from <paramref name="from"/> on unused for the shader.</summary>
		private void ClearData(int from)
		{
			for (var slot = from; slot < MaxSources; slot++)
			{
				_slotPoints[slot] = 0;
				SourceData[slot] = Vector4.zero;
			}
		}

		private int CheckSlot(int slot)
		{
			if ((uint)slot >= (uint)Count)
			{
				throw new ArgumentOutOfRangeException(nameof(slot));
			}

			return slot;
		}

		private static double Distance(double n0, double e0, double n1, double e1)
		{
			var dn = n1 - n0;
			var de = e1 - e0;
			return Math.Sqrt(dn * dn + de * de);
		}
	}
}
