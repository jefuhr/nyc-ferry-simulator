// Simple harbor water for URP: depth-tinted colour, normal-mapped ripples, Schlick fresnel against
// the sky model in FerrySimSky.hlsl (driven by SunController), and a sun glint. Transparent, no depth write.
//
// Depth tint reads _CameraDepthTexture, so the camera must request the depth texture and the
// renderer must copy depth after opaques (FerrySim_URP_Renderer: Copy Depth Mode = After Opaques).
// Without it every pixel gets the deep colour, which is the safe failure.
//
// Ripples and waves use shared world east/north coordinates: each renderer passes how its object space maps to
// them (_WaterOriginHi/_WaterOriginLo/_WaterAxes, WaterRendererFrame), so harbor patches and the sea clipmap line up
// at their edges. The defaults (origin 0, identity axes) keep the slice water's object x/z, which are already metres
// east/north of the world frame.
//
// Roles (_WaterFlags): x = 1 animates with the simulation's render time (_FerrySimTime, stops when paused) instead of
// engine time; y = 1 is a far-field harbor patch, which skips its fragments inside the sea clipmap's square; z = 1 is
// the sea clipmap (SeaClipmap), which is lifted to the still water and displaced by the sea components, shaded with
// their analytic normals and foam, and drawn only in the 100 m cells the patches draw. The sea globals and maths are in
// Sea/FerrySimSea.hlsl. With no sea (component count 0) nothing here changes the look of the water.
Shader "FerrySim/Water"
{
	Properties
	{
		_ShallowColor ("Shallow Colour (alpha = opacity)", Color) = (0.16, 0.36, 0.34, 0.45)
		_DeepColor ("Deep Colour (alpha = opacity)", Color) = (0.02, 0.10, 0.13, 0.96)
		_AbsorptionDistance ("Absorption Distance (m)", Float) = 5.0
		_RippleTileA ("Ripple Tile A (m)", Float) = 11.0
		_RippleTileB ("Ripple Tile B (m)", Float) = 37.0
		_RippleVelocityA ("Ripple Velocity A (east, north m/s)", Vector) = (0.30, 0.12, 0, 0)
		_RippleVelocityB ("Ripple Velocity B (east, north m/s)", Vector) = (-0.14, 0.22, 0, 0)
		_NormalStrength ("Ripple Strength", Range(0, 2)) = 0.55
		_RippleFadeDistance ("Ripple Fade Distance (m)", Float) = 2500
		_FresnelF0 ("Reflectance at Normal Incidence", Range(0, 0.2)) = 0.02
		_SunGlintPower ("Sun Glint Exponent", Float) = 600
		_SunGlintStrength ("Sun Glint Strength", Float) = 3
		_FoamColor ("Foam Colour", Color) = (0.90, 0.93, 0.94, 1)
		_FoamCrestStart ("Foam Starts At Crest Steepness (sum of A k)", Float) = 0.22
		_FoamCrestEnd ("Foam Full At Crest Steepness", Float) = 0.4
		_FoamBreakup ("Whitecap Breakup", Range(0, 1)) = 1
		_ShoreFoamThickness ("Shore Foam Water Thickness (m)", Float) = 0.8
		_ShoreFoamAmplitude ("Shore Foam Full At Wave Amplitude (m)", Float) = 0.6
		[HideInInspector] _WaterOriginHi ("World Origin East/North (64 m multiple)", Vector) = (0, 0, 0, 0)
		[HideInInspector] _WaterOriginLo ("World Origin East/North (remainder)", Vector) = (0, 0, 0, 0)
		[HideInInspector] _WaterAxes ("Object x/z to World East/North", Vector) = (1, 0, 0, 1)
		[HideInInspector] _WaterFlags ("Sim Time, Clip Under Sea, Clipmap", Vector) = (0, 0, 0, 0)
	}

	SubShader
	{
		Tags
		{
			"RenderType" = "Transparent"
			"Queue" = "Transparent-100"
			"RenderPipeline" = "UniversalPipeline"
			"IgnoreProjector" = "True"
		}

		Pass
		{
			Name "WaterForward"
			Tags { "LightMode" = "UniversalForward" }

			Blend SrcAlpha OneMinusSrcAlpha
			ZWrite Off
			ZTest LEqual
			Cull Back

			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex Vert
			#pragma fragment Frag
			#pragma multi_compile_fog

			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
			#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
			#include "FerrySimSky.hlsl"
			#include "Assets/FerrySim/World/Sea/FerrySimSea.hlsl"

			CBUFFER_START(UnityPerMaterial)
				half4 _ShallowColor;
				half4 _DeepColor;
				float _AbsorptionDistance;
				float _RippleTileA;
				float _RippleTileB;
				float4 _RippleVelocityA;
				float4 _RippleVelocityB;
				half _NormalStrength;
				float _RippleFadeDistance;
				half _FresnelF0;
				half _SunGlintPower;
				half _SunGlintStrength;
				half4 _FoamColor;
				float _FoamCrestStart;
				float _FoamCrestEnd;
				float _FoamBreakup;
				float _ShoreFoamThickness;
				float _ShoreFoamAmplitude;
				float4 _WaterOriginHi;
				float4 _WaterOriginLo;
				float4 _WaterAxes;
				float4 _WaterFlags;
			CBUFFER_END

			// Globals: the generated ripple normal map (WaterNormalMap); the sky comes from FerrySimSky.hlsl.
			TEXTURE2D(_FerrySimWaterNormals);
			SAMPLER(sampler_FerrySimWaterNormals);

			struct Attributes
			{
				float4 positionOS : POSITION;
				float3 normalOS : NORMAL;
			};

			struct Varyings
			{
				float4 positionCS : SV_POSITION;
				float3 positionWS : TEXCOORD0;
				float4 coordinates : TEXCOORD1; // xy: world east/north (ripples), zw: east/north from the sea anchor
				half3 normalWS : TEXCOORD2;
				float4 screenPos : TEXCOORD3;
				half fogFactor : TEXCOORD4;
				float4 sea : TEXCOORD5; // xy: gradient d/dEast, d/dNorth; z: crest steepness; w: summed amplitude (mesh-drawn waves)
				float fade : TEXCOORD6;
			};

			// World east/north offset of an object-space point from the renderer's origin.
			float2 WaterAxesOffset(float2 local)
			{
				return float2(dot(_WaterAxes.xy, local), dot(_WaterAxes.zw, local));
			}

			Varyings Vert(Attributes input)
			{
				Varyings output;
				float3 positionOS = input.positionOS.xyz;
				float2 offset = WaterAxesOffset(positionOS.xz);
				float2 world = _WaterOriginHi.xy + (_WaterOriginLo.xy + offset);
				float2 rel = (_WaterOriginHi.xy - _FerrySimSeaAnchorHi.xy) + ((_WaterOriginLo.xy - _FerrySimSeaAnchorLo.xy) + offset);
				float4 sea = float4(0.0, 0.0, 0.0, 0.0);
				float fade = 0.0;
				if (_WaterFlags.z > 0.5)
				{
					// The mesh carries the waves it can draw, with their slope and crests; the fragment adds the shorter ones.
					float chebyshev = max(abs(positionOS.x), abs(positionOS.z));
					float height;
					float2 gradient;
					float crest;
					float energy;
					SeaEvaluate(rel, chebyshev, SeaFilterSpacing(chebyshev), height, gradient, crest, energy);
					fade = SeaFade(chebyshev);
					positionOS.y += SeaStillHeight(rel) + height + SeaWake(rel).x * fade;
					sea = float4(gradient, crest, energy);
				}

				VertexPositionInputs positions = GetVertexPositionInputs(positionOS);
				output.positionCS = positions.positionCS;
				output.positionWS = positions.positionWS;
				output.coordinates = float4(world, rel);
				output.normalWS = TransformObjectToWorldNormal(input.normalOS);
				output.screenPos = ComputeScreenPos(positions.positionCS);
				output.fogFactor = ComputeFogFactor(positions.positionCS.z);
				output.sea = sea;
				output.fade = fade;
				return output;
			}

			// The generated map stores tangent-space x and y in red and green.
			half3 SampleRipple(float2 uv)
			{
				half4 packed = SAMPLE_TEXTURE2D(_FerrySimWaterNormals, sampler_FerrySimWaterNormals, uv);
				half3 normal;
				normal.xy = packed.rg * 2.0h - 1.0h;
				normal.z = sqrt(saturate(1.0h - dot(normal.xy, normal.xy)));
				return normal;
			}

			half4 Frag(Varyings input) : SV_Target
			{
				float2 rel = input.coordinates.zw;
				float pixelFootprint = SeaPixelFootprint(rel);
				if (_WaterFlags.y > 0.5 && SeaInsideClip(rel))
				{
					discard;
				}

				if (_WaterFlags.z > 0.5 && !SeaCovered(rel))
				{
					discard;
				}

				float3 toCamera = GetCameraPositionWS() - input.positionWS;
				float viewDistance = length(toCamera);
				half3 viewDir = (half3)(toCamera / max(viewDistance, 1e-4));

				// Two ripple layers scrolling in different directions, whiteout-blended, faded with distance.
				float2 eastNorth = input.coordinates.xy;
				float time = _WaterFlags.x > 0.5 ? _FerrySimTime : _Time.y;
				half3 rippleA = SampleRipple((eastNorth - _RippleVelocityA.xy * time) / _RippleTileA);
				half3 rippleB = SampleRipple((eastNorth - _RippleVelocityB.xy * time) / _RippleTileB);
				half3 ripple = half3(rippleA.xy + rippleB.xy, rippleA.z * rippleB.z);
				ripple.xy *= _NormalStrength * saturate(1.0 - viewDistance / _RippleFadeDistance);
				ripple = normalize(ripple);

				// Waves' slope, crest steepness and summed amplitude: the mesh-drawn waves from the vertices, plus the shorter
				// waves the mesh filtered, per pixel and filtered by the pixel's size on the water.
				float2 waveGradient = input.sea.xy;
				float crest = input.sea.z;
				float energy = input.sea.w;
				if (_WaterFlags.z > 0.5)
				{
					float chebyshev = SeaChebyshev(rel);
					float2 shortGradient;
					float shortCrest;
					float shortEnergy;
					SeaEvaluateShort(rel, chebyshev, SeaFilterSpacing(chebyshev), pixelFootprint, shortGradient, shortCrest, shortEnergy);
					waveGradient += shortGradient;
					crest += shortCrest;
					energy += shortEnergy;
				}

				// Waves' slope added to the ripples' (zero with no sea, leaving the ripple normal as it was).
				float3 tangentNormal = normalize(float3(ripple.xy / ripple.z - waveGradient, 1.0));

				// Tangent frame along world east and north: object-space direction of +east from the inverse axes.
				half3 up = normalize(input.normalWS);
				float2 eastLocal = float2(_WaterAxes.w, -_WaterAxes.z) / (_WaterAxes.x * _WaterAxes.w - _WaterAxes.y * _WaterAxes.z);
				half3 east = (half3)TransformObjectToWorldDir(float3(eastLocal.x, 0.0, eastLocal.y));
				east = normalize(east - up * dot(east, up));
				half3 north = cross(east, up);
				half3 normal = normalize(east * tangentNormal.x + north * tangentNormal.y + up * tangentNormal.z);

				// Depth tint: water thickness along the view ray from the opaque depth behind the surface.
				float2 screenUV = input.screenPos.xy / input.screenPos.w;
				float sceneEyeDepth = LinearEyeDepth(SampleSceneDepth(screenUV), _ZBufferParams);
				float thickness = max(sceneEyeDepth - input.screenPos.w, 0.0);
				half absorbed = (half)(1.0 - exp(-thickness / max(_AbsorptionDistance, 1e-3)));
				half3 bodyColor = lerp(_ShallowColor.rgb, _DeepColor.rgb, absorbed);
				half bodyAlpha = lerp(_ShallowColor.a, _DeepColor.a, absorbed);

				Light mainLight = GetMainLight();
				half3 lit = bodyColor * (SampleSH(up) + mainLight.color * (0.5h * saturate(dot(up, mainLight.direction))));

				// Reflected sky (the same model the skybox draws), and Schlick's fresnel approximation.
				// Reflections never point below the horizon: the ripples are small slopes.
				half3 reflected = reflect(-viewDir, normal);
				reflected.y = abs(reflected.y);
				half3 sky = FerrySimSkyColor(reflected, 48.0, 0.45, 0.12);
				half fresnel = _FresnelF0 + (1.0h - _FresnelF0) * pow(1.0h - saturate(dot(normal, viewDir)), 5.0h);

				half3 halfway = normalize(mainLight.direction + viewDir);
				half3 glint = mainLight.color * (_SunGlintStrength * pow(saturate(dot(normal, halfway)), _SunGlintPower) * step(0.0h, dot(up, mainLight.direction)));

				half3 color = lerp(lit, sky, fresnel) + glint;
				half alpha = saturate(lerp(bodyAlpha, 1.0h, fresnel) + dot(glint, half3(0.3333h, 0.3333h, 0.3333h)));

				// Foam: steep crests, the shoreline (thin water) when there are waves, and wakes. All zero with no sea.
				if (_WaterFlags.z > 0.5)
				{
					// Whitecaps scatter: the crest threshold shifts with the ripple map read at two world scales (31 m and
					// 89 m tiles: 3 to 45 m features, around the 10 to 15 m spacing of the crest lattice the few short
					// components make), so crests on that lattice foam at random instead of in rows. Shading only. The
					// noise has a standard deviation of about 0.17; the mean shift of 0.045 keeps the total foam cover
					// within about 10 % of the unbroken threshold.
					float breakup = 0.0;
					if (_FoamBreakup > 0.0)
					{
						half2 coarse = SAMPLE_TEXTURE2D(_FerrySimWaterNormals, sampler_FerrySimWaterNormals, eastNorth / 31.0).rg;
						half2 broad = SAMPLE_TEXTURE2D(_FerrySimWaterNormals, sampler_FerrySimWaterNormals, eastNorth.yx / 89.0 + 0.37).rg;
						float noise = clamp(((coarse.x * 2.0 - 1.0) + (broad.y * 2.0 - 1.0)) / 0.17, -2.5, 2.5);
						breakup = _FoamBreakup * (0.09 * noise + 0.045);
					}

					float crestFoam = SeaSmoothStep(_FoamCrestStart + breakup, _FoamCrestEnd + breakup, crest);
					float shoreFoam = (1.0 - saturate(thickness / max(_ShoreFoamThickness, 1e-3))) * saturate(energy / max(_ShoreFoamAmplitude, 1e-3));
					float foam = saturate(max(crestFoam, shoreFoam) + SeaWake(rel).y * input.fade);
					half pattern = 0.5h * (rippleA.x + rippleB.y);
					foam *= saturate(0.65 + 2.5 * pattern);
					half3 foamLit = _FoamColor.rgb * (SampleSH(up) + mainLight.color * saturate(dot(up, mainLight.direction)));
					color = lerp(color, foamLit, (half)foam);
					alpha = lerp(alpha, 1.0h, (half)foam);
				}
				color = MixFog(color, input.fogFactor);
				return half4(color, alpha);
			}
			ENDHLSL
		}
	}

	FallBack Off
}
