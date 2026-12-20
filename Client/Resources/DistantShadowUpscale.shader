Shader "Hidden/EngineFixes/DistantShadowUpscale"
{
    SubShader
    {
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            HLSLPROGRAM
            #pragma target 4.5
            #pragma only_renderers d3d11
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile __ QUARTER_DEPTH HALF_DEPTH
            #pragma multi_compile __ ENABLE_BLUR_MASK
            #include "UnityCG.cginc"

            // Clean-room /O3 replacement for EFT/DistantShadowUpscaleMask:
            //  - Fixes EFT's HALF_DEPTH center-tap bug (pos >> 2 -> pos >> 1).
            //  - Replaces 10x (4x4 unity_CameraInvProjection matmul + div) with LinearEyeDepth (1 mad + 1 rcp).
            //  - Eliminates all three dcl_indexableTemp GPU scratch arrays (x0[9], x1[9], x2[9]).
            //  - Clamps low-res neighborhood coordinates cleanly at screen edges.
            Texture2D<float> ShadowMaskLowRes;
            Texture2D<float> _LowResDepth;
            Texture2D<float> _CameraDepthTexture;
            Texture2D<float> _BlurMask;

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

            float FastLinearEyeDepth(float z)
            {
                return rcp(_ZBufferParams.z * z + _ZBufferParams.w);
            }

            void EvalNeighbor(
                int2 coord,
                float highResDepth,
                float diagBias,
                inout float accumDiff,
                inout float minDiff,
                inout int2 bestCoord)
            {
                float lowDepth = FastLinearEyeDepth(_LowResDepth.Load(int3(coord, 0)));
                float diff = abs(lowDepth - highResDepth);
                accumDiff += diff;
                if (diff < minDiff)
                {
                    minDiff = diff + diagBias;
                    bestCoord = coord;
                }
            }

            float4 Frag(Varying i) : SV_Target
            {
                int2 pos = int2(i.position.xy);

                #if defined(ENABLE_BLUR_MASK)
                    if (_BlurMask.Load(int3(pos, 0)) < 0.5)
                        discard;
                #endif

                #if defined(QUARTER_DEPTH) || defined(HALF_DEPTH)
                    float rawDepth = _CameraDepthTexture.Load(int3(pos, 0));
                    if (rawDepth <= 0.0)
                        return float4(1.0, 1.0, 1.0, 1.0);

                    float highResDepth = FastLinearEyeDepth(rawDepth);

                    uint lowW, lowH;
                    _LowResDepth.GetDimensions(lowW, lowH);
                    int2 maxLow = int2(lowW - 1u, lowH - 1u);

                    #if defined(QUARTER_DEPTH)
                        int2 base = min(pos >> 2, maxLow);
                    #else
                        int2 base = min(pos >> 1, maxLow);
                    #endif

                    int2 xm = max(base - int2(1, 0), int2(0, 0));
                    int2 xp = min(base + int2(1, 0), maxLow);
                    int2 ym = max(base - int2(0, 1), int2(0, 0));
                    int2 yp = min(base + int2(0, 1), maxLow);

                    float d0 = abs(FastLinearEyeDepth(_LowResDepth.Load(int3(base, 0))) - highResDepth);
                    float accumDiff = d0;
                    float minDiff = d0;
                    int2 bestCoord = base;

                    // Visit the 8 surrounding low-res neighbors in EFT's exact order & diagonal bias (1.5 m).
                    EvalNeighbor(int2(xp.x, base.y), highResDepth, 0.0, accumDiff, minDiff, bestCoord);
                    EvalNeighbor(int2(base.x, yp.y), highResDepth, 0.0, accumDiff, minDiff, bestCoord);
                    EvalNeighbor(int2(xp.x, yp.y),   highResDepth, 1.5, accumDiff, minDiff, bestCoord);
                    EvalNeighbor(int2(xp.x, ym.y),   highResDepth, 1.5, accumDiff, minDiff, bestCoord);
                    EvalNeighbor(int2(xm.x, base.y), highResDepth, 0.0, accumDiff, minDiff, bestCoord);
                    EvalNeighbor(int2(base.x, ym.y), highResDepth, 0.0, accumDiff, minDiff, bestCoord);
                    EvalNeighbor(int2(xm.x, ym.y),   highResDepth, 1.5, accumDiff, minDiff, bestCoord);
                    EvalNeighbor(int2(xm.x, yp.y),   highResDepth, 1.5, accumDiff, minDiff, bestCoord);

                    int2 finalCoord = (accumDiff < 1.5) ? base : bestCoord;
                    float mask = ShadowMaskLowRes.Load(int3(finalCoord, 0));
                    return float4(mask.xxx, 1.0);
                #else
                    float mask = ShadowMaskLowRes.Load(int3(pos, 0));
                    return float4(mask.xxx, 1.0);
                #endif
            }
            ENDHLSL
        }
    }
    Fallback Off
}
