using System;

namespace FerrySim.World.Sea
{
	/// <summary>The wind's shading terms. Not yet implemented.</summary>
	public static class SeaWind
	{
		public const double PastDelayFirst = 0.6;
		public const double PastDelaySecond = 1.2;
		public const double VisibleFoam = 0.5;

		public static double WhitecapCoverage(double windSpeed) => throw new NotImplementedException();

		public static double DetailSlopeVariance(double windSpeed, double resolvedSlopeVariance) => throw new NotImplementedException();

		public static double ResolvedSlopeVariance(SeaComponentTable table) => throw new NotImplementedException();

		public static double FoamThreshold(double coverage, double deviation) => throw new NotImplementedException();

		public static double ModelCoverage(double threshold, double deviation) => throw new NotImplementedException();

		public static double FoamIntensity(double crest, double crestFirst, double crestSecond, double threshold, double deviation, double breakup, double streak) =>
			throw new NotImplementedException();

		public static double Sharpening(double deviation) => throw new NotImplementedException();
	}
}
