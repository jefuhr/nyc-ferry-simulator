using System;
using FerrySim.Core.Contracts;
using FerrySim.Core.Traffic;

namespace FerrySim.Core.Sea
{
	/// <summary>One point of a vessel's recent track, as the wake field uses it.</summary>
	public readonly struct WakePoint
	{
		public WakePoint(double north, double east, double age, double speed, double along, double path)
		{
			North = north;
			East = east;
			Age = age;
			Speed = speed;
			Along = along;
			Path = path;
		}

		public double North { get; }

		public double East { get; }

		/// <summary>Seconds since the vessel was here, at the query time.</summary>
		public double Age { get; }

		/// <summary>The vessel's speed over the ground here, m/s.</summary>
		public double Speed { get; }

		/// <summary>Distance from the vessel's present position back along the track's chords to here, m.</summary>
		public double Along { get; }

		/// <summary>The transverse phase built up along the track's chords from the vessel to here, rad (<see cref="KelvinWake.Path"/> summed).</summary>
		public double Path { get; }
	}

	/// <summary>
	/// The wakes of the day's traffic as a sea surface (ADR 0006): a Kelvin wedge (<see cref="KelvinWake"/>) behind each moving
	/// vessel of a <see cref="TrafficReplay"/>, summed in vessel order. The vessel the player replaces never makes a wake, nor do
	/// static (moored) vessels or vessels slower than <see cref="KelvinWake.SpeedCutoff"/>.
	/// <para>
	/// A vessel's track is a polyline: its present position, then the replay's positions at the <see cref="KnotCount"/> pack times
	/// that are whole multiples of <see cref="KnotSeconds"/> at or before now, newest first, back past the
	/// <see cref="AgeLimit"/>. The knots do not slide with the query time, so the track between them is fixed. The polyline stops
	/// at the first knot where the vessel is absent, and a vessel absent now has no wake. At a point, the nearest segment of the
	/// polyline gives the distance astern, the distance off the track, the age and the vessel's speed there. Near a knot the
	/// segments around it share in the wake with smoothly falling weights (see <c>At</c>), so the wake stays continuous where the
	/// nearest segment changes on the inside of a turn, and a straight track's wake is unchanged.
	/// </para>
	/// <para>
	/// Every member is a pure function of its arguments and the replay. Per knot window, a coarse box per vessel from its reports
	/// alone, and the vessels whose box meets a square around the last query, are cached, so a query looks only at the wakes
	/// that may reach it; the knots and a tighter reach box are cached per vessel and filled only for those. A vessel is skipped
	/// only where its wake is provably zero, so the culled sum has the same bits as the unculled one. The cache makes an instance unsafe to share between threads; use one instance per thread. Everything
	/// is allocated at construction; queries allocate nothing.
	/// </para>
	/// </summary>
	public sealed class TrafficWakeField : ISeaSurface
	{
		/// <summary>Spacing of the track's knots in pack time, s. Estimate: short against a turn, long against the cost.</summary>
		public const double KnotSeconds = 4.0;

		/// <summary>Knots in a track, the newest at or before the query time: they reach back 60 to 64 s.</summary>
		public const int KnotCount = 16;

		/// <summary>Points in a track: the present position and the knots.</summary>
		public const int TrackPoints = KnotCount + 1;

		/// <summary>
		/// How much farther than the nearest a track segment may be, and how far past its ends its foot may lie, and still share in
		/// the wake at a point, m. Estimate: wide enough that the blend across a knot's bisector spans a few of the drawn wake's
		/// texels.
		/// </summary>
		public const double SeamWidth = 4.0;

		/// <summary>
		/// Track segments shorter than this, m, are where the vessel lay still: they carry no track, so they take no share of the
		/// wake (whether they are of no length or, as interpolated reports give, of a fraction of a micrometre, which single
		/// precision cannot tell apart). Unity's drawing takes the same decision from this field's double-precision lengths.
		/// </summary>
		public const double StillSegment = 0.001;

		/// <summary>Age at which a wake has gone, s.</summary>
		public const double AgeLimit = KelvinWake.AgeLimit;

		// The per-vessel speed bound's margins, so rounding in the replay's own arithmetic never escapes it: relative and m/s.
		private const double SpeedMargin = 1.01;
		private const double SpeedSlack = 0.1;

		// Slack on every reach box, m.
		private const double ReachSlack = 1.0;

		// Candidate vessels are kept per grid cell of this side, m, for queries whose stencil reaches no more than the margin
		// beyond the cell; CellCache cells are kept per knot window, the least recently used replaced. A wider stencil gets its
		// own list, built for the query.
		private const double CellSize = 200.0;
		private const double CellMargin = 50.0;
		private const int CellCache = 16;

		private readonly TrafficReplay _replay;
		private readonly bool _cull;
		private readonly bool[] _wakes;
		private readonly double[] _length;
		private readonly double[] _size;
		private readonly double[] _speedBound;

		// Each vessel's knots for the window it was last needed in (the pack time of the newest knot): from it back until the
		// first absence, the chord length from the newest knot to each, and the box outside which the vessel's wake is zero for
		// the whole window. Filled only for vessels a query needs.
		private readonly double[] _knotWindow;
		private readonly int[] _knots;
		private readonly double[] _knotNorth;
		private readonly double[] _knotEast;
		private readonly double[] _knotSpeed;
		private readonly double[] _knotAlong;
		private readonly double[] _knotStep;
		private readonly double[] _minNorth;
		private readonly double[] _maxNorth;
		private readonly double[] _minEast;
		private readonly double[] _maxEast;

		// Per window, for every vessel, a coarse box outside which its wake is zero, from its reports alone (no replay sampling);
		// and per cached cell (and one more slot for wide stencils) the vessels whose coarse box meets the cell and its margin,
		// in vessel order.
		private double _coarseWindow = double.NaN;
		private readonly double[] _coarseMinNorth;
		private readonly double[] _coarseMaxNorth;
		private readonly double[] _coarseMinEast;
		private readonly double[] _coarseMaxEast;
		private readonly long[] _cellNorth = new long[CellCache];
		private readonly long[] _cellEast = new long[CellCache];
		private readonly double[] _cellWindow = new double[CellCache + 1];
		private readonly long[] _cellUsed = new long[CellCache];
		private readonly int[] _cellCount = new int[CellCache + 1];
		private readonly int[] _candidates;
		private long _cellStamp;

		// Each vessel's polyline (TrackPoints a vessel) at the pack time it was last built for, and its point count (0: absent):
		// every lookup at one time (a physics step's stencil, a frame's drawn hulls) builds it once.
		private readonly double[] _polylineTime;
		private readonly int[] _polylinePoints;
		private readonly double[] _north;
		private readonly double[] _east;
		private readonly double[] _age;
		private readonly double[] _speed;
		private readonly double[] _along;
		private readonly double[] _path;
		private readonly double[] _segmentFoot = new double[KnotCount];
		private readonly double[] _segmentPast = new double[KnotCount];
		private readonly double[] _segmentDistance2 = new double[KnotCount];

		/// <summary>
		/// The wakes of <paramref name="replay"/>'s vessels. Simulation time t reads the replay at t + <paramref name="epochOffset"/>
		/// (<see cref="TrafficRun.EpochOffset"/>). <paramref name="removedVessel"/> is the pack index of the vessel the player
		/// replaces (<see cref="TrafficRun.RemovedVessel"/>), or −1. <paramref name="cull"/> false sums every vessel everywhere, for
		/// tests: the result has the same bits.
		/// </summary>
		public TrafficWakeField(TrafficReplay replay, double epochOffset, int removedVessel, bool cull = true)
		{
			_replay = replay ?? throw new ArgumentNullException(nameof(replay));
			if (double.IsNaN(epochOffset) || double.IsInfinity(epochOffset))
			{
				throw new ArgumentException("The epoch offset must be finite.", nameof(epochOffset));
			}

			EpochOffset = epochOffset;
			RemovedVessel = removedVessel;
			_cull = cull;
			var pack = replay.Pack;
			var count = replay.Count;
			_wakes = new bool[count];
			_length = new double[count];
			_size = new double[count];
			_speedBound = new double[count];
			_knotWindow = new double[count];
			_knots = new int[count];
			_knotNorth = new double[count * KnotCount];
			_knotEast = new double[count * KnotCount];
			_knotSpeed = new double[count * KnotCount];
			_knotAlong = new double[count * KnotCount];
			_knotStep = new double[count * KnotCount];
			_minNorth = new double[count];
			_maxNorth = new double[count];
			_minEast = new double[count];
			_maxEast = new double[count];
			_coarseMinNorth = new double[count];
			_coarseMaxNorth = new double[count];
			_coarseMinEast = new double[count];
			_coarseMaxEast = new double[count];
			_candidates = new int[(CellCache + 1) * count];
			for (var c = 0; c <= CellCache; c++)
			{
				_cellWindow[c] = double.NaN;
			}

			_polylineTime = new double[count];
			_polylinePoints = new int[count];
			_north = new double[count * TrackPoints];
			_east = new double[count * TrackPoints];
			_age = new double[count * TrackPoints];
			_speed = new double[count * TrackPoints];
			_along = new double[count * TrackPoints];
			_path = new double[count * TrackPoints];
			var any = false;
			for (var v = 0; v < count; v++)
			{
				var vessel = pack.Vessels[v];
				var hull = vessel.Hull;
				_length[v] = hull.Length;
				_size[v] = KelvinWake.SizeScale(hull.Length, hull.Beam, hull.Draft);
				_speedBound[v] = vessel.Moving ? SpeedBound(pack.Reports, vessel) : 0.0;
				_wakes[v] = v != removedVessel && vessel.Moving && vessel.Reports > 1 && _size[v] > 0 && _speedBound[v] >= KelvinWake.SpeedCutoff;
				_knotWindow[v] = double.NaN;
				_polylineTime[v] = double.NaN;
				any |= _wakes[v];
			}

			IsCalm = !any;
		}

		/// <summary>The same field for a scenario's traffic, leaving out the vessel the run leaves out.</summary>
		public static TrafficWakeField ForRun(TrafficRun run) =>
			new TrafficWakeField((run ?? throw new ArgumentNullException(nameof(run))).Replay, run.EpochOffset, run.RemovedVessel);

		/// <summary>True when no vessel can ever make a wake: none in the pack, or only static, slow or left-out ones.</summary>
		public bool IsCalm { get; }

		public TrafficReplay Replay => _replay;

		/// <summary>Seconds from the pack's epoch to simulation time zero.</summary>
		public double EpochOffset { get; }

		/// <summary>The vessel left out, or −1.</summary>
		public int RemovedVessel { get; }

		/// <summary>Vessels in the pack.</summary>
		public int Count => _wakes.Length;

		/// <summary>The pack time at simulation time <paramref name="time"/>.</summary>
		public double PackTime(double time) => time + EpochOffset;

		/// <summary>The pack time of the newest knot at or before <paramref name="packTime"/>.</summary>
		public static double KnotTime(double packTime) => Math.Floor(packTime / KnotSeconds) * KnotSeconds;

		/// <summary>Whether the vessel can ever make a wake: moving, not left out and fast enough at some time.</summary>
		public bool MakesWake(int vessel) => vessel >= 0 && vessel < _wakes.Length && _wakes[vessel];

		/// <summary>The vessel's hull length, m.</summary>
		public double Length(int vessel) => _length[vessel];

		/// <summary>The vessel's <see cref="KelvinWake.SizeScale"/>, m.</summary>
		public double SizeScale(int vessel) => _size[vessel];

		/// <summary>
		/// A bound on the speed over the ground of a vessel that can make a wake (<see cref="MakesWake"/>), anywhere in the replay,
		/// m/s: within a span of time it moves no farther than this times the span. Zero for any other vessel.
		/// </summary>
		public double SpeedBound(int vessel) => MakesWake(vessel) ? _speedBound[vessel] : 0.0;

		/// <summary>
		/// Vessels the last <see cref="Elevation"/> or <see cref="SampleHull"/> looked at: those whose wake may reach the point by
		/// their reports this knot window (every vessel when not culling). A measure of cost, for tests and profiling.
		/// </summary>
		public int LastVesselsVisited { get; private set; }

		public double Elevation(double north, double east, double time)
		{
			var packTime = time + EpochOffset;
			if (IsCalm || !Finite(north) || !Finite(east) || !Finite(packTime))
			{
				return 0.0;
			}

			var window = KnotTime(packTime);
			var count = Visit(window, north, east, 0.0, out var list);
			var sum = 0.0;
			for (var i = 0; i < count; i++)
			{
				var v = _cull ? _candidates[list + i] : i;
				if (!Ready(v, window) || (_cull && Outside(v, north, east, 0.0)) || !Polyline(v, packTime, window, out var points))
				{
					continue;
				}

				sum += At(v, points, north, east);
			}

			return sum;
		}

		/// <summary>
		/// A five-point stencil over the waterplane: the centre, the bow and stern at half the length along the heading, and the
		/// port and starboard sides at half the beam. The elevation is their mean; the slopes are bow minus stern over the length
		/// and starboard minus port over the beam (zero for a zero length or beam).
		/// </summary>
		public void SampleHull(double north, double east, double heading, double length, double beam, double time, out WaveExcitation excitation)
		{
			excitation = default;
			var packTime = time + EpochOffset;
			if (IsCalm || !Finite(north) || !Finite(east) || !Finite(heading) || !Finite(length) || !Finite(beam) || !Finite(packTime))
			{
				return;
			}

			var halfLength = length > 0 ? 0.5 * length : 0.0;
			var halfBeam = beam > 0 ? 0.5 * beam : 0.0;
			var cos = Math.Cos(heading);
			var sin = Math.Sin(heading);
			var bowNorth = north + halfLength * cos;
			var bowEast = east + halfLength * sin;
			var sternNorth = north - halfLength * cos;
			var sternEast = east - halfLength * sin;
			var starboardNorth = north - halfBeam * sin;
			var starboardEast = east + halfBeam * cos;
			var portNorth = north + halfBeam * sin;
			var portEast = east - halfBeam * cos;
			var reach = Math.Max(halfLength, halfBeam);

			var window = KnotTime(packTime);
			var count = Visit(window, north, east, reach, out var list);
			double centre = 0.0, bow = 0.0, stern = 0.0, starboard = 0.0, port = 0.0;
			for (var i = 0; i < count; i++)
			{
				var v = _cull ? _candidates[list + i] : i;
				if (!Ready(v, window) || (_cull && Outside(v, north, east, reach)) || !Polyline(v, packTime, window, out var points))
				{
					continue;
				}

				if (Clear(v, points, north, east, reach))
				{
					continue;
				}

				centre += At(v, points, north, east);
				bow += At(v, points, bowNorth, bowEast);
				stern += At(v, points, sternNorth, sternEast);
				starboard += At(v, points, starboardNorth, starboardEast);
				port += At(v, points, portNorth, portEast);
			}

			excitation = new WaveExcitation((centre + bow + stern + starboard + port) / 5.0,
				halfLength > 0 ? (bow - stern) / (2.0 * halfLength) : 0.0,
				halfBeam > 0 ? (starboard - port) / (2.0 * halfBeam) : 0.0);
		}

		/// <summary>
		/// Writes the vessel's track at simulation time <paramref name="time"/>, as the field uses it, into
		/// <paramref name="destination"/> (at least <see cref="TrackPoints"/> long): the present position, then the knots newest
		/// first. Returns the number of points: 0 when the vessel makes no wake or is absent now, fewer than
		/// <see cref="TrackPoints"/> when its track starts within the last minute. Uses no cache: for drawing, alongside physics.
		/// </summary>
		public int Track(int vessel, double time, Span<WakePoint> destination)
		{
			if (destination.Length < TrackPoints)
			{
				throw new ArgumentException("A track needs " + TrackPoints + " points.", nameof(destination));
			}

			var packTime = time + EpochOffset;
			if (!MakesWake(vessel) || !Finite(packTime) || !_replay.TrySample(vessel, packTime, out var head))
			{
				return 0;
			}

			var window = KnotTime(packTime);
			destination[0] = new WakePoint(head.North, head.East, 0.0, head.SpeedOverGround, 0.0, 0.0);
			var count = 1;
			var chord = 0.0;
			var arc = 0.0;
			double lastNorth = 0.0, lastEast = 0.0;
			for (var j = 0; j < KnotCount; j++)
			{
				var knotTime = window - j * KnotSeconds;
				if (!_replay.TrySample(vessel, knotTime, out var knot))
				{
					break;
				}

				if (j == 0)
				{
					chord = Distance(head.North, head.East, knot.North, knot.East);
				}
				else
				{
					arc += Distance(lastNorth, lastEast, knot.North, knot.East);
				}

				lastNorth = knot.North;
				lastEast = knot.East;
				var previous = destination[count - 1];
				var along = chord + arc;
				destination[count++] = new WakePoint(knot.North, knot.East, packTime - knotTime, knot.SpeedOverGround, along,
					previous.Path + KelvinWake.Path(previous.Speed, knot.SpeedOverGround, along - previous.Along, 1.0));
			}

			return count;
		}

		/// <summary>
		/// The vessels to look at for a query at (<paramref name="north"/>, <paramref name="east"/>) with stencil reach
		/// <paramref name="reach"/> in knot window <paramref name="window"/>, from <see cref="_candidates"/> at
		/// <paramref name="list"/>: when culling, those whose coarse box meets the point's grid cell widened by the margin (the
		/// stencil lies inside it), in vessel order, else all of them. Every vessel left out has a zero wake at the query's
		/// points, so the sum keeps its bits.
		/// </summary>
		private int Visit(double window, double north, double east, double reach, out int list)
		{
			list = 0;
			if (!_cull)
			{
				LastVesselsVisited = _wakes.Length;
				return _wakes.Length;
			}

			if (window != _coarseWindow)
			{
				for (var v = 0; v < _wakes.Length; v++)
				{
					if (_wakes[v])
					{
						Coarse(v, window);
					}
				}

				_coarseWindow = window;
			}

			int slot;
			double south, west, size, margin;
			if (reach <= CellMargin)
			{
				var cellNorth = (long)Math.Floor(north / CellSize);
				var cellEast = (long)Math.Floor(east / CellSize);
				slot = -1;
				var oldest = 0;
				for (var c = 0; c < CellCache; c++)
				{
					if (_cellWindow[c] == window && _cellNorth[c] == cellNorth && _cellEast[c] == cellEast)
					{
						slot = c;
						break;
					}

					if (_cellUsed[c] < _cellUsed[oldest])
					{
						oldest = c;
					}
				}

				_cellUsed[slot >= 0 ? slot : oldest] = ++_cellStamp;
				if (slot >= 0)
				{
					list = slot * _wakes.Length;
					LastVesselsVisited = _cellCount[slot];
					return _cellCount[slot];
				}

				slot = oldest;
				_cellNorth[slot] = cellNorth;
				_cellEast[slot] = cellEast;
				south = cellNorth * CellSize;
				west = cellEast * CellSize;
				size = CellSize;
				margin = CellMargin;
			}
			else
			{
				slot = CellCache;
				south = north;
				west = east;
				size = 0.0;
				margin = reach;
			}

			list = slot * _wakes.Length;
			var minNorth = south - margin;
			var maxNorth = south + size + margin;
			var minEast = west - margin;
			var maxEast = west + size + margin;
			var count = 0;
			for (var v = 0; v < _wakes.Length; v++)
			{
				if (_wakes[v] && _coarseMinNorth[v] <= maxNorth && _coarseMaxNorth[v] >= minNorth &&
					_coarseMinEast[v] <= maxEast && _coarseMaxEast[v] >= minEast)
				{
					_candidates[list + count++] = v;
				}
			}

			_cellWindow[slot] = window;
			_cellCount[slot] = count;
			LastVesselsVisited = count;
			return count;
		}

		/// <summary>
		/// Vessel <paramref name="v"/>'s coarse box for knot window <paramref name="window"/>, from its reports alone. Its wake
		/// there comes from positions at pack times from the oldest knot (window − 60 s) to the latest query time (window + 4 s).
		/// The vessel is present only between two reports of a segment or at a lone report's time, and within an interval it is
		/// never farther than its speed bound times the time from either end; so every such position lies in the box of the
		/// reports of the intervals meeting that span, each grown by the nearer end's reach. The wake reaches no farther from them
		/// than the wedge of a track that long (speed bound × 64 s) plus its edge and the seam width (see <see cref="Bound"/>).
		/// </summary>
		private void Coarse(int v, double window)
		{
			var r = _replay.Pack.Reports;
			var vessel = _replay.Pack.Vessels[v];
			var first = vessel.FirstReport;
			var end = first + vessel.Reports;
			var from = window - (KnotCount - 1) * KnotSeconds;
			var to = window + KnotSeconds;
			var speed = _speedBound[v];
			double minNorth = double.PositiveInfinity, maxNorth = double.NegativeInfinity;
			double minEast = double.PositiveInfinity, maxEast = double.NegativeInfinity;

			// The last report at or before the span's start (or the first report).
			var low = first;
			var high = end - 1;
			while (low < high)
			{
				var middle = (low + high + 1) >> 1;
				if (r.T[middle] <= from)
				{
					low = middle;
				}
				else
				{
					high = middle - 1;
				}
			}

			for (var i = low; i < end && r.T[i] <= to; i++)
			{
				if (i + 1 < end && r.SegmentIndex[i + 1] == r.SegmentIndex[i] && r.T[i + 1] >= from)
				{
					// Between reports i and i + 1, over the part of the interval in the span: within the reach of each report since
					// or until it, and inside the ellipse whose foci are the two reports (the distances to them sum to at most the
					// speed bound times the interval).
					var start = Math.Max(from, r.T[i]);
					var stop = Math.Min(to, r.T[i + 1]);
					var after = speed * Math.Max(0.0, stop - r.T[i]);
					var before = speed * Math.Max(0.0, r.T[i + 1] - start);
					var lowNorth = Math.Max(r.N[i] - after, r.N[i + 1] - before);
					var highNorth = Math.Min(r.N[i] + after, r.N[i + 1] + before);
					var lowEast = Math.Max(r.E[i] - after, r.E[i + 1] - before);
					var highEast = Math.Min(r.E[i] + after, r.E[i + 1] + before);
					Ellipse(r.N[i], r.E[i], r.N[i + 1], r.E[i + 1], 0.5 * speed * (r.T[i + 1] - r.T[i]), out var halfNorth, out var halfEast);
					var midNorth = 0.5 * (r.N[i] + r.N[i + 1]);
					var midEast = 0.5 * (r.E[i] + r.E[i + 1]);
					minNorth = Math.Min(minNorth, Math.Max(lowNorth, midNorth - halfNorth));
					maxNorth = Math.Max(maxNorth, Math.Min(highNorth, midNorth + halfNorth));
					minEast = Math.Min(minEast, Math.Max(lowEast, midEast - halfEast));
					maxEast = Math.Max(maxEast, Math.Min(highEast, midEast + halfEast));
				}
				else if (r.T[i] >= from)
				{
					minNorth = Math.Min(minNorth, r.N[i]);
					maxNorth = Math.Max(maxNorth, r.N[i]);
					minEast = Math.Min(minEast, r.E[i]);
					maxEast = Math.Max(maxEast, r.E[i]);
				}
			}

			var margin = (speed * (KnotCount * KnotSeconds) + SeamWidth) * KelvinWake.TanOuter + KelvinWake.EdgeMinimum + 2 * SeamWidth + ReachSlack;
			_coarseMinNorth[v] = minNorth - margin;
			_coarseMaxNorth[v] = maxNorth + margin;
			_coarseMinEast[v] = minEast - margin;
			_coarseMaxEast[v] = maxEast + margin;
		}

		/// <summary>
		/// The half extents, north and east, of the box around the ellipse with foci (<paramref name="n0"/>,
		/// <paramref name="e0"/>) and (<paramref name="n1"/>, <paramref name="e1"/>) and semi-major axis
		/// <paramref name="semiMajor"/>: the points whose distances to the two foci sum to at most twice it. Slack covers
		/// rounding; a semi-major axis shorter than half the focal distance (never, with the speed bound's margins) gives the
		/// box of the circle around the foci.
		/// </summary>
		private static void Ellipse(double n0, double e0, double n1, double e1, double semiMajor, out double halfNorth, out double halfEast)
		{
			var dn = n1 - n0;
			var de = e1 - e0;
			var focal = Math.Sqrt(dn * dn + de * de);
			var a = Math.Max(semiMajor, 0.5 * focal) + ReachSlack;
			var c = 0.5 * focal;
			var b2 = a * a - c * c;
			var un2 = focal > 0 ? dn / focal * (dn / focal) : 1.0;
			var ue2 = focal > 0 ? de / focal * (de / focal) : 1.0;
			halfNorth = Math.Sqrt(a * a * un2 + b2 * (1.0 - un2));
			halfEast = Math.Sqrt(a * a * ue2 + b2 * (1.0 - ue2));
		}

		/// <summary>
		/// Brings vessel <paramref name="v"/>'s knots to <paramref name="window"/> if they are not there; false when it has none
		/// (it makes no wake, or is absent at the newest knot). When the window has moved on by one knot since the vessel was last
		/// needed, as it does at every 4 s of a run, the knots shift by one and only the newest is sampled; the chord sums are
		/// redone in the same order as a full fill, so both ways give the same bits.
		/// </summary>
		private bool Ready(int v, double window)
		{
			if (!_wakes[v])
			{
				return false;
			}

			if (_knotWindow[v] == window)
			{
				return _knots[v] > 0;
			}

			var shift = window == _knotWindow[v] + KnotSeconds;
			_knotWindow[v] = window;
			var first = v * KnotCount;
			var n = 0;
			if (shift)
			{
				if (_replay.TrySample(v, window, out var knot))
				{
					var kept = Math.Min(_knots[v], KnotCount - 1);
					if (kept > 0)
					{
						Array.Copy(_knotNorth, first, _knotNorth, first + 1, kept);
						Array.Copy(_knotEast, first, _knotEast, first + 1, kept);
						Array.Copy(_knotSpeed, first, _knotSpeed, first + 1, kept);
						Array.Copy(_knotStep, first, _knotStep, first + 1, kept);
						_knotStep[first + 1] = Distance(knot.North, knot.East, _knotNorth[first + 1], _knotEast[first + 1]);
					}

					_knotNorth[first] = knot.North;
					_knotEast[first] = knot.East;
					_knotSpeed[first] = knot.SpeedOverGround;
					_knotStep[first] = 0.0;
					n = kept + 1;
				}
			}
			else
			{
				for (var j = 0; j < KnotCount; j++)
				{
					if (!_replay.TrySample(v, window - j * KnotSeconds, out var knot))
					{
						break;
					}

					var i = first + j;
					_knotStep[i] = j > 0 ? Distance(_knotNorth[i - 1], _knotEast[i - 1], knot.North, knot.East) : 0.0;
					_knotNorth[i] = knot.North;
					_knotEast[i] = knot.East;
					_knotSpeed[i] = knot.SpeedOverGround;
					n++;
				}
			}

			_knots[v] = n;
			if (n > 0)
			{
				Bound(v, first, n);
			}

			return n > 0;
		}

		/// <summary>
		/// The chord sums from the newest knot, and the box outside which vessel <paramref name="v"/>'s wake is zero for the whole
		/// window: now is within one window of the newest knot, so the vessel is within speed × window of it, and the track's
		/// length astern (which bounds the wedge's width) within that plus the knots' own chords.
		/// </summary>
		private void Bound(int v, int first, int n)
		{
			var arc = 0.0;
			double minNorth = double.PositiveInfinity, maxNorth = double.NegativeInfinity;
			double minEast = double.PositiveInfinity, maxEast = double.NegativeInfinity;
			for (var i = first; i < first + n; i++)
			{
				arc += _knotStep[i];
				_knotAlong[i] = arc;
				minNorth = Math.Min(minNorth, _knotNorth[i]);
				maxNorth = Math.Max(maxNorth, _knotNorth[i]);
				minEast = Math.Min(minEast, _knotEast[i]);
				maxEast = Math.Max(maxEast, _knotEast[i]);
			}

			var reach = _speedBound[v] * KnotSeconds;
			// A segment's wake may come from its line up to SeamWidth past the track's oldest knot.
			var margin = reach + (reach + arc + SeamWidth) * KelvinWake.TanOuter + KelvinWake.EdgeMinimum + 2 * SeamWidth + ReachSlack;
			_minNorth[v] = minNorth - margin;
			_maxNorth[v] = maxNorth + margin;
			_minEast[v] = minEast - margin;
			_maxEast[v] = maxEast + margin;
		}

		private bool Outside(int v, double north, double east, double reach) =>
			north < _minNorth[v] - reach || north > _maxNorth[v] + reach || east < _minEast[v] - reach || east > _maxEast[v] + reach;

		/// <summary>
		/// Vessel <paramref name="v"/>'s polyline at <paramref name="packTime"/> (its knots ready for <paramref name="window"/>),
		/// built once per pack time: the same knots and head give the same bits however often it is rebuilt. False when it has no
		/// segment.
		/// </summary>
		private bool Polyline(int v, double packTime, double window, out int points)
		{
			if (_polylineTime[v] == packTime)
			{
				points = _polylinePoints[v];
				return points > 0;
			}

			_polylineTime[v] = packTime;
			_polylinePoints[v] = points = 0;
			if (!_replay.TrySample(v, packTime, out var head))
			{
				return false;
			}

			var first = v * KnotCount;
			var b = v * TrackPoints;
			_north[b] = head.North;
			_east[b] = head.East;
			_age[b] = 0.0;
			_speed[b] = head.SpeedOverGround;
			_along[b] = 0.0;
			_path[b] = 0.0;
			var chord = Distance(head.North, head.East, _knotNorth[first], _knotEast[first]);
			var n = _knots[v];
			for (var j = 0; j < n; j++)
			{
				var i = first + j;
				_north[b + j + 1] = _knotNorth[i];
				_east[b + j + 1] = _knotEast[i];
				_age[b + j + 1] = packTime - (window - j * KnotSeconds);
				_speed[b + j + 1] = _knotSpeed[i];
				_along[b + j + 1] = chord + _knotAlong[i];
				_path[b + j + 1] = _path[b + j] + KelvinWake.Path(_speed[b + j], _speed[b + j + 1], _along[b + j + 1] - _along[b + j], 1.0);
			}

			_polylinePoints[v] = points = n + 1;
			return true;
		}

		/// <summary>
		/// Vessel <paramref name="v"/>'s wake at a point, from the polyline in hand. Each segment near the point (up to
		/// <see cref="SeamWidth"/> farther than the nearest) whose line's foot lies on it (or up to <see cref="SeamWidth"/> past
		/// its ends) gives the wake from that foot, its line extended; they are averaged with weights falling smoothly with both
		/// distances. Collinear segments give the same foot, so a straight track's wake is exact; across a knot's bisector on the
		/// inside of a turn the wake blends instead of jumping. Where no segment has full weight (past the track's ends, outside
		/// a turn's knots, where the nearest point is a knot) the nearest point's wake makes up the rest of the weight.
		/// </summary>
		private double At(int v, int points, double north, double east)
		{
			var segments = points - 1;
			var b = v * TrackPoints;
			var nearest2 = double.PositiveInfinity;
			var nearest = 0;
			for (var j = 0; j < segments; j++)
			{
				var dn = _north[b + j + 1] - _north[b + j];
				var de = _east[b + j + 1] - _east[b + j];
				var rn = north - _north[b + j];
				var re = east - _east[b + j];
				var length2 = dn * dn + de * de;
				var length = _along[b + j + 1] - _along[b + j];
				if (!(length >= StillSegment))
				{
					_segmentDistance2[j] = double.PositiveInfinity;
					_segmentPast[j] = double.PositiveInfinity;
					continue;
				}

				var s = length2 > 0 ? (rn * dn + re * de) / length2 : 0.0;
				var clamped = s < 0.0 ? 0.0 : s > 1.0 ? 1.0 : s;
				var qn = rn - clamped * dn;
				var qe = re - clamped * de;
				var d2 = qn * qn + qe * qe;
				_segmentFoot[j] = s;
				_segmentPast[j] = (s < 0.0 ? -s : s > 1.0 ? s - 1.0 : 0.0) * length;
				_segmentDistance2[j] = d2;
				if (d2 < nearest2)
				{
					nearest2 = d2;
					nearest = j;
				}
			}

			if (nearest2 >= Clearance2(b, points))
			{
				return 0.0;
			}

			var reach = Math.Sqrt(nearest2) + SeamWidth;
			var reach2 = reach * reach;
			var sum = 0.0;
			var weights = 0.0;
			var most = 0.0;
			for (var j = 0; j < segments; j++)
			{
				if (!(_segmentDistance2[j] < reach2) || !(_segmentPast[j] < SeamWidth))
				{
					continue;
				}

				var near = Fade((Math.Sqrt(_segmentDistance2[j]) - Math.Sqrt(nearest2)) / SeamWidth);
				var weight = near * Fade(_segmentPast[j] / SeamWidth);
				if (!(weight > 0.0))
				{
					continue;
				}

				weights += weight;
				most = Math.Max(most, weight);
				sum += weight * Wake(v, j, _segmentFoot[j], north, east);
			}

			var rest = 1.0 - most;
			if (rest > 0.0)
			{
				var s = _segmentFoot[nearest];
				weights += rest;
				sum += rest * Wake(v, nearest, s < 0.0 ? 0.0 : s > 1.0 ? 1.0 : s, north, east);
			}

			return sum / weights;
		}

		/// <summary>
		/// The squared distance from the track (polyline at <paramref name="b"/>) at and beyond which its wake is exactly zero.
		/// A segment shares in the wake at a point only through its line's foot within <see cref="SeamWidth"/> of its ends,
		/// where the distance astern is at most the track's length plus the seam width, and the point is off that line by more
		/// than sqrt(nearest² − seam²); the nearest point's own wake is off by the nearest distance. The Kelvin pattern
		/// (<see cref="KelvinWake.Elevation"/>) is zero beyond its outer edge, tan(half angle + edge width) times the distance
		/// astern, or <see cref="KelvinWake.EdgeMinimum"/> beyond the inner edge where that is wider. Slack covers rounding.
		/// </summary>
		private double Clearance2(int b, int points)
		{
			var outer = (_along[b + points - 1] + SeamWidth) * KelvinWake.TanOuter + KelvinWake.EdgeMinimum + ReachSlack;
			return outer * outer + SeamWidth * SeamWidth;
		}

		/// <summary>
		/// True when vessel <paramref name="v"/>'s wake is zero everywhere within <paramref name="reach"/> of the point: its
		/// track is farther from the point than the clearance (<see cref="Clearance2"/>) plus the reach. One pass over the
		/// segments for all of a stencil's points.
		/// </summary>
		private bool Clear(int v, int points, double north, double east, double reach)
		{
			var b = v * TrackPoints;
			var nearest2 = double.PositiveInfinity;
			for (var j = b; j < b + points - 1; j++)
			{
				var dn = _north[j + 1] - _north[j];
				var de = _east[j + 1] - _east[j];
				var rn = north - _north[j];
				var re = east - _east[j];
				var length2 = dn * dn + de * de;
				var s = length2 > 0 ? (rn * dn + re * de) / length2 : 0.0;
				var clamped = s < 0.0 ? 0.0 : s > 1.0 ? 1.0 : s;
				var qn = rn - clamped * dn;
				var qe = re - clamped * de;
				nearest2 = Math.Min(nearest2, qn * qn + qe * qe);
			}

			var beyond = Math.Sqrt(nearest2) - reach;
			return beyond > 0 && beyond * beyond >= Clearance2(b, points);
		}

		/// <summary>The wake from the point a fraction <paramref name="s"/> along segment <paramref name="j"/>'s line (0 to 1 on the segment).</summary>
		private double Wake(int v, int j, double s, double north, double east)
		{
			var b = v * TrackPoints;
			var age = _age[b + j] + s * (_age[b + j + 1] - _age[b + j]);
			if (!(age < AgeLimit))
			{
				return 0.0;
			}

			var fn = _north[b + j] + s * (_north[b + j + 1] - _north[b + j]);
			var fe = _east[b + j] + s * (_east[b + j + 1] - _east[b + j]);
			var offset = Math.Sqrt((north - fn) * (north - fn) + (east - fe) * (east - fe));
			var length = _along[b + j + 1] - _along[b + j];
			return KelvinWake.Elevation(_along[b + j] + s * length, offset, age,
				_speed[b + j] + s * (_speed[b + j + 1] - _speed[b + j]), _length[v], _size[v],
				_path[b + j] + KelvinWake.Path(_speed[b + j], _speed[b + j + 1], length, s));
		}

		/// <summary>1 at 0, 0 from 1 on, smooth between.</summary>
		private static double Fade(double u) => u <= 0.0 ? 1.0 : u >= 1.0 ? 0.0 : 1.0 - u * u * (3.0 - 2.0 * u);

		/// <summary>
		/// A bound on the vessel's speed over the ground anywhere in the replay, m/s: per interval the most of both ends' AIS
		/// speeds, the chord's speed and the middle control leg of the Hermite curve's derivative (whose Bézier hull holds it).
		/// </summary>
		private static double SpeedBound(TrafficReports r, TrafficVessel vessel)
		{
			var bound = 0.0;
			var end = vessel.FirstReport + vessel.Reports;
			for (var i = vessel.FirstReport; i < end; i++)
			{
				var valid0 = Velocity(r, i, out var vn0, out var ve0);
				bound = Math.Max(bound, Math.Sqrt(vn0 * vn0 + ve0 * ve0));
				if (i + 1 >= end || r.SegmentIndex[i + 1] != r.SegmentIndex[i])
				{
					continue;
				}

				var dt = r.T[i + 1] - r.T[i];
				if (!(dt > 0))
				{
					continue;
				}

				var cn = (r.N[i + 1] - r.N[i]) / dt;
				var ce = (r.E[i + 1] - r.E[i]) / dt;
				bound = Math.Max(bound, Math.Sqrt(cn * cn + ce * ce));
				if (valid0 & Velocity(r, i + 1, out var vn1, out var ve1))
				{
					var mn = 3.0 * cn - vn0 - vn1;
					var me = 3.0 * ce - ve0 - ve1;
					bound = Math.Max(bound, Math.Sqrt(mn * mn + me * me));
				}
			}

			return bound * SpeedMargin + SpeedSlack;
		}

		private static bool Velocity(TrafficReports r, int i, out double north, out double east)
		{
			double sog = r.Sog[i];
			double cog = r.Cog[i];
			if (double.IsNaN(sog) || double.IsNaN(cog))
			{
				north = 0.0;
				east = 0.0;
				return false;
			}

			north = sog * Math.Cos(cog);
			east = sog * Math.Sin(cog);
			return true;
		}

		private static double Distance(double n0, double e0, double n1, double e1)
		{
			var dn = n1 - n0;
			var de = e1 - e0;
			return Math.Sqrt(dn * dn + de * de);
		}

		private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
	}
}
