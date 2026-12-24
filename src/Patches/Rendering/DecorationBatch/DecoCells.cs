using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// Marks the cells of each image that hold only transparent texels. DecoQuad looks there first and reads the large image
// only where something can show. The result is what the stock shader writes for a transparent texel, so no pixel changes.
// The quads keep their size: other corners would round the texture coordinates of the remaining pixels differently.
internal static partial class DecoBatch
{
    // One column of 64x64 cells per image, in a texture one column high.
    private const int CellColumns = 256;
    private static bool emptyCells;
    private static int cellColumns;
    private static RenderTexture cells;
    private static readonly Dictionary<Texture2D, int> cellSlots = new();

    private static void CreateCells(DecoStore store)
    {
        // Forced anisotropic filtering reads texels beyond the neighbours that the scan covers.
        if (!ProgramReady() || !emptyCells || SystemInfo.maxTextureSize < CellColumns * OpaqueCells ||
            (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0 ||
            QualitySettings.anisotropicFiltering == AnisotropicFiltering.ForceEnable) return;
        cells = new RenderTexture(CellColumns * OpaqueCells, OpaqueCells, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
            { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
        if (!cells.Create())
        {
            ReleaseCells();
            return;
        }
        // Scan here, before Play. An image that a later event brings in is scanned when it first shows.
        for (int id = 0; id < store.Count; id++)
            if (rows[id].Owned && store.At(id).Sprite is { } sprite && sprite) EmptyCells(sprite.texture, Vector2.one);
        AsyncGPUReadback.WaitAllRequests();
    }

    private static void ReleaseCells()
    {
        cellSlots.Clear();
        cellColumns = 0;
        if (cells)
        {
            cells.Release();
            Object.Destroy(cells);
        }
        cells = null;
    }

    // The column of an image, from 1, or 0 when all of its pixels must be sampled.
    private static int EmptyCells(Texture2D texture, Vector2 tile)
    {
        if (!cells || tile.x != 1 && texture.wrapModeU != TextureWrapMode.Repeat || tile.y != 1 && texture.wrapModeV != TextureWrapMode.Repeat) return 0;
        if (cellSlots.TryGetValue(texture, out int slot)) return slot;
        cellSlots.Add(texture, 0);
        // A smaller mip mixes texels from farther away than one neighbour.
        if (cellColumns == CellColumns || texture.mipmapCount != 1 || texture.anisoLevel > 1) return 0;
        var sheet = cells;
        int column = cellColumns++;
        var target = Cells(opaqueProgram, texture);
        Graphics.CopyTexture(target, 0, 0, 0, 0, OpaqueCells, OpaqueCells, sheet, 0, 0, column * OpaqueCells, 0);
        AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32, request =>
        {
            RenderTexture.ReleaseTemporary(target);
            if (request.hasError || !ReferenceEquals(sheet, cells)) return;
            int empty = 0;
            foreach (var cell in request.GetData<Color32>()) if (cell.r != 0) empty++;
            // The lookup costs time in the other pixels, so it must pay off.
            if (empty >= OpaqueCells * OpaqueCells / 4) cellSlots[texture] = column + 1;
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
