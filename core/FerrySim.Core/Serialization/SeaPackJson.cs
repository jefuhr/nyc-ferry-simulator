using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FerrySim.Core.Sea;
using FerrySim.Core.World;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FerrySim.Core.Serialization
{
	/// <summary>Names the missing, malformed or corrupt sea pack file.</summary>
	public sealed class SeaPackException : Exception
	{
		public SeaPackException(string file, string message, Exception inner = null)
			: base(file + ": " + message, inner) { File = file; }
		public string File { get; }
	}

	/// <summary>Raw-byte validating loader for ferrysim-harbor-sea/1.</summary>
	public static class SeaPackJson
	{
		private static readonly string[] Payloads = { "fetch.bin", "exposure.bin", "depth_cap.bin" };
		private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
		private static readonly int[] Weights = { 1, 1, 1, 1, 2, 3, 4, 3, 2, 1, 1, 1, 1, 1, 1, 1 };
		private const int MaxManifestBytes = 1024 * 1024; // current harbor manifest is about 22 KiB
		private static readonly int[] Strides = { 32, 6, 4 };
		private static readonly byte[] Nul = { 0 };
		private const int FetchCap = 40000;
		private const int FetchNoData = 65535;
		private const float FloatNoData = -1;

		/// <summary>
		/// Verifies inventory, per-file hashes and manifest-first aggregate hash before decoding
		/// any binary values. Bind the returned pack to its runtime with SeaPack.CreateField.
		/// </summary>
		public static SeaPack Load(string folder) => Load(folder, null);

		/// <summary>Also check the supplied runtime's identity and lattice before allocating payload arrays.</summary>
		public static SeaPack Load(string folder, HarborRuntimePack runtime)
		{
			if (string.IsNullOrEmpty(folder)) throw new ArgumentException("A sea pack folder is required.", nameof(folder));
			var manifestPath = Path.Combine(folder, "manifest.json");
			var digestPath = Path.Combine(folder, "DIGEST");
			try
			{
				var expected = new HashSet<string>(Payloads, StringComparer.Ordinal) { "manifest.json", "DIGEST" };
				foreach (var path in Directory.GetFileSystemEntries(folder))
				{
					if (!expected.Remove(Path.GetFileName(path))) throw Error(path, "unexpected sea file.");
					if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
						throw Error(path, "sea pack files must be ordinary files, not links or directories.");
				}
				foreach (var name in expected) throw Error(Path.Combine(folder, name), "missing sea file.");

				var digest = EnvironmentPackDigests.ParseDigestFile(ReadBounded(digestPath, 65));
				if (digest == null) throw Error(digestPath, "expected 64 lowercase hex characters and LF.");
				var manifestBytes = ReadBounded(manifestPath, MaxManifestBytes);

				// Only bounded manifest metadata is parsed before the raw integrity check:
				// the lattice determines exact lengths, and the recorded hashes identify
				// a damaged payload. No payload bytes are materialized or decoded yet.
				var manifest = Parse(manifestPath, manifestBytes);
				if (!(manifest["files"] is JObject files) || files.Count != Payloads.Length)
					throw Error(manifestPath, "file inventory mismatch.");
				var rows = Integer(manifest["rows"], manifestPath);
				var columns = Integer(manifest["cols"], manifestPath);
				var count = (long)rows * columns;
				if (rows < 2 || columns < 2 || count > int.MaxValue / 32)
					throw Error(manifestPath, "invalid sea lattice.");

				var streams = new FileStream[Payloads.Length];
				var recorded = new string[Payloads.Length];
				try
				{
					// Check every declared length before reading any payload, including
					// interrupted exports that retain a large binary from an older grid.
					for (var i = 0; i < streams.Length; i++)
					{
						var path = Path.Combine(folder, Payloads[i]);
						recorded[i] = Digest(files[Payloads[i]], manifestPath);
						streams[i] = File.OpenRead(path);
						if (streams[i].Length != count * Strides[i])
							throw Error(path, "length differs from lattice.");
					}
					using (var aggregate = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
					{
						AppendName(aggregate, "manifest.json");
						aggregate.AppendData(manifestBytes);
						aggregate.AppendData(Nul);
						var buffer = new byte[64 * 1024];
						for (var i = 0; i < streams.Length; i++)
						{
							AppendName(aggregate, Payloads[i]);
							using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
							var remaining = count * Strides[i];
							while (remaining > 0)
							{
								var length = streams[i].Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
								if (length == 0) throw Error(Path.Combine(folder, Payloads[i]), "unexpected end of file.");
								fileHash.AppendData(buffer, 0, length);
								aggregate.AppendData(buffer, 0, length);
								remaining -= length;
							}
							if (streams[i].ReadByte() != -1 || Hex(fileHash.GetHashAndReset()) != recorded[i])
								throw Error(Path.Combine(folder, Payloads[i]), "length or SHA-256 mismatch against manifest.json.");
							aggregate.AppendData(Nul);
						}
						if (Hex(aggregate.GetHashAndReset()) != digest)
							throw Error(digestPath, "manifest.json or DIGEST: aggregate digest mismatch.");
					}

					ValidateManifest(manifest, manifestPath);
					var runtimeDigest = Digest(manifest["runtime_digest"], manifestPath);
					var depthDigest = Digest(manifest["environment_depth_digest"], manifestPath);
					var north = Number(manifest["origin_north_m"], manifestPath);
					var east = Number(manifest["origin_east_m"], manifestPath);
					if (north % 250 != 0 || east % 250 != 0) throw Error(manifestPath, "invalid sea lattice.");
					if (runtime != null)
					{
						var lattice = runtime.Geoid;
						if (runtime.Digest != runtimeDigest || runtime.EnvironmentDepthDigest != depthDigest)
							throw Error(manifestPath, "Sea pack runtime or environment depth digest mismatch.");
						if (lattice == null || lattice.Rows != rows || lattice.Columns != columns ||
							lattice.OriginNorth != north || lattice.OriginEast != east || lattice.CellSize != 250)
							throw Error(manifestPath, "Sea pack runtime coordinate frame or lattice mismatch.");
					}
					var bytes = new byte[Payloads.Length][];
					for (var i = 0; i < streams.Length; i++)
					{
						var path = Path.Combine(folder, Payloads[i]);
						streams[i].Position = 0;
						bytes[i] = ReadExact(streams[i], count * Strides[i], path);
						// Confirm the bytes materialized are the bytes just integrity-checked.
						if (EnvironmentPackDigests.Sha256Hex(bytes[i]) != recorded[i])
							throw Error(path, "changed during verification.");
					}
					return Decode(folder, digest, runtimeDigest, depthDigest, north, east, rows, columns, bytes);
				}
				finally
				{
					foreach (var stream in streams) stream?.Dispose();
				}
			}
			catch (SeaPackException) { throw; }
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
				e is OverflowException || e is JsonException)
			{
				throw Error(folder, e.Message, e);
			}
		}

		private static SeaPack Decode(string folder, string digest, string runtimeDigest, string depthDigest,
			double north, double east, int rows, int columns, byte[][] bytes)
		{
			var count = rows * columns;
			var fetch = new double[count * SeaField.SectorCount];
			var exposure = new double[fetch.Length];
			var depth = new double[count];
			var hasData = new bool[count];
			var fetchPath = Path.Combine(folder, Payloads[0]);
			var exposurePath = Path.Combine(folder, Payloads[1]);
			var depthPath = Path.Combine(folder, Payloads[2]);
			for (var node = 0; node < count; node++)
			{
				var offset = node * SeaField.SectorCount;
				var unused = U16(bytes[0], 2 * offset) == FetchNoData;
				for (var s = 0; s < SeaField.SectorCount; s++)
				{
					var value = U16(bytes[0], 2 * (offset + s));
					if ((value == FetchNoData) != unused || (!unused && value > FetchCap))
						throw Error(fetchPath, $"invalid fetch or partial no-data at node {node}.");
					fetch[offset + s] = unused ? 0 : value;
				}
				hasData[node] = !unused;

				var share = F32(bytes[1], 6 * node);
				var mask = U16(bytes[1], 6 * node + 4);
				if (unused)
				{
					if (share != FloatNoData || mask != 0)
						throw Error(exposurePath, $"invalid no-data exposure at node {node}.");
				}
				else
				{
					var weight = 0;
					for (var s = 0; s < SeaField.SectorCount; s++)
					{
						if ((mask & (1 << s)) == 0) continue;
						weight += Weights[s];
						if (fetch[offset + s] != FetchCap)
							throw Error(exposurePath, $"ocean-exposed fetch must equal cap at node {node}, sector {s}.");
					}
					if (share != (float)(weight / 25.0))
						throw Error(exposurePath, $"exposure share disagrees with sector mask at node {node}.");
					// Preserve the node's weighted share only in exposed sectors. A north-only
					// opening cannot admit the model's fixed southeast swell.
					for (var s = 0; s < SeaField.SectorCount; s++)
						if ((mask & (1 << s)) != 0) exposure[offset + s] = share;
				}

				var cap = F32(bytes[2], 4 * node);
				if (float.IsNaN(cap) || float.IsInfinity(cap) || (unused && cap != FloatNoData) ||
					(cap < 0 && cap != FloatNoData))
					throw Error(depthPath, $"invalid depth at node {node}.");
				depth[node] = cap == FloatNoData ? 0 : cap;
			}
			return new SeaPack(digest, runtimeDigest, depthDigest, north, east, 250, rows, columns,
				fetch, exposure, depth, hasData);
		}

		private static void ValidateManifest(JObject manifest, string path)
		{
			ExpectText(manifest, "format", SeaPack.Format, path);
			ExpectInteger(manifest, "schema_version", 1, path);
			ExpectText(manifest, "region", "harbor", path);
			ExpectText(manifest, "notice", "Estimated sea exposure; not for navigation", path);
			ExpectText(manifest, "coordinate_frame", SeaPack.CoordinateFrame, path);
			ExpectText(manifest, "layout", "row-major south-to-north; columns west-to-east", path);
			ExpectInteger(manifest, "sector_count", SeaField.SectorCount, path);
			ExpectText(manifest, "sector_order", "clockwise from north, 22.5 degree sector centres", path);
			ExpectInteger(manifest, "fetch_cap_m", FetchCap, path);
			ExpectInteger(manifest, "continuation_m", 5000, path);
			ExpectText(manifest, "fetch_type", "little-endian uint16 metres", path);
			ExpectInteger(manifest, "fetch_nodata", FetchNoData, path);
			ExpectText(manifest, "exposure_type", "little-endian float32 share followed by uint16 sector mask", path);
			ExpectText(manifest, "depth_cap_type", "little-endian float32 metres", path);
			ExpectText(manifest, "depth_datum", "MLLW", path);
			if (Number(manifest["cell_m"], path) != 250 || Number(manifest["exposure_nodata"], path) != FloatNoData ||
				Number(manifest["depth_cap_nodata"], path) != FloatNoData)
				throw Error(path, "invalid cell spacing or no-data marker.");
			if (!(manifest["origin_latlon"] is JArray origin) || origin.Count != 2 ||
				Number(origin[0], path) != 40.7 || Number(origin[1], path) != -74.015)
				throw Error(path, "unsupported world origin.");
			if (!(manifest["exposure_weights"] is JArray weights) || weights.Count != Weights.Length)
				throw Error(path, "invalid exposure weights.");
			for (var i = 0; i < Weights.Length; i++)
				if (Integer(weights[i], path) != Weights[i]) throw Error(path, "invalid exposure weights.");
			Digest(manifest["boundary_sha256"], path);
			if (!(manifest["sources"] is JArray sources)) throw Error(path, "invalid source inventory.");
			string previous = null;
			foreach (var source in sources)
			{
				if (!(source is JObject item)) throw Error(path, "invalid source inventory.");
				var name = Text(item["file"], path);
				if (string.IsNullOrEmpty(name) || name.Contains("\\") || name.Contains(":") ||
					(previous != null && string.CompareOrdinal(previous, name) >= 0))
					throw Error(path, "invalid or unordered source inventory.");
				foreach (var part in name.Split('/'))
					if (part.Length == 0 || part == "." || part == "..")
						throw Error(path, "source paths must be harbor-relative.");
				Digest(item["sha256"], path);
				previous = name;
			}
		}

		private static JObject Parse(string path, byte[] bytes)
		{
			try
			{
				using var text = new StringReader(Utf8.GetString(bytes));
				using var reader = new JsonTextReader(text)
				{
					DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Double, MaxDepth = 100
				};
				var result = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
				if (reader.Read() || !(result is JObject manifest)) throw Error(path, "expected one JSON object.");
				return manifest;
			}
			catch (Exception e) when (e is JsonException || e is DecoderFallbackException)
			{
				throw Error(path, "invalid JSON: " + e.Message, e);
			}
		}

		private static byte[] ReadBounded(string path, int maxBytes)
		{
			try
			{
				using var stream = File.OpenRead(path);
				if (stream.Length > maxBytes) throw Error(path, "file exceeds bounded size.");
				return ReadExact(stream, stream.Length, path);
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
			{ throw Error(path, e.Message, e); }
		}

		private static byte[] ReadExact(FileStream stream, long length, string path)
		{
			if (stream.Length != length) throw Error(path, "length changed during verification.");
			var bytes = new byte[checked((int)length)];
			var offset = 0;
			while (offset < bytes.Length)
			{
				var count = stream.Read(bytes, offset, bytes.Length - offset);
				if (count == 0) throw Error(path, "unexpected end of file.");
				offset += count;
			}
			if (stream.ReadByte() != -1) throw Error(path, "length changed during verification.");
			return bytes;
		}

		private static void AppendName(IncrementalHash hash, string name)
		{
			hash.AppendData(Encoding.UTF8.GetBytes(name));
			hash.AppendData(Nul);
		}

		private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

		private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
		private static float F32(byte[] bytes, int offset) =>
			BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4)));
		private static string Text(JToken token, string path) => token?.Type == JTokenType.String
			? (string)token : throw Error(path, "expected JSON string.");
		private static string Digest(JToken token, string path)
		{
			var value = Text(token, path);
			if (!EnvironmentPackDigests.IsHexDigest(value)) throw Error(path, "invalid SHA-256 digest.");
			return value;
		}
		private static double Number(JToken token, string path)
		{
			if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
				throw Error(path, "expected finite JSON number.");
			var value = (double)token;
			if (double.IsNaN(value) || double.IsInfinity(value)) throw Error(path, "expected finite JSON number.");
			return value;
		}
		private static int Integer(JToken token, string path)
		{
			if (token?.Type != JTokenType.Integer || Number(token, path) < 0 || Number(token, path) > int.MaxValue)
				throw Error(path, "expected nonnegative int32 JSON integer.");
			return (int)token;
		}
		private static void ExpectText(JObject manifest, string name, string value, string path)
		{
			if (Text(manifest[name], path) != value) throw Error(path, "unsupported " + name + "; expected " + value + ".");
		}
		private static void ExpectInteger(JObject manifest, string name, int value, string path)
		{
			if (Integer(manifest[name], path) != value) throw Error(path, "unsupported " + name + "; expected " + value + ".");
		}
		private static SeaPackException Error(string path, string message, Exception inner = null) => new SeaPackException(path, message, inner);
	}
}
