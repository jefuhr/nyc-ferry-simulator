using CesiumForUnity;
using FerrySim.Core.World;
using FerrySim.HarborWater;
using FerrySim.Sim;
using FerrySim.World.Sea;
using Unity.Mathematics;
using UnityEngine;

namespace FerrySim.Harbor
{
	/// <summary>
	/// One run's visual sea. Camera controllers and origin shifting have finished before this
	/// update; render wakes first, then upload the clipmap so both use this frame's anchor/time.
	/// No rendering data is supplied back to the simulation.
	/// </summary>
	[DefaultExecutionOrder(110)]
	[DisallowMultipleComponent]
	public sealed class HarborSeaView : MonoBehaviour
	{
		private VesselSimulationRunner _runner;
		private CesiumGeoreference _georeference;
		private Camera _camera;

		public SeaClipmap Clipmap { get; private set; }
		public WakeRenderer Wakes { get; private set; }

		public void Configure(HarborSceneContext context, HarborWaterService water,
			System.Collections.Generic.IReadOnlyList<HarborWaterPatch> patches, Material material, Shader wakeShader, HarborGeoidLattice lattice)
		{
			_runner = context.Runner;
			_georeference = context.Georeference;
			_camera = context.CameraRig.GetComponent<Camera>();
			var environment = _runner.RunEnvironment;
			var source = new WindSeaComponentSource(environment.ObserverWindSea, lattice.OriginNorth, lattice.OriginEast,
				lattice.CellSize, () => _runner.RenderTime);
			Clipmap = gameObject.AddComponent<SeaClipmap>();
			Clipmap.FollowsCamera = false;
			Clipmap.ViewCamera = _camera;
			Clipmap.Configure(water, patches, material, source);
			var wakeHost = new GameObject("Harbor wakes");
			wakeHost.transform.SetParent(transform, false);
			Wakes = wakeHost.AddComponent<WakeRenderer>();
			Wakes.WakeShader = wakeShader;
			var particulars = _runner.Parameters.Particulars;
			Wakes.Configure(environment.ObserverWakeField, particulars.LengthWaterline.Value, particulars.Beam.Value,
				(particulars.MaxDraft ?? particulars.Draft).Value);
			// We drive Render explicitly rather than Connect/LateUpdate: the wake texture must
			// be ready before the clipmap uploads its world-relative rectangle.
		}

		private void LateUpdate() => UpdateFrame();

		/// <summary>Updates the authored view once without allocating new components or delegates.</summary>
		public void UpdateFrame()
		{
			if (!isActiveAndEnabled || _runner == null || _camera == null || _georeference == null) return;
			var local = _georeference.transform.InverseTransformPoint(_camera.transform.position);
			var ecef = _georeference.TransformUnityPositionToEarthCenteredEarthFixed(new double3(local.x, local.y, local.z));
			SeaClipmap.WorldNorthEast(ecef, out var north, out var east);
			var pose = _runner.RenderPose;
			var time = _runner.RenderTime;
			Wakes.Render(time, _runner.IsRunActive, pose.North, pose.East, _runner.Telemetry.SpeedOverGround, north, east);
			// The own-ship patch follows the drawn hull whenever there is one: from the first run start, live or replayed,
			// and at its last pose after a run ends.
			Clipmap.UpdateSea(north, east, _runner.IsInitialized && _runner.RunId > 0, pose.North, pose.East);
			WaterRendererFrame.SetSimulationTime(time);
		}

		/// <summary>Disable synchronously before destroying, so no retired view can upload the next run's globals.</summary>
		public void Retire()
		{
			gameObject.SetActive(false);
			ClearGlobals();
			if (Application.isPlaying) Destroy(gameObject);
			else DestroyImmediate(gameObject);
		}

		private void OnDisable() => ClearGlobals();

		internal static void ClearGlobals()
		{
			SeaWakeHook.Clear();
			Shader.SetGlobalTexture(SeaWakeHook.TextureId, (Texture)null);
			SeaShaderState.UploadOff();
			WaterRendererFrame.SetSimulationTime(0);
		}
	}
}
