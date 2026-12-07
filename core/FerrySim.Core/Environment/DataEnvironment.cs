using System;
using FerrySim.Core.Contracts;

namespace FerrySim.Core.Env
{
	/// <summary>
	/// The water and air of one real day, from an <see cref="EnvironmentPack"/>. Simulation time t (seconds since the
	/// scenario start) reads the pack at t + (scenario start − pack epoch).
	/// <list type="bullet">
	/// <item>Depth: the water level minus the bed elevation, bilinear on the depth grids. The water level is each gauge's
	/// series at that time, blended by inverse distance squared or the pack's optional southern tide domain. Outside every grid, or where the bed is
	/// unknown, it is the depth set's outside depth, and the miss is counted.</item>
	/// <item>Current: from the <see cref="ICurrentField"/>, by default the provisional <see cref="StationBlendCurrentField"/>.</item>
	/// <item>Wind: uniform, the first wind station's mean wind at that time; synthetic gust timing requires explicit opt-in.</item>
	/// <item>Before or after the pack's coverage window, every value is held at the window's nearer edge, and the hold is counted.</item>
	/// </list>
	/// Every sample is deterministic and allocation-free. <see cref="Coverage"/> reports the misses and holds for the UI.
	/// Not thread-safe: the counters and the per-time caches belong to one simulation thread.
	/// </summary>
	public sealed class DataEnvironment : IEnvironment
	{
		private readonly DepthSet _depth;
		private readonly ICurrentField _currentField;
		private readonly VectorSeries _wind;
		internal bool HasNonzeroWind { get; }
		private readonly WindStation _windStation;
		private readonly double[] _gustTimes;
		private readonly GustOptions _gusts;
		private readonly ScalarSeries[] _gauges;
		private readonly double[] _gaugeNorth;
		private readonly double[] _gaugeEast;
		private readonly double[] _levels;
		private readonly double _offset;
		private readonly double _coverageStart;
		private readonly double _coverageEnd;
		private readonly WaterLevelBlend _blend;
		private readonly int _outerGauge, _innerGauge;
		private readonly int[] _northIndices;
		private readonly double[] _northGaugeNorth, _northGaugeEast, _northLevels;
		private readonly double _inletDn, _inletDe, _inletLengthSquared;
		private double _levelTime = double.NaN;
		private long _samples;
		private long _timeHolds;
		private long _depthSamples;
		private long _depthMisses;

		/// <summary>
		/// The pack's day with its own current field: the channel field when the pack has a current-field basis, the
		/// station blend otherwise.
		/// </summary>
		public DataEnvironment(EnvironmentPack pack, DateTimeOffset scenarioStartUtc)
			: this(pack, scenarioStartUtc, DefaultField(pack ?? throw new ArgumentNullException(nameof(pack))))
		{
		}

		/// <summary>The pack's day with a given current field, keeping the original API and mean-wind behavior.</summary>
		public DataEnvironment(EnvironmentPack pack, DateTimeOffset scenarioStartUtc, ICurrentField currentField)
			: this(pack, scenarioStartUtc, currentField, null)
		{
		}

		/// <summary>The pack's day with an explicit current field and optional synthetic gust settings.</summary>
		public DataEnvironment(EnvironmentPack pack, DateTimeOffset scenarioStartUtc, ICurrentField currentField, GustOptions gusts)
		{
			Pack = pack ?? throw new ArgumentNullException(nameof(pack));
			_currentField = currentField ?? throw new ArgumentNullException(nameof(currentField));
			_depth = pack.Depth;
			_windStation = pack.WindStations.Count > 0 ? pack.WindStations[0] : null;
			_wind = _windStation?.Velocity;
			if (_wind != null)
				for (var i = 0; i < _wind.Count; i++)
				{
					var value = _wind.Value(i);
					if (value.North != 0 || value.East != 0) { HasNonzeroWind = true; break; }
				}
			_gusts = gusts;
			if (gusts != null && gusts.Enabled && _wind != null)
			{
				_gustTimes = new double[_wind.Count];
				for (var i = 0; i < _gustTimes.Length; i++) _gustTimes[i] = _wind.Time(i);
			}
			var gauges = pack.WaterLevelStations;
			_gauges = new ScalarSeries[gauges.Count];
			_gaugeNorth = new double[gauges.Count];
			_gaugeEast = new double[gauges.Count];
			_levels = new double[gauges.Count];
			for (var i = 0; i < gauges.Count; i++)
			{
				_gauges[i] = gauges[i].Level;
				_gaugeNorth[i] = gauges[i].North;
				_gaugeEast[i] = gauges[i].East;
			}

			_blend = pack.WaterLevelBlend;
			if (_blend != null)
			{
				for (var i = 0; i < gauges.Count; i++)
				{
					if (gauges[i].Id == _blend.OuterGauge) _outerGauge = i;
					if (gauges[i].Id == _blend.InnerGauge) _innerGauge = i;
				}
				_northIndices = new int[_blend.NorthGauges.Count];
				_northGaugeNorth = new double[_northIndices.Length];
				_northGaugeEast = new double[_northIndices.Length];
				_northLevels = new double[_northIndices.Length];
				for (var n = 0; n < _northIndices.Length; n++)
				{
					for (var i = 0; i < gauges.Count; i++)
					{
						if (gauges[i].Id != _blend.NorthGauges[n]) continue;
						_northIndices[n] = i;
						_northGaugeNorth[n] = _gaugeNorth[i];
						_northGaugeEast[n] = _gaugeEast[i];
						break;
					}
				}
				_inletDn = _gaugeNorth[_innerGauge] - _blend.InletNorth;
				_inletDe = _gaugeEast[_innerGauge] - _blend.InletEast;
				_inletLengthSquared = _inletDn * _inletDn + _inletDe * _inletDe;
			}

			ScenarioStartUtc = scenarioStartUtc.ToUniversalTime();
			_offset = (ScenarioStartUtc.UtcTicks - pack.EpochUtc.UtcTicks) / (double)TimeSpan.TicksPerSecond;
			_coverageStart = pack.CoverageStart;
			_coverageEnd = pack.CoverageEnd;
		}

		public EnvironmentPack Pack { get; }

		/// <summary>The scenario's absolute start, UTC: simulation time zero.</summary>
		public DateTimeOffset ScenarioStartUtc { get; }

		public ICurrentField CurrentField => _currentField;

		/// <summary>Seconds from the pack's epoch to the scenario start: pack time = simulation time + this.</summary>
		public double EpochOffset => _offset;

		/// <summary>Pack time (seconds since the pack's epoch) of a simulation time, before any hold at the coverage edges.</summary>
		public double PackTime(double time) => time + _offset;

		/// <summary>What has been made up so far: depth misses, holds at the coverage edges, and the series' gaps.</summary>
		public EnvironmentCoverage Coverage => new EnvironmentCoverage(
			At(_coverageStart), At(_coverageEnd), _coverageStart - _offset, _coverageEnd - _offset, _depth.OutsideDepth,
			_depthSamples, _depthMisses, _samples, _timeHolds, _wind == null, Pack.Notes, Pack.HeldGaps);

		/// <summary>
		/// Zeroes the sample, miss and hold counts, and the channel field's count of samples outside its grids, for example
		/// before the run a report is about.
		/// </summary>
		public void ResetCounters()
		{
			_samples = 0;
			_timeHolds = 0;
			_depthSamples = 0;
			_depthMisses = 0;
			if (_currentField is ChannelCurrentField channel)
			{
				channel.ResetCounters();
			}
		}

		public HorizontalVector SampleCurrent(double north, double east, double time) => _currentField.Sample(north, east, HeldPackTime(time));

		public HorizontalVector SampleWind(double north, double east, double time) => WindAtPackTime(HeldPackTime(time));

		// Historical wind reads describe the sea state, not a physics sample. Use the
		// same coverage clamp and gust timing without mutating the run counters.
		internal HorizontalVector SampleWindUncounted(double time)
		{
			var packTime = time + _offset;
			if (!(packTime >= _coverageStart && packTime <= _coverageEnd))
				packTime = packTime > _coverageEnd ? _coverageEnd : _coverageStart;
			return WindAtPackTime(packTime);
		}

		private HorizontalVector WindAtPackTime(double packTime)
		{
			var mean = _wind == null ? HorizontalVector.Zero : _wind.Sample(packTime);
			if (_gustTimes == null) return mean;
			SeriesTime.Locate(_gustTimes, packTime, out var lower, out var upper, out var fraction);
			var a = _windStation.Gust(lower);
			// Missing endpoints remain unknown; never fill a missing gust with a measured neighbour.
			var ceiling = lower == upper || fraction == 0 ? a : a + fraction * (_windStation.Gust(upper) - a);
			return _gusts.Apply(mean, ceiling, packTime);
		}

		public double SampleDepth(double north, double east, double time)
		{
			var packTime = HeldPackTime(time);
			_depthSamples++;
			if (_depth.Sample(north, east, out var bed) != BedSample.Known)
			{
				_depthMisses++;
				return _depth.OutsideDepth;
			}

			return WaterLevelAt(north, east, packTime) - bed;
		}

		/// <summary>Water surface height above NAVD88 at a world position and simulation time, m.</summary>
		public double SampleWaterLevel(double north, double east, double time) => WaterLevelAt(north, east, HeldPackTime(time));

		/// <summary>
		/// Writes normalized, time-independent tide-gauge weights in pack station order, at the
		/// supplied offset. Does not sample the series or update coverage counters. A dot product
		/// with the gauge levels at the same held pack time gives the local tide (to rounding).
		/// The physics path retains its original unnormalized sum/divide and interpolation order;
		/// a normalized dot product need not be bit-identical except for one-hot weights (an external
		/// sum can still lose the sign of a zero level).
		/// </summary>
		/// <exception cref="ArgumentException">The weight storage is null or too short at the given offset.</exception>
		public void WaterLevelWeights(double north, double east, double[] weights, int offset)
		{
			if (weights == null || offset < 0 || offset > weights.Length - _gauges.Length)
				throw new ArgumentException("Gauge weight storage is too small.", nameof(weights));

			if (_blend == null)
			{
				WriteIdwWeights(north, east, _gaugeNorth, _gaugeEast, null, 1.0, weights, offset);
				return;
			}

			Array.Clear(weights, offset, _gauges.Length);
			TideMix(north, east, out var northern, out var inner);
			if (northern > 0)
				WriteIdwWeights(north, east, _northGaugeNorth, _northGaugeEast, _northIndices, northern, weights, offset);
			if (northern < 1)
			{
				weights[offset + _outerGauge] = (1.0 - northern) * (1.0 - inner);
				weights[offset + _innerGauge] = (1.0 - northern) * inner;
			}
		}

		// Normalization is intentionally only for the accessor: InverseDistanceSquared.Blend
		// sums raw weight*level then divides once, which the legacy physics hashes require.
		private static void WriteIdwWeights(double north, double east, double[] stationNorth, double[] stationEast,
			int[] indices, double fraction, double[] weights, int offset)
		{
			if (stationNorth.Length == 1)
			{
				weights[offset + (indices == null ? 0 : indices[0])] = fraction;
				return;
			}

			var total = 0.0;
			var at = -1;
			for (var i = 0; i < stationNorth.Length; i++)
			{
				var dn = north - stationNorth[i];
				var de = east - stationEast[i];
				var squared = dn * dn + de * de;
				if (squared <= InverseDistanceSquared.AtStation)
				{
					at = i;
					break;
				}
				var index = offset + (indices == null ? i : indices[i]);
				weights[index] = 1.0 / squared;
				total += weights[index];
			}

			for (var i = 0; i < stationNorth.Length; i++)
			{
				var index = offset + (indices == null ? i : indices[i]);
				var share = at >= 0 ? (i == at ? 1.0 : 0.0) : weights[index] / total;
				weights[index] = fraction * share;
			}
		}

		/// <summary>Bed elevation (NAVD88 m, positive up) at a world position, without counting a sample.</summary>
		public BedSample SampleBedElevation(double north, double east, out double bedElevation) => _depth.Sample(north, east, out bedElevation);

		private double WaterLevelAt(double north, double east, double packTime)
		{
			if (!(packTime == _levelTime))
			{
				for (var i = 0; i < _gauges.Length; i++)
				{
					_levels[i] = _gauges[i].Sample(packTime);
				}

				if (_blend != null)
					for (var n = 0; n < _northIndices.Length; n++)
						_northLevels[n] = _levels[_northIndices[n]];
				_levelTime = packTime;
			}

			if (_blend == null)
				return InverseDistanceSquared.Blend(north, east, _gaugeNorth, _gaugeEast, _levels);
			var domain = TideMix(north, east, out var transition, out var fraction);
			if (domain == TideDomain.North)
				return InverseDistanceSquared.Blend(north, east, _northGaugeNorth, _northGaugeEast, _northLevels);
			var southern = fraction <= 0 ? _levels[_outerGauge] : fraction >= 1 ? _levels[_innerGauge] :
				_levels[_outerGauge] + fraction * (_levels[_innerGauge] - _levels[_outerGauge]);
			if (domain == TideDomain.South) return southern;
			var legacy = InverseDistanceSquared.Blend(north, east, _northGaugeNorth, _northGaugeEast, _northLevels);
			return southern + transition * (legacy - southern);
		}

		private enum TideDomain { North, South, Transition }

		// Both the physics evaluation and normalized weights use precisely these domain
		// fractions. Keep the branch separately from the fraction: near a transition edge
		// smoothstep may round to 0 or 1, but the legacy physics still evaluates its lerp.
		private TideDomain TideMix(double north, double east, out double northern, out double inner)
		{
			var projected = north * _blend.AxisNorth + east * _blend.AxisEast;
			if (projected >= _blend.North)
			{
				northern = 1;
				inner = 0;
				return TideDomain.North;
			}
			var progress = ((north - _blend.InletNorth) * _inletDn + (east - _blend.InletEast) * _inletDe) / _inletLengthSquared;
			inner = SmoothStep(progress);
			if (projected <= _blend.South)
			{
				northern = 0;
				return TideDomain.South;
			}
			northern = SmoothStep((projected - _blend.South) / (_blend.North - _blend.South));
			return TideDomain.Transition;
		}

		private static double SmoothStep(double x)
		{
			if (x <= 0) return 0;
			if (x >= 1) return 1;
			return x * x * (3 - 2 * x);
		}

		private double HeldPackTime(double time)
		{
			_samples++;
			var packTime = time + _offset;
			if (packTime >= _coverageStart && packTime <= _coverageEnd)
			{
				return packTime;
			}

			_timeHolds++;
			return packTime > _coverageEnd ? _coverageEnd : _coverageStart;
		}

		private DateTimeOffset At(double packTime) => Pack.EpochUtc.AddTicks((long)Math.Round(packTime * TimeSpan.TicksPerSecond));

		private static ICurrentField DefaultField(EnvironmentPack pack) => pack.CurrentField != null
			? (ICurrentField)new ChannelCurrentField(pack.CurrentField, pack.CurrentStations)
			: new StationBlendCurrentField(pack.CurrentStations);
	}
}
