// Properties, tags and render state copy Hidden/BlendModes/VisualDeco/Grab. BuildPortable.py compiles this file with Unity.
Shader "Hidden/Potato/DecoModern" {
    Properties {
        _MainTex ("_MainTex", 2D) = "white" {}
        _Tex1 ("_Tex1", 2D) = "white" {}
        _Tex2 ("_Tex2", 2D) = "white" {}
        _Tex3 ("_Tex3", 2D) = "white" {}
        _Tex4 ("_Tex4", 2D) = "white" {}
        _Tex5 ("_Tex5", 2D) = "white" {}
        _Tex6 ("_Tex6", 2D) = "white" {}
        _Tex7 ("_Tex7", 2D) = "white" {}
        _Cells ("_Cells", 2D) = "black" {}
        _Color ("Color", Color) = (1,1,1,1)
        _Opacity ("Opacity", Float) = 1
        _Tile ("Tile", Vector) = (1,1,0,0)
    }
    SubShader {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "PreviewType"="Plane" }
        Pass {
            Cull Back
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma target 4.5
#pragma only_renderers d3d11 metal
#define MODERN 1
#define BLEND 0
#include "DecoQuad.hlsl"
            ENDHLSL
        }
    }
}
