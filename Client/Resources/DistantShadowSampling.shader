Shader "Hidden/EngineFixes/DistantShadowSampling"
{
    SubShader
    {
        // Pass 0: Compute distant shadow mask (replaces EFT/DistantShadowComputeMask pass 0).
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            HLSLPROGRAM
            #pragma target 4.5
            #pragma only_renderers d3d11
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile __ LOWRES_DEPTH
            #pragma multi_compile __ DISTANT_SHADOWS_BLEND
            #pragma multi_compile __ ENABLE_PARALLAX
            #pragma multi_compile __ USE_GAUSS_DISTRIBUTION
            #pragma multi_compile __ RENDER_FOR_SCOPE
            #include "UnityCG.cginc"

            // Clean-room /O3 replacement for EFT/DistantShadowComputeMask pass 0:
            //  - Skips pure sky pixels (depth <= 0 in reversed-Z) and out-of-frustum pixels.
            //    Never skips near-foreground geometry because SHADOWS_SPLIT_SPHERES uses min(globalShadow, shadow) at all depths.
            //  - Replaces 50x (4x4 matmul + div + 4K fetch) FindOccluder with wave-uniform sub-texel skip
            //    and 12-step orthographic incremental march (0 matmuls/divides in loop).
            //  - Uses CPU-precomputed rotated offsets and normalized weights (0 exp()/div per pixel).
            Texture2D<float> _CameraDepthTexture, _LowResDepth;
            Texture2D<float> GlobalShadowSampled, GlobalShadowSampled2;
            SamplerState sampler_GlobalShadowSampled, sampler_GlobalShadowSampled2;
            float4x4 GlobalShadowWorldToScreen, GlobalShadowWorldToScreen2;
            float4 GlobalShadowL0, GlobalShadowL1, GlobalShadowL0Old;
            float4 GlobalShadowSettings, GlobalShadowTexelSize, GlobalShadowProj;
            float ParallaxSearchMul;
            int _FTFX_DSCount;
            float _EF_DSInvCount;
            // .xy = unrotated offset in texels, .z = uniform normalized weight (1 / count)
            float4 _FTFX_DSTaps[25];
            // .xy = rotated Gaussian offset in texels, .z = normalized Gaussian weight
            float4 _EF_DSGaussTaps[25];
            #if defined(RENDER_FOR_SCOPE)
                StructuredBuffer<float2> HaltonOffsets;
            #endif

            struct Input
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varying
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varying Vert(Input i)
            {
                Varying o;
                o.position = float4(i.vertex.xy, 0.5, i.vertex.w);
                o.uv = i.uv;
                return o;
            }

            float EvaluateShadow(float3 world, float3 oldLight, float4x4 projection, bool previous)
            {
                float4 proj0 = mul(projection, float4(world, 1.0));
                float3 p0 = proj0.xyz * rcp(proj0.w);

                #if defined(RENDER_FOR_SCOPE)
                    float2 filterPad = 2.6 * GlobalShadowTexelSize.xy;
                #else
                    float2 filterPad = 3.5 * GlobalShadowTexelSize.xy;
                #endif

                #if defined(ENABLE_PARALLAX)
                    // Wave-uniform sun drift check: skip parallax search completely when stationary
                    // or when the maximum possible shadow shift is strictly sub-texel (< 0.1 texels).
                    float3 diff = GlobalShadowL1.xyz - oldLight;
                    float diffLenSq = dot(diff, diff);
                    if (diffLenSq > 1e-12 && ParallaxSearchMul > 0.0)
                    {
                        float3 direction = GlobalShadowL1.xyz * (1.0 + sqrt(diffLenSq)) - oldLight;
                        float3 dDir = mul((float3x3)projection, direction);
                        float3 totalStep = dDir * ParallaxSearchMul;
                        float maxZRange = 1.0 + abs(totalStep.z);
                        float2 maxUvShift = abs(dDir.xy) * (0.5 * maxZRange);
                        float2 maxUvShiftTx = maxUvShift * GlobalShadowTexelSize.zw;
                        float maxDepthShift = abs(dDir.z) * maxZRange;

                        if (max(maxUvShiftTx.x, maxUvShiftTx.y) >= 0.1 || maxDepthShift >= 0.00005)
                        {
                            float2 uvCheck = p0.xy * 0.5 + 0.5;
                            float2 totalPad = filterPad + maxUvShift;
                            if (any(uvCheck + totalPad < 0.0) || any(uvCheck - totalPad > 1.0))
                                return 1.0;

                            // Orthographic incremental march (midpoint rule, 12 steps):
                            // GlobalShadowWorldToScreen is strictly orthographic (row 3 == 0,0,0,1),
                            // avoiding 50 matrix multiplies and 50 divisions per pixel.
                            float3 dp = totalStep * (1.0 / 12.0);
                            float3 p = p0 + dp * 0.5;
                            float sum = 0.0;
                            float count = 0.0;
                            [unroll] for (int s = 0; s < 12; s++)
                            {
                                float2 suv = p.xy * 0.5 + 0.5;
                                float occ = previous
                                    ? GlobalShadowSampled2.SampleLevel(sampler_GlobalShadowSampled2, suv, 0)
                                    : GlobalShadowSampled.SampleLevel(sampler_GlobalShadowSampled, suv, 0);
                                if (occ < p.z)
                                {
                                    sum += p.z - occ;
                                    count += 1.0;
                                }
                                p += dp;
                            }
                            if (count > 0.0)
                                p0 += dDir * (sum / count);
                        }
                    }
                #endif

                float2 uv = p0.xy * 0.5 + 0.5;
                if (any(uv + filterPad < 0.0) || any(uv - filterPad > 1.0))
                    return 1.0;

                float zBiased = p0.z + GlobalShadowSettings.y;
                float visSum = 0.0;

                [loop] for (int i = 0; i < _FTFX_DSCount; i++)
                {
                    #if defined(RENDER_FOR_SCOPE)
                        float2 offset = HaltonOffsets[i] * 2.5 * GlobalShadowTexelSize.xy;
                        float weight = _EF_DSInvCount;
                    #elif defined(USE_GAUSS_DISTRIBUTION)
                        float3 tap = _EF_DSGaussTaps[i].xyz;
                        float2 offset = tap.xy * GlobalShadowTexelSize.xy;
                        float weight = tap.z;
                    #else
                        float3 tap = _FTFX_DSTaps[i].xyz;
                        float2 offset = tap.xy * GlobalShadowTexelSize.xy;
                        float weight = tap.z;
                    #endif

                    float2 tapUV = uv + offset;
                    float depth = previous
                        ? GlobalShadowSampled2.SampleLevel(sampler_GlobalShadowSampled2, tapUV, 0)
                        : GlobalShadowSampled.SampleLevel(sampler_GlobalShadowSampled, tapUV, 0);
                    bool lit = (depth < zBiased) || any(abs(tapUV - 0.5) > 0.5);
                    visSum += lit ? weight : 0.0;
                }

                return saturate(visSum);
            }

            float4 Frag(Varying i) : SV_Target
            {
                #if defined(LOWRES_DEPTH)
                    float depth = _LowResDepth.Load(int3(i.position.xy, 0));
                #else
                    float depth = _CameraDepthTexture.Load(int3(i.position.xy, 0));
                #endif

                // Reversed-Z sky early-out: unrendered skybox pixels (depth == 0) cannot receive terrain shadows.
                if (depth <= 0.0)
                    return float4(1.0, 1.0, 1.0, 1.0);

                float4 clip = float4(float3(i.uv.x, 1.0 - i.uv.y, 1.0 - depth) * 2.0 - 1.0, 1.0);
                float4 view = mul(unity_CameraInvProjection, clip);
                view.xyz *= rcp(view.w);
                view.z = -view.z;
                float3 world = mul(unity_CameraToWorld, float4(view.xyz, 1.0)).xyz;

                float visibility = EvaluateShadow(world, GlobalShadowL0.xyz, GlobalShadowWorldToScreen, false);
                #if defined(DISTANT_SHADOWS_BLEND)
                    float blend = saturate(GlobalShadowProj.z);
                    if (blend < 0.999)
                    {
                        float prevVis = EvaluateShadow(world, GlobalShadowL0Old.xyz, GlobalShadowWorldToScreen2, true);
                        visibility = lerp(prevVis, visibility, blend);
                    }
                #endif

                return float4(visibility.xxx, 1.0);
            }
            ENDHLSL
        }

        // Pass 1: Build full-res blur/upscale active mask (_BlurMask, replaces EFT/DistantShadowComputeMask pass 1).
        // Supports BOTH QUARTER_DEPTH (1 gather = 8x8 full-res footprint) and HALF_DEPTH (4 contiguous gathers = 8x8 full-res footprint).
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            HLSLPROGRAM
            #pragma target 4.5
            #pragma only_renderers d3d11
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile __ QUARTER_DEPTH HALF_DEPTH

            Texture2D<float> ShadowMaskLowRes;
            SamplerState my_linear_clamp_sampler;

            struct Input
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varying
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varying Vert(Input i)
            {
                Varying o;
                o.position = float4(i.vertex.xy, 0.5, i.vertex.w);
                o.uv = i.uv;
                return o;
            }

            float4 Frag(Varying i) : SV_Target
            {
                float2 uv = float2(i.uv.x, 1.0 - i.uv.y);

                #if defined(HALF_DEPTH)
                    uint w, h;
                    ShadowMaskLowRes.GetDimensions(w, h);
                    float2 texel = rcp(float2(w, h));
                    float4 g0 = ShadowMaskLowRes.GatherRed(my_linear_clamp_sampler, uv + float2(-texel.x, -texel.y));
                    float4 g1 = ShadowMaskLowRes.GatherRed(my_linear_clamp_sampler, uv + float2( texel.x, -texel.y));
                    float4 g2 = ShadowMaskLowRes.GatherRed(my_linear_clamp_sampler, uv + float2(-texel.x,  texel.y));
                    float4 g3 = ShadowMaskLowRes.GatherRed(my_linear_clamp_sampler, uv + float2( texel.x,  texel.y));
                    float4 m4 = min(min(g0, g1), min(g2, g3));
                    float minVal = min(min(m4.x, m4.y), min(m4.z, m4.w));
                #else
                    float4 g = ShadowMaskLowRes.GatherRed(my_linear_clamp_sampler, uv);
                    float minVal = min(min(g.x, g.y), min(g.z, g.w));
                #endif

                float active = (minVal > 0.89) ? 0.0 : 1.0;
                return float4(active.xxxx);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
