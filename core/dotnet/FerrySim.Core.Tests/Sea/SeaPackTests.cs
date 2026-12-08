using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FerrySim.Core.Contracts;
using FerrySim.Core.Sea;
using FerrySim.Core.Serialization;
using FerrySim.Core.World;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace FerrySim.Core.Tests.Sea
{
	// Integrity before decoding, exact layout, no-data and mask consistency, and runtime linkage.
	public class SeaPackTests
	{
		private static readonly string[] Payloads = { "fetch.bin", "exposure.bin", "depth_cap.bin" };
		private const string Frame = "NED horizontal metres; north,east; heights NAVD88 unless explicitly stated";
		private static readonly string RuntimeDigest = new string('a', 64);
		private static readonly string DepthDigest = new string('b', 64);
		private string _folder;

		[SetUp]
		public void Setup()
		{
			_folder = Path.Combine(Path.GetTempPath(), "sea-pack-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_folder);
			WriteFixture();
		}

		[TearDown]
		public void Cleanup() => Directory.Delete(_folder, true);

		[Test]
		public void LoadsFieldWithExpectedSectorsAndNoData()
		{
			var pack = SeaPackJson.Load(_folder);
			Assert.That(pack.RuntimeDigest, Is.EqualTo(RuntimeDigest));
			Assert.That(pack.EnvironmentDepthDigest, Is.EqualTo(DepthDigest));
			Assert.That(pack.Digest, Is.EqualTo(File.ReadAllText(Path.Combine(_folder, "DIGEST")).Trim()));
			var field = pack.CreateField(Runtime());
			AssertNode(field, 0, 0, 6, 40000, (float)(4.0 / 25), 8);
			AssertNode(field, 0, 0, 0, 1000, 0, 8);
			// North-only exposure is not southeast exposure.
			AssertNode(field, 0, 250, 0, 40000, (float)(1.0 / 25), 4);
			AssertNode(field, 0, 250, 6, 2006, 0, 4);
			// Unknown depth retains valid fetch/exposure but cannot generate waves.
			AssertNode(field, 250, 0, 6, 40000, (float)(4.0 / 25), 0);
			AssertNode(field, 250, 250, 6, 0, 0, 0);
			AssertNode(field, 125, 125, 6, (40000 + 2006 + 40000) / 4.0, 2 * (float)(4.0 / 25) / 4.0, 3);
			var wind = new UniformEnvironment(HorizontalVector.Zero, HorizontalVector.FromSpeedFrom(10, 6 * Math.PI / 8), 50);
			var sea = new WindSea(wind, field);
			Assert.That(sea.Elevation(250, 0, 45), Is.Zero);
			Assert.That(sea.Elevation(250, 250, 45), Is.Zero);
			Assert.That(sea.Elevation(251, 251, 45), Is.Zero);
		}

		[TestCase("manifest.json")]
		[TestCase("DIGEST")]
		[TestCase("fetch.bin")]
		[TestCase("exposure.bin")]
		[TestCase("depth_cap.bin")]
		public void FlippedByteNamesTheDamagedFile(string name)
		{
			var path = Path.Combine(_folder, name);
			var bytes = File.ReadAllBytes(path);
			bytes[bytes.Length / 2] ^= 1;
			File.WriteAllBytes(path, bytes);
			var error = Assert.Throws<SeaPackException>(() => SeaPackJson.Load(_folder));
			Assert.That(error.Message, Does.Contain(name));
		}

		[TestCase("fetch.bin")]
		[TestCase("exposure.bin")]
		[TestCase("depth_cap.bin")]
		[TestCase("manifest.json")]
		[TestCase("DIGEST")]
		public void OversizedFileIsRejectedBeforeAllocatingItsContents(string name)
		{
			// Warm the normal reader and the exception path; the sparse file costs no large
			// write and the allocation delta detects reading it into a managed byte array.
			SeaPackJson.Load(_folder);
			using (var file = File.OpenWrite(Path.Combine(_folder, name))) file.SetLength(16 * 1024 * 1024);
			var before = GC.GetAllocatedBytesForCurrentThread();
			var error = Assert.Throws<SeaPackException>(() => SeaPackJson.Load(_folder));
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.That(error.Message, Does.Contain(name));
			Assert.That(allocated, Is.LessThan(2 * 1024 * 1024), $"allocated {allocated} bytes for a rejected file");
		}

		[Test]
		public void BadDigestLineWinsBeforeReadingOversizedPayload()
		{
			using (var file = File.OpenWrite(Path.Combine(_folder, "fetch.bin"))) file.SetLength(16 * 1024 * 1024);
			File.WriteAllText(Path.Combine(_folder, "DIGEST"), "invalid");
			var before = GC.GetAllocatedBytesForCurrentThread();
			var error = Assert.Throws<SeaPackException>(() => SeaPackJson.Load(_folder));
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.That(error.Message, Does.Contain("DIGEST"));
			Assert.That(allocated, Is.LessThan(2 * 1024 * 1024));
		}

		[TestCase("fetch.bin")]
		[TestCase("exposure.bin")]
		[TestCase("depth_cap.bin")]
		public void RehashedWrongLengthRefused(string name)
		{
			var path = Path.Combine(_folder, name);
			File.WriteAllBytes(path, File.ReadAllBytes(path).Concat(new byte[] { 0 }).ToArray());
			Rehash(Manifest());
			Reject(name);
		}

		[TestCase("format", "\"ferrysim-harbor-sea/2\"")]
		[TestCase("rows", "2.0")]
		[TestCase("origin_north_m", "1")]
		[TestCase("cell_m", "500")]
		[TestCase("runtime_digest", "\"wrong\"")]
		public void RehashedWrongManifestRefused(string name, string value)
		{
			var manifest = Manifest();
			manifest[name] = JToken.Parse(value);
			Rehash(manifest);
			Reject("manifest.json");
		}

		[TestCase("fetch.bin", 0, 65535)]
		[TestCase("fetch.bin", 0, 40001)]
		[TestCase("fetch.bin", 12, 39999)]
		[TestCase("exposure.bin", 4, 0)]
		[TestCase("exposure.bin", 22, 1)]
		public void RehashedInconsistentFetchOrMaskRefused(string name, int offset, int value)
		{
			var bytes = File.ReadAllBytes(Path.Combine(_folder, name));
			bytes[offset] = (byte)value;
			bytes[offset + 1] = (byte)(value >> 8);
			File.WriteAllBytes(Path.Combine(_folder, name), bytes);
			Rehash(Manifest());
			Reject(name == "fetch.bin" && value == 39999 ? "exposure.bin" : name);
		}

		[TestCase("depth_cap.bin", 0, -2f)]
		[TestCase("depth_cap.bin", 0, float.NaN)]
		[TestCase("depth_cap.bin", 12, 1f)]
		[TestCase("exposure.bin", 0, 0.2f)]
		[TestCase("exposure.bin", 0, float.PositiveInfinity)]
		public void RehashedBadFloatsRefused(string name, int offset, float value)
		{
			var bytes = File.ReadAllBytes(Path.Combine(_folder, name));
			BitConverter.GetBytes(value).CopyTo(bytes, offset);
			File.WriteAllBytes(Path.Combine(_folder, name), bytes);
			Rehash(Manifest());
			Reject(name);
		}

		[Test]
		public void InventoryMustBeExact()
		{
			File.WriteAllText(Path.Combine(_folder, "extra"), "extra");
			Reject("extra");
			File.Delete(Path.Combine(_folder, "extra"));
			File.Delete(Path.Combine(_folder, "fetch.bin"));
			Reject("fetch.bin");
		}

		[Test]
		public void RuntimeLinkageRequiredAndNoDataOutsideActiveNodes()
		{
			var pack = SeaPackJson.Load(_folder);
			Assert.Throws<ArgumentException>(() => pack.CreateField(Runtime(digest: DepthDigest)));
			Assert.Throws<ArgumentException>(() => pack.CreateField(Runtime(depthDigest: RuntimeDigest)));
			Assert.Throws<ArgumentException>(() => pack.CreateField(Runtime(north: 250)));
			Assert.That(() => SeaPackJson.Load(_folder, Runtime(north: 250)),
				Throws.TypeOf<SeaPackException>().With.Message.Contains("lattice mismatch"));
			Assert.That(() => SeaPackJson.Load(_folder, Runtime(digest: DepthDigest)),
				Throws.TypeOf<SeaPackException>().With.Message.Contains("digest"));
			Assert.Throws<ArgumentException>(() => pack.CreateField(Runtime(mask: new byte[] { 0 })));
		}

		[Test]
		public void InactiveCellWithFourActiveCornerNodesNeverInterpolates()
		{
			// The central cell is inactive, but every corner has incident active cells.
			WriteFixture(4, 4, allWet: true);
			var mask = Enumerable.Repeat((byte)1, 9).ToArray();
			mask[4] = 0;
			var field = SeaPackJson.Load(_folder).CreateField(Runtime(rows: 4, columns: 4, mask: mask));
			Assert.That(field.TrySample(375, 375, 6, out var absent), Is.False);
			Assert.That(absent.Depth, Is.Zero);
			Assert.That(field.TrySample(250, 375, 6, out var edge), Is.True);
			Assert.That(edge.Depth, Is.EqualTo(8));
			Assert.That(field.TrySample(375, 200, 6, out _), Is.True);
			var sea = new WindSea(UniformEnvironment.Calm, field);
			Assert.That(sea.Elevation(375, 375, 35), Is.Zero);
			sea.SampleHull(375, 375, 0, 26, 8, 35, out var hull);
			Assert.That(hull.Elevation, Is.Zero);
		}

		[Test]
		public void PythonBuilderFixtureLoads()
		{
			var path = Path.Combine(RepoPaths.Root, "core/dotnet/FerrySim.Core.Tests/Sea/PythonFixture");
			var pack = SeaPackJson.Load(path);
			var field = pack.CreateField(Runtime(digest: pack.RuntimeDigest, depthDigest: pack.EnvironmentDepthDigest,
				rows: 17, columns: 17));
			// Fixture: island 750 m south of the centre; all other rays reach ocean.
			AssertNode(field, 2000, 2000, 8, 750, 0, 6.5);
			AssertNode(field, 2000, 2000, 6, 40000, (float)(23.0 / 25), 6.5);
			AssertNode(field, 1000, 2000, 6, 0, 0, 0);
		}

		private void Reject(string file)
		{
			var error = Assert.Throws<SeaPackException>(() => SeaPackJson.Load(_folder));
			Assert.That(error.Message, Does.Contain(file));
		}

		private static void AssertNode(SeaField field, double north, double east, int sector, double fetch, double exposure, double depth)
		{
			Assert.That(field.TrySample(north, east, sector, out var sample), Is.True);
			Assert.That(sample.Fetch, Is.EqualTo(fetch));
			Assert.That(sample.Exposure, Is.EqualTo(exposure).Within(1e-8));
			Assert.That(sample.Depth, Is.EqualTo(depth).Within(1e-6));
		}

		private static HarborRuntimePack Runtime(string digest = null, string depthDigest = null, double north = 0,
			int rows = 2, int columns = 2, byte[] mask = null)
		{
			var manifest = HarborValue.FromFields(new Dictionary<string, HarborValue>
			{
				["coordinate_frame"] = HarborValue.FromText(Frame),
				["origin_latlon"] = HarborValue.FromItems(new[] { HarborValue.FromNumber(40.7), HarborValue.FromNumber(-74.015) })
			});
			return new HarborRuntimePack("harbor", digest ?? RuntimeDigest, depthDigest ?? DepthDigest,
				Array.Empty<HarborAid>(), Array.Empty<HarborBridge>(), Array.Empty<HarborStop>(), Array.Empty<HarborBarge>(),
				new HarborGeoidLattice(north, 0, 250, rows, columns, new double[rows * columns],
					mask ?? Enumerable.Repeat((byte)1, (rows - 1) * (columns - 1)).ToArray()),
				null, Array.Empty<HarborFootprint>(), manifest, "");
		}

		private void WriteFixture(int rows = 2, int columns = 2, bool allWet = false)
		{
			using (var fetch = new BinaryWriter(File.Create(Path.Combine(_folder, "fetch.bin"))))
			using (var exposure = new BinaryWriter(File.Create(Path.Combine(_folder, "exposure.bin"))))
			using (var depth = new BinaryWriter(File.Create(Path.Combine(_folder, "depth_cap.bin"))))
			{
				for (var node = 0; node < rows * columns; node++)
				{
					var unused = !allWet && node == 3;
					var bit = node == 1 && !allWet ? 0 : 6;
					for (var sector = 0; sector < 16; sector++)
						fetch.Write((ushort)(unused ? 65535 : sector == bit ? 40000 : (node + 1) * 1000 + sector));
					exposure.Write(unused ? -1f : bit == 6 ? (float)(4.0 / 25) : (float)(1.0 / 25));
					exposure.Write((ushort)(unused ? 0 : 1 << bit));
					depth.Write(unused || (!allWet && node == 2) ? -1f : !allWet && node == 1 ? 4f : 8f);
				}
			}
			Rehash(new JObject
			{
				["format"] = "ferrysim-harbor-sea/1", ["schema_version"] = 1, ["region"] = "harbor",
				["notice"] = "Estimated sea exposure; not for navigation", ["origin_latlon"] = new JArray(40.7, -74.015),
				["coordinate_frame"] = Frame, ["origin_north_m"] = 0, ["origin_east_m"] = 0,
				["cell_m"] = 250, ["rows"] = rows, ["cols"] = columns,
				["layout"] = "row-major south-to-north; columns west-to-east", ["sector_count"] = 16,
				["sector_order"] = "clockwise from north, 22.5 degree sector centres",
				["fetch_cap_m"] = 40000, ["continuation_m"] = 5000,
				["exposure_weights"] = new JArray(1,1,1,1,2,3,4,3,2,1,1,1,1,1,1,1),
				["fetch_type"] = "little-endian uint16 metres", ["fetch_nodata"] = 65535,
				["exposure_type"] = "little-endian float32 share followed by uint16 sector mask", ["exposure_nodata"] = -1,
				["depth_cap_type"] = "little-endian float32 metres", ["depth_cap_nodata"] = -1, ["depth_datum"] = "MLLW",
				["runtime_digest"] = RuntimeDigest, ["environment_depth_digest"] = DepthDigest, ["boundary_sha256"] = new string('c', 64),
				["sources"] = new JArray(new JObject { ["file"] = "index.json", ["sha256"] = new string('d', 64) })
			});
		}

		private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

		private JObject Manifest() => JObject.Parse(File.ReadAllText(Path.Combine(_folder, "manifest.json")));

		private void Rehash(JObject manifest)
		{
			var files = new JObject();
			foreach (var name in Payloads) files[name] = Hex(SHA256.HashData(File.ReadAllBytes(Path.Combine(_folder, name))));
			manifest["files"] = files;
			File.WriteAllText(Path.Combine(_folder, "manifest.json"), manifest.ToString(Formatting.None) + "\n", new UTF8Encoding(false));
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			foreach (var name in new[] { "manifest.json" }.Concat(Payloads))
			{
				hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
				hash.AppendData(File.ReadAllBytes(Path.Combine(_folder, name)));
				hash.AppendData(new byte[] { 0 });
			}
			File.WriteAllText(Path.Combine(_folder, "DIGEST"), Hex(hash.GetHashAndReset()) + "\n");
		}
	}
}
