// Joins consecutive pixel-local camera filters into one pass. Each original pass stores 8-bit colour,
// so Store repeats that rounding between steps. Expressions keep the order of the game's own GLCore programs.
// HEAD selects a first filter that may read any pixel of the source: 0 none, 1 TV_80, 2 Sharpen, 3 the last pass of VideoBloom.
// Rain and FishEye are absent because no port matched them exactly.
#ifdef VERTEX
#version 150
#extension GL_ARB_explicit_attrib_location : require
uniform vec4 hlslcc_mtx4x4unity_ObjectToWorld[4];
uniform vec4 hlslcc_mtx4x4unity_MatrixVP[4];
in vec4 in_POSITION0;
in vec2 in_TEXCOORD0;
out vec2 vs_TEXCOORD0;
vec4 u_xlat0;
vec4 u_xlat1;
void main()
{
    vs_TEXCOORD0.xy = in_TEXCOORD0.xy;
    u_xlat0 = in_POSITION0.yyyy * hlslcc_mtx4x4unity_ObjectToWorld[1];
    u_xlat0 = hlslcc_mtx4x4unity_ObjectToWorld[0] * in_POSITION0.xxxx + u_xlat0;
    u_xlat0 = hlslcc_mtx4x4unity_ObjectToWorld[2] * in_POSITION0.zzzz + u_xlat0;
    u_xlat0 = u_xlat0 + hlslcc_mtx4x4unity_ObjectToWorld[3];
    u_xlat1 = u_xlat0.yyyy * hlslcc_mtx4x4unity_MatrixVP[1];
    u_xlat1 = hlslcc_mtx4x4unity_MatrixVP[0] * u_xlat0.xxxx + u_xlat1;
    u_xlat1 = hlslcc_mtx4x4unity_MatrixVP[2] * u_xlat0.zzzz + u_xlat1;
    gl_Position = hlslcc_mtx4x4unity_MatrixVP[3] * u_xlat0.wwww + u_xlat1;
}

#endif
#ifdef FRAGMENT
#version 150
#extension GL_ARB_explicit_attrib_location : require
#extension GL_ARB_gpu_shader5 : require
#define HEAD 0
uniform vec4 _Head[2];
// Operation, then its value and time.
uniform vec4 _Steps[8];
uniform float _Count;
uniform sampler2D _MainTex;
in vec2 vs_TEXCOORD0;
layout(location = 0) out vec4 SV_Target0;

#define _TimeX _Head[0].x
#if HEAD == 1
#define _ScreenResolution _Head[1]
vec4 Head()
{
    vec2 uv = vs_TEXCOORD0.xy;
    precise vec3 w = uv.yyx * vec3(21.0, 29.0, 16.0);
    precise vec2 p = fma(vec2(_TimeX), vec2(0.300000012, 0.699999988), w.xy);
    precise float a = uv.y * 31.0;
    a = fma(_TimeX, 0.330000013, a);
    a = a + 0.300000012;
    precise float b = sin(p.y) * sin(p.x);
    b = sin(a) * b;
    precise vec2 q;
    q.x = 0.0;
    precise vec2 k = uv + vec2(0.00100000005);
    q.x = fma(fma(b, 0.00170000002, 0.0250000004), 0.75, k.x);
    q.y = -0.0149999997 + k.y;
    precise vec2 o;
    o.x = fma(b, 0.00170000002, uv.x) + 0.00100000005;
    o.y = uv.y + 0.00100000005;
    precise vec3 t = texture(_MainTex, o).xyz;
    precise vec3 c = fma(texture(_MainTex, q).xyz, vec3(0.0799999982, 0.0500000007, 0.0799999982), t);
    c = c + vec3(0.0500000007);
    precise vec3 d = c * c;
    d = d * 0.400000006;
    c = clamp(fma(c, vec3(0.600000024), d), 0.0, 1.0);
    precise vec2 m = vec2(1.0) - uv;
    precise float v = uv.y * w.z;
    v = m.x * v;
    v = m.y * v;
    v = log2(v) * 0.300000012;
    c = exp2(v) * c;
    precise float l = uv.y * _ScreenResolution.y;
    l = fma(l, 1.5, _TimeX * 3.5);
    l = fma(sin(l), 0.349999994, 0.349999994);
    l = log2(l) * 1.70000005;
    c = c * vec3(3.66000009, 2.94000006, 2.66000009);
    c = fma(exp2(l), 0.699999988, 0.400000006) * c;
    precise vec2 e = _TimeX * vec2(2.5999999, 110.0);
    precise float f = sin(fma(uv.y, 6.0, e.x)) + 1.95000005;
    f = min(floor(f), 1.10000002);
    f = fma(sin(e.y), 0.00999999978, f * 0.25);
    c = fma(vec3(f), c, c);
    bool outside = uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0;
    return vec4(outside ? vec3(0.0) : c, 1.0);
}
#elif HEAD == 2
#define _Value _Head[0].y
#define _Value2 _Head[0].z
#define _ScreenResolution _Head[1]
vec4 Head()
{
    vec2 uv = vs_TEXCOORD0.xy;
    precise vec4 d = vec2(_Value2 / _ScreenResolution.x, 0.0).xyyx;
    precise vec4 p = d + uv.xyxy, n = -d + uv.xyxy;
    precise vec4 c = texture(_MainTex, uv);
    precise vec4 l = texture(_MainTex, n.xy), b = texture(_MainTex, n.zw);
    precise vec4 r = texture(_MainTex, p.xy), t = texture(_MainTex, p.zw);
    precise vec4 sum = t + (b + (r + (l + c)));
    sum = sum * _Value;
    precise vec4 x = fma(c * _Value, vec4(9.0), c);
    x = fma(-sum, vec4(1.80000007), x);
    vec4 low = min(t, min(b, min(r, min(l, c))));
    vec4 high = max(t, max(b, max(r, max(l, c))));
    return min(high, max(x, low));
}
#elif HEAD == 3
uniform sampler2D _MediumBloom;
uniform sampler2D _LargeBloom;
vec4 Head()
{
    vec4 a = texture(_LargeBloom, vs_TEXCOORD0.xy);
    a = a * _Head[1];
    a = a * _Head[0].yyyy;
    vec4 b = texture(_MediumBloom, vs_TEXCOORD0.xy);
    b = b * _Head[1];
    a = b * _Head[0].xxxx + a;
    b = texture(_MainTex, vs_TEXCOORD0.xy);
    if (_Head[0].z == 0.0) return a + b;
    vec4 c = a + b;
    a = (-b) * a + c;
    return max(a, b);
}
#endif

// The colour a later pass samples after v was written to an 8-bit target. Measured on NVIDIA; checked at startup.
vec4 Store(vec4 v)
{
    precise vec4 r = ceil(floor(clamp(v, 0.0, 1.0) * 4096.0) * (255.0 / 4096.0) - 0.5);
    precise vec4 z = r * 0.00392156862745098;
    precise vec4 e = fma(vec4(-255.0), z, r);
    z = fma(e, vec4(0.00392156862745098), z);
    return z;
}

vec4 Step(vec4 a, vec4 s)
{
    int op = int(s.x);
    precise vec4 r = a;
    if (op <= 2)
    {
        precise float g = dot(a.xyz, vec3(0.222000003, 0.707000017, 0.0710000023));
        precise vec3 d = (-a.xyz) + vec3(g);
        r.xyz = fma(d, s.yyy, a.xyz);
        if (op == 1) r.xyz = fma(s.yyy, vec3(0.437000006, 0.171000004, 0.0780000016), r.xyz);
        r.w = 1.0;
    }
    else if (op == 3)
    {
        precise vec3 d = a.xyz + vec3(-0.5, -0.5, -0.5);
        r.xyz = fma(d, s.yyy, vec3(0.5, 0.5, 0.5));
        r.w = 1.0;
    }
    else if (op == 4)
    {
        precise vec3 x;
        precise vec2 z;
        x.xy = vs_TEXCOORD0.xy + vec2(4.0, 4.0);
        x.x = x.y * x.x;
        x.x = x.x * s.z;
        x.xyz = x.xxx * vec3(10.0, 0.769230783, 0.08130081);
        z.xy = floor(x.yz);
        x.xy = fma(-z.xy, vec2(13.0, 123.0), x.xx);
        x.xy = x.xy + vec2(1.0, 1.0);
        x.x = x.y * x.x;
        z.x = x.x * 100.0;
        z.x = floor(z.x);
        x.x = fma(-z.x, 0.00999999978, x.x);
        x.x = x.x + -0.00499999989;
        r = fma(x.xxxx, s.yyyy, a);
    }
    else if (op == 5)
    {
        // One direction of the blur at size 0: five reads of the same pixel.
        precise vec3 x = a.xyz + a.xyz;
        x = a.xyz + x;
        x = a.xyz + x;
        x = a.xyz + x;
        r.xyz = x * vec3(0.200000003, 0.200000003, 0.200000003);
        r.w = 1.0;
    }
    return r;
}

void main()
{
#if HEAD == 0
    vec4 c = texture(_MainTex, vs_TEXCOORD0.xy);
#else
    vec4 c = Head();
#endif
    int count = int(_Count);
    for (int i = 0; i < count; i++)
    {
        // The last colour goes to the real target, which rounds it as before.
        if (HEAD != 0 || i != 0) c = Store(c);
        c = Step(c, _Steps[i]);
    }
    SV_Target0 = c;
}

#endif
