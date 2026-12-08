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
// Sea/FerrySimSea.hlsl. With no sea (component count 0) nothing here changes the look of the water. w = 1 (with z = 1)
// is the own-ship patch (SeaShipPatch): a half-metre grid in the clipmap's object space around the own ship, with every
// wave at full height near the hull, turning into the clipmap's own surface toward its seam; inside the seam it draws
// and the clipmap does not.
//
// Wind (_FerrySimSeaWind, zero in calm air, so calm water looks as it always has): every water renderer adds the
// roughness below the sea model's 3 m floor, Cox and Munk's slopes the drawn waves leave. Near the camera it is drawn
// as two wind-aligned, world-fixed layers of the ripple map, faded out before they alias; what they cannot draw, and
// the slopes of waves no longer drawn (filtered, faded, or beyond the clipmap), become statistical roughness: a
// rough-surface fresnel (Bruneton, Neyret and Holzschuch 2010), reflection of higher sky, and a wider, dimmer sun glint.
// On the clipmap, crests look sharper (normals only) and whitecaps follow the wind (SeaWind, SeaFoamCalibration).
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
		_FoamCrestStart ("Whitecaps Need Crest Steepness Of At Least (sum of A k)", Float) = 0.06
		_FoamCrestEnd ("Whitecaps Fully Allowed From Crest Steepness", Float) = 0.12
		_FoamBreakup ("Whitecap Breakup", Range(0, 1)) = 1
		_WindRoughness ("Wind Roughness (and Unresolved Whitecaps)", Range(0, 1)) = 1
		_RoughSkyLift ("Rough Water Reflects Sky Higher By (slope deviations)", Float) = 1
		[HideInInspector] _FoamDiagnostic ("Diagnostic: 1 Water Green and Visible Crest Foam Red, 2 No Foam", Float) = 0
		_ShoreFoamThickness ("Shore Foam Water Thickness (m)", Float) = 0.8
		_ShoreFoamAmplitude ("Shore Foam Full At Wave Amplitude (m)", Float) = 0.6
		[HideInInspector] _WaterOriginHi ("World Origin East/North (64 m multiple)", Vector) = (0, 0, 0, 0)
		[HideInInspector] _WaterOriginLo ("World Origin East/North (remainder)", Vector) = (0, 0, 0, 0)
		[HideInInspector] _WaterAxes ("Object x/z to World East/North", Vector) = (1, 0, 0, 1)
		[HideInInspector] _WaterFlags ("Sim Time, Clip Under Sea, Clipmap, Own-Ship Patch", Vector) = (0, 0, 0, 0)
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
				float _WindRoughness;
				float _RoughSkyLift;
				float _FoamDiagnostic;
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
				float4 seaWind : TEXCOORD7; // xy: crest measure 0.6 s and 1.2 s ago; z, w: slope variance drawn and of all components (unfaded)
			};

			// World east/north offset of an object-space point from the renderer's origin.
			float2 WaterAxesOffset(float2 local)
			{
				return float2(dot(_WaterAxes.xy, local), dot(_WaterAxes.zw, local));
			}

			// World east/north from the sea anchor of an object-space point, as the vertex shader computes it.
			float2 WaterRel(float2 local)
			{
				return (_WaterOriginHi.xy - _FerrySimSeaAnchorHi.xy) + ((_WaterOriginLo.xy - _FerrySimSeaAnchorLo.xy) + WaterAxesOffset(local));
			}

			// What the clipmap's vertex shader gives its vertex at an object-space lattice point: object-space height, the
			// sea varying (gradient, crest, energy) and the wind varying.
			void ClipmapVertex(float2 local, out float y, out float4 sea, out float4 seaWind)
			{
				float chebyshev = max(abs(local.x), abs(local.y));
				float2 rel = WaterRel(local);
				float height;
				float2 gradient;
				float crest;
				float energy;
				SeaEvaluateWind(rel, chebyshev, SeaFilterSpacing(chebyshev), height, gradient, crest, energy, seaWind);
				y = -SeaCurvatureDrop(local);
				y += SeaStillHeight(rel) + height + SeaWake(rel).x * SeaFade(chebyshev);
				sea = float4(gradient, crest, energy);
			}

			// The clipmap as drawn at an object-space point: its vertices' values, linear in the triangle under the point.
			void ClipmapSurface(float2 p, out float y, out float4 sea, out float4 seaWind)
			{
				float2 a;
				float2 b;
				float2 c;
				float3 w;
				SeaClipmapTriangle(p, a, b, c, w);
				float ya;
				float yb;
				float yc;
				float4 seaA;
				float4 seaB;
				float4 seaC;
				float4 windA;
				float4 windB;
				float4 windC;
				ClipmapVertex(a, ya, seaA, windA);
				ClipmapVertex(b, yb, seaB, windB);
				ClipmapVertex(c, yc, seaC, windC);
				y = w.x * ya + w.y * yb + w.z * yc;
				sea = w.x * seaA + w.y * seaB + w.z * seaC;
				seaWind = w.x * windA + w.y * windB + w.z * windC;
			}

			Varyings Vert(Attributes input)
			{
				Varyings output;
				float3 positionOS = input.positionOS.xyz;
				bool shipPatch = _WaterFlags.w > 0.5;
				if (shipPatch)
				{
					// The own-ship patch's grid, moved to its centre on the clipmap's half-metre lattice.
					positionOS.xz += _FerrySimSeaPatch.xy;
				}

				float2 offset = WaterAxesOffset(positionOS.xz);
				float2 world = _WaterOriginHi.xy + (_WaterOriginLo.xy + offset);
				float2 rel = (_WaterOriginHi.xy - _FerrySimSeaAnchorHi.xy) + ((_WaterOriginLo.xy - _FerrySimSeaAnchorLo.xy) + offset);
				float4 sea = float4(0.0, 0.0, 0.0, 0.0);
				float4 seaWind = float4(0.0, 0.0, 0.0, 0.0);
				float fade = 0.0;
				if (shipPatch)
				{
					// Every wave at full height (half a metre filters none of them); from the exact radius out, each wave's
					// weight turns to the clipmap's filter (the same sum); then a blend into what the clipmap draws at this
					// point, so at the seam the two are the same surface. Vertices past the seam by more than a triangle
					// belong to no drawn fragment and are skipped.
					float chebyshev = max(abs(positionOS.x), abs(positionOS.z));
					float distance = SeaPatchDistance(rel);
					fade = SeaFade(chebyshev);
					positionOS.y = -SeaCurvatureDrop(positionOS.xz);
					if (distance <= _FerrySimSeaPatchShape.w + 1.5 * FERRYSIM_SEA_PATCH_SPACING)
					{
						float height;
						float2 gradient;
						float crest;
						float energy;
						SeaEvaluateWindToward(rel, chebyshev, FERRYSIM_SEA_PATCH_SPACING, SeaFilterSpacing(chebyshev), SeaPatchFilter(distance),
							height, gradient, crest, energy, seaWind);
						positionOS.y += SeaStillHeight(rel) + height + SeaWake(rel).x * fade;
						sea = float4(gradient, crest, energy);
						float blend = SeaPatchBlend(distance);
						[branch]
						if (blend > 0.0)
						{
							float clipY;
							float4 clipSea;
							float4 clipWind;
							ClipmapSurface(positionOS.xz, clipY, clipSea, clipWind);
							positionOS.y = lerp(positionOS.y, clipY, blend);
							sea = lerp(sea, clipSea, blend);
							seaWind = lerp(seaWind, clipWind, blend);
						}
					}
				}
				else if (_WaterFlags.z > 0.5)
				{
					// The mesh carries the waves it can draw, with their slope and crests; the fragment adds the shorter ones.
					float chebyshev = max(abs(positionOS.x), abs(positionOS.z));
					float height;
					float2 gradient;
					float crest;
					float energy;
					SeaEvaluateWind(rel, chebyshev, SeaFilterSpacing(chebyshev), height, gradient, crest, energy, seaWind);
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
				output.seaWind = seaWind;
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

				// Inside its seam the own-ship patch draws and the clipmap does not; outside, the other way round.
				if (_WaterFlags.z > 0.5 && SeaPatchDraws(rel) != (_WaterFlags.w > 0.5))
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
				float4 seaWind = input.seaWind;
				if (_WaterFlags.z > 0.5)
				{
					float chebyshev = SeaChebyshev(rel);
					float2 shortGradient;
					float shortCrest;
					float shortEnergy;
					float3 shortWind;
					float meshFootprint = SeaFilterSpacing(chebyshev);
					if (_WaterFlags.w > 0.5)
					{
						meshFootprint = lerp(FERRYSIM_SEA_PATCH_SPACING, meshFootprint, SeaPatchFilter(SeaPatchDistance(rel)));
					}

					SeaEvaluateShortWind(rel, chebyshev, meshFootprint, pixelFootprint, shortGradient, shortCrest, shortEnergy, shortWind);
					waveGradient += shortGradient;
					crest += shortCrest;
					energy += shortEnergy;
					seaWind.xyz += shortWind;
				}

				// Crests in units of the crest deviation the pixel draws: the anchor's, scaled by the share of the slope
				// variance drawn here (filtering removes short waves with distance) and by the edge fade, so the foam
				// level and the sharpening mean the same everywhere the waves draw.
				float deviation = _FerrySimSeaFoam.y;
				float drawnShare = seaWind.w > 0.0 ? saturate(seaWind.z / seaWind.w) : 0.0;
				float localDeviation = deviation * sqrt(drawnShare) * input.fade;
				float3 crests = localDeviation > 1e-5 ? float3(crest, seaWind.xy) / localDeviation : float3(0.0, 0.0, 0.0);

				// Crest sharpening, normals only: slope / (1 - s crest), as a trochoid's, steeper on crests and flatter in troughs.
				waveGradient /= max(0.4, 1.0 - _FerrySimSeaFoam.z * crests.x);

				// The wind's roughness below the model's floor: two world-fixed, wind-aligned layers of the ripple map, each
				// faded out as the pixel grows past its features (no sparkle); what they cannot draw stays as statistical
				// roughness, with the slope variance of waves not drawn here.
				float detailVariance = _FerrySimSeaWind.w * _WindRoughness;
				float2 detailSlope = float2(0.0, 0.0);
				float roughness = 0.0;
				if (detailVariance > 0.0)
				{
					float2 downWind = _FerrySimSeaWind.xy;
					float2 crossWind = float2(-downWind.y, downWind.x);
					float2 frame = float2(dot(rel, downWind), dot(rel, crossWind));
					float drawn0 = 1.0 - SeaSmoothStep(FERRYSIM_SEA_DETAIL0.x / 26.0, FERRYSIM_SEA_DETAIL0.x / 5.0, pixelFootprint);
					float drawn1 = 1.0 - SeaSmoothStep(FERRYSIM_SEA_DETAIL1.x / 26.0, FERRYSIM_SEA_DETAIL1.x / 5.0, pixelFootprint);
					float2 slopes = float2(0.0, 0.0);
					if (drawn0 > 0.0)
					{
						half3 layer0 = SampleRipple(frame / FERRYSIM_SEA_DETAIL0 + _FerrySimSeaDetail.xy);
						slopes += drawn0 * layer0.xy / layer0.z;
					}

					if (drawn1 > 0.0)
					{
						half3 layer1 = SampleRipple(frame / FERRYSIM_SEA_DETAIL1 + _FerrySimSeaDetail.zw);
						slopes += drawn1 * layer1.xy / layer1.z;
					}

					// Each layer carries half the detail variance; the map's own mean square slope is about 0.028.
					detailSlope = sqrt(0.5 * detailVariance / 0.028) * (slopes.x * downWind + slopes.y * crossWind);
					roughness += 0.5 * detailVariance * ((1.0 - drawn0 * drawn0) + (1.0 - drawn1 * drawn1));
				}

				float drawnWaves = _WaterFlags.z > 0.5 ? drawnShare * input.fade * input.fade : 0.0;
				roughness += _WindRoughness * deviation * deviation * (1.0 - drawnWaves);
				float totalRoughness = roughness + _WindRoughness * deviation * deviation * drawnWaves;

				// Waves' slope added to the ripples' (zero with no sea, leaving the ripple normal as it was).
				float3 tangentNormal = normalize(float3(ripple.xy / ripple.z - waveGradient + detailSlope, 1.0));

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
				// Statistical roughness (mean square slope not drawn here; zero in calm air, leaving all three as they were):
				// facets turned toward the viewer reflecting higher sky, a Blinn lobe widened as a Beckmann one would be
				// (2 / n + roughness), and the mean fresnel of a rough surface (Bruneton, Neyret and Holzschuch 2010).
				float slopeDeviation = sqrt(0.5 * roughness);
				float3 reflected = reflect(-viewDir, normal);
				reflected.y = abs(reflected.y);
				if (roughness > 0.0)
				{
					float raised = min(sqrt(reflected.y * reflected.y + _RoughSkyLift * _RoughSkyLift * slopeDeviation * slopeDeviation), 1.0);
					float2 level = reflected.xz * (sqrt(1.0 - raised * raised) / max(length(reflected.xz), 1e-4));
					reflected = float3(level.x, raised, level.y);
				}

				half3 sky = FerrySimSkyColor((half3)reflected, 48.0, 0.45, 0.12);
				half fresnel = _FresnelF0 + (1.0h - _FresnelF0) * pow(1.0h - saturate(dot(normal, viewDir)), 5.0h);
				if (totalRoughness > 0.0)
				{
					// The mean is the rough surface's, over every slope at this pixel, drawn or not, so it is the same either
					// side of the clipmap fade (drawn facets tilted away are not hidden per pixel; the mean fresnel accounts
					// for that). The drawn normal still modulates it as Schlick's ratio, so wave faces keep their shading.
					float macroCosine = saturate(dot(up, viewDir));
					float totalDeviation = sqrt(0.5 * totalRoughness);
					float rough = _FresnelF0 + (1.0 - _FresnelF0) * pow(1.0 - macroCosine, 5.0 * exp(-2.69 * totalDeviation)) / (1.0 + 22.7 * pow(totalDeviation, 1.5));
					float smooth = _FresnelF0 + (1.0 - _FresnelF0) * pow(1.0 - macroCosine, 5.0);
					fresnel = (half)saturate(fresnel * rough / max(smooth, 1e-3));
				}

				float glintPower = _SunGlintPower / (1.0 + 0.5 * _SunGlintPower * roughness);
				float glintStrength = _SunGlintStrength * (glintPower + 2.0) / (_SunGlintPower + 2.0);
				half3 halfway = normalize(mainLight.direction + viewDir);
				half3 glint = mainLight.color * (half)(glintStrength * pow(saturate(dot(normal, halfway)), glintPower) * step(0.0h, dot(up, mainLight.direction)));

				half3 color = lerp(lit, sky, fresnel) + glint;
				half alpha = saturate(lerp(bodyAlpha, 1.0h, fresnel) + dot(glint, half3(0.3333h, 0.3333h, 0.3333h)));

				// Whitecap cover (Monahan and O'Muircheartaigh) where whitecaps are not drawn, as their mean; zero in calm air. Part
				// of the wind's statistical shading, so the roughness knob covers it too.
				float unresolvedFoam = _FerrySimSeaFoam.y > 0.0 && _FoamDiagnostic < 1.5 ? _FerrySimSeaDetailStreak.z * _WindRoughness : 0.0;

				// Foam: steep crests, the shoreline (thin water) when there are waves, and wakes. All zero with no sea.
				if (_WaterFlags.z > 0.5)
				{
					// Whitecaps (SeaWind, SeaFoamCalibration): crests now and 0.6 s and 1.2 s ago (foam trailing a breaking
					// crest, fainter), in drawn crest deviations, against the calibrated level shifted by world-fixed breakup
					// noise (the ripple map at 31 m and 89 m tiles, mean 0, deviation about 0.17) and down-wind streaks (the
					// streak layer, 70 m along the wind by 7 m across, deviation about 0.12). The breakup knob turns both down
					// (a little breakup noise stays) and blends to the level calibrated that way, so the cover stays the same. A crest-steepness floor keeps foam off slopes
					// too gentle to break. Shading only. SeaWind.FoamIntensity mirrors this: change both together.
					float crestFoam = 0.0;
					if (localDeviation > 1e-5 && _FerrySimSeaFoam.x < 1e5)
					{
						half2 coarse = SAMPLE_TEXTURE2D(_FerrySimWaterNormals, sampler_FerrySimWaterNormals, eastNorth / 31.0).rg;
						half2 broad = SAMPLE_TEXTURE2D(_FerrySimWaterNormals, sampler_FerrySimWaterNormals, eastNorth.yx / 89.0 + 0.37).rg;
						float breakup = clamp(((coarse.x * 2.0 - 1.0) + (broad.y * 2.0 - 1.0)) / 0.17, -3.5, 3.5);
						float2 downWind = dot(_FerrySimSeaWind.xy, _FerrySimSeaWind.xy) > 0.0 ? _FerrySimSeaWind.xy : float2(1.0, 0.0);
						float2 frame = float2(dot(rel, downWind), dot(rel, float2(-downWind.y, downWind.x)));
						half streakSample = SAMPLE_TEXTURE2D(_FerrySimWaterNormals, sampler_FerrySimWaterNormals, frame / FERRYSIM_SEA_STREAK + _FerrySimSeaDetailStreak.xy).r;
						float streak = clamp((streakSample * 2.0 - 1.0) / 0.12, -3.5, 3.5);
						float level = lerp(_FerrySimSeaFoam.w, _FerrySimSeaFoam.x, _FoamBreakup) - lerp(0.25, 0.4, _FoamBreakup) * breakup - _FoamBreakup * 0.6 * streak;
						float now = saturate((crests.x - level) / 0.35);
						float first = 0.85 * saturate((crests.y - level) / 0.35);
						float second = 0.7 * saturate((crests.z - level) / 0.35);
						float scale = sqrt(drawnShare) * input.fade;
						float steepest = max(crest, max(seaWind.x, seaWind.y));
						crestFoam = max(now, max(first, second)) * SeaSmoothStep(_FoamCrestStart * scale, _FoamCrestEnd * scale, steepest);
					}

					// Where most of the crest field is not drawn (short waves filtered with distance, the edge fade), drawn
					// whitecaps are too few: their mean cover, which the far patches draw, fills in for the share not drawn.
					float drawnFoam = saturate((drawnShare - 0.5) / 0.4) * input.fade;
					crestFoam = saturate(crestFoam * input.fade + unresolvedFoam * (1.0 - drawnFoam));

					float shoreFoam = (1.0 - saturate(thickness / max(_ShoreFoamThickness, 1e-3))) * saturate(energy / max(_ShoreFoamAmplitude, 1e-3));
					float foam = saturate(shoreFoam + SeaWake(rel).y * input.fade);
					half pattern = 0.5h * (rippleA.x + rippleB.y);
					foam *= saturate(0.65 + 2.5 * pattern);
					foam = _FoamDiagnostic > 1.5 ? 0.0 : max(foam, crestFoam);
					if (_FoamDiagnostic > 0.5)
					{
						return half4(crestFoam > 0.5 ? 1.0h : 0.0h, 1.0h, 0.0h, 1.0h);
					}

					half3 foamLit = _FoamColor.rgb * (SampleSH(up) + mainLight.color * saturate(dot(up, mainLight.direction)));
					color = lerp(color, foamLit, (half)foam);
					alpha = lerp(alpha, 1.0h, (half)foam);
				}
				else if (unresolvedFoam > 0.0)
				{
					// Far patches: whitecaps too small and far to draw, as their mean cover.
					half3 foamLit = _FoamColor.rgb * (SampleSH(up) + mainLight.color * saturate(dot(up, mainLight.direction)));
					color = lerp(color, foamLit, (half)unresolvedFoam);
					alpha = lerp(alpha, 1.0h, (half)unresolvedFoam);
				}

				color = MixFog(color, input.fogFactor);
				return half4(color, alpha);
			}
			ENDHLSL
		}
	}

	FallBack Off
}
