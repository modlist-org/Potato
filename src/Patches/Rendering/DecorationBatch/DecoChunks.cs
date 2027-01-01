using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

internal static partial class DecoBatch
{
    private static int[][] pages;
    private static int[] runCapacity;
    // The layers of the members of a page that shares its depth with native images.
    private static int[][] pageLayers;
    // A native image can lie at the depth of a page. One with a blend mode copies the screen before the rows of the page.
    private static bool[] nativeAtSlot, copyAtSlot;
    private static (int Slot, int Page, int Offset)[][] multiOffsets;
    private static int[] lastSlot;
    private static (int Page, int Offset)[] lastOffset;

    private static (int Page, int Offset) FindOffset(int id, int slot)
    {
        var list = multiOffsets[id];
        if (list.Length <= 16)
        {
            for (int i = 0; i < list.Length; i++)
                if (list[i].Slot == slot) return (list[i].Page, list[i].Offset);
        }
        else
        {
            int lo = 0, hi = list.Length - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int s = list[mid].Slot;
                if (s == slot) return (list[mid].Page, list[mid].Offset);
                if (s < slot) lo = mid + 1; else hi = mid - 1;
            }
        }
        throw new KeyNotFoundException($"Missing page offset for decoration {id} slot {slot}");
    }

    private static void AddNative(int id, int page)
    {
        nativeAtSlot[page] = true;
        if (owner.Blends(id)) copyAtSlot[page] = true;
    }

    // A row that leaves the batch is from now on drawn between its pages.
    private static void Hand(int id)
    {
        if (lastSlot == null || lastSlot[id] == -1) return;
        if (multiOffsets?[id] is { } list) foreach (var at in list) Add(at.Page);
        else Add(lastOffset[id].Page);

        void Add(int page)
        {
            AddNative(id, page);
            foreach (var view in views) view.Recheck(page);
            if (barrierBefore == null) return;
            int rank = ranks[page];
            barrierBefore[rank] = true;
            if (rank + 1 < barrierBefore.Length) barrierBefore[rank + 1] = true;
        }
    }

    private static void CompileSlots(DecoStore store)
    {
        var slots = store.Slots;
        if (slots == null) // Native static leases have exactly one depth each.
        {
            slots = new();
            for (int i = 0; i < store.Count; i++)
            {
                int slot = DecoStore.Slot(store.At(i).Depth);
                if (!slots.TryGetValue(slot, out var ids)) slots.Add(slot, ids = new());
                ids.Add(i);
            }
        }
        var result = new List<int[]>(slots.Count);
        var kept = new List<int>(slots.Count);
        lastSlot = new int[rows.Length];
        Array.Fill(lastSlot, -1);
        lastOffset = new (int, int)[rows.Length];
        multiOffsets = null;
        var counts = new int[rows.Length];
        foreach (var pair in slots)
            foreach (int id in pair.Value)
                if (rows[id].Owned) counts[id]++;
        for (int id = 0; id < counts.Length; id++)
            if (counts[id] > 1)
            {
                multiOffsets ??= new (int, int, int)[rows.Length][];
                multiOffsets[id] = new (int, int, int)[counts[id]];
                counts[id] = 0;
            }
        foreach (var pair in slots)
        {
            var ids = new List<int>(pair.Value.Count);
            foreach (int id in pair.Value) if (rows[id].Owned) ids.Add(id);
            if (ids.Count == 0) continue;
            ids.Sort((a, b) => store.TopKey(b).CompareTo(store.TopKey(a)));
            int pageIndex = result.Count;
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];
                if (lastSlot[id] == -1) { lastSlot[id] = pair.Key; lastOffset[id] = (pageIndex, i); }
                if (multiOffsets != null && multiOffsets[id] is { } list)
                    list[counts[id]++] = (pair.Key, pageIndex, i);
            }
            result.Add(ids.ToArray());
            kept.Add(pair.Key);
        }
        if (multiOffsets != null)
            for (int id = 0; id < multiOffsets.Length; id++)
                if (multiOffsets[id] is { Length: > 16 } list)
                    Array.Sort(list, static (a, b) => a.Slot.CompareTo(b.Slot));
        pages = result.ToArray();
        pageSlots = kept.ToArray();
        runCapacity = new int[pages.Length];
        pageLayers = new int[pages.Length][];
        nativeAtSlot = new bool[pages.Length];
        copyAtSlot = new bool[pages.Length];
        for (int page = 0; page < pages.Length; page++)
        {
            pageLayers[page] = store.Layers(pageSlots[page], pages[page]);
            if (slots.TryGetValue(pageSlots[page], out var all))
                foreach (int id in all)
                {
                    if (rows[id].Owned) continue;
                    ref var ns = ref store.At(id);
                    if (ns.Mask == MaskingType.Mask) continue;
                    var t = ns.Source?.eventType;
                    if (t is ADOFAI.LevelEventType.AddParticle or ADOFAI.LevelEventType.AddText) continue;
                    AddNative(id, page);
                }
        }
        for (int page = 0; page < pages.Length; page++)
        {
            // Hiding arbitrary members cannot add runs to a fixed sequence. Count
            // swaps, destination readers and animated material uniforms separately.
            int previous = -1;
            for (int i = 0; i < pages[page].Length; i++)
            {
                int id = pages[page][i];
                ref var s = ref store.At(id);
                if (s.CanSwap || s.Blend != DecorationBlendMode.None || s.Mask != MaskingType.None)
                {
                    runCapacity[page]++;
                    previous = -1;
                    continue;
                }
                if (previous < 0 || pageLayers[page] is { } layers && layers[i] != layers[i - 1] ||
                    store.At(previous).Smooth != s.Smooth || !store.At(previous).Tile.Equals(s.Tile) ||
                    !ReferenceEquals(rows[previous].Image?.Texture, rows[id].Image?.Texture) ||
                    store.At(previous).Source?.GetString("decorationImage") != s.Source?.GetString("decorationImage"))
                    runCapacity[page]++;
                previous = id;
            }
        }
    }

    // Clear the least significant set bit and return its ascending offset.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Pop(ref uint bits)
    {
        int i = FloorInstances.Low(bits);
        bits &= bits - 1;
        return i;
    }

    internal struct Run
    {
        internal Texture2D Texture;
        internal bool Smooth, Isolated;
        internal DecorationBlendMode Blend;
        internal MaskingType Mask;
        internal Vector2 Tile;
        internal int Start, End, Layer;
        // A record draw binds several keys. An entry with End 0 is empty.
        internal const int Textures = 8;
        internal Run[] Keys;
        // The visible members use only the first keys.
        internal int Used;

        // A draw has one shader, one stencil test and one render queue.
        internal bool SameProgram(in Run r) => Mask == r.Mask && Blend == r.Blend && Layer == r.Layer;

        internal bool Matches(in Run r)
        {
            if (Mask != r.Mask || Layer != r.Layer) return false;
            if (Keys != null)
            {
                for (int i = 0; i < Keys.Length; i++) if (Keys[i].End != 0 && Keys[i].Matches(r)) return true;
                return false;
            }
            return ReferenceEquals(Texture, r.Texture) && Blend == r.Blend && Smooth == r.Smooth &&
                (Blend != DecorationBlendMode.None || Tile.x == r.Tile.x && Tile.y == r.Tile.y);
        }

        // DecoQuad.glsl reads tiling in xy and, for point sampling only, the texture size in zw.
        private static class Table
        {
            internal static readonly int[] Textures = Array.ConvertAll(
                new[] { "_MainTex", "_Tex1", "_Tex2", "_Tex3", "_Tex4", "_Tex5", "_Tex6", "_Tex7" }, Shader.PropertyToID);
            internal static readonly int Params = Shader.PropertyToID("_Params");
            internal static readonly Vector4[] Values = new Vector4[Run.Textures];
            internal static readonly int Slots = Shader.PropertyToID("_Slots");
            internal static readonly Vector4[] Columns = new Vector4[Run.Textures];
        }

        internal void Apply(MaterialPropertyBlock block)
        {
            block.Clear();
            if (Keys != null)
            {
                bool blended = Blend != DecorationBlendMode.None;
                for (int i = 0; i < Keys.Length; i++)
                {
                    ref var key = ref Keys[i];
                    if (key.End == 0) continue;
                    block.SetTexture(Table.Textures[i], key.Texture);
                    bool point = !key.Smooth;
                    var tile = blended ? Vector2.one : key.Tile;
                    Table.Values[i] = new Vector4(tile.x, tile.y, point ? key.Texture.width : 0, point ? key.Texture.height : 0);
                    Table.Columns[i] = new Vector4(EmptyCells(key.Texture, tile), 0);
                }
                block.SetVectorArray(Table.Params, Table.Values);
                block.SetVectorArray(Table.Slots, Table.Columns);
                return;
            }
            block.SetTexture(scrDecorationManager.ShaderProperty_MainTex, Texture);
            block.SetFloat(scrDecorationManager.ShaderProperty_RepeatX, Tile.x);
            block.SetFloat(scrDecorationManager.ShaderProperty_RepeatY, Tile.y);
        }
    }

    private sealed partial class View
    {
        private readonly Page[] chunks = new Page[pages.Length];
        private readonly (int Page, int Offset)[] location = new (int, int)[rows.Length];
        private readonly int[] dirtyChunks = new int[pages.Length];
        private const int Programs = 3 + 7 * 3;
        // By program, then by the size that Small returns.
        private readonly Material[] variants = new Material[Programs * 9];
        // The same programs for the runs between native images.
        private readonly Dictionary<int, Material> layered = new();
        private readonly MaterialPropertyBlock block = new();
        // Direct3D 11 queues the edits of a buffer behind the frames that draw from it, so one buffer gets each edit once.
        // The OpenGL driver copies all of such a buffer, which takes over 6 ms. There more buffers than queued frames take turns.
        private readonly GraphicsBuffer[] ring = Array.Empty<GraphicsBuffer>();
        private GraphicsBuffer buffer;
        private int turn;
        private readonly Edits recordEdits, indexEdits;

        // One bit per edited slot and turn. Each buffer misses all edits since its own last turn.
        private sealed class Edits
        {
            private readonly uint[][] turns;
            private readonly int[] low, high;
            private readonly int gap;
            internal DecoPage.Ranges Stale = new() { Items = new DecoPage.Range[64] };

            // Edits closer than the gap share one upload call.
            internal Edits(int slots, int gap, int buffers)
            {
                this.gap = gap;
                (turns, low, high) = (new uint[buffers][], new int[buffers], new int[buffers]);
                for (int i = 0; i < buffers; i++)
                {
                    turns[i] = new uint[(slots + 31) >> 5];
                    (low[i], high[i]) = (int.MaxValue, -1);
                }
            }

            internal bool Any(int turn) => high[turn] >= 0;

            internal void Clear(int turn)
            {
                if (high[turn] < 0) return;
                Array.Clear(turns[turn], low[turn], high[turn] - low[turn] + 1);
                (low[turn], high[turn]) = (int.MaxValue, -1);
            }

            internal void Add(int turn, int slot)
            {
                int word = slot >> 5;
                turns[turn][word] |= 1u << (slot & 31);
                if (word < low[turn]) low[turn] = word;
                if (word > high[turn]) high[turn] = word;
            }

            private static int TrailingZeros(uint x)
            {
                int i = 0;
                if ((x & 0xFFFFu) == 0) { i += 16; x >>= 16; }
                if ((x & 0xFFu) == 0) { i += 8; x >>= 8; }
                if ((x & 0xFu) == 0) { i += 4; x >>= 4; }
                if ((x & 0x3u) == 0) { i += 2; x >>= 2; }
                return i + ((x & 1u) == 0 ? 1 : 0);
            }

            private static int HighestBit(uint x)
            {
                int i = 1;
                if ((x & 0xFFFF0000u) != 0) { i += 16; x >>= 16; }
                if ((x & 0xFF00u) != 0) { i += 8; x >>= 8; }
                if ((x & 0xF0u) != 0) { i += 4; x >>= 4; }
                if ((x & 0xCu) != 0) { i += 2; x >>= 2; }
                return i + ((x & 2u) != 0 ? 1 : 0);
            }

            // Every gap is at least one word, so the ends of a word's edits describe it.
            internal void Collect()
            {
                Stale.Count = 0;
                if (turns.Length == 1)
                {
                    int first = low[0], last = high[0];
                    if (last < first) return;
                    var words = turns[0];
                    for (int word = first; word <= last; word++)
                    {
                        uint bits = words[word];
                        if (bits == 0) continue;
                        int baseSlot = word << 5;
                        Stale.Add(baseSlot + TrailingZeros(bits), baseSlot + HighestBit(bits), gap);
                    }
                    return;
                }
                int lo = int.MaxValue, hi = -1;
                for (int i = 0; i < turns.Length; i++)
                {
                    lo = Math.Min(lo, low[i]);
                    hi = Math.Max(hi, high[i]);
                }
                for (int word = lo; word <= hi; word++)
                {
                    uint bits = turns[0][word];
                    for (int i = 1; i < turns.Length; i++) bits |= turns[i][word];
                    if (bits == 0) continue;
                    int baseSlot = word << 5;
                    Stale.Add(baseSlot + TrailingZeros(bits), baseSlot + HighestBit(bits), gap);
                }
            }
        }

        // Unmanaged copies of all pages, so one upload can span pages and the gaps between edits.
        // The tail holds one texture index per slot.
        private NativeArray<DecoInstance> records;
        private NativeArray<float> tail;
        private unsafe DecoInstance* recordPtr;
        private unsafe float* tailPtr;
        private readonly int slots;
        // The slot of every page member. Rows that start to move together are neighbours.
        private readonly int[] places;
        private readonly Slots[] direct = new Slots[pages.Length];
        private readonly Slots[] blendedPages;
        private readonly Vector4[] drawnBoxes = new Vector4[64];
        private readonly bool depthSort;
        private bool planar;
        private int touched;

        internal unsafe View(Camera camera)
        {
            Camera = camera;
            depthSort = camera.transparencySortMode is TransparencySortMode.Default or TransparencySortMode.Orthographic &&
                GraphicsSettings.transparencySortMode is TransparencySortMode.Default or TransparencySortMode.Orthographic;
            if (ProgramReady())
            {
                if (ranks == null) CompileRanks();
                foreach (var ids in pages) if (Fixed(ids)) slots += ids.Length;
                places = Places(slots);
                // Direct3D 11 buffers updates in the driver. Other backends copy straight to one slot of the ring.
                bool queued = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11;
                ring = new GraphicsBuffer[queued ? 1 : 4];
                recordEdits = new(slots, queued ? 64 : 256, ring.Length);
                indexEdits = new(slots, queued ? 512 : 2048, ring.Length);
                try
                {
                    // Unity requires uploads in whole strides. One float also fits the tail,
                    // which the shader reads as vectors after all records.
                    if (slots != 0)
                    {
                        records = new NativeArray<DecoInstance>(slots, Allocator.Persistent, NativeArrayOptions.ClearMemory);
                        tail = new NativeArray<float>((slots + 3) / 4 * 4, Allocator.Persistent, NativeArrayOptions.ClearMemory);
                        recordPtr = (DecoInstance*)NativeArrayUnsafeUtility.GetUnsafePtr(records);
                        tailPtr = (float*)NativeArrayUnsafeUtility.GetUnsafePtr(tail);
                        for (int i = 0; i < ring.Length; i++)
                        {
                            ring[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, slots * 16 + tail.Length, 4);
                            // New GPU memory is undefined. Zero records cover no pixels.
                            ring[i].SetData(records);
                            ring[i].SetData(tail, 0, slots * 16, tail.Length);
                        }
                        buffer = ring[ring.Length - 1];
                    }
                }
                catch (Exception ex)
                {
                    for (int i = 0; i < ring.Length; i++) { ring[i]?.Dispose(); ring[i] = null; }
                    if (records.IsCreated) records.Dispose();
                    if (tail.IsCreated) tail.Dispose();
                    recordPtr = null;
                    tailPtr = null;
                    Main.Warn($"Using decoration vertex streams: {ex.Message}");
                }
            }
            for (int i = 0; i < rows.Length; i++)
            {
                if (!rows[i].Owned) continue;
                ref var s = ref owner.At(i);
                Variant(new Run { Smooth = s.Smooth, Blend = s.Blend, Mask = s.Mask }, buffer != null);
            }
            for (int page = 0; page < pages.Length; page++)
                if (pageLayers[page] is { } layers)
                    for (int i = 0; i < layers.Length; i++)
                    {
                        ref var s = ref owner.At(pages[page][i]);
                        Variant(new Run { Smooth = s.Smooth, Blend = s.Blend, Mask = s.Mask, Layer = layers[i] }, buffer != null);
                    }
            // Every size, so that Warm compiles it before Play.
            if (buffer != null && smallPrograms != null)
                foreach (var mask in new[] { MaskingType.None, MaskingType.VisibleInsideMask, MaskingType.VisibleOutsideMask })
                {
                    var run = new Run { Mask = mask };
                    for (int size = 1; size <= smallPrograms.Length && variants[Slot(run, true)] is not null; size++) Variant(run, true, size);
                }
            if (buffer != null && (blendCellPrograms != null || hwBlendPrograms != null))
                foreach (var mask in new[] { MaskingType.None, MaskingType.VisibleInsideMask, MaskingType.VisibleOutsideMask })
                    for (int b = 1; b <= 6; b++)
                    {
                        var run = new Run { Blend = (DecorationBlendMode)b, Mask = mask };
                        if (variants[Slot(run, true)] is null) continue;
                        if (blendCellPrograms != null) Variant(run, true, 1);
                        if (hwBlendPrograms != null && IsLinearBlend(run.Blend))
                        {
                            if (run.Blend == DecorationBlendMode.LinearDodge) { Variant(run, true, 2); Variant(run, true, 3); }
                            Variant(run, true, 4); Variant(run, true, 5);
                        }
                    }
            int first = 0;
            var blendedList = new List<Slots>();
            for (int i = 0; i < pages.Length; i++)
            {
                if (buffer != null && Fixed(pages[i]))
                {
                    var page = new Slots(i, pages[i], pageLayers[i], runCapacity[i], first, ranks == null ? 0 : RankDepth(ranks[i]));
                    try
                    {
                        page.Create(this);
                        page.KeepSpans(this);
                        chunks[i] = direct[i] = page;
                        if (page.HasBlended) blendedList.Add(page);
                    }
                    catch (Exception ex)
                    {
                        page.Dispose();
                        Main.Warn($"Using vertex streams for one decoration depth: {ex.Message}");
                    }
                    first += pages[i].Length;
                }
                chunks[i] ??= new Chunk(pages[i], pageLayers[i], runCapacity[i]);
            }
            blendedPages = blendedList.ToArray();
            CreateOccluders();
        }

        // The stock blend shaders cannot read records.
        private static bool Fixed(int[] ids)
        {
            if (blendPrograms != null) return true;
            foreach (int id in ids) if (owner.At(id).Blend != DecorationBlendMode.None) return false;
            return true;
        }

        private static int[] Places(int slots)
        {
            var places = new int[slots];
            var keys = new long[slots];
            var order = new int[slots];
            int n = 0;
            for (int page = 0; page < pages.Length; page++)
                if (Fixed(pages[page]))
                    foreach (int id in pages[page])
                    {
                        keys[n] = owner.Ranks == null ? n : (long)owner.Rank(id, pageSlots[page]) << 32 | (uint)id;
                        // A moving camera rewrites these rows in every frame.
                        if (Cohort(owner.At(id)) != FixedRows) keys[n] |= 1L << 62;
                        order[n] = n++;
                    }
            Array.Sort(keys, order);
            for (int i = 0; i < slots; i++) places[order[i]] = i;
            return places;
        }

        private static bool IsLinearBlend(DecorationBlendMode blend) =>
            blend is DecorationBlendMode.LinearDodge or DecorationBlendMode.Screen or DecorationBlendMode.Multiply;

        private static Shader HwBlendShader(DecorationBlendMode blend, int small) => blend switch
        {
            DecorationBlendMode.LinearDodge => hwBlendPrograms[small == 2 ? 0 : small == 3 ? 2 : small == 4 ? 1 : 3],
            DecorationBlendMode.Screen => hwBlendPrograms[small is 3 or 5 ? 5 : 4],
            _ => hwBlendPrograms[small is 3 or 5 ? 7 : 6]
        };

        // The smallest program for the visible images of a draw: for None, 1..4 (plain) and 5..8 (cells);
        // for Blend != None, 0 (grab), 1 (grab+cells), 2..5 (hardware linear blend 1/8-tex without/with cells).
        // Looks at the first Used keys. An image behind them that shows again keeps its key, so more of them ask again.
        private static int Small(in Run run, int bound, bool hwBlend)
        {
            if (run.Blend != DecorationBlendMode.None)
            {
                bool hasCells = false;
                for (int i = 0; i < run.Used; i++)
                {
                    ref var key = ref run.Keys[i];
                    if (key.End != 0 && EmptyCells(key.Texture, Vector2.one) != 0) { hasCells = true; break; }
                }
                if (hwBlend)
                {
                    if (run.Blend == DecorationBlendMode.LinearDodge)
                    {
                        if (bound is >= 2 and <= 5 && run.Used <= Capacity(bound, run.Blend) && (bound is 3 or 5 || !hasCells)) return bound;
                        return run.Used <= 1 ? (hasCells ? 3 : 2) : (hasCells ? 5 : 4);
                    }
                    if (bound is 4 or 5 && (bound == 5 || !hasCells)) return bound;
                    return hasCells ? 5 : 4;
                }
                return hasCells && blendCellPrograms != null ? 1 : 0;
            }
            if (smallPrograms == null) return 0;
            bool lookup = false;
            for (int i = 0; i < run.Used; i++)
            {
                ref var key = ref run.Keys[i];
                if (key.End == 0) continue;
                if (!key.Smooth) return 0;
                lookup |= EmptyCells(key.Texture, key.Tile) != 0;
            }
            if (run.Used <= Capacity(bound, run.Blend) && bound != 0 && (bound > 4 || !lookup)) return bound;
            return (run.Used <= 1 ? 1 : run.Used == 2 ? 2 : run.Used <= 4 ? 3 : 4) + (lookup ? 4 : 0);
        }

        // How many images a program of this size draws.
        private static int Capacity(int small, DecorationBlendMode blend) =>
            blend != DecorationBlendMode.None ? (small is 2 or 3 && blend == DecorationBlendMode.LinearDodge ? 1 : Run.Textures) :
            small == 0 ? Run.Textures : 1 << (small - 1 & 3);

        // Records carry the sampling mode, so one program covers both.
        private static int Slot(in Run run, bool records) => !records ? run.Smooth ? 1 : 0 :
            run.Blend == DecorationBlendMode.None && run.Mask == MaskingType.None ? 2 : 3 + (int)run.Blend * 3 +
            (run.Mask == MaskingType.VisibleInsideMask ? 1 : run.Mask == MaskingType.VisibleOutsideMask ? 2 : 0);

        private Material Variant(in Run run, bool records = false, int small = 0)
        {
            bool blend = run.Blend != DecorationBlendMode.None;
            if (blend && !records) return blends[(run.Blend, run.Smooth)];
            int slot = small * Programs + Slot(run, records);
            if (run.Layer != 0)
            {
                if (!layered.TryGetValue(run.Layer * variants.Length + slot, out var known))
                {
                    known = new Material(Variant(run with { Layer = 0 }, records, small)) { hideFlags = HideFlags.HideAndDontSave, renderQueue = DecoStore.FirstLayer + run.Layer };
                    if (records) Connect(known);
                    layered.Add(run.Layer * variants.Length + slot, known);
                }
                return known;
            }
            if (variants[slot] is null)
            {
                Shader shader = !records ? legacy :
                    !blend ? (small != 0 ? smallPrograms[small - 1] : legacyProgram) :
                    small == 0 ? blendPrograms[(int)run.Blend] :
                    small == 1 ? blendCellPrograms[(int)run.Blend - 1] :
                    HwBlendShader(run.Blend, small);
                var m = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                // Stock draws the blended rows of a depth after all its normal rows.
                if (blend) m.renderQueue = 3001;
                if (run.Mask != MaskingType.None) m.SetFloat("_StencilComp", (float)(run.Mask == MaskingType.VisibleInsideMask
                    ? CompareFunction.LessEqual : CompareFunction.Greater));
                if (records)
                {
                    Connect(m);
                    if (cells) m.SetTexture("_Cells", cells);
                }
                else m.SetPointSamplingVariant(!run.Smooth);
                variants[slot] = m;
            }
            return variants[slot];
        }

        // A smaller program between native images gets its material only when a draw first needs it, so occluders can be on already.
        private void Connect(Material m)
        {
            m.SetBuffer("_PotatoData", buffer);
            m.SetFloat("_Depth", occluding ? 1 : 0);
        }

        internal void Warm(Action<Material> add)
        {
            foreach (var material in variants) add(material);
        }

        internal void Recheck(int page) => direct[page]?.Recheck();

        private Page Queue(int page)
        {
            var chunk = chunks[page];
            if (!chunk.Dirty) dirtyChunks[touched++] = page;
            chunk.Dirty = true;
            return chunk;
        }

        private void Detach(int id)
        {
            ref var old = ref location[id];
            if (old.Page == 0) return;
            Queue(old.Page - 1).Set(old.Offset, false);
            old = default;
        }

        private void Touch(int id, DecoDirty dirty)
        {
            ref var old = ref location[id];
            ref var s = ref owner.At(id);
            if (old.Page == 0 || (dirty & DecoDirty.Order) != 0)
            {
                int slot = DecoStore.Slot(s.Depth);
                if (lastSlot[id] != slot)
                {
                    lastOffset[id] = FindOffset(id, slot);
                    lastSlot[id] = slot;
                }
                var next = lastOffset[id];
                if (next.Page + 1 != old.Page)
                {
                    Detach(id);
                    old = (next.Page + 1, next.Offset);
                    Queue(next.Page).Set(next.Offset, true);
                }
            }
            Queue(old.Page - 1).Change(old.Offset, (dirty & DecoDirty.Image) != 0);
        }

        // Also runs on worker threads. Writes the record of a row that stays in its page and keeps its image.
        private Hit Rewrite(int id, Hit hit, out int place)
        {
            place = 0;
            var dirty = changes[id];
            if (hit == Hit.Same && dirty == 0 || !planar || index[id] == 0 || (dirty & ~(DecoDirty.Pose | DecoDirty.Color)) != 0) return hit;
            var at = location[id];
            if (direct[at.Page - 1] is not { } page) return hit;
            hit = page.Rewrite(this, at.Offset, id, out place);
            if (hit != Hit.Moved) changes[id] = 0;
            return hit;
        }

        private void Edit(int place)
        {
            DecoGpuStats.Records++;
            recordEdits.Add(turn, place);
        }

        // Only the depth of a page can change its order, and pages hold visible rows only. One wide
        // box then stays valid while the rows move. Other cameras get exact bounds.
        private void Flatten(bool value)
        {
            if (planar == value) return;
            planar = value;
            for (int i = 0; i < direct.Length; i++)
            {
                if (direct[i] == null) continue;
                direct[i].Loosen();
                Queue(i);
            }
        }

        private void Submit()
        {
            for (int i = 0; i < touched; i++) chunks[dirtyChunks[i]].Update(this);
            touched = 0;
            SyncSpans();
            if (hwBlendPrograms != null)
                for (int i = 0; i < blendedPages.Length; i++)
                {
                    var p = blendedPages[i];
                    if (p.Visible && p.ConsumeMoved()) p.SyncBlend(this);
                }
            if (buffer == null || !recordEdits.Any(turn) && !indexEdits.Any(turn)) return;
            DecoGpuStats.Begin(DecoGpuStats.Stage.Upload);
            buffer = ring[turn];
            Upload(recordEdits, records, 0, DecoInstance.Size);
            Upload(indexEdits, tail, slots * 16, 4);
            turn = (turn + 1) % ring.Length;
            recordEdits.Clear(turn);
            indexEdits.Clear(turn);
            if (ring.Length > 1)
            {
                for (int i = 2; i < variants.Length; i++) if (variants[i] is { } m) m.SetBuffer("_PotatoData", buffer);
                foreach (var pair in layered) pair.Value.SetBuffer("_PotatoData", buffer);
            }
            DecoGpuStats.End(DecoGpuStats.Stage.Upload);
        }

        private void Upload<T>(Edits edits, NativeArray<T> data, int target, int size) where T : struct
        {
            edits.Collect();
            for (int i = 0; i < edits.Stale.Count; i++)
            {
                var r = edits.Stale.Items[i];
                buffer.SetData(data, r.Start, target + r.Start, r.End - r.Start);
                DecoGpuStats.Bytes += (r.End - r.Start) * size;
            }
            DecoGpuStats.Uploads += edits.Stale.Count;
        }

        // Reuse an earlier page's _GrabTexture when no intervening draw or barrier overlaps this page's blended rows.
        private void ShareGrabs()
        {
            if (blendedPages.Length < 2) return;
            int grabbers = 0, minRank = int.MaxValue, maxRank = -1;
            if (planar && ranks != null && rankOrder != null && barrierBefore != null)
                for (int i = 0; i < blendedPages.Length; i++)
                {
                    var p = blendedPages[i];
                    if (!p.WantsGrab) continue;
                    grabbers++;
                    int rk = ranks[p.PageIndex];
                    if (rk < minRank) minRank = rk;
                    if (rk > maxRank) maxRank = rk;
                }
            Matrix4x4 vp = default;
            bool ok = grabbers >= 2;
            if (ok)
            {
                vp = screenValid ? screen : Camera.projectionMatrix * Camera.worldToCameraMatrix;
                ok = vp.m30 == 0 && vp.m31 == 0 && vp.m32 == 0 && vp.m33 == 1;
            }
            screenValid = false;
            if (!ok)
            {
                for (int i = 0; i < blendedPages.Length; i++) blendedPages[i].SetGrabShared(this, false);
                return;
            }
            bool hasGrab = false;
            int drawnCount = 0;
            for (int r = minRank; r <= maxRank; r++)
            {
                if (barrierBefore[r]) { hasGrab = false; drawnCount = 0; }
                var chunk = chunks[rankOrder[r]];
                if (!chunk.Drawn) continue;
                if (chunk is not Slots s) { hasGrab = false; drawnCount = 0; continue; }
                if (s.Layer < 0 || (mask & 1 << s.Layer) == 0)
                {
                    if (s.WantsGrab) s.SetGrabShared(this, false);
                    continue;
                }
                if (!hasGrab && !s.WantsGrab) continue;
                bool hasBox = false;
                float ax0 = 0, ay0 = 0, ax1 = 0, ay1 = 0;
                if (s.WantsGrab)
                {
                    bool share = false;
                    if (hasGrab && drawnCount < drawnBoxes.Length && s.BlendedXyBounds(out float bx0, out float by0, out float bx1, out float by1))
                    {
                        share = true;
                        for (int k = 0; k < drawnCount; k++)
                        {
                            var d = drawnBoxes[k];
                            if (bx0 <= d.z && bx1 >= d.x && by0 <= d.w && by1 >= d.y) { share = false; break; }
                        }
                    }
                    s.SetGrabShared(this, share);
                    if (r == maxRank) break;
                    if (!share)
                    {
                        hasBox = s.ActiveXyBounds(out ax0, out ay0, out ax1, out ay1);
                        // Only an on-screen page is guaranteed not to be frustum-culled before its grab submesh runs.
                        hasGrab = hasBox && OnScreen(in vp, ax0, ay0, ax1, ay1);
                        drawnCount = 0;
                    }
                }
                if (hasGrab)
                {
                    if (drawnCount >= drawnBoxes.Length) { hasGrab = false; continue; }
                    if (!hasBox) hasBox = s.ActiveXyBounds(out ax0, out ay0, out ax1, out ay1);
                    if (hasBox) drawnBoxes[drawnCount++] = new Vector4(ax0, ay0, ax1, ay1);
                    else hasGrab = false;
                }
            }
        }

        private static bool OnScreen(in Matrix4x4 vp, float x0, float y0, float x1, float y1)
        {
            float nx0 = float.PositiveInfinity, ny0 = float.PositiveInfinity;
            float nx1 = float.NegativeInfinity, ny1 = float.NegativeInfinity;
            for (int c = 0; c < 4; c++)
            {
                float x = (c & 1) == 0 ? x0 : x1, y = (c & 2) == 0 ? y0 : y1;
                float px = vp.m00 * x + vp.m01 * y + vp.m03, py = vp.m10 * x + vp.m11 * y + vp.m13;
                if (px < nx0) nx0 = px; if (px > nx1) nx1 = px;
                if (py < ny0) ny0 = py; if (py > ny1) ny1 = py;
            }
            return nx1 >= -.995f && nx0 <= .995f && ny1 >= -.995f && ny0 <= .995f;
        }

        // A view that is on shows rows of the layers of its last draw only.
        internal bool On { get; private set; }
        internal int Layers => mask;

        internal void Enable(bool value)
        {
            On = value;
            foreach (var chunk in chunks) if (chunk.Drawn) chunk.Renderer.enabled = value;
            if (occluding) occluders.enabled = value;
        }

        internal unsafe void Dispose()
        {
            foreach (var chunk in chunks) chunk.Dispose();
            DisposeOccluders();
            foreach (var material in variants) if (material) Object.Destroy(material);
            foreach (var material in layered.Values) if (material) Object.Destroy(material);
            foreach (var item in ring) item?.Dispose();
            if (records.IsCreated) records.Dispose();
            if (tail.IsCreated) tail.Dispose();
            recordPtr = null;
            tailPtr = null;
        }

        private abstract class Page
        {
            protected const MeshUpdateFlags Flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
            internal readonly Mesh mesh = new() { hideFlags = HideFlags.HideAndDontSave };
            internal readonly MeshRenderer Renderer;
            internal bool Dirty, Visible, Occluded;
            internal bool Drawn => Visible && !Occluded;
            protected readonly int[] members;
            protected readonly List<Material> materials = new();

            internal void SetOccluded(bool value)
            {
                if (Occluded == value) return;
                Occluded = value;
                if (Visible) Renderer.enabled = !value;
            }

            protected Page(int[] members)
            {
                this.members = members;
                var go = new GameObject("Decoration batch") { hideFlags = HideFlags.HideAndDontSave };
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                Renderer = go.AddComponent<MeshRenderer>();
                Renderer.enabled = false;
                Renderer.allowOcclusionWhenDynamic = false;
                Renderer.shadowCastingMode = ShadowCastingMode.Off;
                Renderer.receiveShadows = false;
            }

            internal void Dispose()
            {
                if (Renderer)
                {
                    Renderer.enabled = false;
                    Object.Destroy(Renderer.gameObject);
                }
                Object.Destroy(mesh);
            }

            internal abstract void Set(int offset, bool value);
            internal abstract void Change(int offset, bool layout);
            internal abstract void Update(View v);

            // Quads never move in the vertex buffer order, so indices are written once.
            // The three zeros at the end make a triangle without pixels.
            protected void Indices(int size, int more = 0)
            {
                bool large = size + more > 16383;
                mesh.SetIndexBufferParams((size + more) * 6 + 3, large ? IndexFormat.UInt32 : IndexFormat.UInt16);
                var indices = new int[(size + more) * 6 + 3];
                for (int i = 0, j = 0; i < (size + more) * 4; i += 4)
                {
                    if (i == size * 4 && more != 0) j += 3;
                    indices[j++] = i;
                    indices[j++] = i + 1;
                    indices[j++] = i + 2;
                    indices[j++] = i;
                    indices[j++] = i + 2;
                    indices[j++] = i + 3;
                }
                if (large) mesh.SetIndexBufferData(indices, 0, 0, indices.Length, Flags);
                else mesh.SetIndexBufferData(Array.ConvertAll(indices, i => checked((ushort)i)), 0, 0, indices.Length, Flags);
            }

            // Stores without a preflight manifest have no multi-run contract.
            protected void Submeshes(int maxRuns)
            {
                materials.Capacity = maxRuns;
                mesh.subMeshCount = owner.Slots == null ? 1 : maxRuns;
                for (int i = 0; i < mesh.subMeshCount; i++) Clear(i);
            }

            protected void Clear(int i) => mesh.SetSubMesh(i, new SubMeshDescriptor(0, 0), Flags);

            protected void Submesh(int i, in Run run, Bounds bounds)
            {
                DecoGpuStats.Submeshes++;
                mesh.SetSubMesh(i, new SubMeshDescriptor(run.Start * 6, (run.End - run.Start) * 6)
                {
                    firstVertex = run.Start * 4, vertexCount = (run.End - run.Start) * 4, bounds = bounds
                }, Flags);
            }
        }

        // Fixed slots. Hiding, showing, tinting or moving a member rewrites its record only.
        private sealed partial class Slots : Page
        {
            private static readonly VertexAttributeDescriptor[] Layout = {
                new(VertexAttribute.Position, VertexAttributeFormat.Float32, 4, 0),
                new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 4, 1)
            };
            private const float Wide = 1e10f;
            private readonly DecoPage page;
            private readonly Shape[] images;
            private readonly Vector4[] uv;
            private readonly int pageIndex, first;
            private readonly float depth;
            private readonly MaskingType[] masks;
            private readonly int[] layers;
            private int layer = -1, submitted;
            // The size of the program that each draw has.
            // The program of each draw, and how many of its keys that choice looked at.
            private int[] small = Array.Empty<int>(), looked = Array.Empty<int>();
            private bool grabs, hwBlend, wantsGrab, grabShared, hasActiveBox, hasBlendedBox;
            private volatile bool moved, boxDirty = true;
            private float boxX0, boxY0, boxX1, boxY1, blendX0, blendY0, blendX1, blendY1;
            private Bounds extent;

            internal readonly bool HasBlended, HasLinearBlend;
            internal int PageIndex => pageIndex;
            internal int Layer => layer;
            internal bool WantsGrab => Drawn && wantsGrab;
            internal bool Copies => Visible && wantsGrab;
            internal void Recheck() => moved = true;
            internal bool ConsumeMoved() { if (!moved) return false; moved = false; return true; }

            internal Slots(int pageIndex, int[] members, int[] layers, int maxRuns, int first, float depth) : base(members)
            {
                this.pageIndex = pageIndex;
                this.layers = layers;
                this.first = first;
                this.depth = depth;
                int size = members.Length;
                images = new Shape[size];
                uv = new Vector4[size * 4];
                masks = new MaskingType[size];
                for (int i = 0; i < size; i++)
                {
                    ref var st = ref owner.At(members[i]);
                    if (st.Blend != DecorationBlendMode.None)
                    {
                        HasBlended = true;
                        if (IsLinearBlend(st.Blend)) HasLinearBlend = true;
                    }
                    masks[i] = st.Mask;
                    images[i] = rows[members[i]].Image ?? Image(st.Sprite)?.For(st);
                    Texture(i);
                }
                page = new DecoPage(size, maxRuns);
                Compile();
            }

            internal void Create(View v)
            {
                FindBlocks(v);
                int size = members.Length, more = blocks == null ? 0 : firstBlock[size];
                var corners = new Vector4[(size + more) * 4];
                for (int i = 0; i < size * 4; i++) corners[i] = new(v.places[first + (i >> 2)] * 4 + (i & 3), 0, v.slots * 4, depth);
                mesh.SetVertexBufferParams((size + more) * 4, Layout);
                if (more != 0)
                {
                    // A second value of 1 tells the program that the corner lies inside the quad.
                    var parts = new Vector4[more * 4];
                    for (int i = 0; i < size; i++)
                    {
                        WriteSpan(i, parts, firstBlock[i] * 4);
                        for (int k = firstBlock[i] * 4; k < firstBlock[i + 1] * 4; k++) corners[size * 4 + k] = new(v.places[first + i] * 4, 1, v.slots * 4, depth);
                    }
                    mesh.SetVertexBufferData(parts, 0, size * 4, parts.Length, 1, Flags);
                }
                mesh.SetVertexBufferData(corners, 0, 0, corners.Length, 0, Flags);
                mesh.SetVertexBufferData(uv, 0, 0, uv.Length, 1, Flags);
                Indices(size, more);
                Submeshes(page.Runs.Length + 1);
            }

            private Run Key(int offset)
            {
                ref var s = ref owner.At(members[offset]);
                return new Run { Texture = images[offset]?.Texture, Smooth = s.Smooth, Tile = s.Tile,
                    Blend = s.Blend, Mask = s.Mask, Layer = layers == null ? 0 : layers[offset] };
            }

            private void Compile()
            {
                for (int i = 0; i < members.Length; i++) page.Compile(i, Key(i), owner.At(members[i]).CanSwap);
            }

            // xy is the corner's own UV. zw is the UV used when the quad is mirrored.
            private void Texture(int offset)
            {
                var shape = images[offset];
                if (shape == null) return;
                Corners(shape, out var a, out var b, out var c, out var d);
                int i = offset * 4;
                uv[i] = new(a.x, a.y, a.x, a.y);
                uv[i + 1] = new(b.x, b.y, d.x, d.y);
                uv[i + 2] = new(c.x, c.y, c.x, c.y);
                uv[i + 3] = new(d.x, d.y, b.x, b.y);
            }

            internal override void Set(int offset, bool value) => page.Set(offset, value);
            internal override void Change(int offset, bool layout) => page.Change(offset);

            internal override void Update(View v)
            {
                Dirty = false;
                bool compile = false;
                DecoGpuStats.Begin(DecoGpuStats.Stage.Record);
                for (int word = 0; word < page.Words; word++)
                {
                    uint bits = page.Take(word);
                    while (bits != 0)
                    {
                        int offset = word * 32 + Pop(ref bits);
                        DecoGpuStats.Records++;
                        if (!page.IsActive(offset)) { page.Hide(offset); continue; }
                        int id = members[offset];
                        ref var s = ref owner.At(id);
                        var image = rows[id].Image;
                        if (!ReferenceEquals(images[offset], image))
                        {
                            images[offset] = image;
                            Texture(offset);
                            mesh.SetVertexBufferData(uv, offset * 4, offset * 4, 4, 1, Flags);
                            UpdateSpan(offset);
                            compile |= !page.Rekey(offset, Key(offset));
                        }
                        if (masks[offset] != s.Mask)
                        {
                            masks[offset] = s.Mask;
                            compile |= !page.Rekey(offset, Key(offset));
                        }
                        // A depth page has one layer and one order.
                        if (layer < 0)
                        {
                            Renderer.gameObject.layer = layer = s.Layer;
                            Renderer.sortingLayerID = s.SortingLayer;
                            Renderer.sortingOrder = s.Order;
                        }
                        ref var q = ref v.quads[id];
                        var tint = Tint(s);
                        if (image.Alternate) page.Write(offset, q.B, q.C, q.D, q.A, tint);
                        else page.Write(offset, q.A, q.B, q.C, q.D, tint);
                    }
                }
                if (compile) Compile();
                boxDirty = true;
                DecoGpuStats.End(DecoGpuStats.Stage.Record);
                Queue(v);
                bool nextVisible = page.Active != 0;
                if (Visible != nextVisible)
                {
                    Visible = nextVisible;
                    Renderer.enabled = nextVisible && !Occluded;
                }
                if (!Visible) { wantsGrab = false; grabShared = false; return; }
                DecoGpuStats.Begin(DecoGpuStats.Stage.Submit);
                Submit(v);
                DecoGpuStats.End(DecoGpuStats.Stage.Submit);
            }

            internal unsafe Hit Rewrite(View v, int offset, int id, out int place)
            {
                ref var s = ref owner.At(id);
                ref var q = ref v.quads[id];
                var tint = Tint(s);
                var hit = images[offset].Alternate ? page.Rewrite(offset, in q.B, in q.C, in q.D, in q.A, in tint)
                    : page.Rewrite(offset, in q, in tint);
                if (hit == Hit.Written)
                {
                    place = v.places[first + offset];
                    v.recordPtr[place] = page.Records[offset];
                    // Other threads read this cache line all the time.
                    if (!boxDirty) boxDirty = true;
                    if (HasLinearBlend && !moved) moved = true;
                    return hit;
                }
                place = 0;
                return hit;
            }

            internal void Loosen() => page.MoveAll();

            // Hardware linear blend is pixel-exact whenever no native sprite/object shares the depth and
            // no active blended member overlaps any other active member of this same depth.
            private unsafe bool CanUseHwBlend(int count)
            {
                if (hwBlendPrograms == null || nativeAtSlot[pageIndex] || count == 0) return false;
                for (int i = count - 1; i >= 0; i--)
                {
                    var b = page.Runs[i].Blend;
                    if (b == DecorationBlendMode.None) break;
                    if (!IsLinearBlend(b)) return false;
                }
                if (page.Active <= 1) return true;
                if (page.Active > 64) return false;
                float* x0 = stackalloc float[64], y0 = stackalloc float[64], x1 = stackalloc float[64], y1 = stackalloc float[64];
                byte* isBlend = stackalloc byte[64];
                int n = 0;
                for (int w = 0; w < page.Words; w++)
                {
                    uint bits = page.ActiveWord(w);
                    while (bits != 0)
                    {
                        int offset = w * 32 + Pop(ref bits);
                        ref var r = ref page.Records[offset];
                        float lx = r.A.x, hx = lx, ly = r.A.y, hy = ly;
                        if (r.B.x < lx) lx = r.B.x; else if (r.B.x > hx) hx = r.B.x;
                        if (r.C.x < lx) lx = r.C.x; else if (r.C.x > hx) hx = r.C.x;
                        if (r.D.x < lx) lx = r.D.x; else if (r.D.x > hx) hx = r.D.x;
                        if (r.B.y < ly) ly = r.B.y; else if (r.B.y > hy) hy = r.B.y;
                        if (r.C.y < ly) ly = r.C.y; else if (r.C.y > hy) hy = r.C.y;
                        if (r.D.y < ly) ly = r.D.y; else if (r.D.y > hy) hy = r.D.y;
                        x0[n] = lx - 1e-4f; x1[n] = hx + 1e-4f;
                        y0[n] = ly - 1e-4f; y1[n] = hy + 1e-4f;
                        isBlend[n] = owner.At(members[offset]).Blend != DecorationBlendMode.None ? (byte)1 : (byte)0;
                        n++;
                    }
                }
                for (int a = 0; a < n; a++)
                {
                    if (isBlend[a] == 0) continue;
                    float ax0 = x0[a], ax1 = x1[a], ay0 = y0[a], ay1 = y1[a];
                    for (int b = 0; b < n; b++)
                        if (b != a && ax0 <= x1[b] && ax1 >= x0[b] && ay0 <= y1[b] && ay1 >= y0[b]) return false;
                }
                return true;
            }

            internal bool ActiveXyBounds(out float x0, out float y0, out float x1, out float y1)
            {
                if (boxDirty) ComputeBoxes();
                x0 = boxX0; y0 = boxY0; x1 = boxX1; y1 = boxY1;
                return hasActiveBox;
            }

            internal bool BlendedXyBounds(out float x0, out float y0, out float x1, out float y1)
            {
                if (boxDirty) ComputeBoxes();
                x0 = blendX0; y0 = blendY0; x1 = blendX1; y1 = blendY1;
                return hasBlendedBox;
            }

            private void ComputeBoxes()
            {
                boxDirty = false;
                float ax0 = float.PositiveInfinity, ay0 = float.PositiveInfinity, ax1 = float.NegativeInfinity, ay1 = float.NegativeInfinity;
                float bx0 = float.PositiveInfinity, by0 = float.PositiveInfinity, bx1 = float.NegativeInfinity, by1 = float.NegativeInfinity;
                bool anyA = false, anyB = false;
                for (int w = 0; w < page.Words; w++)
                {
                    uint bits = page.ActiveWord(w);
                    while (bits != 0)
                    {
                        int offset = w * 32 + Pop(ref bits);
                        ref var r = ref page.Records[offset];
                        float lx = r.A.x, hx = lx, ly = r.A.y, hy = ly;
                        if (r.B.x < lx) lx = r.B.x; else if (r.B.x > hx) hx = r.B.x;
                        if (r.C.x < lx) lx = r.C.x; else if (r.C.x > hx) hx = r.C.x;
                        if (r.D.x < lx) lx = r.D.x; else if (r.D.x > hx) hx = r.D.x;
                        if (r.B.y < ly) ly = r.B.y; else if (r.B.y > hy) hy = r.B.y;
                        if (r.C.y < ly) ly = r.C.y; else if (r.C.y > hy) hy = r.C.y;
                        if (r.D.y < ly) ly = r.D.y; else if (r.D.y > hy) hy = r.D.y;
                        anyA = true;
                        if (lx < ax0) ax0 = lx; if (hx > ax1) ax1 = hx;
                        if (ly < ay0) ay0 = ly; if (hy > ay1) ay1 = hy;
                        if (HasBlended && owner.At(members[offset]).Blend != DecorationBlendMode.None)
                        {
                            anyB = true;
                            if (lx < bx0) bx0 = lx; if (hx > bx1) bx1 = hx;
                            if (ly < by0) by0 = ly; if (hy > by1) by1 = hy;
                        }
                    }
                }
                hasActiveBox = anyA;
                boxX0 = ax0 - 1e-4f; boxY0 = ay0 - 1e-4f; boxX1 = ax1 + 1e-4f; boxY1 = ay1 + 1e-4f;
                hasBlendedBox = anyB;
                blendX0 = bx0 - 1e-4f; blendY0 = by0 - 1e-4f; blendX1 = bx1 + 1e-4f; blendY1 = by1 + 1e-4f;
            }

            internal void SyncBlend(View v)
            {
                int count = page.RunCount;
                bool hasBlend = count != 0 && page.Runs[count - 1].Blend != DecorationBlendMode.None;
                if (!hasBlend) return;
                bool nextHw = CanUseHwBlend(count);
                if (nextHw == hwBlend) return;
                hwBlend = nextHw;
                wantsGrab = !nextHw;
                if (!wantsGrab) grabShared = false;
                ApplyGrabAndMaterials(v, count, wantsGrab && !grabShared, extent);
            }

            internal void SetGrabShared(View v, bool shared)
            {
                if (grabShared == shared) return;
                grabShared = shared;
                if (!Visible || !wantsGrab) return;
                ApplyGrabAndMaterials(v, page.RunCount, !shared, extent);
            }

            private void ApplyGrabAndMaterials(View v, int count, bool grabbing, in Bounds bounds)
            {
                int total = grabbing ? count + 1 : count;
                if (total > mesh.subMeshCount)
                {
                    mesh.subMeshCount = total;
                    mesh.bounds = extent;
                }
                for (int i = total; i < submitted; i++) Clear(i);
                if (grabbing) mesh.SetSubMesh(count, new SubMeshDescriptor(members.Length * 6, 3) { vertexCount = 4, bounds = bounds }, Flags);
                submitted = total;
                grabs = grabbing;
                if (small.Length < count) Array.Resize(ref small, page.Runs.Length);
                Bind(v, count, grabbing);
            }

            private int Program(int i, int bound)
            {
                ref var run = ref page.Runs[i];
                if (looked.Length <= i) Array.Resize(ref looked, page.Runs.Length);
                looked[i] = run.Used;
                return Small(run, bound, hwBlend);
            }

            private void Bind(View v, int count, bool grabbing)
            {
                materials.Clear();
                for (int i = 0; i < count; i++) materials.Add(v.Variant(page.Runs[i], true, small[i] = Program(i, 0)));
                if (grabbing) materials.Add(grab);
                Renderer.SetSharedMaterials(materials);
                for (int i = 0; i < count; i++)
                {
                    DecoGpuStats.Blocks++;
                    page.Runs[i].Apply(v.block);
                    Renderer.SetPropertyBlock(v.block, i);
                }
            }

            private unsafe void Queue(View v)
            {
                var recDst = v.recordPtr;
                var recSrc = page.Records;
                var places = v.places;
                int turn = v.turn;
                for (int i = 0; i < page.RecordRanges.Count; i++)
                {
                    var r = page.RecordRanges.Items[i];
                    for (int j = r.Start; j < r.End; j++)
                    {
                        int place = places[first + j];
                        recDst[place] = recSrc[j];
                        v.recordEdits.Add(turn, place);
                    }
                }
                page.Uploaded();
            }

            private unsafe void Submit(View v)
            {
                bool layout = page.Layout();
                int count = page.RunCount;
                // CompileSlots puts the blended members last.
                bool hasBlend = count != 0 && page.Runs[count - 1].Blend != DecorationBlendMode.None;
                bool nextHw = hasBlend && CanUseHwBlend(count);
                bool modeChanged = nextHw != hwBlend;
                hwBlend = nextHw;
                wantsGrab = hasBlend && !nextHw;
                if (!wantsGrab) grabShared = false;
                bool grabbing = wantsGrab && !grabShared;
                int total = grabbing ? count + 1 : count;
                // Growing the submesh list makes Unity recompute bounds from slot numbers.
                bool resized = total > mesh.subMeshCount;
                if (resized) mesh.subMeshCount = total;
                var bounds = page.Bounds(v.planar);
                if (v.planar) bounds = new Bounds(new Vector3(0, 0, bounds.center.z), new Vector3(Wide, Wide, bounds.size.z));
                // A renderer culls and sorts by the mesh bounds. Submesh bounds follow layout changes only,
                // because every SetSubMesh call costs more than the rest of a one-quad update.
                if (resized || !extent.Equals(bounds)) mesh.bounds = extent = bounds;
                moved = false;
                if (!layout && !modeChanged && grabbing == grabs) return;
                if (page.IndexRange.End != 0)
                {
                    var r = page.IndexRange;
                    page.IndexRange = default;
                    float* idxDst = v.tailPtr;
                    for (int i = r.Start; i < r.End; i++)
                    {
                        int place = v.places[first + i];
                        if (idxDst[place] == page.Index[i]) continue;
                        idxDst[place] = page.Index[i];
                        v.indexEdits.Add(v.turn, place);
                    }
                }
                bool rebind = total != submitted || grabbing != grabs || modeChanged;
                // Unity logs a warning when a range overlaps one that is still stale.
                for (int i = 0; i < submitted; i++)
                    if (i >= count || layout && (page.Changes[i] & DecoPage.RangeChanged) != 0) Clear(i);
                if (small.Length < count) Array.Resize(ref small, page.Runs.Length);
                for (int i = 0; i < count; i++)
                {
                    int change = layout ? page.Changes[i] : 0;
                    ref var run = ref page.Runs[i];
                    if (i < submitted)
                    {
                        if (modeChanged || (change & DecoPage.KeyChanged) != 0 || run.Used > looked[i])
                            small[i] = Program(i, modeChanged ? 0 : small[i]);
                        rebind |= !ReferenceEquals(materials[i], v.Variant(run, true, small[i]));
                    }
                    if (resized || (change & DecoPage.RangeChanged) != 0) Range(i, run, bounds);
                }
                if (grabbing) mesh.SetSubMesh(count, new SubMeshDescriptor(members.Length * 6, 3) { vertexCount = 4, bounds = bounds }, Flags);
                submitted = total;
                grabs = grabbing;
                if (rebind)
                {
                    Bind(v, count, grabbing);
                    return;
                }
                for (int i = 0; i < count; i++)
                {
                    if (!layout || (page.Changes[i] & DecoPage.KeyChanged) == 0) continue;
                    DecoGpuStats.Blocks++;
                    page.Runs[i].Apply(v.block);
                    Renderer.SetPropertyBlock(v.block, i);
                }
            }
        }

        // Also runs on worker threads. SpriteRenderer draws its colour from bytes.
        private static Color Tint(in DecoState s) =>
            new(Whole(s.Color.r), Whole(s.Color.g), Whole(s.Color.b), Whole(s.Color.a * s.Opacity));

        // The engine clamps and rounds halves up, unlike Color32. Without the clamp an opacity of 4000% turns a soft edge solid.
        internal static float Whole(float v) => !(v > 0f) ? 0f : v >= 1f ? 1f : (int)((float)(v * 255f) + .5f) / 255f;

        private static void Corners(Shape shape, out Vector2 a, out Vector2 b, out Vector2 c, out Vector2 d) =>
            (a, b, c, d) = shape.Alternate ? (shape.B, shape.C, shape.D, shape.A) : (shape.A, shape.B, shape.C, shape.D);

        // Dense vertex streams for unsupported graphics APIs. A row with a blend or mask only gets here when
        // the graphics buffers cannot be created, and then loses the shared screen copy and the mask test.
        private sealed class Chunk : Page
        {
            private static readonly VertexAttributeDescriptor[] Layout = {
                new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
                new(VertexAttribute.Color, VertexAttributeFormat.Float32, 4, 1),
                new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 2)
            };
            private readonly int[] dense, layers;
            private readonly uint[] active, changed;
            private readonly Vector3[] minima, maxima;
            private readonly bool[] moved;
            private bool topology;
            private Vector3[] positions = Array.Empty<Vector3>();
            private Color[] colors;
            private Vector2[] uv;
            private Run[] runs;
            private int length, runCount, layer = -1, sortingLayer, order;

            internal Chunk(int[] members, int[] layers, int maxRuns) : base(members)
            {
                this.layers = layers;
                dense = new int[members.Length];
                active = new uint[(members.Length + 31) >> 5];
                changed = new uint[active.Length];
                minima = new Vector3[active.Length];
                maxima = new Vector3[active.Length];
                moved = new bool[active.Length];
                mesh.MarkDynamic();
                Allocate(members.Length, maxRuns);
            }

            internal override void Set(int offset, bool value)
            {
                uint bit = 1u << (offset & 31);
                ref var word = ref active[offset >> 5];
                if (value) word |= bit;
                else word &= ~bit;
                topology = true;
            }

            internal override void Change(int offset, bool layout)
            {
                changed[offset >> 5] |= 1u << (offset & 31);
                topology |= layout;
            }

            private void Allocate(int size, int maxRuns)
            {
                positions = new Vector3[size * 4];
                colors = new Color[size * 4];
                uv = new Vector2[size * 4];
                runs = new Run[maxRuns];
                mesh.SetVertexBufferParams(size * 4, Layout);
                // Resizing the submesh list scans every position. Unity empties the mesh
                // when undefined vertex memory holds a NaN.
                mesh.SetVertexBufferData(positions, 0, 0, positions.Length, 0, Flags);
                Indices(size);
                Submeshes(maxRuns);
            }

            private struct Span
            {
                private int first, end;
                internal bool Changed => end != 0;
                internal void Add<T>(Mesh mesh, T[] data, int start, int stream) where T : struct
                {
                    // Coalesce close edits; bound driver calls for scattered updates.
                    if (end != 0 && start - end > 64)
                    {
                        Upload(mesh, data, stream);
                        end = 0;
                    }
                    if (end == 0) first = start;
                    end = start + 4;
                }

                internal void Upload<T>(Mesh mesh, T[] data, int stream) where T : struct
                {
                    if (end == 0) return;
                    mesh.SetVertexBufferData(data, first, first, end - first, stream, Flags);
                    DecoGpuStats.Uploads++;
                    DecoGpuStats.Bytes += (end - first) * (stream == 0 ? 12 : stream == 1 ? 16 : 8);
                }
            }

            internal override void Update(View v)
            {
                Dirty = false;
                int n = topology ? 0 : length, total = topology ? 0 : runCount;
                Span pos = default, color = default, tex = default;
                bool rebuild = false;
                for (int word = 0; word < active.Length; word++)
                {
                    uint bits = topology ? active[word] : changed[word] & active[word];
                    changed[word] = 0;
                    while (bits != 0)
                    {
                        int offset = word * 32 + Pop(ref bits);
                        int id = members[offset];
                        int i = topology ? dense[offset] = n++ : dense[offset];
                        ref var s = ref owner.At(id);
                        if (topology)
                        {
                            if (i == 0)
                            {
                                if (layer != s.Layer) Renderer.gameObject.layer = layer = s.Layer;
                                if (sortingLayer != s.SortingLayer) Renderer.sortingLayerID = sortingLayer = s.SortingLayer;
                                if (order != s.Order) Renderer.sortingOrder = order = s.Order;
                            }
                            var r = new Run { Texture = rows[id].Image.Texture, Smooth = s.Smooth, Blend = s.Blend, Tile = s.Tile,
                                Start = i, Layer = layers == null ? 0 : layers[offset] };
                            // Every destination reader needs its own grab, even beside the same variant.
                            if (i == 0 || s.Blend != DecorationBlendMode.None || !runs[total - 1].Matches(r))
                            {
                                if (total >= runCount || !runs[total].Matches(r) || runs[total].Start != i) rebuild = true;
                                runs[total++] = r;
                            }
                            runs[total - 1].End = i + 1;
                        }
                        Write(v, id, i, ref pos, ref color, ref tex);
                    }
                }
                topology = false;
                bool nextVisible = n != 0;
                if (Visible != nextVisible)
                {
                    Visible = nextVisible;
                    Renderer.enabled = nextVisible && !Occluded;
                }
                if (!Visible) return;
                pos.Upload(mesh, positions, 0);
                color.Upload(mesh, colors, 1);
                tex.Upload(mesh, uv, 2);
                if (pos.Changed || length != n)
                {
                    // Cache bounds per 32 dense quads. Only dirty blocks and the
                    // shortened tail need another vertex scan.
                    int blocks = (n + 31) >> 5;
                    if (length != n) moved[blocks - 1] = true;
                    var min = positions[0];
                    var max = min;
                    for (int block = 0; block < blocks; block++)
                    {
                        if (moved[block])
                        {
                            moved[block] = false;
                            int start = block * 128;
                            int end = Math.Min(n * 4, start + 128);
                            Vector3 low = positions[start], high = low;
                            for (int i = start + 1; i < end; i++)
                            {
                                low = Vector3.Min(low, positions[i]);
                                high = Vector3.Max(high, positions[i]);
                            }
                            minima[block] = low;
                            maxima[block] = high;
                        }
                        min = Vector3.Min(min, minima[block]);
                        max = Vector3.Max(max, maxima[block]);
                    }
                    var next = new Bounds((min + max) * .5f, max - min + Vector3.one * .002f);
                    if (!mesh.bounds.Equals(next)) mesh.bounds = next;
                }
                bool layoutChanged = rebuild || total != runCount || length != n;
                if (layoutChanged)
                {
                    materials.Clear();
                    if (total > mesh.subMeshCount) mesh.subMeshCount = total;
                    // Unity logs a warning when a range overlaps one that is still stale.
                    for (int i = 0; i < runCount; i++) Clear(i);
                }
                if (layoutChanged)
                {
                    var bounds = mesh.bounds;
                    for (int i = 0; i < total; i++)
                    {
                        ref var run = ref runs[i];
                        Submesh(i, run, bounds);
                        materials.Add(v.Variant(run));
                    }
                    Renderer.SetSharedMaterials(materials);
                    for (int i = 0; i < total; i++)
                    {
                        runs[i].Apply(v.block);
                        Renderer.SetPropertyBlock(v.block, i);
                    }
                }
                runCount = total;
                length = n;
            }

            private void Write(View v, int id, int i, ref Span pos, ref Span color, ref Span tex)
            {
                ref var s = ref owner.At(id);
                var q = v.quads[id];
                var shape = rows[id].Image;
                if (shape.Alternate) (q.A, q.B, q.C, q.D) = (q.B, q.C, q.D, q.A);
                bool flip = Vector3.Cross(q.B - q.A, q.C - q.A).z > 0;
                if (flip) (q.B, q.D) = (q.D, q.B);
                int j = i * 4;
                if (i >= length || !positions[j].Equals(q.A) || !positions[j + 1].Equals(q.B) ||
                    !positions[j + 2].Equals(q.C) || !positions[j + 3].Equals(q.D))
                {
                    positions[j] = q.A; positions[j + 1] = q.B;
                    positions[j + 2] = q.C; positions[j + 3] = q.D;
                    moved[i >> 5] = true;
                    pos.Add(mesh, positions, j, 0);
                }
                var tint = Tint(s);
                if (i >= length || !colors[j].Equals(tint))
                {
                    colors[j] = colors[j + 1] = colors[j + 2] = colors[j + 3] = tint;
                    color.Add(mesh, colors, j, 1);
                }
                Corners(shape, out var a, out var b, out var c, out var d);
                if (flip) (b, d) = (d, b);
                if (i >= length || !uv[j].Equals(a) || !uv[j + 1].Equals(b) ||
                    !uv[j + 2].Equals(c) || !uv[j + 3].Equals(d))
                {
                    uv[j] = a; uv[j + 1] = b; uv[j + 2] = c; uv[j + 3] = d;
                    tex.Add(mesh, uv, j, 2);
                }
            }
        }
    }
}
