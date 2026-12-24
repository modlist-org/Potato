// Direct3D 11 and Metal port of the SCAN variant of DecoQuad.glsl. Keep the two in step.
Shader "Hidden/Potato/DecoOpaque" {
    Properties { _MainTex ("_MainTex", 2D) = "white" {} }
    SubShader {
        Pass {
            Cull Off
            ZWrite Off
            ZTest Always
            HLSLPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma target 4.5
#pragma only_renderers d3d11 metal
Texture2D _MainTex;
float4 vert(float4 position : POSITION0) : SV_Position { return float4(position.xy, 0.5, 1.0); }
// One pixel per cell of a 64x64 grid. Alpha 1 means that all texels of the cell and their neighbours are opaque.
// Red 1 means that they are all transparent, also when the image repeats.
float4 frag(float4 position : SV_Position) : SV_Target0 {
    int2 size, cell = int2(position.xy);
    _MainTex.GetDimensions(size.x, size.y);
    int2 low = (cell * size >> 6) - 1, high = (cell + 1) * size + 63 >> 6;
    float least = low.x >= 0 && low.y >= 0 && high.x < size.x && high.y < size.y ? 1.0 : 0.0, most = 0.0;
    [loop] for (int y = low.y; y <= high.y; y++)
        [loop] for (int x = low.x; x <= high.x; x++) {
            int2 at = int2(x, y);
            at += at < 0 ? size : 0;
            at -= at >= size ? size : 0;
            float alpha = _MainTex.Load(int3(at, 0)).w;
            least = min(least, alpha);
            most = max(most, alpha);
            if (least < 1.0 && most > 0.0) return 0.0;
        }
    return float4(most == 0.0 ? 1.0 : 0.0, 0.0, 0.0, least == 1.0 ? 1.0 : 0.0);
}
            ENDHLSL
        }
    }
}
