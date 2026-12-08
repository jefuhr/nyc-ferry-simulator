using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FerrySim.Chartplotter;
using FerrySim.Core.Radar;
using Newtonsoft.Json.Linq;
using System.Threading;
using FerrySim.Core.Serialization;
using FerrySim.Core.World;
using FerrySim.Core.World.Chart;
using FerrySim.Sim;
using NUnit.Framework;

namespace FerrySim.Harbor.Tests.Integration
{
	/// <summary>
	/// Failure modes of the shared chart load: a start that blocks on the seconds the pack takes; a second scene loading
	/// a second copy; a corrupt pack throwing on the worker thread instead of reporting the file; a failure or a success
	/// published before its fields are.
	/// </summary>
	public class HarborChartLoadTests
	{
		[SetUp]
		public void Reset() => HarborChartLoad.ResetForTests();

		private static HarborChartPack FakePack(string digest)
		{
			var layers = new List<ChartFeatureLayer>();
			for (var i = 0; i < 8; i++)
			{
				layers.Add(new ChartFeatureLayer(new List<ChartFeature>(), new Dictionary<long, int[]>()));
			}

			return new HarborChartPack(digest, "runtime", layers, HarborValue.Null);
		}

		private static void WaitUntilSettled(HarborChartLoad load, double seconds = 10)
		{
			var watch = Stopwatch.StartNew();
			while (load.State == HarborChartLoadState.Loading)
			{
				Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(seconds), "the load did not settle");
				Thread.Sleep(5);
			}
		}

		[Test]
		public void BeginReturnsAtOnceAndASecondBeginSharesTheOneLoad()
		{
			using (var gate = new ManualResetEventSlim())
			{
				var calls = 0;
				var pack = FakePack("one");
				var load = HarborChartLoad.Begin("fake", () => { Interlocked.Increment(ref calls); gate.Wait(); return new HarborChartLoad.Result { Pack = pack }; });
				Assert.That(load.State, Is.EqualTo(HarborChartLoadState.Loading), "the caller never waits");
				Assert.That(load.Pack, Is.Null);
				Assert.That(double.IsNaN(load.TotalMilliseconds), Is.True);
				var again = HarborChartLoad.Begin("fake", () => throw new InvalidOperationException("a second load must never start"));
				Assert.That(again, Is.SameAs(load));
				Assert.That(HarborChartLoad.StartedCount, Is.EqualTo(1));
				Assert.That(HarborChartLoad.Find("fake"), Is.SameAs(load));
				gate.Set();
				WaitUntilSettled(load);
				Assert.That(load.IsReady, Is.True, load.Error);
				Assert.That(calls, Is.EqualTo(1), "exactly once per process");
				Assert.That(load.Pack, Is.SameAs(pack));
				Assert.That(again.Pack, Is.SameAs(pack), "no second copy");
				Assert.That(load.TotalMilliseconds, Is.GreaterThanOrEqualTo(0));
			}
		}

		[Test]
		public void AFailingLoadReportsItsErrorInsteadOfThrowing()
		{
			var load = HarborChartLoad.Begin("broken", () => throw new HarborChartPackException("/packs/chart/DIGEST", "aggregate digest mismatch."));
			WaitUntilSettled(load);
			Assert.That(load.IsFailed, Is.True);
			Assert.That(load.Error, Does.Contain("DIGEST").And.Contain("digest mismatch"));
			Assert.That(load.Pack, Is.Null);
			Assert.That(load.RadarScene, Is.Null);
			Assert.That(load.Tessellation, Is.Null);
		}

		[Test]
		public void AnEmptyResultIsAFailure()
		{
			var load = HarborChartLoad.Begin("empty", () => new HarborChartLoad.Result());
			WaitUntilSettled(load);
			Assert.That(load.IsFailed, Is.True);
			Assert.That(load.Error, Does.Contain("no pack"));
		}

		[Test, Category("HarborRealData")]
		public void ACorruptPackOnDiskFailsNamingTheFile()
		{
			var harbor = Path.Combine(SimPaths.RepoRoot, "data", "processed", "harbor");
			if (!Directory.Exists(Path.Combine(harbor, "runtime")) || !Directory.Exists(Path.Combine(harbor, "chart")))
			{
				Assert.Ignore("The harbor data is not copied.");
			}

			var runtime = HarborRuntimePackJson.Load(Path.Combine(harbor, "runtime"));
			var folder = Path.Combine(Path.GetTempPath(), "ferrysim-corrupt-chart-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(folder);
			try
			{
				foreach (var file in Directory.GetFiles(Path.Combine(harbor, "chart")))
				{
					var name = Path.GetFileName(file);
					if (name == "soundings.json")
					{
						File.WriteAllText(Path.Combine(folder, name), "[]");
					}
					else
					{
						File.Copy(file, Path.Combine(folder, name));
					}
				}

				var load = HarborChartLoad.Start(folder, runtime);
				WaitUntilSettled(load, 60);
				Assert.That(load.IsFailed, Is.True);
				Assert.That(load.Error, Does.Contain("DIGEST").Or.Contain("soundings.json"));
				Assert.That(load.Pack, Is.Null);
			}
			finally
			{
				Directory.Delete(folder, true);
			}
		}

		[Test, Category("HarborRealData")]
		public void TheRealPackLoadsOnceWithItsIndexAndTessellation()
		{
			var harbor = Path.Combine(SimPaths.RepoRoot, "data", "processed", "harbor");
			if (!Directory.Exists(Path.Combine(harbor, "runtime")) || !Directory.Exists(Path.Combine(harbor, "chart")))
			{
				Assert.Ignore("The harbor data is not copied.");
			}

			var runtime = HarborRuntimePackJson.Load(Path.Combine(harbor, "runtime"));
			var folder = Path.Combine(harbor, "chart");
			var first = HarborChartLoad.Start(folder, runtime);
			WaitUntilSettled(first, 120);
			Assert.That(first.IsReady, Is.True, first.Error);
			Assert.That(first.Pack.Digest, Is.EqualTo(File.ReadAllText(Path.Combine(folder, "DIGEST")).Trim()));
			Assert.That(first.Pack.RuntimeDigest, Is.EqualTo(runtime.Digest));
			Assert.That(first.RadarScene.FeatureCount, Is.GreaterThan(1000));
			Assert.That(first.Tessellation.VertexCount, Is.GreaterThan(1000));
			Assert.That(first.Tessellation.Stops.Count, Is.EqualTo(25));
			var before = GC.GetTotalMemory(true);
			var second = HarborChartLoad.Start(folder, runtime);
			var after = GC.GetTotalMemory(true);
			Assert.That(second, Is.SameAs(first), "a second scene shares the one load");
			Assert.That(second.Pack, Is.SameAs(first.Pack));
			Assert.That(HarborChartLoad.StartedCount, Is.EqualTo(1));
			Assert.That(after - before, Is.LessThan(1 << 20), "no second copy in memory");
			TestContext.WriteLine("chart load " + first.LoadMilliseconds.ToString("F0") + " ms, radar index " + first.IndexMilliseconds.ToString("F0") + " ms, tessellation " +
				first.TessellationMilliseconds.ToString("F0") + " ms, total " + first.TotalMilliseconds.ToString("F0") + " ms; managed " + first.ManagedBytesBefore + " -> " + first.ManagedBytesAfter + " bytes");
		}
	
		[Test]
		public void FixtureLoadReleasesRadarLayerAndKeepsPackedOutputIdentical()
		{
			var runtime = HarborRuntimePackJson.Load(Path.Combine(SimPaths.RepoRoot, "core/dotnet/FerrySim.Core.Tests/World/Fixtures"));
			// The old runtime fixture predates the coordinate_frame manifest property.
			var fields = new Dictionary<string, HarborValue>(runtime.Manifest.Fields)
			{
				["coordinate_frame"] = HarborValue.FromText("NED horizontal metres; north,east; heights NAVD88 unless explicitly stated")
			};
			runtime = new HarborRuntimePack(runtime.Region, runtime.Digest, runtime.EnvironmentDepthDigest, runtime.Aids,
				runtime.Bridges, runtime.Stops, runtime.Barges, runtime.Geoid, runtime.Coverage, runtime.Footprints,
				HarborValue.FromFields(fields), runtime.ContactsJson);
			var folder = Path.Combine(Path.GetTempPath(), "ferrysim-compact-chart-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(folder);
			try
			{
				WriteChartFixture(folder, runtime);
				CheckCompactedOutput(folder, runtime);

				// The optimised load must still verify radar bytes; no skipping the discarded layer.
				File.AppendAllText(Path.Combine(folder, "radar_obstructions.json"), " ");
				Assert.Throws<HarborChartPackException>(() => HarborChartLoad.Work(folder, runtime));
			}
			finally { Directory.Delete(folder, true); }
		}

		[Test, Explicit("Requires real chart/runtime data; run by exact test filter."), Category("HarborRealData")]
		public void RealLoadReleasesRadarLayerAndKeepsPackedOutputIdentical()
		{
			var harbor = Environment.GetEnvironmentVariable("FERRYSIM_M2_HARBOR") ??
				Path.Combine(SimPaths.RepoRoot, "data", "processed", "harbor");
			var runtime = HarborRuntimePackJson.Load(Path.Combine(harbor, "runtime"));
			CheckCompactedOutput(Path.Combine(harbor, "chart"), runtime);
		}

		private sealed class OutputSnapshot
		{
			public string Digest, RuntimeDigest, Radar, Tessellation;
			public int Features, Edges, CellReferences;
			public readonly int[] LayerCounts = new int[8];
		}

		// Do not keep a second resident full pack alive while exercising the real load.
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static OutputSnapshot FullOutput(string folder, HarborRuntimePack runtime)
		{
			var full = HarborChartPackJson.Load(folder, runtime);
			Assert.That(full[ChartLayer.RadarObstructions].Features.Count, Is.GreaterThan(0), "full reader remains unchanged");
			var radar = RadarScene.FromPacks(full, runtime);
			var chart = ChartTessellation.Build(full, runtime);
			var snapshot = new OutputSnapshot
			{
				Digest = full.Digest, RuntimeDigest = full.RuntimeDigest, Radar = RadarDigest(radar),
				Tessellation = TessellationDigest(chart), Features = radar.FeatureCount, Edges = radar.EdgeCount,
				CellReferences = radar.CellReferenceCount
			};
			foreach (ChartLayer layer in Enum.GetValues(typeof(ChartLayer)))
				snapshot.LayerCounts[(int)layer] = full[layer].Features.Count;
			return snapshot;
		}

		private static void CheckCompactedOutput(string folder, HarborRuntimePack runtime)
		{
			var expected = FullOutput(folder, runtime);
			var result = HarborChartLoad.Work(folder, runtime);
			Assert.That(result.Pack.Digest, Is.EqualTo(expected.Digest));
			Assert.That(result.Pack.RuntimeDigest, Is.EqualTo(expected.RuntimeDigest));
			Assert.That(result.RadarScene.FeatureCount, Is.EqualTo(expected.Features));
			Assert.That(result.RadarScene.EdgeCount, Is.EqualTo(expected.Edges));
			Assert.That(result.RadarScene.CellReferenceCount, Is.EqualTo(expected.CellReferences));
			Assert.That(RadarDigest(result.RadarScene), Is.EqualTo(expected.Radar));
			Assert.That(TessellationDigest(result.Tessellation), Is.EqualTo(expected.Tessellation));
			Assert.That(result.Tessellation.Chart, Is.SameAs(result.Pack), "no full chart retained by the tessellation");
			foreach (ChartLayer layer in Enum.GetValues(typeof(ChartLayer)))
				if (layer != ChartLayer.RadarObstructions)
					Assert.That(result.Pack[layer].Features.Count, Is.EqualTo(expected.LayerCounts[(int)layer]), layer.ToString());
			var exception = Assert.Throws<InvalidOperationException>(() => result.Pack[ChartLayer.RadarObstructions].CreateQueryBuffer(1));
			Assert.That(exception.Message, Does.Contain("RadarObstructions"));
			Assert.Throws<InvalidOperationException>(() => RadarScene.FromPacks(result.Pack, runtime));
			TestContext.WriteLine($"radar edges={result.RadarScene.EdgeCount}, cells={result.RadarScene.SpatialCellCount}, refs={result.RadarScene.CellReferenceCount}, digest={expected.Radar}; chart vertices={result.Tessellation.VertexCount}, triangles={result.Tessellation.TriangleCount}, digest={expected.Tessellation}");
		}

		// Hash the actual packed arrays (including private feature metadata and cell ranges), not just counts.
		private static string RadarDigest(RadarScene radar) => Digest(writer =>
		{
			foreach (var name in new[] { "Features", "Segments", "EdgeFeatures", "CellEdges", "Aids", "Cells" })
			{
				var field = typeof(RadarScene).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
				WritePacked(writer, field.GetValue(radar));
			}
		});

		// Every drawable set's public fields, including feature-to-item indices, labels and contour depths.
		private static string TessellationDigest(ChartTessellation tessellation) => Digest(writer =>
		{
			foreach (var set in new object[] { tessellation.Land, tessellation.DepthAreas, tessellation.Fairways,
				tessellation.Coastlines, tessellation.Contours, tessellation.ChannelLines, tessellation.FairwayOutlines,
				tessellation.HazardOutlines, tessellation.Bridges, tessellation.Barges, tessellation.Soundings,
				tessellation.Hazards, tessellation.Aids, tessellation.Stops })
				foreach (var field in set.GetType().GetFields().OrderBy(f => f.Name, StringComparer.Ordinal))
					WritePacked(writer, field.GetValue(set));
			WritePacked(writer, tessellation.ChartedContours);
		});

		private static string Digest(Action<BinaryWriter> write)
		{
			using (var hash = SHA256.Create())
			{
				using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
				using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
				{
					write(writer);
					writer.Flush();
					stream.FlushFinalBlock();
				}
				return BitConverter.ToString(hash.Hash).Replace("-", "");
			}
		}

		private static void WritePacked(BinaryWriter writer, object value)
		{
			writer.Write(value != null);
			if (value == null) return;
			switch (value)
			{
				case double d: writer.Write(BitConverter.DoubleToInt64Bits(d)); return;
				case int i: writer.Write(i); return;
				case long l: writer.Write(l); return;
				case bool b: writer.Write(b); return;
				case string s: writer.Write(s); return;
				case Enum e: writer.Write(Convert.ToInt32(e)); return;
				case IDictionary dictionary:
					writer.Write(dictionary.Count);
					foreach (long key in dictionary.Keys.Cast<long>().OrderBy(k => k))
					{
						writer.Write(key);
						WritePacked(writer, dictionary[key]);
					}
					return;
				case ICollection collection:
					writer.Write(collection.Count);
					foreach (var item in collection) WritePacked(writer, item);
					return;
				case RadarSegment segment:
					writer.Write(segment.N0); writer.Write(segment.E0); writer.Write(segment.N1); writer.Write(segment.E1); return;
			}
			// FeatureInfo, CellRange and RadarTarget are value types with scalar properties.
			if (!value.GetType().IsValueType) throw new InvalidOperationException("Unexpected packed type " + value.GetType());
			foreach (var property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
				.OrderBy(p => p.Name, StringComparer.Ordinal))
				WritePacked(writer, property.GetValue(value));
		}

		private static void WriteChartFixture(string folder, HarborRuntimePack runtime)
		{
			var names = new[] { "land", "depth_areas", "contours", "soundings", "hazards", "channels", "radar_obstructions", "references" };
			var files = new JObject(); var counts = new JObject();
			foreach (var name in names)
			{
				var rows = new JArray(); var attributes = new JArray(); var cells = new JObject();
				if (name == "land" || name == "radar_obstructions")
				{
					// Nonempty polygon occupies a single cell; the radar also has a height-bearing building.
					rows.Add(JArray.Parse(name == "land"
						? "[\"land-a\",\"a\",\"LNDARE\",0,[\"Polygon\",[[[10,10],[10,100],[100,100],[100,10],[10,10]]]],[]]"
						: "[\"radar-a\",\"a\",\"building\",0,[\"Polygon\",[[[10,10],[10,100],[100,100],[100,10],[10,10]]]],[]]"));
					attributes.Add(name == "land" ? new JObject() : new JObject { ["roof_navd88_m"] = 12.5 });
					cells["0,0"] = new JArray(0);
				}
				var fields = name == "references" ? new[] { "id", "runtime_layer", "runtime_id", "bounds_ne_m" }
					: new[] { "id", "source_id", "feature_class", "attribute_index", "geometry_ne_m", "cells" };
				var layer = new JObject
				{
					["format"] = "ferrysim-chart-layer/1", ["fields"] = new JArray(fields), ["features"] = rows,
					["attributes"] = attributes, ["grid"] = new JObject { ["cell_m"] = 250, ["cells"] = cells }
				};
				var file = name + ".json";
				var bytes = Encoding.UTF8.GetBytes(layer.ToString());
				File.WriteAllBytes(Path.Combine(folder, file), bytes);
				using (var hash = SHA256.Create()) files[file] = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
				counts[name] = rows.Count;
			}
			var manifest = new JObject
			{
				["format"] = "ferrysim-harbor-chart/1", ["schema_version"] = 1, ["grid_cell_m"] = 250,
				["depth_datum"] = "MLLW", ["runtime_digest"] = runtime.Digest,
				["origin_latlon"] = new JArray(runtime.Manifest["origin_latlon"].Items.Select(v => v.Number.Value)),
				["coordinate_frame"] = runtime.Manifest["coordinate_frame"].Text, ["files"] = files, ["counts"] = counts
			};
			File.WriteAllBytes(Path.Combine(folder, "manifest.json"), Encoding.UTF8.GetBytes(manifest.ToString()));
			using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
			{
				foreach (var file in new[] { "manifest.json" }.Concat(names.Select(n => n + ".json")))
				{
					hash.AppendData(Encoding.UTF8.GetBytes(file + "\0"));
					hash.AppendData(File.ReadAllBytes(Path.Combine(folder, file)));
					hash.AppendData(new byte[] { 0 });
				}
				File.WriteAllText(Path.Combine(folder, "DIGEST"), BitConverter.ToString(hash.GetHashAndReset()).Replace("-", "").ToLowerInvariant() + "\n");
			}
		}

		/// <summary>Review item 3: a second composition loads its own runtime pack; the first one, used by the shared load, must then be collectable.</summary>
		[Test, Category("HarborRealData")]
		public void ASecondCompositionDoesNotKeepTheFirstRuntimePackAlive()
		{
			var harbor = Path.Combine(SimPaths.RepoRoot, "data", "processed", "harbor");
			if (!Directory.Exists(Path.Combine(harbor, "runtime")) || !Directory.Exists(Path.Combine(harbor, "chart")))
			{
				Assert.Ignore("The harbor data is not copied.");
			}

			var folder = Path.Combine(harbor, "chart");
			var first = StartWithAFreshRuntime(harbor, folder, out var firstRuntime);
			WaitUntilSettled(first, 120);
			Assert.That(first.IsReady, Is.True, first.Error);
			// The second composition holds its own pack (as a scene's services do); the first is referenced by nothing but the cache's products.
			var secondPack = HarborRuntimePackJson.Load(Path.Combine(harbor, "runtime"));
			var second = HarborChartLoad.Start(folder, secondPack);
			Assert.That(second, Is.SameAs(first), "the same key shares the one load");
			for (var i = 0; i < 5 && firstRuntime.IsAlive; i++)
			{
				GC.Collect();
				GC.WaitForPendingFinalizers();
				GC.Collect();
			}

			Assert.That(firstRuntime.IsAlive, Is.False, "the obsolete runtime pack is collectable: the cached tessellation holds no runtime pack");
			// By design the shared products reference no runtime pack at all (the fix for review item 3); the digest is the only link they carry, so it is the only secondary check.
			Assert.That(second.Tessellation.RuntimeDigest, Is.EqualTo(secondPack.Digest), "the shared products carry the live composition's pack digest");
			GC.KeepAlive(secondPack);
			GC.KeepAlive(second);
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static HarborChartLoad StartWithAFreshRuntime(string harbor, string folder, out WeakReference runtime)
		{
			var pack = HarborRuntimePackJson.Load(Path.Combine(harbor, "runtime"));
			runtime = new WeakReference(pack);
			return HarborChartLoad.Start(folder, pack);
		}
}
}
