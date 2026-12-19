// ペン本体用シェーダー（1 マテリアルで軸・輪・窓・ペン先を描き分ける）
// UV2.x に部位番号: 0 = 軸, 1 = 輪, 2 = 窓, 3 = ペン先の球
// ペン先の球は頂点がすべて中心にあり、法線方向に _TipSize/2 だけ広げて大きさを変える
Shader "PenGimmick/PenBody"
{
    Properties
    {
        _BodyColor ("Body Color", Color) = (0.08, 0.08, 0.1, 1)
        _RingColor ("Ring Color", Color) = (0.75, 0.75, 0.8, 1)
        _Hue ("Hue", Range(0, 1)) = 0
        _Sat ("Saturation", Range(0, 1)) = 0
        _Val ("Value", Range(0, 1)) = 1
        _Alpha ("Alpha", Range(0, 1)) = 1
        _TipSize ("Tip Size (m)", Float) = 0.006
        _CheckerScale ("Checker Scale (around, along)", Vector) = (8, 14, 0, 0)
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" "VRCFallback"="Unlit" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            #include "Lighting.cginc"

            float4 _BodyColor, _RingColor, _CheckerScale;
            float _Hue, _Sat, _Val, _Alpha, _TipSize;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv     : TEXCOORD0;
                float2 part   : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos    : SV_POSITION;
                float2 uv     : TEXCOORD0;
                float  part   : TEXCOORD1;
                float3 normal : TEXCOORD2;
                float3 wpos   : TEXCOORD3;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float3 HsvToRgb(float3 c)
            {
                float3 p = abs(frac(c.xxx + float3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0);
                return c.z * lerp(1.0, saturate(p - 1.0), c.y);
            }

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float4 p = v.vertex;
                if (v.part.x > 2.5) p.xyz += v.normal * (_TipSize * 0.5);
                o.pos = UnityObjectToClipPos(p);
                o.wpos = mul(unity_ObjectToWorld, p).xyz;
                o.normal = UnityObjectToWorldNormal(v.normal);
                o.uv = v.uv;
                o.part = v.part.x;
                return o;
            }

            float4 frag (v2f i) : SV_Target
            {
                // 窓とペン先: 今の色を市松模様の上に重ねる（透明度が見て分かる）
                if (i.part > 1.5)
                {
                    float3 rgb = HsvToRgb(saturate(float3(_Hue, _Sat, _Val)));
                    float2 c = floor(i.uv * _CheckerScale.xy);
                    float3 checker = fmod(c.x + c.y, 2.0) < 0.5 ? 0.9 : 0.45;
                    rgb = lerp(checker, rgb, saturate(_Alpha));
                #ifndef UNITY_COLORSPACE_GAMMA
                    rgb = GammaToLinearSpace(rgb);
                #endif
                    return float4(rgb, 1);
                }

                // 軸と輪: 簡単なライティング（拡散 + 鏡面 + 環境光）
                float3 albedo = i.part > 0.5 ? _RingColor.rgb : _BodyColor.rgb;
                float3 n = normalize(i.normal);
                // ライトの無いワールドでも NaN にならないよう少しずらす
                float3 l = normalize(_WorldSpaceLightPos0.xyz + float3(0, 1e-4, 0));
                float3 vdir = normalize(_WorldSpaceCameraPos - i.wpos);
                float3 h = normalize(l + vdir);
                float diff = saturate(dot(n, l));
                float spec = pow(saturate(dot(n, h)), 48.0) * (i.part > 0.5 ? 1.0 : 0.5);
                float3 col = albedo * (_LightColor0.rgb * diff + ShadeSH9(float4(n, 1)))
                           + _LightColor0.rgb * spec;
                return float4(col, 1);
            }
            ENDCG
        }
    }
}
