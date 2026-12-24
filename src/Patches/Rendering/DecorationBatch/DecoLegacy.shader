// Properties, tags and render state copy Sprites/Tile. BuildPortable.py compiles this file with Unity, and again
// as DecoBlend1 to DecoBlend6 with BLEND set.
Shader "Hidden/Potato/DecoLegacy" {
    Properties {
        [PerRendererData] _MainTex ("_MainTex", 2D) = "white" {}
        [PerRendererData] _Tex1 ("_Tex1", 2D) = "white" {}
        [PerRendererData] _Tex2 ("_Tex2", 2D) = "white" {}
        [PerRendererData] _Tex3 ("_Tex3", 2D) = "white" {}
        [PerRendererData] _Tex4 ("_Tex4", 2D) = "white" {}
        [PerRendererData] _Tex5 ("_Tex5", 2D) = "white" {}
        [PerRendererData] _Tex6 ("_Tex6", 2D) = "white" {}
        [PerRendererData] _Tex7 ("_Tex7", 2D) = "white" {}
        _Cells ("_Cells", 2D) = "black" {}
        _Color ("Tint", Color) = (1,1,1,1)
        RepeatX ("RepeatX", Float) = 1
        RepeatY ("RepeatY", Float) = 1
        // 8 is Always, so the default draws unmasked.
        _StencilComp ("_StencilComp", Float) = 8
    }
    SubShader {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" "PreviewType"="Plane" "CanUseSpriteAtlas"="True" }
        Pass {
            Cull Off
            ZWrite Off
            Blend One OneMinusSrcAlpha
            // Sprite mask test as Unity sets it on a SpriteRenderer.
            Stencil { Ref 1 ReadMask 127 WriteMask 0 Comp [_StencilComp] }
            HLSLPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma target 4.5
#pragma only_renderers d3d11 metal
#define MODERN 0
#define BLEND 0
#include "DecoQuad.hlsl"
            ENDHLSL
        }
    }
}
