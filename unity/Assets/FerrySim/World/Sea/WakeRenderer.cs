using System;
using System.Diagnostics;
using CesiumForUnity;
using FerrySim.Core.Sea;
using FerrySim.Sim;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace FerrySim.World.Sea
{
	/// <summary>
	/// Draws the wakes of the own ship and nearby traffic (<see cref="WakeSources"/>) into a camera-centred 512 by 512 RG
	/// half-float target covering 600 m, red the wake height (m) and green the foam (0..1), and hands it to the water through
	/// <see cref="SeaWakeHook"/>. One preallocated mesh of one quad per source is drawn additively by a fixed
	/// <see cref="CommandBuffer"/> run with <see cref="Graphics.ExecuteCommandBuffer"/>: no renderer feature, no change to the
	/// URP assets. Each fragment evaluates the core's Kelvin pattern from the segments of its source's track near it
	/// (<c>WakeRibbon.shader</c>; <see cref="WakeShaderMirror"/> is its CPU twin), so the drawn traffic wakes follow
	/// <see cref="TrafficWakeField.Elevation"/> to well within the 5 cm of ADR 0006 at every texel.
	/// <para>
	/// The target's centre snaps to its own texel grid, so texels stay fixed in the world as the camera moves. Drawing uses
	/// simulation render time, so wakes stop when the simulation is paused. Per-frame updates allocate nothing.
	/// </para>
	/// <para>
	/// Feed it with <see cref="Render"/> every frame, or connect a runner (<see cref="Connect"/>) and let <c>LateUpdate</c>
	/// read the own ship's drawn pose and speed, the run's render time and the camera's world position.
	/// </para>
	/// </summary>
	[DisallowMultipleComponent]
	public sealed class WakeRenderer : MonoBehaviour
	{
		/// <summary>Texels a side.</summary>
		public const int Resolution = 512;

		/// <summary>Side of the square the target covers, m.</summary>
		public const double Size = 600.0;

		/// <summary>One texel, m (exact in binary).</summary>
		public const double Texel = Size / Resolution;

		public const string ShaderName = "Hidden/FerrySim/WakeRibbon";

		private static readonly int PointsId = Shader.PropertyToID("_WakePoints");
		private static readonly int AlongId = Shader.PropertyToID("_WakeAlong");
		private static readonly int SourceId = Shader.PropertyToID("_WakeSource");
		private static readonly int TransformId = Shader.PropertyToID("_WakeTransform");
		private static readonly int Kelvin0Id = Shader.PropertyToID("_WakeKelvin0");
		private static readonly int Kelvin1Id = Shader.PropertyToID("_WakeKelvin1");
		private static readonly int Kelvin2Id = Shader.PropertyToID("_WakeKelvin2");
		private static readonly int Kelvin3Id = Shader.PropertyToID("_WakeKelvin3");
		private static readonly int Foam0Id = Shader.PropertyToID("_WakeFoam0");
		private static readonly int Foam1Id = Shader.PropertyToID("_WakeFoam1");

		[Tooltip("FerrySim/WakeRibbon. Reference it here so player builds include it; empty: found by name.")]
		[SerializeField] private Shader wakeShader;

		[SerializeField] private Camera viewCamera;

		private readonly WakeSources _sources = new WakeSources();
		private readonly Vector3[] _vertices = new Vector3[WakeSources.MaxSources * 4];
		private readonly Stopwatch _watch = new Stopwatch();
		private RenderTexture _target;
		private Material _material;
		private Mesh _mesh;
		private CommandBuffer _commands;
		private bool _hooked;
		private VesselSimulationRunner _runner;
		private CesiumGeoreference _georeference;

		/// <summary>The wake target: R height (m), G foam, u east, v north.</summary>
		public RenderTexture Target => _target;

		public WakeSources Sources => _sources;

		/// <summary>World north/east of the target's centre, on the texel grid.</summary>
		public double CenterNorth { get; private set; }

		public double CenterEast { get; private set; }

		/// <summary>Main-thread cost of the last <see cref="Render"/>, ms.</summary>
		public double LastMilliseconds { get; private set; }

		/// <summary>True when the last <see cref="Render"/> drew at least one wake (and the hook holds the target).</summary>
		public bool Drawing { get; private set; }

		public Camera ViewCamera
		{
			get => viewCamera;
			set => viewCamera = value;
		}

		public Shader WakeShader
		{
			get => wakeShader;
			set => wakeShader = value;
		}

		/// <summary>
		/// Binds the run: its traffic wakes (null for none; the own ship still draws its own) and the own ship's hull, m.
		/// Call again for each run; the tracks start over.
		/// </summary>
		public void Configure(TrafficWakeField traffic, double ownLength, double ownBeam, double ownDraft)
		{
			EnsureResources();
			_sources.Configure(traffic, ownLength, ownBeam, ownDraft);
		}

		/// <summary>
		/// Lets <c>LateUpdate</c> drive the wakes from a runner: its render time, the own ship's drawn pose and speed over the
		/// ground, and the camera's world position through the georeference. Configure first.
		/// </summary>
		public void Connect(VesselSimulationRunner runner, CesiumGeoreference georeference, Camera camera)
		{
			_runner = runner;
			_georeference = georeference;
			viewCamera = camera;
		}

		/// <summary>
		/// Draws this frame's wakes at simulation time <paramref name="time"/> around the camera's world north/east and hands the
		/// target to the water. <paramref name="ownValid"/> false draws no own wake (and starts its track over).
		/// </summary>
		public void Render(double time, bool ownValid, double ownNorth, double ownEast, double ownSpeed, double cameraNorth, double cameraEast)
		{
			_watch.Restart();
			EnsureResources();
			CenterNorth = Math.Round(cameraNorth / Texel) * Texel;
			CenterEast = Math.Round(cameraEast / Texel) * Texel;
			_sources.Update(time, ownValid, ownNorth, ownEast, ownSpeed, cameraNorth, cameraEast, CenterNorth, CenterEast);
			Drawing = _sources.Count > 0;
			if (Drawing)
			{
				_sources.Quads(_vertices, 0.5 * Size);
				_mesh.SetVertices(_vertices, 0, _vertices.Length);
				_material.SetVectorArray(PointsId, _sources.PointData);
				_material.SetVectorArray(AlongId, _sources.AlongData);
				_material.SetVectorArray(SourceId, _sources.SourceData);
				Graphics.ExecuteCommandBuffer(_commands);
				SeaWakeHook.Set(_target, CenterNorth - 0.5 * Size, CenterEast - 0.5 * Size, Size, Size);
				_hooked = true;
			}
			else if (_hooked)
			{
				SeaWakeHook.Clear();
				_hooked = false;
			}

			_watch.Stop();
			LastMilliseconds = _watch.Elapsed.TotalMilliseconds;
		}

		private void LateUpdate()
		{
			var runner = _runner;
			if (runner == null || _georeference == null || !runner.IsInitialized)
			{
				return;
			}

			var view = viewCamera != null ? viewCamera : Camera.main;
			if (view == null)
			{
				return;
			}

			var local = _georeference.transform.InverseTransformPoint(view.transform.position);
			var ecef = _georeference.TransformUnityPositionToEarthCenteredEarthFixed(new double3(local.x, local.y, local.z));
			SeaClipmap.WorldNorthEast(ecef, out var cameraNorth, out var cameraEast);
			var pose = runner.RenderPose;
			Render(runner.RenderTime, runner.IsRunActive, pose.North, pose.East, runner.Telemetry.SpeedOverGround, cameraNorth, cameraEast);
		}

		private void OnDisable()
		{
			if (_hooked)
			{
				SeaWakeHook.Clear();
				_hooked = false;
			}

			Drawing = false;
		}

		private void OnDestroy()
		{
			OnDisable();
			_commands?.Release();
			_commands = null;
			if (_target != null)
			{
				_target.Release();
				DestroySafely(_target);
			}

			DestroySafely(_mesh);
			DestroySafely(_material);
		}

		private void EnsureResources()
		{
			if (_commands != null)
			{
				return;
			}

			var shader = wakeShader != null ? wakeShader : Shader.Find(ShaderName);
			if (shader == null)
			{
				throw new InvalidOperationException("Shader " + ShaderName + " is not available; reference it in WakeRenderer.WakeShader for player builds.");
			}

			var format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf) ? RenderTextureFormat.RGHalf : RenderTextureFormat.ARGBHalf;
			_target = new RenderTexture(Resolution, Resolution, 0, format, RenderTextureReadWrite.Linear)
			{
				name = "FerrySim wakes",
				filterMode = FilterMode.Bilinear,
				wrapMode = TextureWrapMode.Clamp,
				useMipMap = false,
				autoGenerateMips = false,
				hideFlags = HideFlags.DontSave,
			};
			_target.Create();
			_material = new Material(shader) { name = "FerrySim wakes", hideFlags = HideFlags.DontSave };
			_material.SetVector(TransformId, new Vector4((float)(2.0 / Size), SystemInfo.graphicsUVStartsAtTop ? -1f : 1f, WakeShaderMirror.SeamWidth, 0f));
			_material.SetVector(Kelvin0Id, new Vector4(WakeShaderMirror.HalfAngle, WakeShaderMirror.EdgeWidth, WakeShaderMirror.TanOuter, WakeShaderMirror.TransverseShare));
			_material.SetVector(Kelvin1Id, new Vector4(WakeShaderMirror.AmplitudeCoefficient, WakeShaderMirror.HighFroude, WakeShaderMirror.NearField, WakeShaderMirror.Gravity));
			_material.SetVector(Kelvin2Id, new Vector4(WakeShaderMirror.SpeedCutoff, WakeShaderMirror.SpeedFull, WakeShaderMirror.AgeLimit, WakeShaderMirror.AgeFadeStart));
			_material.SetVector(Kelvin3Id, new Vector4(WakeShaderMirror.ShortestWave, WakeShaderMirror.ShortWaveFull, WakeShaderMirror.TanHalf, WakeShaderMirror.EdgeMinimum));
			_material.SetVector(Foam0Id, new Vector4(WakeShaderMirror.FoamLife, WakeShaderMirror.FoamSpread, WakeShaderMirror.FoamSpeed, WakeShaderMirror.CuspFoamWidth));
			_material.SetVector(Foam1Id, new Vector4(WakeShaderMirror.CuspFoamHeight, WakeShaderMirror.CuspFoamShare, 0f, 0f));
			_material.SetVectorArray(PointsId, _sources.PointData);
			_material.SetVectorArray(AlongId, _sources.AlongData);
			_material.SetVectorArray(SourceId, _sources.SourceData);

			_mesh = new Mesh { name = "FerrySim wake quads", hideFlags = HideFlags.DontSave };
			_mesh.MarkDynamic();
			_mesh.SetVertices(_vertices);
			var slots = new Vector2[_vertices.Length];
			var indices = new int[WakeSources.MaxSources * 6];
			for (var slot = 0; slot < WakeSources.MaxSources; slot++)
			{
				for (var k = 0; k < 4; k++) slots[slot * 4 + k] = new Vector2(slot, 0f);
				// Clockwise seen from above (x east, y north): south-west, north-west, north-east, south-east.
				var v = slot * 4;
				var i = slot * 6;
				indices[i] = v;
				indices[i + 1] = v + 1;
				indices[i + 2] = v + 2;
				indices[i + 3] = v;
				indices[i + 4] = v + 2;
				indices[i + 5] = v + 3;
			}

			_mesh.SetUVs(0, slots);
			_mesh.SetTriangles(indices, 0);
			_mesh.bounds = new Bounds(Vector3.zero, new Vector3((float)Size * 4, (float)Size * 4, 10f));

			_commands = new CommandBuffer { name = "FerrySim wakes" };
			_commands.SetRenderTarget(_target);
			_commands.ClearRenderTarget(false, true, Color.clear);
			_commands.DrawMesh(_mesh, Matrix4x4.identity, _material, 0, 0);
		}

		private static void DestroySafely(UnityEngine.Object target)
		{
			if (target == null)
			{
				return;
			}

			if (Application.isPlaying)
			{
				UnityEngine.Object.Destroy(target);
			}
			else
			{
				DestroyImmediate(target);
			}
		}
	}
}
