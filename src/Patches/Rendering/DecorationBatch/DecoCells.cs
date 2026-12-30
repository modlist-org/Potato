using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// Marks the cells of each image that hold only transparent texels. DecoQuad looks there first and reads the large image
// only where something can show. The result is what the stock shader writes for a transparent texel, so no pixel changes.
internal static partial class DecoBatch
{
    // One block of 64x64 cells per image. Both shader sources use eight bits for the column.
    private const int CellColumns = 256, CellLines = 4, CellLimit = CellColumns * CellLines;
    private static bool emptyCells;
    private static int cellColumns;
    private static RenderTexture cells;

    private struct CellMeta
    {
        internal bool Ready, AllEmpty, HasTrim;
        internal RectInt Trim;
        internal RectInt[] Opaque;
        internal uint[] Filled;
    }

    // By instance ID, because a reference from here would keep textures that the game has dropped. The editor scans the images
    // of a chart once, and Play finds them here.
    private static readonly Dictionary<int, int> cellSlots = new();
    private static readonly Dictionary<int, CellMeta> cellMeta = new();
    private static int cellRequests;

    private static void CreateCells(DecoStore store)
    {
        // Forced anisotropic filtering reads texels beyond the neighbours that the scan covers.
        if (!ProgramReady() || !emptyCells || SystemInfo.maxTextureSize < CellColumns * OpaqueCells ||
            (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0 ||
            QualitySettings.anisotropicFiltering == AnisotropicFiltering.ForceEnable)
        {
            ReleaseCells();
            return;
        }
        var images = new Dictionary<int, Texture2D>();
        var kept = new HashSet<int>();
        for (int id = 0; id < store.Count; id++)
        {
            if (!rows[id].Owned || store.At(id).Sprite is not { } sprite || !sprite) continue;
            var texture = sprite.texture;
            int key = texture.GetInstanceID();
            if (!cellSlots.ContainsKey(key)) images[key] = texture;
            else if (cellMeta.ContainsKey(key)) kept.Add(key);
        }
        if (cells && (!cells.IsCreated() || cellColumns + images.Count > CellLimit && images.Count != 0 && kept.Count * 2 < cellColumns))
        {
            // Another chart. Its images need the room, and the ones that both show are scanned again. In a chart with more images
            // than the sheet holds, a new one is drawn from all of its pixels instead.
            ReleaseCells();
            CreateCells(store);
            return;
        }
        if (!cells) cells = new RenderTexture(CellColumns * OpaqueCells, CellLines * OpaqueCells, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
            { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
        if (!cells.IsCreated() && !cells.Create())
        {
            ReleaseCells();
            return;
        }
        // Scan here, before Play. An image that a later event brings in is scanned when it first shows.
        foreach (var texture in images.Values) EmptyCells(texture, Vector2.one);
        // Until its result is there, an image is drawn from all of its pixels. The editor can wait like that.
        if (cellRequests != 0 && !DecoStore.Editing) AsyncGPUReadback.WaitAllRequests();
    }

    internal static void ReleaseCells()
    {
        cellSlots.Clear();
        cellMeta.Clear();
        cellColumns = 0;
        if (cells)
        {
            cells.Release();
            Object.Destroy(cells);
        }
        cells = null;
        ReleaseCellScratch();
    }

    private static void ApplyCellInfo(DecoStore store)
    {
        if (DecoStore.Editing || !cells) return;
        // Also the images of rows that show later.
        for (int id = 0; id < rows.Length; id++) if (rows[id].Owned) Image(store.At(id).Sprite);
        foreach (var shape in shapes.Values)
        {
            if (!cellMeta.TryGetValue(shape.Texture.GetInstanceID(), out var info) || !info.Ready) continue;
            if (info.Opaque != null && shape.Opaque == null)
                shape.Opaque = new OpaqueParts { Requested = true, Ready = true, Rects = info.Opaque };
            shape.Filled = info.Filled;
            if (shape.Trimmed != null) shape.Trimmed.Filled = info.Filled;
            if (info.AllEmpty) { shape.AllEmpty = true; continue; }
            if (info.HasTrim && shape.Extent.Equals(Vector2.one) && (!repeats.TryGetValue(shape.Texture, out int bits) || bits == 0))
                shape.Trim(info.Trim);
        }
        for (int id = 0; id < rows.Length; id++)
            if (rows[id].Owned && rows[id].Image is { } image && (image.AllEmpty || image.Trimmed != null)) Dirty(id, DecoDirty.Image);
    }

    // The column of an image, from 1, or 0 when all of its pixels must be sampled.
    private static int EmptyCells(Texture2D texture, Vector2 tile)
    {
        if (!cells || tile.x != 1 && texture.wrapModeU != TextureWrapMode.Repeat || tile.y != 1 && texture.wrapModeV != TextureWrapMode.Repeat) return 0;
        int key = texture.GetInstanceID();
        if (cellSlots.TryGetValue(key, out int slot)) return slot;
        cellSlots.Add(key, 0);
        // A smaller mip mixes texels from farther away than one neighbour.
        if (cellColumns == CellLimit || texture.mipmapCount != 1 || texture.anisoLevel > 1) return 0;
        var sheet = cells;
        int column = cellColumns++;
        // The lookup costs a little for each pixel that shows. Compressed images are cheap to read and need more empty cells to gain.
        int enough = OpaqueCells * OpaqueCells * (TexturePrefetch.Image.Compressed(texture.format) ? 5 : 2) / 8;
        var target = Cells(opaqueProgram, texture);
        Graphics.CopyTexture(target, 0, 0, 0, 0, OpaqueCells, OpaqueCells, sheet, 0, 0, column % CellColumns * OpaqueCells, column / CellColumns * OpaqueCells);
        cellRequests++;
        AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32, request =>
        {
            cellRequests--;
            RenderTexture.ReleaseTemporary(target);
            if (request.hasError || !ReferenceEquals(sheet, cells)) return;
            var data = request.GetData<Color32>();
            if (data.Length != OpaqueCells * OpaqueCells) return;
            int empty = 0, opaque = 0, minX = OpaqueCells, minY = OpaqueCells, maxX = -1, maxY = -1;
            for (int i = 0; i < data.Length; i++)
            {
                var c = data[i];
                if (c.r != 0) empty++;
                else
                {
                    int x = i % OpaqueCells, y = i / OpaqueCells;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
                if (c.a == 255) opaque++;
            }
            RectInt[] opaqueRects = Array.Empty<RectInt>();
            if (opaque >= OpaqueCells * OpaqueCells / 100)
            {
                var parts = new OpaqueParts();
                parts.Find(i => data[i].a == 255);
                opaqueRects = parts.Rects;
            }
            var trim = maxX >= minX ? new RectInt(minX, minY, maxX - minX + 1, maxY - minY + 1) : default;
            if (empty >= enough) cellSlots[key] = column + 1;
            cellMeta[key] = new CellMeta
            {
                Ready = true,
                AllEmpty = empty == OpaqueCells * OpaqueCells,
                HasTrim = maxX >= minX && trim.width * trim.height < OpaqueCells * OpaqueCells * 3 / 4,
                Trim = trim,
                Opaque = opaqueRects,
                Filled = FilledBlocks(i => data[i].r != 0)
            };
        });
        return 0;
    }

    // Transparent except one off-centre block, so a flipped or shifted result fails.
    private static bool EmptyDraws(Shader shader)
    {
        const int size = 128;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        var read = new Texture2D(OpaqueCells, OpaqueCells, TextureFormat.RGBA32, false);
        var active = RenderTexture.active;
        RenderTexture target = null;
        try
        {
            var pixels = new Color32[size * size];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color32(255, 255, 255, (byte)(i % size is >= 0 and < 20 && i / size is >= 40 and < 60 ? 1 : 0));
            texture.SetPixels32(pixels);
            texture.Apply(false);
            target = Cells(shader, texture);
            RenderTexture.active = target;
            read.ReadPixels(new Rect(0, 0, OpaqueCells, OpaqueCells), 0, 0, false);
            var got = read.GetPixels32();
            // Two texels per cell. The neighbours take one more cell on each side, across the edge of the image too.
            for (int i = 0; i < got.Length; i++)
                if (got[i].r == 0 != (i % OpaqueCells is < 11 or 63 && i / OpaqueCells is >= 19 and < 31) || got[i].r is not (0 or 255)) return false;
            return true;
        }
        finally
        {
            RenderTexture.active = active;
            if (target) RenderTexture.ReleaseTemporary(target);
            Object.DestroyImmediate(texture);
            Object.DestroyImmediate(read);
        }
    }
}
