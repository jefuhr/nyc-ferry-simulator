using System;
using FerrySim.HarborWater;
using UnityEngine;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// Everything <c>FerrySim/Water</c> reads about the sea, packed into the exact float arrays the shader declares. The
	/// shader's globals are these values; <see cref="SeaSurfaceEvaluator"/> evaluates the same arrays on the CPU.
	/// All arrays are allocated once at their fixed shader sizes, so uploading allocates nothing.
	/// </summary>
	public sealed class SeaShaderState
	{
		/// <summary>Amplitude grid nodes, padded to the maximum.</summary>
		public const int AmplitudeNodes = SeaComponentTable.GridNodes;

		/// <summary>Float4 groups of four components per node.</summary>
		public const int ComponentGroups = SeaComponentTable.MaxComponents / 4;

		/// <summary>Still-water grid nodes per side.</summary>
		public const int StillGridSize = 8;

		/// <summary>Coverage cells per side.</summary>
		public const int CoverageCells = 16;

		/// <summary>Coverage cell size: the harbor water patches' common lattice, metres.</summary>
		public const double CoverageCellSize = HarborWaterPatch.Spacing;

		public static readonly int WavesId = Shader.PropertyToID("_FerrySimSeaWaves");
		public static readonly int AmplitudeId = Shader.PropertyToID("_FerrySimSeaAmplitude");
		public static readonly int GridId = Shader.PropertyToID("_FerrySimSeaGrid");
		public static readonly int ParamsId = Shader.PropertyToID("_FerrySimSeaParams");
		public static readonly int AnchorHiId = Shader.PropertyToID("_FerrySimSeaAnchorHi");
		public static readonly int AnchorLoId = Shader.PropertyToID("_FerrySimSeaAnchorLo");
		public static readonly int ClipId = Shader.PropertyToID("_FerrySimSeaClip");
		public static readonly int ClipInverseId = Shader.PropertyToID("_FerrySimSeaClipInverse");
		public static readonly int StillId = Shader.PropertyToID("_FerrySimSeaStill");
		public static readonly int StillGridId = Shader.PropertyToID("_FerrySimSeaStillGrid");
		public static readonly int CoverageId = Shader.PropertyToID("_FerrySimSeaCoverage");
		public static readonly int CoverageGridId = Shader.PropertyToID("_FerrySimSeaCoverageGrid");
		public static readonly int WindId = Shader.PropertyToID("_FerrySimSeaWind");

		/// <summary>Packs the wind's shading terms: roughness, whitecap threshold, crest sharpening and the detail frame. Not yet implemented.</summary>
		public void PackWind(SeaComponentTable table, SeaDetailFrame frame) => throw new NotImplementedException();

		/// <summary>Per component: (kEast, kNorth, phase at the anchor, epoch weight).</summary>
		public readonly Vector4[] Waves = new Vector4[SeaComponentTable.MaxComponents];

		private readonly int[] _order = new int[SeaComponentTable.MaxComponents];

		/// <summary>Per node and group of four components: their amplitudes, metres. Index node * 8 + component / 4.</summary>
		public readonly Vector4[] Amplitude = new Vector4[AmplitudeNodes * ComponentGroups];

		/// <summary>Still-water ellipsoidal heights, four nodes per element, row-major from the south-west.</summary>
		public readonly Vector4[] Still = new Vector4[StillGridSize * StillGridSize / 4];

		/// <summary>Covered 100 m cells (1 or 0), four per element, row-major from the south-west.</summary>
		public readonly Vector4[] Coverage = new Vector4[CoverageCells * CoverageCells / 4];

		/// <summary>Amplitude grid: (first node east - anchor east, first node north - anchor north, 1 / spacing, nodes per side - 1).</summary>
		public Vector4 Grid;

		/// <summary>(component count, fade start, fade end, unused).</summary>
		public Vector4 Params;

		/// <summary>Anchor east/north split into an exactly representable multiple of 64 m (Hi) and the rest (Lo).</summary>
		public Vector4 AnchorHi;

		public Vector4 AnchorLo;

		/// <summary>(half size, enabled 0/1, unused, unused): patches skip fragments inside the square the clipmap draws.</summary>
		public Vector4 Clip;

		/// <summary>World east/north offset from the anchor to clipmap-local x/z: x = c.x e + c.y n, z = c.z e + c.w n.</summary>
		public Vector4 ClipInverse = new Vector4(1, 0, 0, 1);

		/// <summary>(first node east - anchor east, first node north - anchor north, 1 / spacing, nodes per side - 1).</summary>
		public Vector4 StillGrid;

		/// <summary>(first cell east - anchor east, first cell north - anchor north, 1 / cell size, cells per side).</summary>
		public Vector4 CoverageGrid;

		public int Count => (int)Params.x;

		/// <summary>Packs a component table, with the anchor taken from the table.</summary>
		public void PackWaves(SeaComponentTable table)
		{
			// Shortest first: the fragment shader adds only the short components the mesh filtered and stops at the first
			// one the mesh draws fully. Insertion sort on a fixed array: no allocation.
			var count = table.Count;
			for (var i = 0; i < count; i++)
			{
				var wavelength = table.Wave(i).Wavelength;
				var j = i;
				for (; j > 0 && table.Wave(_order[j - 1]).Wavelength > wavelength; j--)
				{
					_order[j] = _order[j - 1];
				}

				_order[j] = i;
			}

			for (var i = 0; i < Waves.Length; i++)
			{
				if (i < count)
				{
					var w = table.Wave(_order[i]);
					Waves[i] = new Vector4((float)w.WaveEast, (float)w.WaveNorth, (float)w.Phase, (float)table.EpochWeight(_order[i]));
				}
				else
				{
					Waves[i] = Vector4.zero;
				}
			}

			var size = table.GridSize;
			for (var row = 0; row < SeaComponentTable.MaxGridSize; row++)
			{
				for (var column = 0; column < SeaComponentTable.MaxGridSize; column++)
				{
					var node = row * SeaComponentTable.MaxGridSize + column;
					for (var group = 0; group < ComponentGroups; group++)
					{
						var value = Vector4.zero;
						if (row < size && column < size)
						{
							for (var j = 0; j < 4; j++)
							{
								var component = group * 4 + j;
								value[j] = component < count ? (float)table.Amplitude(_order[component], row, column) : 0f;
							}
						}

						Amplitude[node * ComponentGroups + group] = value;
					}
				}
			}

			Grid = new Vector4((float)(table.GridEast - table.AnchorEast), (float)(table.GridNorth - table.AnchorNorth), (float)(1.0 / table.GridSpacing), size - 1);
			Params = new Vector4(count, (float)SeaClipmapLayout.FadeStart, (float)SeaClipmapLayout.FadeEnd, 0f);
			WaterRendererFrame.Split(table.AnchorEast, out var eastHi, out var eastLo);
			WaterRendererFrame.Split(table.AnchorNorth, out var northHi, out var northLo);
			AnchorHi = new Vector4(eastHi, northHi, 0f, 0f);
			AnchorLo = new Vector4(eastLo, northLo, 0f, 0f);
		}

		/// <summary>Sets the whole state to "no sea": no components, no clip.</summary>
		public void Clear()
		{
			Array.Clear(Waves, 0, Waves.Length);
			Params = new Vector4(0f, (float)SeaClipmapLayout.FadeStart, (float)SeaClipmapLayout.FadeEnd, 0f);
			Clip = Vector4.zero;
		}

		/// <summary>Writes every value to the shader globals.</summary>
		public void Upload()
		{
			Shader.SetGlobalVectorArray(WavesId, Waves);
			Shader.SetGlobalVectorArray(AmplitudeId, Amplitude);
			Shader.SetGlobalVectorArray(StillId, Still);
			Shader.SetGlobalVectorArray(CoverageId, Coverage);
			Shader.SetGlobalVector(GridId, Grid);
			Shader.SetGlobalVector(ParamsId, Params);
			Shader.SetGlobalVector(AnchorHiId, AnchorHi);
			Shader.SetGlobalVector(AnchorLoId, AnchorLo);
			Shader.SetGlobalVector(ClipId, Clip);
			Shader.SetGlobalVector(ClipInverseId, ClipInverse);
			Shader.SetGlobalVector(StillGridId, StillGrid);
			Shader.SetGlobalVector(CoverageGridId, CoverageGrid);
		}

		/// <summary>Turns the sea off in the shader globals without touching other state: no waves and no patch clipping.</summary>
		public static void UploadOff()
		{
			Shader.SetGlobalVector(ParamsId, new Vector4(0f, (float)SeaClipmapLayout.FadeStart, (float)SeaClipmapLayout.FadeEnd, 0f));
			Shader.SetGlobalVector(ClipId, Vector4.zero);
		}
	}
}
