using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using UnityEngine;

namespace Potato;

internal sealed class FloorTemplateCache
{
    internal sealed class Template
    {
        internal readonly Vector3[] Vertices;
        internal readonly Color[] Colors;
        internal readonly Vector2[] UV0, UV1, Polygon;
        internal readonly int[] Indices;
        internal Bounds Bounds;
        internal bool Valid { get; private set; } = true;
        internal int Bytes => 256 + 28 * Vertices.Length + 8 * Polygon.Length + 4 * Indices.Length;

        internal Template(int count, Vector2[] polygon, int[] indices, Color[] colors = null)
        {
            Vertices = new Vector3[count];
            Colors = colors ?? new Color[count];
            UV0 = new Vector2[count];
            UV1 = new Vector2[count];
            Polygon = polygon;
            Indices = indices;
            for (int i = 0; i < indices.Length; i++)
                if ((uint)indices[i] >= count) Valid = false;
        }

        internal void Set(int i, Vector2 xy, Vector2 uv)
        {
            Vertices[i] = xy;
            Colors[i] = Color.white;
            UV0[i] = uv;
            UV1[i] = xy;
            if (!float.IsFinite(xy.x) || !float.IsFinite(xy.y) || !float.IsFinite(uv.x) || !float.IsFinite(uv.y))
                Valid = false;
            if (i == 0) Bounds = new Bounds(xy, Vector3.zero);
            else Bounds.Encapsulate((Vector3)xy);
        }
    }

    private readonly struct Key : IEquatable<Key>
    {
        private readonly int a, b, w, l, points, flags;
        private static unsafe int Bits(float value) => *(int*)&value;

        internal Key(float entry, float exit, float width, float length, int curvature, bool sprite, bool hex, bool inset)
        {
            a = Bits(entry); b = Bits(exit); w = Bits(width); l = Bits(length); points = curvature;
            flags = (sprite ? 1 : 0) | (hex ? 2 : 0) | (inset ? 4 : 0);
        }

        public bool Equals(Key k) => a == k.a && b == k.b && w == k.w && l == k.l && points == k.points && flags == k.flags;
        public override bool Equals(object other) => other is Key k && Equals(k);
        public override int GetHashCode() => unchecked(((((a * 397 ^ b) * 397 ^ w) * 397 ^ l) * 397 ^ points) * 397 ^ flags);
    }

    internal const int Capacity = 16384;
    private const int ByteLimit = 32 * 1024 * 1024, MissLimit = 32;
    private readonly Dictionary<Key, LinkedListNode<(Key Key, Template Mesh)>> lookup = new(1024);
    private readonly LinkedList<(Key Key, Template Mesh)> recent = new();
    private readonly List<int> indices = new(1024);
    // Floors are white. One array for each vertex count saves a third of a cached shape.
    private static readonly Dictionary<int, Color[]> whites = new();
    private int bytes, misses;
    internal readonly Template Simple = Quad(new Rect(-.5f, -.5f, 1, 1), new Rect(.5f, 0, 0, 0));

    // Only managed polygon math runs on this receiver. No Awake, UpdateMesh, cache key or native Mesh.
    // Bind per generation so the installed geometry hooks run.
    private readonly FloorMesh scratch = (FloorMesh)FormatterServices.GetUninitializedObject(typeof(FloorMesh));
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private readonly Action<FloorMesh, float, float, float, float, int> positions =
        (Action<FloorMesh, float, float, float, float, int>)typeof(FloorMesh).GetMethod("GetPositions", Instance)
            .CreateDelegate(typeof(Action<FloorMesh, float, float, float, float, int>));
    private static readonly FieldInfo insetFlag = typeof(FloorMesh).GetField("useFInset2", Instance);
    private static readonly FieldInfo[] rings = Fields(Static, "mainPolygon0", "mainPolygon1", "mainPolygon2", "mainPolygon3",
        "cwShadowPolygon0", "cwShadowPolygon1", "ccwShadowPolygon0", "ccwShadowPolygon1");
    private static readonly FieldInfo[] connections = Fields(Static, "mainPolygon0Conn", "mainPolygon1Conn",
        "mainPolygon2Conn", "cwShadowPolygonConn", "ccwShadowPolygonConn");
    private static readonly FieldInfo[] distances = Fields(Instance, "insetDistance0", "insetDistance1", "insetDistance2");
    private static readonly FieldInfo overlap = typeof(FloorMesh).GetField("pathOverlaps", Instance);
    private static readonly FieldInfo spikes = typeof(FloorMesh).GetField("cornerRaysIntersectBeforeSpikes", Instance);
    private static readonly FieldInfo diamond = typeof(FloorMesh).GetField("diamondShadowOuterVertexDistance", Static);
    private readonly List<Vector2>[] points = new List<Vector2>[8];
    private readonly Func<FloorMesh, float, float, float> corner =
        (Func<FloorMesh, float, float, float>)typeof(FloorMesh).GetMethod("SmallestAngleBetweenTwoAngles", Instance)
            .CreateDelegate(typeof(Func<FloorMesh, float, float, float>));
    private float cornerAngle;
    internal int Epoch { get; private set; }
    internal bool Deferred { get; private set; }

    private static FieldInfo[] Fields(BindingFlags flags, params string[] names) =>
        Array.ConvertAll(names, name => typeof(FloorMesh).GetField(name, flags));

    internal void BeginPass()
    {
        misses = 0;
        Deferred = false;
        // Sample the game's corner calculation so live geometry changes invalidate cached meshes.
        float angle = corner(scratch, 0, Mathf.PI * .75f);
        if (angle == cornerAngle) return;
        cornerAngle = angle;
        Epoch++;
        lookup.Clear();
        recent.Clear();
        bytes = 0;
    }

    internal Template Get(float entry, float exit, float width, float length, int curvature,
        bool sprite, bool hex, bool inset, bool priority = true)
    {
        var key = new Key(entry, exit, width, length, curvature, sprite, hex, inset);
        if (lookup.TryGetValue(key, out var node))
        {
            if (recent.First != node)
            {
                recent.Remove(node);
                recent.AddFirst(node);
            }
            return node.Value.Mesh;
        }
        if (!priority && misses++ >= MissLimit)
        {
            Deferred = true;
            return Simple;
        }
        if (curvature is < 3 or > 256) throw new ArgumentOutOfRangeException(nameof(curvature));
        indices.Clear();
        var mesh = hex ? Hex(length) : sprite ? Quad(new Rect(-.5f, -.5f, 1, 1), new Rect(-.5f, -.5f, 1, 1)) :
            Polygon(entry, exit, width, length, curvature, inset);
        while (lookup.Count >= Capacity || bytes + mesh.Bytes > ByteLimit)
        {
            var old = recent.Last.Value;
            lookup.Remove(old.Key);
            bytes -= old.Mesh.Bytes;
            recent.RemoveLast();
        }
        lookup.Add(key, recent.AddFirst((key, mesh)));
        bytes += mesh.Bytes;
        return mesh;
    }

    private static Color[] White(int count)
    {
        if (whites.TryGetValue(count, out var colors)) return colors;
        colors = new Color[count];
        colors.AsSpan().Fill(Color.white);
        return whites[count] = colors;
    }

    internal static Template Quad(Rect xy, Rect uv)
    {
        var mesh = new Template(4, new Vector2[4], new[] { 0, 2, 1, 0, 3, 2 });
        for (int i = 0; i < 4; i++)
        {
            bool right = i == 0 || i == 3, top = i < 2;
            mesh.Polygon[i] = new Vector2(right ? xy.xMax : xy.xMin, top ? xy.yMax : xy.yMin);
            mesh.Set(i, mesh.Polygon[i], new Vector2(right ? uv.xMax : uv.xMin, top ? uv.yMax : uv.yMin));
        }
        return mesh;
    }

    private Template Hex(float length)
    {
        for (int offset = 0; offset <= 12; offset += 12) Knit(offset, 6, 6, null);
        var mesh = new Template(24, new Vector2[6], indices.ToArray());
        for (int i = 0; i < 24; i++)
        {
            float angle = Mathf.PI / 2f + Mathf.PI / 3f * (i % 6);
            float radius = i >= 18 ? length + .11f : i >= 6 && i < 12 ? 0 : length;
            var v = new Vector2(Mathf.Cos(angle) * radius, Mathf.Sin(angle) * radius);
            mesh.Set(i, v, new Vector2(.5f, i >= 18 ? 2 : i >= 6 && i < 12 ? 0 : 1));
            if (i < 6) mesh.Polygon[i] = v;
        }
        return mesh;
    }

    // GetPositions replaces some of its static lists. Snapshot them synchronously on the game thread.
    private Template Polygon(float entry, float exit, float width, float length, int curvature, bool inset)
    {
        insetFlag.SetValue(scratch, inset);
        positions(scratch, entry * Mathf.Deg2Rad, exit * Mathf.Deg2Rad, width, length, curvature);
        int count = 0;
        for (int i = 0; i < rings.Length; i++)
        {
            points[i] = (List<Vector2>)rings[i].GetValue(null);
            count += points[i].Count;
        }
        int offset = 0, connection = 0;
        for (int i = 0; i < points.Length; i++)
        {
            if (i is 0 or 1 or 2 or 4 or 6)
            {
                var links = (List<int>)connections[connection++].GetValue(null);
                Knit(offset, points[i].Count, points[i + 1].Count, links);
                if (i == 1 && links.Count != 0 && (bool)overlap.GetValue(scratch) && !(bool)spikes.GetValue(scratch))
                {
                    int start = offset + points[1].Count, last = start + points[2].Count - 1;
                    Triangle(start - 1, last, start);
                    Triangle(start - 1, start, offset);
                    for (int j = 1; j <= 3; j++) Triangle(start - 1, last - j, last - j + 1);
                }
            }
            offset += points[i].Count;
        }
        var mesh = new Template(count, points[0].ToArray(), indices.ToArray(), White(count));
        float y = 1, d = (float)diamond.GetValue(null);
        int vertex = 0;
        for (int i = 0; i < points.Length; i++)
        {
            if (i is > 0 and < 4) y -= (float)distances[i - 1].GetValue(scratch) / width;
            if (i >= 4) y = i % 2 == 0 ? 2 : 1;
            if (i == 6 && d > 0) y -= d;
            for (int j = 0; j < points[i].Count; j++)
            {
                bool tip = i == 6 && d > 0 && (j == 0 || j == 2);
                mesh.Set(vertex++, points[i][j], new Vector2(.5f, tip ? 1 : y));
            }
        }
        return mesh;
    }

    private void Knit(int offset, int count, int inner, List<int> links)
    {
        int n = links?.Count ?? count;
        for (int i = 0; i < count && i < n; i++)
        {
            int a = links == null ? i : links[i];
            if (a > 10000) continue;
            int b = links == null ? (i + 1) % n : links[(i + 1) % n];
            int next = offset + (i + 1) % count;
            Triangle(offset + i, offset + count + a, next);
            if (a != b && b >= 0) Triangle(next, offset + count + a, offset + count + (a + 1) % inner);
        }
    }

    private void Triangle(int a, int b, int c)
    {
        indices.Add(a); indices.Add(b); indices.Add(c);
    }
}
