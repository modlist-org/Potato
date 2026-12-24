using System;
using UnityEngine;

namespace Potato;

// The rectangle is a screen-aligned box projected onto the track plane. Its world AABB is broad phase only.
internal readonly struct TileIntersection
{
    private readonly Vector2 a, b, c, d;
    internal readonly Rect Bounds;

    internal TileIntersection(Vector2 point) : this(point, point, point, point) { }

    internal TileIntersection(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        this.a = a; this.b = b; this.c = c; this.d = d;
        var lo = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
        var hi = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
        Bounds = Rect.MinMaxRect(lo.x, lo.y, hi.x, hi.y);
    }

    private static double Cross(Vector2 p, Vector2 q, Vector2 r) =>
        ((double)q.x - p.x) * (r.y - p.y) - ((double)q.y - p.y) * (r.x - p.x);

    private static bool Intersect(Vector2 p, Vector2 q, Vector2 r, Vector2 s) =>
        Math.Max(p.x, q.x) >= Math.Min(r.x, s.x) && Math.Max(r.x, s.x) >= Math.Min(p.x, q.x) &&
        Math.Max(p.y, q.y) >= Math.Min(r.y, s.y) && Math.Max(r.y, s.y) >= Math.Min(p.y, q.y) &&
        Cross(p, q, r) * Cross(p, q, s) <= 0 && Cross(r, s, p) * Cross(r, s, q) <= 0;

    private static Vector2 Local(Vector2 p, in Matrix4x4 m, double det)
    {
        double x = (double)p.x - m.m03, y = (double)p.y - m.m13;
        return new Vector2((float)((m.m11 * x - m.m01 * y) / det), (float)((m.m00 * y - m.m10 * x) / det));
    }

    internal bool Hits(Vector2[] polygon, in Matrix4x4 matrix)
    {
        double det = (double)matrix.m00 * matrix.m11 - (double)matrix.m10 * matrix.m01;
        if (polygon.Length < 3 || det == 0 || !double.IsFinite(det)) return false;
        var p = Local(a, matrix, det);
        if (!float.IsFinite(p.x) || !float.IsFinite(p.y)) return false;
        bool rect = Bounds.width > 0 || Bounds.height > 0;
        var q = rect ? Local(b, matrix, det) : p;
        var r = rect ? Local(c, matrix, det) : p;
        var s = rect ? Local(d, matrix, det) : p;
        var last = polygon[polygon.Length - 1];
        if (rect && Cross(p, q, r) != 0)
        {
            double sign = Math.Sign(Cross(p, q, r));
            if (Cross(p, q, last) * sign >= 0 && Cross(q, r, last) * sign >= 0 &&
                Cross(r, s, last) * sign >= 0 && Cross(s, p, last) * sign >= 0) return true;
        }
        bool inside = false;
        foreach (var v in polygon)
        {
            double side = Cross(last, v, p);
            if (side == 0 && p.x >= Math.Min(last.x, v.x) && p.x <= Math.Max(last.x, v.x) &&
                p.y >= Math.Min(last.y, v.y) && p.y <= Math.Max(last.y, v.y)) return true;
            if ((last.y > p.y) != (v.y > p.y) && (side > 0) == (v.y > last.y)) inside = !inside;
            if (rect && (Intersect(last, v, p, q) || Intersect(last, v, q, r) ||
                         Intersect(last, v, r, s) || Intersect(last, v, s, p))) return true;
            last = v;
        }
        return inside;
    }
}
