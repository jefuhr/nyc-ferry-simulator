using System;
using System.Collections.Generic;
using UnityEngine;

namespace FerrySim.HarborWater
{
	/// <summary>
	/// Benchmark-only diagnostics for the water: switches that take one piece of the sea out of the frame, so its cost can be
	/// measured by difference, and an optional all-frame recorder of the water's profiler markers
	/// (<see cref="WaterMarkerRecorder"/>). Nothing is off and nothing is recorded unless the player is started with
	/// <see cref="OffArgument"/> or <see cref="MarkersArgument"/>; the product never passes either.
	/// </summary>
	public static class WaterDiagnostics
	{
		/// <summary>Comma-separated pieces to switch off: clipmap, ship-patch, wake, roughness, patch-tide (or none).</summary>
		public const string OffArgument = "-ferrysim-water-off";

		/// <summary>Path of the JSON the all-frame marker recorder writes when the player quits.</summary>
		public const string MarkersArgument = "-ferrysim-water-markers";

		public static int WindRoughnessId => Shader.PropertyToID("_WindRoughness");

		[Flags]
		public enum Pieces
		{
			None = 0,

			/// <summary>The camera-centred sea clipmap: the 100 m patches then draw as with no sea.</summary>
			Clipmap = 1,

			/// <summary>The own-ship patch: the clipmap draws under the hull.</summary>
			ShipPatch = 2,

			/// <summary>The wake renderer: no wake sources, no wake target.</summary>
			Wake = 4,

			/// <summary>The wind's roughness and unresolved whitecaps in the water shader (<c>_WindRoughness</c> 0).</summary>
			Roughness = 8,

			/// <summary>The 100 m patches' per-frame tide update (the baked heights are held).</summary>
			PatchTide = 16,
		}

		private static readonly Dictionary<string, Pieces> Names = new Dictionary<string, Pieces>(StringComparer.Ordinal)
		{
			["none"] = Pieces.None,
			["clipmap"] = Pieces.Clipmap,
			["ship-patch"] = Pieces.ShipPatch,
			["wake"] = Pieces.Wake,
			["roughness"] = Pieces.Roughness,
			["patch-tide"] = Pieces.PatchTide,
		};

		/// <summary>The pieces switched off; <see cref="Pieces.None"/> unless the benchmark asked (tests may set it).</summary>
		public static Pieces Off { get; set; }

		public static bool IsOff(Pieces piece) => (Off & piece) != 0;

		/// <summary>The pieces <see cref="OffArgument"/> names; throws on an unknown piece or a missing value.</summary>
		public static Pieces ParseOff(IReadOnlyList<string> args)
		{
			var value = Value(args, OffArgument);
			if (value == null)
			{
				return Pieces.None;
			}

			var off = Pieces.None;
			foreach (var part in value.Split(','))
			{
				var name = part.Trim();
				if (!Names.TryGetValue(name, out var piece))
				{
					throw new ArgumentException(OffArgument + ": unknown piece '" + name + "'; use " + string.Join(", ", Names.Keys));
				}

				off |= piece;
			}

			return off;
		}

		/// <summary>The path <see cref="MarkersArgument"/> names, or null; throws on a missing value.</summary>
		public static string ParseMarkersPath(IReadOnlyList<string> args) => Value(args, MarkersArgument);

		/// <summary>Zeroes the wind roughness on <paramref name="water"/> when <see cref="Pieces.Roughness"/> is off.</summary>
		public static void Apply(Material water)
		{
			if (water != null && IsOff(Pieces.Roughness) && water.HasProperty(WindRoughnessId))
			{
				water.SetFloat(WindRoughnessId, 0f);
			}
		}

		private static string Value(IReadOnlyList<string> args, string name)
		{
			for (var i = 0; i < args.Count; i++)
			{
				if (args[i] != name)
				{
					continue;
				}

				if (i + 1 >= args.Count || args[i + 1].StartsWith("-", StringComparison.Ordinal))
				{
					throw new ArgumentException(name + " needs a value");
				}

				return args[i + 1];
			}

			return null;
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Initialize()
		{
			if (Application.isEditor)
			{
				return;
			}

			var args = Environment.GetCommandLineArgs();
			Off = ParseOff(args);
			if (Off != Pieces.None)
			{
				Debug.Log("FerrySim water diagnostics: switched off " + Off);
			}

			var markers = ParseMarkersPath(args);
			if (markers != null)
			{
				WaterMarkerRecorder.Start(markers);
			}
		}
	}

	/// <summary>All-frame totals of one profiler marker: per-frame time from the frame it was bound, call counts, a histogram.</summary>
	public sealed class MarkerTotals
	{
		/// <summary>Histogram bucket width, ms; the last bucket holds everything above.</summary>
		public const double BucketMilliseconds = 0.05;

		private const int Buckets = 1000;
		private readonly int[] _histogram = new int[Buckets];

		public MarkerTotals(string name)
		{
			Name = name;
		}

		public string Name { get; }

		public long Frames { get; private set; }

		public long Calls { get; private set; }

		public double TotalMilliseconds { get; private set; }

		public double MaxMilliseconds { get; private set; }

		public double MeanMilliseconds => Frames > 0 ? TotalMilliseconds / Frames : 0;

		/// <summary>Adds one frame: the marker's summed time in nanoseconds and its call count (0 for a frame it did not run).</summary>
		public void Add(long nanoseconds, long calls)
		{
			var ms = nanoseconds * 1e-6;
			Frames++;
			Calls += calls;
			TotalMilliseconds += ms;
			MaxMilliseconds = Math.Max(MaxMilliseconds, ms);
			_histogram[Math.Min(Buckets - 1, (int)(ms / BucketMilliseconds))]++;
		}

		public long FramesOver(double milliseconds)
		{
			long over = 0;
			for (var i = Buckets - 1; i >= 0 && i * BucketMilliseconds >= milliseconds; i--)
			{
				over += _histogram[i];
			}

			return over;
		}

		/// <summary>The upper edge of the histogram bucket holding quantile <paramref name="q"/>, ms.</summary>
		public double Quantile(double q)
		{
			var target = (long)Math.Ceiling(q * Frames);
			long seen = 0;
			for (var i = 0; i < Buckets; i++)
			{
				seen += _histogram[i];
				if (seen >= target && seen > 0)
				{
					return (i + 1) * BucketMilliseconds;
				}
			}

			return MaxMilliseconds;
		}
	}
}
