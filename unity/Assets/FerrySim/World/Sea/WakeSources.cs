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

		/// <summary>Pieces drawn per source: a rectangle around each segment of its track, then a square around each knot.</summary>
		public const int PiecesPerSource = 2 * (Points - 1);

		/// <summary>Pieces in the mesh.</summary>
		public const int MaxPieces = MaxSources * PiecesPerSource;

		// Margin around each piece beyond the wedge, the foam and the seam, m: covers the shader's single-precision rounding.
		private const double PieceSlack = 2.0;

		// Margin on a piece's segment window beyond the seam width, m: covers the shader's single-precision distances.
		private const double WindowSlack = 0.5;

		/// <summary>How far a segment's rectangle piece reaches past the segment's ends, m.</summary>
		public const double SegmentExtend = TrafficWakeField.SeamWidth + PieceSlack;

		/// <summary>
		/// The limit a segment window's bound is held to for a rectangle piece, m: the reach past the segment's ends, the seam
		/// width and a margin (see <see cref="Pieces(Vector3[], Vector2[], double, bool)"/>).
		/// </summary>
		public const double SegmentWindowLimit = SegmentExtend + TrafficWakeField.SeamWidth + WindowSlack;

		/// <summary>The window value marking a rectangle piece whose window the shader works out itself (x), with its half width in y.</summary>
		public const float ShaderWindow = -1f;

		// Margin on the age beyond which a piece draws nothing, s.
		private const double AgeSlack = 0.05;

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
		/// Writes four vertices per piece, <see cref="PiecesPerSource"/> pieces per slot (x east, y north, relative to the centre,
		/// m), whose union holds every point where the source's wake or foam is non-zero, so drawing only them draws the whole
		/// wake. A point's wake comes from segments whose line's foot lies within the seam width of their ends, at that foot, and
		/// from its nearest point on the track. Piece k (k &lt; <see cref="Points"/> − 1) is the rectangle around segment k,
		/// extended along it by the seam width at both ends and widened on each side by the widest the wedge, the stern foam and
		/// the cusp foam reach from any such foot (at the older end plus the seam width); it holds the feet's contributions and a
		/// nearest point inside the segment. Piece <see cref="Points"/> − 1 + k is the square around knot k + 1 as wide as its own
		/// wedge, for points whose nearest point is that knot (outside a turn, past the track's end). A piece whose ages are all
		/// at or past <see cref="KelvinWake.AgeLimit"/> draws nothing and, like unused pieces and slots, is a degenerate quad at
		/// the centre. Pieces overlap; the shader writes each texel once per source.
		/// <para>
		/// A piece wholly outside the target square (half side <paramref name="halfSize"/> m around the centre) is degenerate
		/// too. Each drawn piece's four <paramref name="windows"/> hold the first and last segment (x, y) its texels need: every
		/// segment that can be within the seam width of the nearest segment at some point of the piece. The nearest is no
		/// farther than the piece's own segment or knot. In a segment's rectangle that is at most the offset across plus the
		/// reach past the ends, and a segment is left out when its least distance less that, found on the rectangle's long
		/// edges, is beyond the seam width (see ScanSegment). Around a knot it is at most the piece's farthest corner from the
		/// knot, and a segment is left out when its gap from the piece, along the piece's two edge directions or from its
		/// centre, is beyond that plus the seam width. So the shader's loop over the window gives each texel the whole track's
		/// sum.
		/// </para>
		/// </summary>
		public void Pieces(Vector3[] vertices, Vector2[] windows, double halfSize) => Pieces(vertices, windows, halfSize, false);

		/// <summary>
		/// <see cref="Pieces(Vector3[], Vector2[], double)"/>; with <paramref name="shaderWindows"/>, each drawn rectangle piece's
		/// windows hold (<see cref="ShaderWindow"/>, its half width) instead, for the vertex shader to work the window out the
		/// same way (WakeRibbon.shader's WakeWindow), off the main thread.
		/// </summary>
		public void Pieces(Vector3[] vertices, Vector2[] windows, double halfSize, bool shaderWindows)
		{
			if (vertices == null || vertices.Length < MaxPieces * 4)
			{
				throw new ArgumentException("Pieces need " + MaxPieces * 4 + " vertices.", nameof(vertices));
			}

			if (windows == null || windows.Length < MaxPieces * 4)
			{
				throw new ArgumentException("Pieces need " + MaxPieces * 4 + " windows.", nameof(windows));
			}

			for (var slot = 0; slot < MaxSources; slot++)
			{
				var n = slot < Count ? _slotPoints[slot] : 0;
				var first = slot * Points;
				var beam = n >= 2 ? 0.5 * _slotBeam[slot] : 0.0;
				for (var k = 0; k < Points - 1; k++)
				{
					var segment = (slot * PiecesPerSource + k) * 4;
					var knot = (slot * PiecesPerSource + Points - 1 + k) * 4;
					if (k + 1 >= n)
					{
						Degenerate(vertices, segment);
						Degenerate(vertices, knot);
						continue;
					}

					var a = first + k;
					var b = a + 1;
					var an = _north[a] - CenterNorth;
					var ae = _east[a] - CenterEast;
					var bn = _north[b] - CenterNorth;
					var be = _east[b] - CenterEast;
					var dn = bn - an;
					var de = be - ae;
					var length = Math.Sqrt(dn * dn + de * de);
					var seam = TrafficWakeField.SeamWidth;

					// The youngest age any foot on the segment's line within the seam width of its ends can have.
					var youngest = length > 0 ? _age[a] - seam * Math.Abs(_age[b] - _age[a]) / length : _age[a];
					if (youngest >= KelvinWake.AgeLimit + AgeSlack)
					{
						Degenerate(vertices, segment);
					}
					else
					{
						var un = length > 0 ? dn / length : 1.0;
						var ue = length > 0 ? de / length : 0.0;
						var extend = seam + PieceSlack;
						var half = Reach(_along[b] + seam, beam);
						_half[k] = half;
						Corner(vertices, segment, an - un * extend, ae - ue * extend, -ue, un, half);
						Corner(vertices, segment + 1, an - un * extend, ae - ue * extend, ue, -un, half);
						Corner(vertices, segment + 2, bn + un * extend, be + ue * extend, ue, -un, half);
						Corner(vertices, segment + 3, bn + un * extend, be + ue * extend, -ue, un, half);
					}

					if (_age[b] >= KelvinWake.AgeLimit + AgeSlack)
					{
						Degenerate(vertices, knot);
					}
					else
					{
						Fan(vertices, knot, b, k + 2 < n, an, ae, bn, be, Reach(_along[b], beam));
					}
				}

				for (var i = 0; i < n; i++)
				{
					_relNorth[i] = _north[first + i] - CenterNorth;
					_relEast[i] = _east[first + i] - CenterEast;
				}

				for (var piece = 0; piece < PiecesPerSource; piece++)
				{
					var v = (slot * PiecesPerSource + piece) * 4;
					if (vertices[v].x == vertices[v + 2].x && vertices[v].y == vertices[v + 2].y &&
						vertices[v + 1].x == vertices[v + 3].x && vertices[v + 1].y == vertices[v + 3].y)
					{
						Window(windows, v, 0, 0);
					}
					else if (!Meets(vertices, v, halfSize))
					{
						Degenerate(vertices, v);
						Window(windows, v, 0, 0);
					}
					else
					{
						if (shaderWindows && piece < Points - 1)
						{
							Window(windows, v, ShaderWindow, (float)_half[piece]);
						}
						else
						{
							Window(vertices, windows, v, n, piece);
						}
					}
				}
			}
		}

		private static bool Meets(Vector3[] vertices, int v, double halfSize)
		{
			double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
			for (var k = 0; k < 4; k++)
			{
				minX = Math.Min(minX, vertices[v + k].x);
				maxX = Math.Max(maxX, vertices[v + k].x);
				minY = Math.Min(minY, vertices[v + k].y);
				maxY = Math.Max(maxY, vertices[v + k].y);
			}

			return maxX >= -halfSize && minX <= halfSize && maxY >= -halfSize && minY <= halfSize;
		}

		private static void Window(Vector2[] windows, int v, float x, float y) =>
			windows[v] = windows[v + 1] = windows[v + 2] = windows[v + 3] = new Vector2(x, y);

		// The segment window of drawn piece v of a track of n points (relative in _relNorth, _relEast; see Pieces). Scans in
		// from both ends: the window is the first and last segment that may be needed, and the piece's own segment or knot
		// always is.
		private void Window(Vector3[] vertices, Vector2[] windows, int v, int n, int piece)
		{
			int lo, hi;
			if (piece < Points - 1)
			{
				SegmentFrame(piece, _half[piece]);
				lo = ScanSegment(0, n - 2, 1);
				hi = ScanSegment(n - 2, lo, -1);
			}
			else
			{
				KnotFrame(vertices, v, piece - (Points - 1) + 1);
				lo = ScanKnot(0, n - 2, 1);
				hi = ScanKnot(n - 2, lo, -1);
			}

			Window(windows, v, lo, hi);
		}

		// The track's points relative to the centre, for the slot being windowed.
		private readonly double[] _relNorth = new double[Points];
		private readonly double[] _relEast = new double[Points];

		// The half width of each segment's rectangle piece, for the slot being windowed.
		private readonly double[] _half = new double[Points];

		// The frame of a rectangle piece around segment k: the segment's start and direction; the piece's extent along and
		// across it.
		private double _fn, _fe, _un, _ue, _s0, _s1, _h0, _h1;

		// The frame of a knot piece: its centre and radius, its two edge directions and extents, and its farthest from the knot.
		private double _cn, _ce, _radius, _xn, _xe, _yn, _ye, _x0, _x1, _y0, _y1, _farthest;

		// The rectangle piece around segment k (Pieces): from SegmentExtend before its start to as far past its end, and
		// half on either side; the shader's WakeWindow works from the same frame.
		private void SegmentFrame(int k, double half)
		{
			_fn = _relNorth[k];
			_fe = _relEast[k];
			var dn = _relNorth[k + 1] - _fn;
			var de = _relEast[k + 1] - _fe;
			var length = Math.Sqrt(dn * dn + de * de);
			_un = length > 0 ? dn / length : 1.0;
			_ue = length > 0 ? de / length : 0.0;
			_s0 = -SegmentExtend;
			_s1 = length + SegmentExtend;
			_h0 = -half;
			_h1 = half;
		}

		// From segment `from` toward `to` by `step`, the first segment that may be within the seam width of the nearest segment
		// somewhere in the rectangle piece of the last frame; `to` if none before it. At a point (s along, h across) of the piece
		// the nearest segment is no farther than the own one, |h| + SegmentExtend; segment j is at least sqrt(gs² + gh(h)²) away, with gs
		// the gap between its span along and the piece's, gh(h) between h and its span across. sqrt(gs² + gh(h)²) − |h| only
		// falls as |h| grows on either side, so its least over the piece is at the piece's two long edges.
		private int ScanSegment(int from, int to, int step)
		{
			const double limit = SegmentWindowLimit;
			for (var j = from; j != to; j += step)
			{
				double rn = _relNorth[j] - _fn, re = _relEast[j] - _fe, qn = _relNorth[j + 1] - _fn, qe = _relEast[j + 1] - _fe;
				var sa = rn * _un + re * _ue;
				var sb = qn * _un + qe * _ue;
				var gs = Math.Max(0.0, Gap(sa, sb, _s0, _s1));
				var ha = -rn * _ue + re * _un;
				var hb = -qn * _ue + qe * _un;
				double low = ha < hb ? ha : hb, high = ha < hb ? hb : ha;
				var g0 = Math.Max(0.0, Math.Max(low - _h0, _h0 - high));
				var g1 = Math.Max(0.0, Math.Max(low - _h1, _h1 - high));
				var least = Math.Min(Math.Sqrt(gs * gs + g0 * g0) + _h0, Math.Sqrt(gs * gs + g1 * g1) - _h1);
				if (least <= limit)
				{
					return j;
				}
			}

			return to;
		}

		private void KnotFrame(Vector3[] vertices, int v, int b)
		{
			var kn = _relNorth[b];
			var ke = _relEast[b];
			_cn = _ce = _farthest = 0;
			for (var i = 0; i < 4; i++)
			{
				_cn += 0.25 * vertices[v + i].y;
				_ce += 0.25 * vertices[v + i].x;
				var dn = vertices[v + i].y - kn;
				var de = vertices[v + i].x - ke;
				_farthest = Math.Max(_farthest, Math.Sqrt(dn * dn + de * de));
			}

			_radius = 0;
			for (var i = 0; i < 4; i++)
			{
				var dn = vertices[v + i].y - _cn;
				var de = vertices[v + i].x - _ce;
				_radius = Math.Max(_radius, Math.Sqrt(dn * dn + de * de));
			}

			Axis(vertices[v + 1].y - vertices[v].y, vertices[v + 1].x - vertices[v].x, 1.0, 0.0, out _xn, out _xe);
			Axis(vertices[v + 2].y - vertices[v + 1].y, vertices[v + 2].x - vertices[v + 1].x, -_xe, _xn, out _yn, out _ye);
			_x0 = _y0 = double.MaxValue;
			_x1 = _y1 = double.MinValue;
			for (var i = 0; i < 4; i++)
			{
				var x = vertices[v + i].y * _xn + vertices[v + i].x * _xe;
				var y = vertices[v + i].y * _yn + vertices[v + i].x * _ye;
				_x0 = Math.Min(_x0, x);
				_x1 = Math.Max(_x1, x);
				_y0 = Math.Min(_y0, y);
				_y1 = Math.Max(_y1, y);
			}
		}

		private static void Axis(double north, double east, double otherNorth, double otherEast, out double axisNorth, out double axisEast)
		{
			var length = Math.Sqrt(north * north + east * east);
			axisNorth = length > 0 ? north / length : otherNorth;
			axisEast = length > 0 ? east / length : otherEast;
		}

		// ScanSegment for a knot piece: the nearest segment is no farther than the knot, at most the piece's farthest corner from
		// it; segment j is at least its gap from the piece along either edge direction, or from the piece's centre less its radius.
		private int ScanKnot(int from, int to, int step)
		{
			var limit = _farthest + TrafficWakeField.SeamWidth + WindowSlack;
			for (var j = from; j != to; j += step)
			{
				double an = _relNorth[j], ae = _relEast[j], bn = _relNorth[j + 1], be = _relEast[j + 1];
				var gap = SegmentDistance(_cn, _ce, an, ae, bn, be) - _radius;
				gap = Math.Max(gap, Gap(an * _xn + ae * _xe, bn * _xn + be * _xe, _x0, _x1));
				gap = Math.Max(gap, Gap(an * _yn + ae * _ye, bn * _yn + be * _ye, _y0, _y1));
				if (gap <= limit)
				{
					return j;
				}
			}

			return to;
		}

		// The gap between the interval spanned by a and b and the interval lo..hi, or zero or less if they overlap.
		private static double Gap(double a, double b, double lo, double hi) => Math.Max(Math.Min(a, b) - hi, lo - Math.Max(a, b));

		private static double SegmentDistance(double north, double east, double an, double ae, double bn, double be)
		{
			var dn = bn - an;
			var de = be - ae;
			var length2 = dn * dn + de * de;
			var s = length2 > 0 ? ((north - an) * dn + (east - ae) * de) / length2 : 0.0;
			s = s < 0 ? 0 : s > 1 ? 1 : s;
			var qn = north - an - s * dn;
			var qe = east - ae - s * de;
			return Math.Sqrt(qn * qn + qe * qe);
		}

		/// <summary>
		/// The piece around knot <paramref name="b"/> (relative north and east <paramref name="bn"/>, <paramref name="be"/>;
		/// the previous point at <paramref name="an"/>, <paramref name="ae"/>) holding the points within
		/// <paramref name="half"/> of it whose nearest point on the track is the knot itself: beyond the end of the segment
		/// before it and before the start of the segment after it. Past the track's last point that is a half plane, covered by
		/// the rectangle reaching <paramref name="half"/> beyond the knot; at a knot between two segments it is the wedge outside
		/// the turn between the two segments' normals, covered by the quad of the knot, the two normals' ends at
		/// <paramref name="half"/>, and where the tangents there meet. A knot on a straight track has none; a turn of more than
		/// a right angle gets the square around the knot.
		/// </summary>
		private void Fan(Vector3[] vertices, int knot, int b, bool next, double an, double ae, double bn, double be, double half)
		{
			var u1n = bn - an;
			var u1e = be - ae;
			var l1 = Math.Sqrt(u1n * u1n + u1e * u1e);
			if (!(l1 > 0))
			{
				Square(vertices, knot, bn, be, half);
				return;
			}

			u1n /= l1;
			u1e /= l1;
			if (!next)
			{
				// Past the last point: the half plane beyond it.
				Corner(vertices, knot, bn, be, -u1e, u1n, half);
				Corner(vertices, knot + 1, bn, be, u1e, -u1n, half);
				Corner(vertices, knot + 2, bn + u1n * half, be + u1e * half, u1e, -u1n, half);
				Corner(vertices, knot + 3, bn + u1n * half, be + u1e * half, -u1e, u1n, half);
				return;
			}

			var cn = _north[b + 1] - CenterNorth;
			var ce = _east[b + 1] - CenterEast;
			var u2n = cn - bn;
			var u2e = ce - be;
			var l2 = Math.Sqrt(u2n * u2n + u2e * u2e);
			if (!(l2 > 0))
			{
				Square(vertices, knot, bn, be, half);
				return;
			}

			u2n /= l2;
			u2e /= l2;
			var cross = u1n * u2e - u1e * u2n;
			if (Math.Abs(cross) < 1e-9 && u1n * u2n + u1e * u2e > 0)
			{
				// Straight on: the segments' rectangles, reaching past the knot, hold every point.
				Degenerate(vertices, knot);
				return;
			}

			// The normals bounding the wedge: m1 across the first segment, away from the second; m2 across the second, toward
			// the first's direction.
			double m1n = -u1e, m1e = u1n;
			if (m1n * u2n + m1e * u2e > 0)
			{
				m1n = -m1n;
				m1e = -m1e;
			}

			double m2n = -u2e, m2e = u2n;
			if (m2n * u1n + m2e * u1e < 0)
			{
				m2n = -m2n;
				m2e = -m2e;
			}

			var cosine = m1n * m2n + m1e * m2e;
			if (!(cosine > 0.0))
			{
				Square(vertices, knot, bn, be, half);
				return;
			}

			// Slack on the wedge's sides covers the shader's rounding at the rays.
			var reach = half + PieceSlack;
			var tip = reach / (1.0 + cosine);
			vertices[knot] = Point(bn - (m1n + m2n) * PieceSlack, be - (m1e + m2e) * PieceSlack);
			vertices[knot + 1] = Point(bn + m1n * reach - m2n * PieceSlack, be + m1e * reach - m2e * PieceSlack);
			vertices[knot + 2] = Point(bn + (m1n + m2n) * tip, be + (m1e + m2e) * tip);
			vertices[knot + 3] = Point(bn + m2n * reach - m1n * PieceSlack, be + m2e * reach - m1e * PieceSlack);
		}

		private static Vector3 Point(double north, double east) => new Vector3((float)east, (float)north, 0f);

		private static void Square(Vector3[] vertices, int i, double north, double east, double half)
		{
			vertices[i] = Point(north - half, east - half);
			vertices[i + 1] = Point(north + half, east - half);
			vertices[i + 2] = Point(north + half, east + half);
			vertices[i + 3] = Point(north - half, east + half);
		}

		/// <summary>
		/// The farthest off the track's line the wake or foam reaches from a point <paramref name="along"/> m astern: the wedge to
		/// its outer edge and its narrowest edge (the cusp foam lies inside it), or the stern foam's half beam plus its spread.
		/// </summary>
		private static double Reach(double along, double halfBeam) =>
			Math.Max(along * KelvinWake.TanOuter + KelvinWake.EdgeMinimum, halfBeam + WakeShaderMirror.FoamSpread * along) + PieceSlack;

		private static void Corner(Vector3[] vertices, int i, double north, double east, double sideNorth, double sideEast, double half) =>
			vertices[i] = new Vector3((float)(east + sideEast * half), (float)(north + sideNorth * half), 0f);

		private static void Degenerate(Vector3[] vertices, int i) =>
			vertices[i] = vertices[i + 1] = vertices[i + 2] = vertices[i + 3] = Vector3.zero;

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
