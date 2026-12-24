// Direct3D 11 and Metal port of FloorInstance.glsl. Keep the two files in step.
// Properties, tags and render state copy ADOFAI/FloorMesh. BuildPortable.py compiles this file with Unity.
Shader "Hidden/Potato/FloorInstance" {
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
        _LightTex ("LightTex", 2D) = "white" {}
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
            struct FloorInstance {
                float4 row0, row1, row2, color, shadow, iconColor, offset, icon, paint;
            };
            struct Varyings {
                float4 position : SV_Position;
                float2 edge : TEXCOORD0;
                float2 local : TEXCOORD1;
                nointerpolation float4 tint : TEXCOORD2;
                nointerpolation float4 base : TEXCOORD3;
                nointerpolation float4 shadow : TEXCOORD4;
                nointerpolation float4 iconColor : TEXCOORD5;
                nointerpolation float4 offset : TEXCOORD6;
                nointerpolation float4 icon : TEXCOORD7;
                nointerpolation float2 paint : TEXCOORD8;
                nointerpolation int flags : TEXCOORD9;
            };
            StructuredBuffer<FloorInstance> _PotatoData;
            struct Attributes {
                float4 position : POSITION0;
                float4 color : COLOR0;
                float4 uv : TEXCOORD0;
                float2 local : TEXCOORD1;
            };
            Varyings vert(Attributes v) {
                FloorInstance r = _PotatoData[int(v.uv.w)];
                Varyings o;
                o.flags = int(r.paint.z);
                o.edge = v.uv.xy;
                o.local = v.local;
                o.base = r.color;
                o.tint.xyz = (r.icon.w * ((-r.color.xyz) + 1.0) + r.color.xyz) * v.color.xyz;
                o.tint.w = v.color.w * r.color.w;
                o.shadow = r.shadow;
                o.iconColor = r.iconColor;
                o.offset = r.offset;
                o.icon = r.icon;
                o.paint = r.paint.xy;
                // One constant position gives every triangle of a hidden record zero area.
                if ((o.flags & 1) == 0) { o.position = float4(2.0, 2.0, 2.0, 1.0); return o; }
                // GLSL uses doubles here. Doubles are optional in Direct3D 11 and absent in Metal.
                float3 world = float3(
                    r.row0.x * v.position.x + r.row0.y * v.position.y + r.row0.w,
                    r.row1.x * v.position.x + r.row1.y * v.position.y + r.row1.w,
                    r.row2.x * v.position.x + r.row2.y * v.position.y + r.row2.w);
                o.position = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(world, 1.0)));
                return o;
            }
            float4 _TileTex_ST, _Tint;
            float _Inset, _PerlinStrength, _PerlinScale, _TextureRatio;
            int _Active, _AbsoluteInset;
            Texture2D _MainTex, _PerlinTex, _TileTex;
            Texture2D _IconTex, _IconOutlineTex, _LightTex;
            SamplerState sampler_MainTex, sampler_PerlinTex, sampler_TileTex;
            SamplerState sampler_IconTex, sampler_IconOutlineTex, sampler_LightTex;
            float4 frag(Varyings i) : SV_Target0 {
                [branch] if ((i.flags & 8) != 0) {
                    float4 light = _LightTex.Sample(sampler_LightTex, i.edge) * i.tint;
                    return float4(light.rgb * light.a, light.a);
                }
                float alpha = i.offset.w, on = float(_Active);
                [branch] if (1.0 < i.edge.y) {
                    float falloff = exp2(log2((-i.edge.y) + 2.0) * 1.29999995);
                    float4 fade = falloff * float4(i.base.xyz * i.shadow.xyz, 1.0);
                    fade = fade * i.shadow.wwww;
                    fade = fade * alpha;
                    fade = fade * on;
                    return fade * i.tint.wwww;
                }
                bool sprite = (i.flags & 2) != 0;
                float2 origin = sprite ? float2(0.5, 0.5) : _TileTex_ST.zw;
                float3 shift = sprite ? float3(0.0, 0.0, 0.0) : i.offset.xyz;
                float scale = sprite ? 1.0 : i.paint.x;
                float angle = shift.z * 3.14152908;
                float s = sin(angle), c = cos(angle);
                float2 swing = s * i.local.yx;
                float2 turned = float2(i.local.x * c + (-swing.x), i.local.y * c + swing.y);
                origin = origin + shift.xy;
                float2 uv = origin + turned / scale;
                uv.y = uv.y * _TextureRatio;
                float4 border = float4(1.0, 1.0, 1.0, 1.0);
                [branch] if (_AbsoluteInset != 0 || _Inset < i.edge.y) border = _MainTex.Sample(sampler_MainTex, i.edge) * _Tint;
                float n = _PerlinTex.Sample(sampler_PerlinTex, origin + i.local / _PerlinScale).x * _PerlinStrength;
                border.xyz = min((n * n) * n + border.xyz * i.paint.y, 1.0);
                float4 tile = border * (_TileTex.Sample(sampler_TileTex, uv) * i.tint);
                float body = tile.w * on;

                s = sin(i.icon.x);
                c = cos(i.icon.x);
                swing = s * i.local.yx;
                turned = float2(i.local.x * c + (-swing.x), i.local.y * c + swing.y);
                float2 span = turned / i.icon.y;
                float2 at = span + 0.5;
                at.x = float((i.flags >> 2) & 1) * ((-at.x) + ((-at.x) + 1.0)) + at.x;
                span.x = at.x + -0.5;
                float inside = 0.5 < abs(span.y) || 0.5 < abs(span.x) ? 0.0 : 1.0;
                float4 art = _IconTex.Sample(sampler_IconTex, at) * float((i.flags >> 4) & 1) * i.iconColor;
                float4 outline = _IconOutlineTex.Sample(sampler_IconOutlineTex, at) * float((i.flags >> 5) & 1);
                float4 artIn = inside * art, outlineIn = inside * outline;
                float cover = artIn.w * ((-outline.w) * inside + 1.0) + outlineIn.w;
                float3 ink = ((-art.w) * inside + 1.0) * outlineIn.xyz;
                ink = artIn.xyz * artIn.www + ink;
                float a = cover * ((-tile.w) * on + 1.0) + body;
                float3 rgb = tile.xyz * ((-cover) + 1.0);
                rgb = ink * cover + rgb;
                a = a * (i.tint.w * alpha);
                rgb = i.icon.z * ((-rgb) + 1.0) + rgb;
                return float4(a * rgb, a);
            }
            ENDHLSL
        }
    }
}
