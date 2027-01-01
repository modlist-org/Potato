using System;
using UnityEngine;

namespace Potato;

// Floors that no page holds are sampled on every pass, though most of them are transparent or off screen.
// One that showed nothing is left alone until its pose, the hits, the paint or the pages around it change.
internal sealed partial class VirtualFloorRenderer
{
    private enum Shown { Something, Nothing, OffScreen }

    private struct Rest
    {
        internal int Key, Frame, Pass, Version, Epoch, Hit, Ranges, Layers;
        internal double Song;
        internal PoseStamp Pose;
        // Transparent floors, floors that are off screen while their sphere is, and those of both to leave out of this pass.
        internal uint Clear, Away, Skip;
        internal Vector4[] Spheres;
    }

    private const int RestBits = 32;
    private readonly Rest[] rests = new Rest[128];
    private bool resting;
    private Shown shown;
    private float shownReach;

    private ref Rest RestOf(int id) => ref rests[id / RestBits & (rests.Length - 1)];

    private bool Rests(int id)
    {
        if (!resting) return false;
        ref var r = ref RestOf(id);
        return r.Key == id / RestBits + 1 && r.Pass == lightPass && (r.Skip >> (id & (RestBits - 1)) & 1) != 0;
    }

    // Tells the traversal which floors of the probed leaves it still has to visit.
    private void MarkWanted(double song, int hit)
    {
        // Drop compacts the replay list after whole pages have been submitted.
        var remaining = tree.Probed;
        int ranges = packedCount;
        for (int i = 0; i < packedCount; i++) ranges = (ranges * 31 + packedRanges[i].First) * 31 + packedRanges[i].End;
        var wanted = tree.Want();
        const int words = BoundsHierarchy.LeafSize / RestBits;
        for (int i = 0; i < remaining.Length; i++)
        {
            var (first, end) = remaining[i];
            var want = wanted.AsSpan(i * words, words);
            if (Woven(first)) { want.Clear(); continue; }
            for (int word = 0; word < words; word++)
            {
                int left = end - first - word * RestBits;
                want[word] = left >= RestBits ? uint.MaxValue : left <= 0 ? 0 : (1u << left) - 1;
            }
            if (packedByLeaf.TryGetValue(first / BoundsHierarchy.LeafSize, out ulong span))
                for (int p = (int)(span >> 32); p < (int)(uint)span; p++)
                {
                    var (low, high, page) = packedRanges[p];
                    for (int id = low; id < high; id += RestBits)
                    {
                        uint all = high - id >= RestBits ? uint.MaxValue : (1u << (high - id)) - 1;
                        want[(id - first) / RestBits] &= ~(all & ~page.Holes[(id - low) / RestBits]);
                    }
                }
            for (int word = 0; word < words; word++)
                if (want[word] != 0) want[word] &= ~Resting(first + word * RestBits, end, song, hit, ranges);
        }
        resting = true;
    }

    private uint Resting(int first, int end, double song, int hit, int ranges)
    {
        ref var r = ref RestOf(first);
        int key = first / RestBits + 1;
        if (r.Key != key || r.Frame < activeFrame - 1 || r.Epoch != paintEpoch || r.Hit != hit || r.Ranges != ranges || r.Layers != mask ||
            r.Pose.Attempt != store.AttemptVersion)
        {
            r.Key = key;
            r.Epoch = paintEpoch;
            r.Hit = hit;
            r.Ranges = ranges;
            r.Layers = mask;
            r.Clear = r.Away = 0;
        }
        else if ((r.Clear | r.Away) != 0 && (r.Version != store.FrameVersion || r.Song != song))
        {
            // A new colour alone shows nothing on these floors.
            Span<uint> changed = stackalloc uint[1], tint = stackalloc uint[1];
            uint keep = store.TryPoseChanges(r.Pose, song, first, Math.Min(first + RestBits, end), changed, tint) ? ~changed[0] : 0;
            r.Clear &= keep;
            r.Away &= keep;
        }
        r.Frame = activeFrame;
        r.Pass = lightPass;
        r.Version = store.FrameVersion;
        r.Song = song;
        r.Pose = store.StampPose(song);
        uint skip = r.Clear;
        for (uint bits = r.Away; bits != 0; bits &= bits - 1)
        {
            var s = r.Spheres[FloorInstances.Low(bits)];
            if (OffScreen(s, s.w)) skip |= bits & (0 - bits);
        }
        return r.Skip = skip;
    }

    private bool OffScreen(in Vector3 center, float reach)
    {
        var extent = new Vector3(reach, reach, reach);
        return Beyond(center, extent) && !tree.Frustum.Visible(in center, in extent);
    }

    // Runs right after Emit. The sample is as old as the stamp.
    private void NoteRest(int id, in TilePose pose)
    {
        ref var r = ref RestOf(id);
        if (r.Key != id / RestBits + 1 || r.Pass != lightPass) return;
        uint bit = 1u << (id & (RestBits - 1));
        r.Clear &= ~bit;
        r.Away &= ~bit;
        if (shown == Shown.Something) return;
        // The pages before this floor light the next two. Holds, taps and regions have state of their own.
        if (id == VirtualTileRuntime.PortalId || pose.FlashColor != 0 || store.Interleaves(id) || id > 0 && Packed(id - 1, out _) || id > 1 && Packed(id - 2, out _)) return;
        // A light still follows its floor in the frame after it was on screen.
        if (lights.TryGetValue(id, out var light) && !light.Settled(pose.Opacity, pose.Glow) && light.Seen >= activeFrame - 1) return;
        if (shown == Shown.Nothing) { r.Clear |= bit; return; }
        float scale = Math.Max(Math.Max(Math.Abs(pose.Scale.x), Math.Abs(pose.Scale.y)), Math.Abs(pose.Scale.z));
        float reach = shownReach;
        if (top.Mesh != null) reach = Math.Max(reach, Reach(top.Mesh.Bounds, top.Local));
        if (bottom.Mesh != null) reach = Math.Max(reach, Reach(bottom.Mesh.Bounds, bottom.Local));
        reach = reach * scale * 1.001f + .01f;
        if (!float.IsFinite(reach) || !OffScreen(pose.Position, reach)) return;
        r.Spheres ??= new Vector4[RestBits];
        r.Spheres[id & (RestBits - 1)] = new Vector4(pose.Position.x, pose.Position.y, pose.Position.z, reach);
        r.Away |= bit;
    }
}
