using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.U2D;

namespace Potato;

// Masks with one range and one texture change the stencil at the same two points of the draw order, and each of them adds
// or takes one for every pixel. So one mask that holds all of their quads leaves the same stencil after both points.
internal sealed partial class DecoStore
{
    private const int GroupLimit = ushort.MaxValue / 4;

    private sealed class MaskGroup
    {
        internal readonly List<MaskRow> Rows = new();
        internal SpriteMask Mask;
        private Sprite sprite;
        // The rows of the last write by position, with the stamps and images that it had. Quads after them have no area.
        private Vector3[] points = Array.Empty<Vector3>();
        private MaskRow[] rows = Array.Empty<MaskRow>();
        private int[] stamps = Array.Empty<int>();
        private DecoBatch.Shape[] shapes = Array.Empty<DecoBatch.Shape>();
        private int used;
        private Vector2 origin;
        private bool shown;

        internal void Show(bool value)
        {
            if (shown != value) Mask.enabled = shown = value;
        }

        internal void Write(MaskRow first, Texture2D texture, Transform parent, Vector2 eye)
        {
            bool made = !Mask;
            if (made) Create(first, texture, parent);
            // Points near the origin keep their precision far away from the start of the chart.
            bool far = made || !((eye - origin).sqrMagnitude < 1024);
            if (far) origin = eye;
            // The manager may have moved too.
            var t = Mask.transform;
            var place = t.position;
            if (place.x != origin.x || place.y != origin.y) t.position = new Vector3(origin.x, origin.y, place.z);
            int count = Rows.Count;
            if (count > rows.Length) Reserve(Math.Min(GroupLimit, Math.Max(count, rows.Length * 2)));
            bool moved = false, images = false;
            for (int i = 0; i < count; i++)
            {
                var row = Rows[i];
                if (!far && ReferenceEquals(rows[i], row) && stamps[i] == row.Stamp) continue;
                row.Corners(origin, points, i * 4);
                (rows[i], stamps[i]) = (row, row.Stamp);
                moved = true;
                if (ReferenceEquals(shapes[i], row.Shape)) continue;
                shapes[i] = row.Shape;
                images = true;
            }
            if (count < used)
            {
                Array.Clear(points, count * 4, (used - count) * 4);
                Array.Clear(rows, count, used - count);
                moved = true;
            }
            used = count;
            if (moved)
                using (var data = new NativeArray<Vector3>(points, Allocator.Temp)) sprite.SetVertexAttribute(VertexAttribute.Position, data);
            if (!images) return;
            using var uv = new NativeArray<Vector2>(points.Length, Allocator.Temp);
            var u = uv;
            for (int i = 0; i < rows.Length; i++)
                if (shapes[i] is { } image) (u[i * 4], u[i * 4 + 1], u[i * 4 + 2], u[i * 4 + 3]) = (image.A, image.B, image.C, image.D);
            sprite.SetVertexAttribute(VertexAttribute.TexCoord0, uv);
        }

        // Making the mask takes about half a millisecond, so Bind does it for the groups that it can foresee.
        internal void Prepare(MaskRow first, Texture2D texture, Transform parent, int count)
        {
            if (Mask) return;
            Create(first, texture, parent);
            Reserve(count);
        }

        private void Create(MaskRow first, Texture2D texture, Transform parent)
        {
            var go = UnityEngine.Object.Instantiate(first.Mask.gameObject, parent, false);
            go.name = "Decoration masks";
            go.hideFlags = HideFlags.DontSave;
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            Mask = go.GetComponent<SpriteMask>();
            Mask.sharedMaterial = first.Mask.sharedMaterial;
            Mask.forceRenderingOff = false;
            Mask.enabled = shown = false;
            // Its size only keeps the mask in view. The points are written over it.
            sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f), .0001f, 0, SpriteMeshType.FullRect);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            Mask.sprite = sprite;
        }

        private void Reserve(int count)
        {
            points = new Vector3[count * 4];
            rows = new MaskRow[count];
            stamps = new int[count];
            shapes = new DecoBatch.Shape[count];
            used = 0;
            sprite.SetVertexCount(count * 4);
            using var indices = new NativeArray<ushort>(count * 6, Allocator.Temp);
            var n = indices;
            for (int i = 0, k = 0; i < count * 4; i += 4)
            {
                n[k++] = (ushort)i; n[k++] = (ushort)(i + 1); n[k++] = (ushort)(i + 2);
                n[k++] = (ushort)i; n[k++] = (ushort)(i + 2); n[k++] = (ushort)(i + 3);
            }
            using (var data = new NativeArray<Vector3>(points, Allocator.Temp)) sprite.SetVertexAttribute(VertexAttribute.Position, data);
            sprite.SetIndices(indices);
        }

        internal void Destroy()
        {
            if (Mask) UnityEngine.Object.DestroyImmediate(Mask.gameObject);
            if (sprite) UnityEngine.Object.Destroy(sprite);
        }
    }

    private readonly Dictionary<(long, long, Texture2D), MaskGroup> groupsOfMasks = new();

    private MaskGroup GroupOf(MaskRow row, Texture2D texture)
    {
        if (row.Home != null && ReferenceEquals(row.HomeTexture, texture)) return row.Home;
        var key = (row.Box.Back, row.Box.Front, texture);
        if (!groupsOfMasks.TryGetValue(key, out var group)) groupsOfMasks[key] = group = new();
        row.HomeTexture = texture;
        return row.Home = group;
    }

    private void PrepareGroups()
    {
        if (masks.Count < 2) return;
        foreach (var row in masks)
            if (DecoBatch.Image(states[row.Id].Sprite) is { } shape && shape.Texture) GroupOf(row, shape.Texture).Rows.Add(row);
        foreach (var pair in groupsOfMasks)
        {
            var group = pair.Value;
            if (group.Rows.Count > 1) group.Prepare(group.Rows[0], pair.Key.Item3, manager.transform, Math.Min(GroupLimit, group.Rows.Count));
            group.Rows.Clear();
        }
    }

    // Every row that draws is in Rows of its group, or draws by itself.
    private void MergeMasks(Vector2 eye)
    {
        foreach (var group in groupsOfMasks.Values) group.Rows.Clear();
        foreach (var row in masks)
        {
            row.Group = null;
            if (!row.Shown || row.Rests || !row.Plain || row.Shape is not { } shape || !shape.Texture) continue;
            // A point that is not finite could spoil the others.
            if (!DecoBatch.Finite(row.Box.Min.x + row.Box.Min.y + row.Box.Max.x + row.Box.Max.y)) continue;
            var group = GroupOf(row, shape.Texture);
            if (group.Rows.Count >= GroupLimit) continue;
            group.Rows.Add(row);
            row.Group = group;
        }
        foreach (var pair in groupsOfMasks)
        {
            var group = pair.Value;
            if (group.Rows.Count > 1) group.Write(group.Rows[0], pair.Key.Item3, manager.transform, eye);
            else if (group.Rows.Count == 1) group.Rows[0].Group = null;
            if (group.Mask) group.Show(group.Rows.Count > 1);
        }
    }

    private void DestroyGroups()
    {
        foreach (var group in groupsOfMasks.Values) group.Destroy();
        groupsOfMasks.Clear();
        foreach (var row in masks)
        {
            row.Group = row.Home = null;
            row.HomeTexture = null;
        }
    }
}
