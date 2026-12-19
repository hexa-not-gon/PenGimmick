// ペンのインク用シェーダー
// パーティクルの頂点カラーに「色」ではなく (色相, 彩度, 明度, 透明度) を入れておき、
// ここで HSV→RGB に変換する。粒ごとに値を持つので、あとから色を変えても書いた線の色は変わらない。
Shader "PenGimmick/Ink"
{
    Properties
    {
        [Toggle] _UseProps ("Use Properties (pen tip preview)", Float) = 0
        _Hue ("Hue", Range(0, 1)) = 0
        _Sat ("Saturation", Range(0, 1)) = 0
        _Val ("Value", Range(0, 1)) = 1
        _Alpha ("Alpha", Range(0, 1)) = 1
        [Toggle] _VertexLinear ("Vertex color is converted to linear by Unity", Float) = 1
        _ColorFloor ("Vertex HSV Floor (encoded as floor + (1 - floor) * v)", Range(0, 0.9)) = 0.4
        _Boost ("Brightness Boost", Range(1, 4)) = 1
        [Toggle] _Checker ("Show Alpha with Checker (opaque)", Float) = 0
        _CheckerScale ("Checker Scale (around, along)", Vector) = (8, 6, 0, 0)
        [Enum(Off, 0, On, 1)] _ZWrite ("ZWrite", Float) = 0
        [Toggle] _Disc ("Round Dot (particle billboard)", Float) = 0
        _StencilRef ("Stencil Bit", Float) = 128
        [Enum(UnityEngine.Rendering.CompareFunction)] _StencilComp ("Stencil Comp", Float) = 8
        [Enum(UnityEngine.Rendering.StencilOp)] _StencilPass ("Stencil Pass", Float) = 0
        _TagScale ("Stroke Tag per Radian", Float) = 2048
        _K ("Hidden Range Count", Float) = 0
        _A1 ("Hidden 1 From", Float) = 0
        _B1 ("Hidden 1 To", Float) = 0
        _A2 ("Hidden 2 From", Float) = 0
        _B2 ("Hidden 2 To", Float) = 0
        _A3 ("Hidden 3 From", Float) = 0
        _B3 ("Hidden 3 To", Float) = 0
        _A4 ("Hidden 4 From", Float) = 0
        _B4 ("Hidden 4 To", Float) = 0
        _A5 ("Hidden 5 From", Float) = 0
        _B5 ("Hidden 5 To", Float) = 0
        _A6 ("Hidden 6 From", Float) = 0
        _B6 ("Hidden 6 To", Float) = 0
        _A7 ("Hidden 7 From", Float) = 0
        _B7 ("Hidden 7 To", Float) = 0
        _A8 ("Hidden 8 From", Float) = 0
        _B8 ("Hidden 8 To", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" "VRCFallback"="UnlitTransparent" }
        Cull Off

        CGINCLUDE
            #include "UnityCG.cginc"

            float _UseProps, _Hue, _Sat, _Val, _Alpha, _VertexLinear, _ColorFloor, _Boost, _Checker, _Disc;
            float4 _CheckerScale;
            float _TagScale, _K;
            float _A1, _B1, _A2, _B2, _A3, _B3, _A4, _B4, _A5, _B5, _A6, _B6, _A7, _B7, _A8, _B8;

            struct appdata
            {
                float4 vertex : POSITION;
                float4 color  : COLOR;
                float3 uv     : TEXCOORD0; // xy = UV, z = 粒の回転（線の番号）
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos   : SV_POSITION;
                float4 color : COLOR;
                float2 uv    : TEXCOORD0;
                float  vis   : TEXCOORD1;  // 1 = 表示, 0 = 取り消し済み・区切りの粒
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float3 HsvToRgb(float3 c)
            {
                float3 p = abs(frac(c.xxx + float3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0);
                return c.z * lerp(1.0, saturate(p - 1.0), c.y);
            }

            // 線の番号 tag が i 番目の隠す範囲に入っているか（i が使っている数 _K を超えたら無効）
            float InRange(float tag, float i, float a, float b)
            {
                return (i <= _K + 0.5 && tag >= a - 0.5 && tag <= b + 0.5) ? 1.0 : 0.0;
            }

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color;
                o.uv = v.uv.xy;
                float tag = round(v.uv.z * _TagScale);
                float hidden = 0;
                if (tag > 0.5 && _K > 0.5)
                {
                    hidden += InRange(tag, 1, _A1, _B1);
                    hidden += InRange(tag, 2, _A2, _B2);
                    hidden += InRange(tag, 3, _A3, _B3);
                    hidden += InRange(tag, 4, _A4, _B4);
                    hidden += InRange(tag, 5, _A5, _B5);
                    hidden += InRange(tag, 6, _A6, _B6);
                    hidden += InRange(tag, 7, _A7, _B7);
                    hidden += InRange(tag, 8, _A8, _B8);
                }
                // 区切りの粒（透明度 0）につながる部分は丸ごと消す。補間で 1 未満になる所を捨てるので、
                // 線の端がにじむ（フェードする）ことも、区切りの粒の太さに引っ張られることもない
                float gap = (_UseProps < 0.5 && v.color.a < 0.5 / 255.0) ? 1.0 : 0.0;
                o.vis = (hidden > 0.5 || gap > 0.5) ? 0.0 : 1.0;
                return o;
            }

            float4 frag (v2f i) : SV_Target
            {
                float4 d = i.color;
            #ifndef UNITY_COLORSPACE_GAMMA
                // リニア空間のプロジェクトでは Unity が頂点カラーをリニアに変換して渡すので、元の値に戻す
                if (_VertexLinear > 0.5) d.rgb = LinearToGammaSpace(d.rgb);
            #endif
                // 粒の色は 0 付近の目の粗さを避けるため底上げして入れてある（生成スクリプトの ColorFloor）。元の値に戻す
                d.rgb = saturate((d.rgb - _ColorFloor) / (1.0 - _ColorFloor));
                if (_UseProps > 0.5) d = float4(_Hue, _Sat, _Val, _Alpha);

                float3 rgb = HsvToRgb(saturate(d.rgb)) * _Boost;
                float a = saturate(d.a);
                clip(i.vis - 0.99); // 取り消した線・区切りは描かない（隣とのつなぎ目も含めて消す）
                if (_Disc > 0.5)
                {
                    // 粒を丸い点として描く（線の始まりと終わりの丸い端になる）。縁は 1 ピクセルぼかす
                    float r = length(i.uv - 0.5) * 2.0;
                    clip(1.0 - r);
                    a *= saturate((1.0 - r) / max(fwidth(r), 1e-4));
                }
                if (_Checker > 0.5)
                {
                    // 市松模様の上に色を重ねて、透明度が見て分かるようにする（結果は不透明）
                    float2 c = floor(i.uv * _CheckerScale.xy);
                    float3 checker = fmod(c.x + c.y, 2.0) < 0.5 ? 0.9 : 0.45;
                    rgb = lerp(checker, rgb, a);
                    a = 1.0;
                }
            #ifndef UNITY_COLORSPACE_GAMMA
                rgb = GammaToLinearSpace(rgb);
            #endif
                return float4(rgb, a);
            }

            // 深度だけ書く: 不透明なインク（透明度 100%）の所だけ。後から描かれる半透明の鏡などに上塗りされないようにする
            float4 fragDepth (v2f i) : SV_Target
            {
                clip(i.vis - 0.99);
                clip((_UseProps > 0.5 ? _Alpha : i.color.a) - 0.99);
                if (_Disc > 0.5) clip(0.95 - length(i.uv - 0.5) * 2.0);
                return 0;
            }
        ENDCG

        // 1: 深度（色は書かない）
        Pass
        {
            ColorMask 0
            ZWrite On
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragDepth
            #pragma multi_compile_instancing
            ENDCG
        }

        // 2: 色
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite [_ZWrite]
            // 線（リボン）が描いた所に印を付け、丸い点は印のない所（線の外にはみ出す端の半円）だけに描く。
            // 点が線や点に重なって二重に塗られ、半透明のときに端だけ濃くなるのを防ぐ
            Stencil { Ref [_StencilRef] ReadMask [_StencilRef] WriteMask [_StencilRef] Comp [_StencilComp] Pass [_StencilPass] }
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            ENDCG
        }
    }
}
