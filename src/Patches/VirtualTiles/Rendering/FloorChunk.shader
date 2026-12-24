// Direct3D 11 and Metal port of FloorChunk.glsl. Keep the two files in step.
// Properties, tags and render state copy ADOFAI/FloorMesh. BuildPortable.py compiles this file with Unity.
Shader "Hidden/Potato/FloorChunk" {
    Properties {
        [Toggle] _Active ("Active", Float) = 1
        [Toggle] _IconFlipped ("IconFlipped", Float) = 0
        [Toggle] _AbsoluteInset ("AbsoluteInset", Float) = 0
        [Toggle] _Sprite ("Sprite", Float) = 0
        _TileScale ("TileScale", Float) = 1
        _PerlinScale ("PerlinScale", Float) = 1
        _PerlinStrength ("PerlinStrength", Float) = 1
        _ShadowTune ("ShadowTune", Float) = 1
        _Tint ("Tint", Color) = (1,1,1,1)
        _Color ("Color", Color) = (1,1,1,1)
        _CommentColor ("CommentColor", Color) = (0,0,0,0)
        _IconAngle ("IconAngle", Float) = 0
        _IconScale ("IconScale", Float) = 1
        _IconColor ("IconColor", Color) = (1,1,1,1)
        _UV2Offset ("UV2Offset", Vector) = (1,1,1,1)
        _Flash ("Flash", Float) = 0
        _FlashColor ("FlashColor", Float) = 0
        _TextureRatio ("TextureRatio", Float) = 1
        _Alpha ("Alpha", Float) = 1
        _ShadowColor ("ShadowColor", Color) = (1,1,1,1)
        _Inset ("Inset", Float) = 1
        _TileTex ("TileTex", 2D) = "white" {}
        [NoScaleOffset] _MainTex ("MainTex", 2D) = "white" {}
        [NoScaleOffset] _PerlinTex ("PerlinTex", 2D) = "white" {}
        [NoScaleOffset] _IconTex ("IconTex", 2D) = "white" {}
        [NoScaleOffset] _IconOutlineTex ("IconOutlineTex", 2D) = "white" {}
    }
    SubShader {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="False" "PreviewType"="Plane" "CanUseSpriteAtlas"="True" }
        Pass {
            Cull Off
            ZWrite Off
            Blend One OneMinusSrcAlpha
            HLSLPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma target 4.5
#pragma only_renderers d3d11 metal
#include "UnityShaderVariables.cginc"
            struct Varyings {
                float4 position : SV_Position;
                float2 edge : TEXCOORD0;
                float2 local : TEXCOORD1;
                nointerpolation float3 offset : TEXCOORD2;
                nointerpolation float4 tint : TEXCOORD3;
                nointerpolation int slot : TEXCOORD4;
            };
            struct Attributes {
                float4 position : POSITION0;
                float4 color : COLOR0;
                float4 uv : TEXCOORD0;
                float4 local : TEXCOORD1;
            };
            Varyings vert(Attributes v) {
                Varyings o;
                o.position = mul(unity_MatrixVP, mul(unity_ObjectToWorld, v.position));
                o.edge = v.uv.xy;
                o.local = v.local.xy;
                o.offset = float3(v.local.zw, v.uv.z);
                o.slot = int(v.uv.w);
                o.tint = v.color;
                return o;
            }
            float4 _TileTex_ST, _Tint, _ShadowColor, _IconColor, _CommentColor, _Color;
            float _Alpha, _TileScale, _TextureRatio, _PerlinScale, _PerlinStrength, _ShadowTune, _Inset;
            float _IconAngle, _IconScale;
            int _Active, _AbsoluteInset, _Sprite, _IconFlipped;
            Texture2D _MainTex, _PerlinTex, _TileTex, _IconTex;
            SamplerState sampler_MainTex, sampler_PerlinTex;
            SamplerState sampler_TileTex, sampler_IconTex;
            float4 frag(Varyings i) : SV_Target0 {
                [branch] if (i.slot < 0) {
                    uint id = uint(-1 - i.slot);
                    uint word = id / 24;
                    float4 bits = word < 4 ? _IconColor : word < 8 ? _CommentColor : _Color;
                    if ((int(bits[word % 4]) & (1 << int(id % 24))) == 0) discard;
                    float4 light = _IconTex.Sample(sampler_IconTex, i.edge) * i.tint;
                    return float4(light.rgb * light.a, light.a);
                }
                float4 paint = _IconFlipped != 0 && i.slot >= _IconAngle && i.slot <= _IconScale ? _IconColor : i.tint;
                [branch] if (i.edge.y > 1.0) {
                    float falloff = pow(2.0 - i.edge.y, 1.3);
                    return falloff * float4(paint.rgb * _ShadowColor.rgb, 1.0) * _ShadowColor.a * _Alpha * float(_Active) * paint.a;
                }
                float2 origin = _Sprite != 0 ? float2(0.5, 0.5) : _TileTex_ST.zw + i.offset.xy;
                float angle = _Sprite != 0 ? 0.0 : i.offset.z * 3.14152908;
                float c = cos(angle), s = sin(angle);
                float2 uv = origin + float2(c * i.local.x - s * i.local.y, c * i.local.y + s * i.local.x)
                                     / (_Sprite != 0 ? 1.0 : _TileScale);
                uv.y *= _TextureRatio;
                float4 border = float4(1.0, 1.0, 1.0, 1.0);
                [branch] if (_AbsoluteInset != 0 || _Inset < i.edge.y) border = _MainTex.Sample(sampler_MainTex, i.edge) * _Tint;
                float n = _PerlinTex.Sample(sampler_PerlinTex, origin + i.local / _PerlinScale).r * _PerlinStrength;
                border.rgb = min(border.rgb * _ShadowTune + n * n * n, 1.0);
                float4 tile = _TileTex.Sample(sampler_TileTex, uv) * paint * border;
                float alpha = tile.a * float(_Active) * (paint.a * _Alpha);
                return float4(tile.rgb * alpha, alpha);
            }
            ENDHLSL
        }
    }
}
