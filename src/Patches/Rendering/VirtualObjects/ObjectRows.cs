using System.Collections.Generic;
using System.Linq;
using ADOFAI;
using DG.Tweening;
using UnityEngine;

namespace Potato;

// Floor objects without their prefab. DecoStore owns their pose, opacity and depth like those of an image; FloorObject draws them.
internal sealed partial class DecoStore
{
    private FloorObjectKit kit;
    private FloorObject[] objects;

    private static bool IsObject(LevelEvent e) => FloorObject.IsFloor(e);

    // scrObjectDecoration.SetDepth copies these from the tile.
    private static void SyncDepth(ref DecoState s)
    {
        ref readonly var pose = ref VirtualTileRuntime.DecorationPose(s.Floor);
        s.Layer = pose.Layer != 0 ? pose.Layer : ADOBase.lm.meshFloor.GetComponentInChildren<FloorMesh>(true).gameObject.layer;
        s.SortingLayer = pose.SortingLayerId != 0 ? pose.SortingLayerId : SortingLayer.NameToID("Floor");
        s.Order = pose.Order;
    }

    // The colliders, borders and gizmos of the editor need the prefab, so only Play uses these rows.
    private void CreateObjects()
    {
        for (int id = 0; id < Count; id++)
        {
            ref var s = ref states[id];
            if (!s.External || s.Native is not null) continue;
            objects ??= new FloorObject[Count];
            // On a tie stock puts the highest low 12 bits of the material ID on top. Measured on 1KXYZO, images of the same depth cover floor objects.
            objects[id] = new FloorObject(id, kit, manager.transform, .01f + (4095 - Ties[id]) * .0001f);
            objects[id].Reset(s.Source);
        }
    }

    private void DestroyObjects()
    {
        if (objects != null) foreach (var row in objects) row?.Dispose();
        objects = null;
        kit?.Dispose();
        kit = null;
    }

    private void RemoveObject(int id)
    {
        if (objects?[id] == null) return;
        objects[id].Dispose();
        objects[id] = null;
    }

    private void PlaceObjects()
    {
        if (objects == null) return;
        DecoBatch.Pose pose = default;
        bool read = false;
        foreach (var row in objects)
        {
            if (row == null || !row.Show(states[row.Id])) continue;
            if (!read) { pose = DecoBatch.Pose.Read(manager.transform); read = true; }
            row.Place(states[row.Id], pose);
        }
    }

    // GetTaggedDecorations gives every row once, in this order.
    private static IEnumerable<FloorObject> Targets(ffxSetObjectPlus fx)
    {
        var store = Current;
        if (store?.objects == null || !ReferenceEquals(store.manager, fx.decManager)) yield break;
        string tags = fx.targetTags.Count == 1 && fx.targetTags[0] == Untagged[0] ? "" : string.Join(" ", fx.targetTags);
        foreach (int id in store.Resolve(tags))
            if (store.objects[id] is { } row) yield return row;
    }

    private static void SetObjects(ffxSetObjectPlus __instance)
    {
        if (ADOBase.controller.visualQuality == VisualQuality.Low && (ADOBase.isOfficialLevel || Persistence.forceVisualSettings)) return;
        foreach (var row in Targets(__instance)) row.Apply(__instance);
    }

    // Stock lists only the colour tweens of a floor object.
    private static void ObjectTweens(ffxSetObjectPlus __instance, ref IEnumerable<Tween> __result) =>
        __result = __result.Concat(Targets(__instance).Where(row => row.Tint is { active: true }).Select(row => row.Tint));
}
