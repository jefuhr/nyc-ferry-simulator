using System;
using System.Collections;
using CesiumForUnity;
using FerrySim.Core.Contracts.Geodesy;
using FerrySim.Core.Env;
using FerrySim.Core.World;
using FerrySim.Sim;
using FerrySim.World;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;

namespace FerrySim.HarborWater.Tests
{
	/// <summary>Exercises the real mesh component across tide updates and a floating-origin shift.</summary>
	public class HarborWaterPatchPlayModeTests
	{
		internal static HarborWaterService Synthetic()
		{
			var grid = new HarborGeoidLattice(0, 0, 250, 3, 3, new double[] { -32, -31.9, -31.8, -31.9, -31.8, -31.7, -31.8, -31.7, -31.6 }, new byte[] { 1, 1, 1, 1 });
			var times = new double[]
			{
				-3600,
				0,
				3600,
				90000
			};
			var origin = LocalTangentPlane.World.ToGeodetic(0, 0);
			var remote = LocalTangentPlane.World.ToGeodetic(500, 500);
			var gauges = new[]
			{
				new WaterLevelStation("a", "a", origin.LatitudeDegrees, origin.LongitudeDegrees, 0, 0, "synthetic", "", new ScalarSeries(times, new double[] { -1, 0, 1, 0 }), new bool[4]),
				new WaterLevelStation("b", "b", remote.LatitudeDegrees, remote.LongitudeDegrees, 500, 500, "synthetic", "", new ScalarSeries(times, new double[] { 1, 2, 3, 2 }), new bool[4]),
			};
			var depth = new DepthSet("harbor", "NAVD88", 20, new[] { new DepthGrid("synthetic", 0, 0, 500, 2, 2, new float[] { -10, -10, -10, -10 }) }, Array.Empty<DepthSource>(), "");
			var currents = new[]
			{
				new CurrentStation("c", "c", "harmonic-prediction", origin.LatitudeDegrees, origin.LongitudeDegrees, 0, 0, null, "synthetic", "", new VectorSeries(times, new double[4], new double[4]))
			};
			var epoch = new DateTimeOffset(2025, 7, 14, 4, 0, 0, TimeSpan.Zero);
			var pack = new EnvironmentPack("harbor", "2025-07-14", epoch, -3600, 90000, depth, currents, gauges, Array.Empty<WindStation>(), Array.Empty<string>(), "");
			return new HarborWaterService(new HarborDatum(grid), RunEnvironment.ForPack(pack, epoch));
		}

		[UnityTest]
		public IEnumerator Patches_ShareEdgeNodes_AndStayAnchoredThroughTideAndOriginShift()
		{
			var service = Synthetic();
			var root = new GameObject("water-playmode");
			var geo = root.AddComponent<CesiumGeoreference>();
			var origin = LocalTangentPlane.World.ToGeodetic(200, 200);
			geo.SetOriginLongitudeLatitudeHeight(origin.LongitudeDegrees, origin.LatitudeDegrees, -32);
			HarborWaterPatch Make(int firstEast)
			{
				var child = new GameObject("water-patch");
				child.transform.SetParent(root.transform, false);
				var patch = child.AddComponent<HarborWaterPatch>();
				patch.Configure(service, 0, firstEast, 2, 2, null);
				return patch;
			}

			var a = Make(0);
			var b = Make(2);
			try
			{
				yield return null;
				Assert.That(a.NodeCount, Is.EqualTo(9), "a 2x2 cell patch uses nine shared vertices");
				Assert.That(a.Mesh.triangles.Length, Is.EqualTo(24));
				Assert.That(root.GetComponentsInChildren<Collider>(), Is.Empty, "water never supplies physics depth or contacts");
				foreach (var time in new[]
				{
					0.0,
					3600.0
				}

				)
				{
					a.UpdateWater(time);
					b.UpdateWater(time);
					foreach (var shift in new[]
					{
						0,
						120
					}

					)
					{
						var shifted = LocalTangentPlane.World.ToGeodetic(200 + shift, 200);
						geo.SetOriginLongitudeLatitudeHeight(shifted.LongitudeDegrees, shifted.LatitudeDegrees, -32);
						var av = a.Mesh.vertices;
						var bv = b.Mesh.vertices;
						var shared = 0;
						foreach (var p in av)
						{
							var ecef = a.Frame.ToEcef(p);
							var actual = geo.TransformUnityPositionToEarthCenteredEarthFixed((double3)(float3)a.transform.TransformPoint(p));
							Assert.That(math.distance(actual, ecef), Is.LessThan(.001));
							foreach (var q in bv)
							{
								var other = b.Frame.ToEcef(q);
								if (math.distance(ecef, other) < .001)
								{
									var actualOther = geo.TransformUnityPositionToEarthCenteredEarthFixed((double3)(float3)b.transform.TransformPoint(q));
									Assert.That(math.distance(actual, actualOther), Is.LessThan(.001));
									shared++;
								}
							}
						}

						Assert.That(shared, Is.EqualTo(3), "both patches use the same three common edge coordinates");
					}
				}
			}
			finally
			{
				UnityEngine.Object.Destroy(root);
			}

			yield return null;
		}

		[UnityTest]
		public IEnumerator OriginShift_LeavesHeldWaterInPlace_WithoutAnUpload()
		{
			// The tide schedule holds a patch's vertices between refreshes; a floating-origin shift moves only the anchored
			// transform, so the held water must land on the same earth points on the next frame with no upload at all.
			var service = Synthetic();
			var root = new GameObject("water-playmode-origin-shift");
			var geo = root.AddComponent<CesiumGeoreference>();
			var origin = LocalTangentPlane.World.ToGeodetic(200, 200);
			geo.SetOriginLongitudeLatitudeHeight(origin.LongitudeDegrees, origin.LatitudeDegrees, -32);
			try
			{
				var child = new GameObject("water-patch");
				child.transform.SetParent(root.transform, false);
				var patch = child.AddComponent<HarborWaterPatch>();
				patch.Configure(service, 0, 0, 2, 2, null);
				patch.UpdateWater(100);
				patch.UpdateWater(100.5);
				var uploads = patch.Uploads;
				var held = new Vector3[patch.NodeCount];
				for (var i = 0; i < held.Length; i++) held[i] = patch.Vertices[i];
				foreach (var shift in new[] { 120.0, -300.0, 0.0 })
				{
					var shifted = LocalTangentPlane.World.ToGeodetic(200 + shift, 200 - shift);
					geo.SetOriginLongitudeLatitudeHeight(shifted.LongitudeDegrees, shifted.LatitudeDegrees, -32 + shift / 100);
					yield return null;
					patch.UpdateWater(100.5);
					for (var i = 0; i < patch.NodeCount; i++)
					{
						Assert.That(patch.Vertices[i], Is.EqualTo(held[i]));
						var actual = geo.TransformUnityPositionToEarthCenteredEarthFixed((double3)(float3)child.transform.TransformPoint(patch.Vertices[i]));
						Assert.That(math.distance(actual, patch.Frame.ToEcef(patch.Vertices[i])), Is.LessThan(.001), "shift " + shift);
						var llh = CesiumWgs84Ellipsoid.EarthCenteredEarthFixedToLongitudeLatitudeHeight(actual);
						var ne = LocalTangentPlane.World.ToLocal(new GeodeticPosition(llh.y, llh.x));
						var north = Math.Round(ne.North / HarborWaterPatch.Spacing) * HarborWaterPatch.Spacing;
						var east = Math.Round(ne.East / HarborWaterPatch.Spacing) * HarborWaterPatch.Spacing;
						Assert.That(llh.z, Is.EqualTo(service.EllipsoidalHeight(north, east, 100.5)).Within(HarborWaterPatch.TideErrorBound + .001), "shift " + shift);
					}
				}

				Assert.That(patch.Uploads, Is.EqualTo(uploads), "an origin shift needs no vertex upload");
			}
			finally
			{
				UnityEngine.Object.Destroy(root);
			}

			yield return null;
		}

		[UnityTest]
		public IEnumerator PatchTideSwitch_HoldsTheBakedHeights_OnlyWhenTheBenchmarkAsks()
		{
			// Diagnostic only: with patch-tide off the patches skip their per-frame vertex update, so its cost can be measured.
			var service = Synthetic();
			var root = new GameObject("water-playmode-diagnostics");
			var geo = root.AddComponent<CesiumGeoreference>();
			var origin = LocalTangentPlane.World.ToGeodetic(200, 200);
			geo.SetOriginLongitudeLatitudeHeight(origin.LongitudeDegrees, origin.LatitudeDegrees, -32);
			try
			{
				var child = new GameObject("water-patch");
				child.transform.SetParent(root.transform, false);
				var patch = child.AddComponent<HarborWaterPatch>();
				patch.Configure(service, 0, 0, 2, 2, null);
				var configured = patch.Mesh.vertices;
				patch.UpdateWater(3600);
				var tide = patch.Mesh.vertices;
				Assert.That(Vector3.Distance(tide[0], configured[0]), Is.GreaterThan(0.1f), "the tide moves the water by default");

				WaterDiagnostics.Off = WaterDiagnostics.Pieces.PatchTide;
				patch.UpdateWater(0);
				Assert.That(patch.Mesh.vertices, Is.EqualTo(tide), "held while switched off");
				WaterDiagnostics.Off = WaterDiagnostics.Pieces.None;
				patch.UpdateWater(0);
				Assert.That(Vector3.Distance(patch.Mesh.vertices[0], configured[0]), Is.LessThan(1e-4f));
			}
			finally
			{
				WaterDiagnostics.Off = WaterDiagnostics.Pieces.None;
				UnityEngine.Object.Destroy(root);
			}

			yield return null;
		}
	}
}
