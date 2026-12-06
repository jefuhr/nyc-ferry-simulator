using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace FerrySim.World.Sea.Tests
{
	/// <summary>
	/// Failure modes: the water shader not retained by any scene the player builds, the sea include missing or moved so
	/// the player's shader compiles without the sea, and a shader compile error that the editor would only log.
	/// </summary>
	public class SeaPlayerShaderTests
	{
		private const string HarborScene = "Assets/FerrySim/Harbor/Scenes/Harbor.unity";
		private const string WaterShader = "Assets/FerrySim/World/Shaders/Water.shader";
		private const string SeaInclude = "Assets/FerrySim/World/Sea/FerrySimSea.hlsl";

		[Test]
		public void WaterShader_IsRetainedByTheHarborScene()
		{
			Assert.That(EditorBuildSettings.scenes.Any(scene => scene.enabled && scene.path == HarborScene), Is.True, "the player builds the harbor scene");
			Assert.That(AssetDatabase.GetDependencies(HarborScene, true), Does.Contain(WaterShader), "the harbor scene reaches the water shader (through Water.mat)");
		}

		[Test]
		public void WaterShader_IncludesTheSeaMaths_AndCompiles()
		{
			var source = File.ReadAllText(WaterShader);
			Assert.That(source, Does.Contain("#include \"" + SeaInclude + "\""), "an include is compiled into the shader, so the player needs no other asset");
			Assert.That(File.Exists(SeaInclude), Is.True);
			var shader = AssetDatabase.LoadAssetAtPath<Shader>(WaterShader);
			Assert.That(shader, Is.Not.Null);
			var errors = ShaderUtil.GetShaderMessages(shader).Where(message => message.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error).ToArray();
			Assert.That(errors.Select(message => message.message + " (" + message.file + ":" + message.line + ")"), Is.Empty);
			Assert.That(ShaderUtil.ShaderHasError(shader), Is.False);
		}
	}
}
