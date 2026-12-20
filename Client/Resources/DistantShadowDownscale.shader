Shader "Hidden/EngineFixes/DistantShadowDownscale"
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

            // Clean-room /O3 replacement for EFT/DistantShadowDownscaleDepth.
            // Preserves EFT's checkerboard min/max depth reduction for bilateral upsampling
            // while eliminating /Od integer divide/multiply overhead.
            Texture2D<float> _CameraDepthTexture;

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
                uint2 pos = uint2(i.position.xy);
                bool pickMin = ((pos.x ^ pos.y) & 1u) != 0u;

                #if defined(HALF_DEPTH)
                    uint2 p = pos << 1u;
                    float d0 = _CameraDepthTexture.Load(int3(p.x,      p.y,      0));
                    float d1 = _CameraDepthTexture.Load(int3(p.x + 1u, p.y,      0));
                    float d2 = _CameraDepthTexture.Load(int3(p.x + 1u, p.y + 1u, 0));
                    float d3 = _CameraDepthTexture.Load(int3(p.x,      p.y + 1u, 0));
                    float mn = min(min(d0, d1), min(d2, d3));
                    float mx = max(max(d0, d1), max(d2, d3));
                    float res = pickMin ? mn : mx;
                #elif defined(QUARTER_DEPTH)
                    uint2 p = pos << 2u;
                    // Sub-block (0,0): max
                    float d00 = max(
                        max(_CameraDepthTexture.Load(int3(p.x,      p.y,      0)),
                            _CameraDepthTexture.Load(int3(p.x + 1u, p.y,      0))),
                        max(_CameraDepthTexture.Load(int3(p.x + 1u, p.y + 1u, 0)),
                            _CameraDepthTexture.Load(int3(p.x,      p.y + 1u, 0))));
                    // Sub-block (2,0): min
                    float d10 = min(
                        min(_CameraDepthTexture.Load(int3(p.x + 2u, p.y,      0)),
                            _CameraDepthTexture.Load(int3(p.x + 3u, p.y,      0))),
                        min(_CameraDepthTexture.Load(int3(p.x + 3u, p.y + 1u, 0)),
                            _CameraDepthTexture.Load(int3(p.x + 2u, p.y + 1u, 0))));
                    // Sub-block (0,2): min
                    float d01 = min(
                        min(_CameraDepthTexture.Load(int3(p.x,      p.y + 2u, 0)),
                            _CameraDepthTexture.Load(int3(p.x + 1u, p.y + 2u, 0))),
                        min(_CameraDepthTexture.Load(int3(p.x + 1u, p.y + 3u, 0)),
                            _CameraDepthTexture.Load(int3(p.x,      p.y + 3u, 0))));
                    // Sub-block (2,2): max
                    float d11 = max(
                        max(_CameraDepthTexture.Load(int3(p.x + 2u, p.y + 2u, 0)),
                            _CameraDepthTexture.Load(int3(p.x + 3u, p.y + 2u, 0))),
                        max(_CameraDepthTexture.Load(int3(p.x + 3u, p.y + 3u, 0)),
                            _CameraDepthTexture.Load(int3(p.x + 2u, p.y + 3u, 0))));

                    float mn = min(min(d00, d10), min(d01, d11));
                    float mx = max(max(d00, d10), max(d01, d11));
                    float res = pickMin ? mn : mx;
                #else
                    float res = _CameraDepthTexture.Load(int3(pos, 0));
                #endif

                return float4(res.xxx, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
