// Unity GLCore, transparent, premultiplied, Cull Off, ZWrite Off.
// Port of ADOFAI/FloorMesh with its per-floor uniforms read from one record per body or light.
// The arithmetic keeps the stock expression order. Record values are flat so that the GPU
// rounds each fragment exactly as a uniform. _CommentColor is editor-only and is zero here.
#ifdef VERTEX
#version 150
#extension GL_ARB_explicit_attrib_location : require
#extension GL_ARB_shading_language_420pack : enable
#extension GL_ARB_shader_storage_buffer_object : require
#extension GL_ARB_gpu_shader5 : enable
#extension GL_ARB_gpu_shader_fp64 : enable
struct FloorInstance {
    vec4 row0, row1, row2, color, shadow, iconColor, offset, icon, paint;
};
layout(std430, binding = 0) readonly buffer _PotatoData {
    FloorInstance _PotatoData_buf[];
};
uniform vec4 hlslcc_mtx4x4unity_ObjectToWorld[4], hlslcc_mtx4x4unity_MatrixVP[4];
in vec4 in_POSITION0, in_COLOR0, in_TEXCOORD0;
in vec2 in_TEXCOORD1;
out vec2 edge, local;
flat out vec4 tint, base, shadow, iconColor, offset, icon;
flat out vec2 paint;
flat out int flags;
void main() {
    FloorInstance r = _PotatoData_buf[int(in_TEXCOORD0.w)];
    flags = int(r.paint.z);
    edge = in_TEXCOORD0.xy;
    local = in_TEXCOORD1;
    base = r.color;
    tint.xyz = (vec3(r.icon.w) * ((-r.color.xyz) + vec3(1.0)) + r.color.xyz) * in_COLOR0.xyz;
    tint.w = in_COLOR0.w * r.color.w;
    shadow = r.shadow;
    iconColor = r.iconColor;
    offset = r.offset;
    icon = r.icon;
    paint = r.paint.xy;
    // One constant position gives every triangle of a hidden record zero area.
    if ((flags & 1) == 0) { gl_Position = vec4(2.0, 2.0, 2.0, 1.0); return; }
    // 4.4 transforms vertices in managed code. Mono evaluates that in double and rounds once.
#ifdef GL_ARB_gpu_shader_fp64
    dvec2 at = dvec2(in_POSITION0.xy);
    precise vec3 world = vec3(
        double(r.row0.x) * at.x + double(r.row0.y) * at.y + double(r.row0.w),
        double(r.row1.x) * at.x + double(r.row1.y) * at.y + double(r.row1.w),
        double(r.row2.x) * at.x + double(r.row2.y) * at.y + double(r.row2.w));
#else
    precise vec3 world = vec3(
        r.row0.x * in_POSITION0.x + r.row0.y * in_POSITION0.y + r.row0.w,
        r.row1.x * in_POSITION0.x + r.row1.y * in_POSITION0.y + r.row1.w,
        r.row2.x * in_POSITION0.x + r.row2.y * in_POSITION0.y + r.row2.w);
#endif
    vec4 p = world.yyyy * hlslcc_mtx4x4unity_ObjectToWorld[1];
    p = hlslcc_mtx4x4unity_ObjectToWorld[0] * world.xxxx + p;
    p = hlslcc_mtx4x4unity_ObjectToWorld[2] * world.zzzz + p;
    p = p + hlslcc_mtx4x4unity_ObjectToWorld[3];
    vec4 q = p.yyyy * hlslcc_mtx4x4unity_MatrixVP[1];
    q = hlslcc_mtx4x4unity_MatrixVP[0] * p.xxxx + q;
    q = hlslcc_mtx4x4unity_MatrixVP[2] * p.zzzz + q;
    gl_Position = hlslcc_mtx4x4unity_MatrixVP[3] * p.wwww + q;
}
#endif
#ifdef FRAGMENT
#version 150
#extension GL_ARB_explicit_attrib_location : require
uniform sampler2D _MainTex, _PerlinTex, _TileTex, _IconTex, _IconOutlineTex, _LightTex;
uniform vec4 _TileTex_ST, _Tint;
uniform float _Inset, _PerlinStrength, _PerlinScale, _TextureRatio;
uniform int _Active, _AbsoluteInset;
in vec2 edge, local;
flat in vec4 tint, base, shadow, iconColor, offset, icon;
flat in vec2 paint;
flat in int flags;
layout(location = 0) out vec4 SV_Target0;
void main() {
    if ((flags & 8) != 0) {
        vec4 light = texture(_LightTex, edge) * tint;
        SV_Target0 = vec4(light.rgb * light.a, light.a);
        return;
    }
    float alpha = offset.w, on = float(_Active);
    if (1.0 < edge.y) {
        float falloff = exp2(log2((-edge.y) + 2.0) * 1.29999995);
        vec4 c = falloff * vec4(base.xyz * shadow.xyz, 1.0);
        c = c * shadow.wwww;
        c = c * vec4(alpha);
        c = c * vec4(on);
        SV_Target0 = c * tint.wwww;
        return;
    }
    bool sprite = (flags & 2) != 0;
    vec2 origin = sprite ? vec2(0.5) : _TileTex_ST.zw;
    vec3 shift = sprite ? vec3(0.0) : offset.xyz;
    float scale = sprite ? 1.0 : paint.x;
    float angle = shift.z * 3.14152908;
    float s = sin(angle), c = cos(angle);
    vec2 cross = vec2(s) * local.yx;
    vec2 turned = vec2(local.x * c + (-cross.x), local.y * c + cross.y);
    origin = origin + shift.xy;
    vec2 uv = origin + turned / vec2(scale);
    uv.y = uv.y * _TextureRatio;
    vec4 border = vec4(1.0);
    if (_AbsoluteInset != 0 || _Inset < edge.y) border = texture(_MainTex, edge) * _Tint;
    float n = texture(_PerlinTex, origin + local / vec2(_PerlinScale)).x * _PerlinStrength;
    border.xyz = min(vec3(n * n) * vec3(n) + border.xyz * vec3(paint.y), vec3(1.0));
    vec4 tile = border * (texture(_TileTex, uv) * tint);
    float body = tile.w * on;

    s = sin(icon.x);
    c = cos(icon.x);
    cross = vec2(s) * local.yx;
    turned = vec2(local.x * c + (-cross.x), local.y * c + cross.y);
    vec2 span = turned / vec2(icon.y);
    vec2 at = span + vec2(0.5);
    at.x = float((flags >> 2) & 1) * ((-at.x) + ((-at.x) + 1.0)) + at.x;
    span.x = at.x + -0.5;
    float inside = 0.5 < abs(span.y) || 0.5 < abs(span.x) ? 0.0 : 1.0;
    // A floor without an icon would sample the all-zero tex_clear. Its bit is clear instead,
    // so it does not end a run of floors that share the other textures.
    vec4 art = texture(_IconTex, at) * float((flags >> 4) & 1) * iconColor;
    vec4 line = texture(_IconOutlineTex, at) * float((flags >> 5) & 1);
    vec4 artIn = vec4(inside) * art, lineIn = vec4(inside) * line;
    float cover = artIn.w * ((-line.w) * inside + 1.0) + lineIn.w;
    vec3 ink = vec3((-art.w) * inside + 1.0) * lineIn.xyz;
    ink = artIn.xyz * artIn.www + ink;
    float a = cover * ((-tile.w) * on + 1.0) + body;
    vec3 rgb = tile.xyz * vec3((-cover) + 1.0);
    rgb = ink * vec3(cover) + rgb;
    a = a * (tint.w * alpha);
    rgb = vec3(icon.z) * ((-rgb) + vec3(1.0)) + rgb;
    SV_Target0.xyz = vec3(a) * rgb;
    SV_Target0.w = a;
}
#endif
