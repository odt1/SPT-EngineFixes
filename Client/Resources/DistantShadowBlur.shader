Shader "Hidden/EngineFixes/DistantShadowBlur"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }
    SubShader
    {
        HLSLINCLUDE
        #include "UnityCG.cginc"

        // Clean-room /O3 replacement for EFT/DistantShadowBlur (Pass 0 = H-blur, Pass 1 = V-blur):
        //  - Replaces 16-28x (4x4 unity_CameraInvProjection matmul + div) per pixel with LinearEyeDepth (1 mad + 1 rcp).
        //  - Eliminates dcl_indexableTemp scratch arrays (x0, x1) and redundant pixel<->UV roundtrips.
        //  - Reads _MainTex and _CameraDepthTexture at exact matching clamped integer pixel coordinates.
        Texture2D _MainTex;
        Texture2D<float> _CameraDepthTexture;
        Texture2D<float> _BlurMask;
        float DSBlurThreshold;

        struct Input
        {
            float4 vertex : POSITION;
            float2 uv : TEXCOORD0;
        };

        struct Varying
        {
            float4 pos : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Varying Vert(Input v)
        {
            Varying o;
            o.pos = float4(v.vertex.xy, 0.5, v.vertex.w);
            o.uv = v.uv;
            return o;
        }

        float SampleBlurDepth(float rawDepth)
        {
            #if defined(DISTANT_SHADOW_FIX_GLOW)
                return rcp(_ZBufferParams.z * rawDepth + _ZBufferParams.w);
            #else
                return rawDepth;
            #endif
        }

        void AccumTap(
            int2 pos,
            int2 maxPos,
            int2 offset,
            float weight,
            float centerDepth,
            float threshold,
            inout float accum,
            inout float weightSum)
        {
            int2 tapPos = clamp(pos + offset, int2(0, 0), maxPos);
            float tapDepth = SampleBlurDepth(_CameraDepthTexture.Load(int3(tapPos, 0)));
            if (abs(tapDepth - centerDepth) < threshold)
            {
                accum += _MainTex.Load(int3(tapPos, 0)).x * weight;
                weightSum += weight;
            }
        }

        float4 RunDirectionalBlur(int2 pos, int2 axis)
        {
            #if defined(ENABLE_BLUR_MASK)
                if (_BlurMask.Load(int3(pos, 0)) < 0.5)
                    discard;
            #endif

            float rawCenter = _CameraDepthTexture.Load(int3(pos, 0));
            #if defined(DISTANT_SHADOW_FIX_GLOW) && !defined(ENABLE_BLUR_MASK)
                if (rawCenter <= 0.0)
                    return float4(1.0, 1.0, 1.0, 1.0);
            #endif

            uint texW, texH;
            _MainTex.GetDimensions(texW, texH);
            int2 maxPos = int2(texW - 1u, texH - 1u);

            float centerDepth = SampleBlurDepth(rawCenter);
            float threshold = DSBlurThreshold;

            const float centerWeight = 0.159577;
            float accum = _MainTex.Load(int3(pos, 0)).x * centerWeight;
            float weightSum = centerWeight;

            #if defined(REDUCE_SAMPLES)
                // EFT REDUCE_SAMPLES kernel: _radius = 300 * {+-0.004, +-0.012, +-0.020, +-0.028}
                // Nearest-pixel offsets: +-1, +-4, +-6, +-8 px.
                AccumTap(pos, maxPos, axis * -8, 0.004430, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -6, 0.021596, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -4, 0.077674, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -1, 0.147308, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  1, 0.147308, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  4, 0.077674, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  6, 0.021596, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  8, 0.004430, centerDepth, threshold, accum, weightSum);
            #else
                // EFT full kernel: _radius = 200 * {+-0.004, +-0.008, +-0.012, +-0.016, +-0.020, +-0.024, +-0.028}
                // Point-sampled offsets +-1.6 and +-2.4 both map to +-2 px (combined weight 0.115877 + 0.077674 = 0.193551).
                AccumTap(pos, maxPos, axis * -6, 0.004430, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -5, 0.008958, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -4, 0.021596, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -3, 0.044368, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -2, 0.193551, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis * -1, 0.147308, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  1, 0.147308, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  2, 0.193551, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  3, 0.044368, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  4, 0.021596, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  5, 0.008958, centerDepth, threshold, accum, weightSum);
                AccumTap(pos, maxPos, axis *  6, 0.004430, centerDepth, threshold, accum, weightSum);
            #endif

            float result = accum * rcp(weightSum);
            return float4(result.xxx, 1.0);
        }
        ENDHLSL

        // Pass 0: Horizontal bilateral blur
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            HLSLPROGRAM
            #pragma target 4.5
            #pragma only_renderers d3d11
            #pragma vertex Vert
            #pragma fragment FragH
            #pragma multi_compile __ ENABLE_BLUR_MASK
            #pragma multi_compile __ REDUCE_SAMPLES
            #pragma multi_compile __ DISTANT_SHADOW_FIX_GLOW

            float4 FragH(Varying i) : SV_Target
            {
                return RunDirectionalBlur(int2(i.pos.xy), int2(1, 0));
            }
            ENDHLSL
        }

        // Pass 1: Vertical bilateral blur
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            HLSLPROGRAM
            #pragma target 4.5
            #pragma only_renderers d3d11
            #pragma vertex Vert
            #pragma fragment FragV
            #pragma multi_compile __ ENABLE_BLUR_MASK
            #pragma multi_compile __ REDUCE_SAMPLES
            #pragma multi_compile __ DISTANT_SHADOW_FIX_GLOW

            float4 FragV(Varying i) : SV_Target
            {
                return RunDirectionalBlur(int2(i.pos.xy), int2(0, 1));
            }
            ENDHLSL
        }
    }
    Fallback Off
}
