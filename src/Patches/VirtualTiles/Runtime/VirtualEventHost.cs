using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using ADOFAI;
using ADOFAI.FloorFX;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using E = ADOFAI.LevelEventType;
using Object = UnityEngine.Object;
using static Potato.VirtualTileRuntime;

namespace Potato;

internal sealed class VirtualRangeEffect : ffxPlusBase
{
    internal long Key;
    internal VirtualEventHost Owner;
    public override void StartEffect(scrPlanet planet)
    {
        if (Owner != null && Owner == Events) Store.Fire(Key, TimeNow, Owner);
    }

    public override void ScrubToTime(float t)
    {
        if (Owner == null || Owner != Events || t < startTime) return;
        Store.Fire(Key, t, Owner);
        triggered = true;
    }
}

internal sealed class VirtualDataEffect : ffxPlusBase
{
    internal int Key;
    internal VirtualEventHost Owner;
    public override void StartEffect(scrPlanet planet)
    {
        if (Owner == Events) Owner.StartData(Store.Commands[Key], TimeNow, true);
    }

    public override void ScrubToTime(float t)
    {
        if (Owner != Events || t < startTime) return;
        Owner.StartData(Store.Commands[Key], startTime, false, t);
        triggered = true;
    }
}

internal sealed class VirtualEventHost : IVirtualSink, IDisposable
{
    private readonly GameObject root = new("VirtualEffects");
    // Awake looks for a floor among all components of its object, so thousands of effects on one object take quadratic time.
    private const int PerObject = 32;
    private GameObject shelf;
    private int shelved;
    private readonly Dictionary<long, ffxPlusBase> native = new();
    // One bit for each command in native. Most timed events have no effect there.
    private uint[] hosted;
    private readonly HashSet<int> tagged = new();
    private readonly List<int> hosts = new();
    private readonly Dictionary<long, ffxPlusBase> nested = new();
    internal readonly HashSet<Filter> Filters = new();
    private VirtualDecorationScheduler decorations;
    private VirtualFilterScheduler filters;
    private int[] index;
    private static bool Scheduled(E type) => type is E.MoveDecorations or E.SetFilter or E.SetFilterAdvanced;
    private float time;
    private int checkpoint;
    private double now;
    private float pitch;
    private scrController controller;
    private bool full, settingsReady, landing;
    private ffxPlusBase timedEffect;
    private ffxFlashPlus front, back;
    private ffxCameraPlus camera, finishing;
    private static readonly AccessTools.FieldRef<ffxFlashPlus, Material> FlashMaterial =
        AccessTools.FieldRefAccess<ffxFlashPlus, Material>("material");
    private static readonly Action<ffxFlashPlus> UpdateLayer = AccessTools.MethodDelegate<Action<ffxFlashPlus>>(
        AccessTools.DeclaredMethod(typeof(ffxFlashPlus), "UpdateFlashLayer"));

    private static readonly AccessTools.FieldRef<Tween> ShakeTween =
        AccessTools.StaticFieldRefAccess<Tween>(AccessTools.Field(typeof(ffxShakeScreenPlus), "shakeTween"));

    internal static HashSet<ffxPlusBase> Bucket(scrFloor f, int i) => i switch
    {
        0 => f.perfectEffects, 1 => f.earlyPerfectEffects, 2 => f.latePerfectEffects,
        3 => f.veryEarlyEffects, 4 => f.veryLateEffects, 5 => f.tooEarlyEffects,
        6 => f.tooLateEffects, 7 => f.lossEffects, 8 => f.onCheckpointEffects,
        _ => throw new ArgumentOutOfRangeException(nameof(i))
    };

    internal static void ClearBuckets(scrFloor f)
    {
        for (int i = 0; i < 9; i++) Bucket(f, i).Clear();
    }

    private static bool Claimed(in VirtualEvent e, HashSet<int> tags) =>
        e.Manual || e.ConditionalMask != 0 || (tags.Count > 0 && tags.Contains(e.FloorId));

    private static bool LogicalCamera(in VirtualEvent e, bool claimed) =>
        e.Type == E.MoveCamera && !claimed && e.SourceId >= 0;

    private static bool NeedsPeers(E type) => type == E.SetInputEvent || !EventRouteTable.IsKnown(type);

    internal static void Validate(VirtualFloorStore store, LevelData data, float pitch)
    {
        var ids = new HashSet<int>();
        var blocking = new HashSet<int>();
        var tags = new HashSet<int>();
        foreach (var e in store.Commands)
            if (NeedsPeers(e.Type)) tags.Add(e.FloorId);
        int count = 0;
        foreach (var item in store.Commands)
        {
            var route = EventRouteTable.Route(item.Type);
            bool claimed = Claimed(item, tags);
            if (!claimed && (route is VirtualEventRoute.Data or VirtualEventRoute.Range || Scheduled(item.Type))) continue;
            if (++count > 32768) throw new FormatException("Native effect budget exceeded");
            if (claimed || route == VirtualEventRoute.Pinned && !LogicalCamera(item, claimed))
            {
                ids.Add(item.FloorId);
                // These only need a stable floor. Everything else may act on the hit itself.
                if (claimed || item.RunOnHit || item.Type is not (E.MoveCamera or E.SetFilterAdvanced or E.SetObject))
                    blocking.Add(item.FloorId);
            }
            if (item.Type == E.CallMethod)
            {
                string method = store.Materialize(item.SourceId).GetString("method").TrimAllSpaces().Split('(')[0];
                if (method is not (nameof(Level.Init) or nameof(Level.Hit) or nameof(Level.HideDecorations) or nameof(Level.ShowDecorations)))
                    throw new FormatException("Unaudited CallMethod target: " + method);
            }
            if (item.Type == E.AddComponent &&
                store.Materialize(item.SourceId).GetString("component") is not ("ffxTweenBlizzardPlus" or
                    "ffxFlashPlus" or "ffxShakeScreenPlus" or "ffxSetFrameRatePlus" or "ffxBloomPlus"))
                throw new FormatException("Unaudited AddComponent target");
        }
        foreach (var r in store.Regions)
        {
            if (r.Id >= store.Count - 1) throw new FormatException("Freeroam needs an exit floor");
            if (r.Duration > 131072 && (r.OnBeat != HitSound.None || r.OffBeat != HitSound.None))
                throw new FormatException("Freeroam sound budget exceeded");
            ids.Add(r.Id);
            ids.Add(r.Id + 1);
            blocking.Add(r.Id);
            blocking.Add(r.Id + 1);
            if ((long)r.Width * r.Height > 1024) throw new FormatException("Freeroam grid exceeds 1024 cells");
        }
        if (ids.Count > VirtualFloorProxyPool.AnchorLimit) throw new FormatException("Effect anchor budget exceeded");
        VirtualAttachmentsBridge.Index(store, pitch, ids, data.hitsound, blocking);
    }

    internal void Build(LevelData level, float pitch)
    {
        root.transform.SetParent(Game.transform, false);
        var unique = new HashSet<int>();
        int moves = 0, filterCount = 0;
        foreach (var e in Store.Commands)
        {
            if (NeedsPeers(e.Type)) tagged.Add(e.FloorId);
            if (e.Repeat != 0) continue;
            if (e.Type == E.MoveDecorations) moves++;
            if (e.Type is E.SetFilter or E.SetFilterAdvanced) filterCount++;
        }
        hosted = new uint[(Store.Commands.Count + 31) >> 5];
        if (moves + filterCount > 0) index = new int[Store.Commands.Count];
        if (moves > 0) decorations = new VirtualDecorationScheduler(Store, index, root, moves);
        if (filterCount > 0) filters = new VirtualFilterScheduler(Store, index, root, filterCount, Filters);
        foreach (var e in Store.Commands)
        {
            var route = EventRouteTable.Route(e.Type);
            bool claimed = Claimed(e, tagged);
            if (Scheduled(e.Type) && !claimed) continue;
            bool logicalCamera = LogicalCamera(e, claimed);
            bool pinned = route == VirtualEventRoute.Pinned && !logicalCamera || claimed;
            if (route is VirtualEventRoute.Data or VirtualEventRoute.Range && !pinned) continue;
            int id = e.FloorId;
            if (unique.Add(id)) hosts.Add(id);
            scrFloor f = pinned ? Pool.Anchor(id) : null;
            var source = Store.Materialize(e.SourceId);
            ffxPlusBase fx;
            if (source == null)
            {
                var cam = f.gameObject.AddComponent<ffxCameraPlus>();
                cam.targetPos = level.camPosition * ADOBase.controller.tileSize;
                cam.targetRot = level.camRotation;
                cam.targetZoom = level.camZoom / 100f;
                cam.movementType = level.camRelativeTo;
                cam.dontDisable = level.camEnabledOnLowVFX;
                cam.ease = Ease.Linear;
                cam.startTime = cam.duration = 0;
                f.plusEffects.Insert(0, cam);
                fx = cam;
            }
            else if (pinned && route != VirtualEventRoute.Range && !Scheduled(e.Type) && !e.BackgroundImage)
            {
                if (e.Type == E.Checkpoint && !f.GetComponent<ffxCheckpoint>())
                {
                    var cp = f.gameObject.AddComponent<ffxCheckpoint>();
                    Store.Read(id, out var checkpointFloor);
                    cp.scrubFourBack = checkpointFloor.ScrubFourBack;
                }
                int first = f.plusEffects.Count;
                float offset = e.DegreeOffset - source.GetFloat("angleOffset");
                fx = scnGame.ApplyEvent(source, level.bpm, pitch, Pool.Slots, offset, id);
                // Extensions can handle the event directly without returning a native effect.
                if (!fx && !EventRouteTable.IsKnown(e.Type)) continue;
                if (!fx) throw new InvalidOperationException("No native handler for " + e.Type);
                if (f.plusEffects.Count > first + 1) nested.Add(e.Key, f.plusEffects[first]);
            }
            else
            {
                if (route == VirtualEventRoute.Range || Scheduled(e.Type))
                {
                    if (Scheduled(e.Type))
                    {
                        var handle = f.gameObject.AddComponent<VirtualDataEffect>();
                        handle.Key = (int)e.Key;
                        handle.Owner = this;
                        fx = handle;
                    }
                    else
                    {
                        var handle = f.gameObject.AddComponent<VirtualRangeEffect>();
                        handle.Key = e.Key;
                        handle.Owner = this;
                        fx = handle;
                    }
                    fx.hifiEffect = e.Hifi;
                    fx.disableIfMinFx = e.DisableIfMin;
                    fx.disableIfMaxFx = e.DisableIfMax;
                    fx.duration = e.Duration;
                    string eventTag = source.GetString("eventTag");
                    if (!string.IsNullOrEmpty(eventTag))
                        foreach (var tag in eventTag.Split(' '))
                            if (Game.decManager.hitboxEventTagDecorations.TryGetValue(tag, out var decos))
                                foreach (var deco in decos) deco.hitboxEvents.Add(fx);
                }
                else if (logicalCamera) fx = Shelf().AddComponent<ffxCameraPlus>();
                else fx = Create(pinned ? f.gameObject : Shelf(), e.Type);
                Store.Read(id, out var sample);
                fx.floorID = id;
                fx.floors = Pool.Slots;
                fx.crotchet = 60f / (level.bpm * pitch * sample.Speed);
                if (e.BackgroundImage) Image((ffxCustomBackgroundPlus)fx, source);
                else
                {
                    fx.Decode(source);
                    fx.sourceLevelEvent = source;
                }
                if (pinned) f.plusEffects.Add(fx);
            }
            fx.startTime = e.StartTime;
            fx.degreeOffset = e.DegreeOffset;
            fx.runManually |= e.Manual;
            if (e.ConditionalMask != 0)
            {
                fx.conditionalInfo = new bool[9];
                for (int b = 0; b < 9; b++) fx.conditionalInfo[b] = (e.ConditionalMask & (1 << b)) != 0;
            }
            native.Add(e.Key, fx);
            hosted[e.Key >> 5] |= 1u << (int)e.Key;
        }
        hosts.Sort();
    }

    private GameObject Shelf()
    {
        if (shelved++ % PerObject == 0)
        {
            shelf = new GameObject("Effects");
            shelf.transform.SetParent(root.transform, false);
        }
        return shelf;
    }

    private static ffxPlusBase Create(GameObject g, E type) => type switch
    {
        E.Flash => g.AddComponent<ffxFlashPlus>(), E.ShakeScreen => g.AddComponent<ffxShakeScreenPlus>(),
        E.Bloom => g.AddComponent<ffxBloomPlus>(),
        E.HallOfMirrors => g.AddComponent<ffxHallOfMirrorsPlus>(), E.ScreenTile => g.AddComponent<ffxScreenTilePlus>(),
        E.ScreenScroll => g.AddComponent<ffxScreenScrollPlus>(), E.CustomBackground => g.AddComponent<ffxCustomBackgroundPlus>(),
        E.SetFrameRate => g.AddComponent<ffxSetFrameRatePlus>(),
        E.SetText => g.AddComponent<ffxSetTextPlus>(), E.SetDefaultText => g.AddComponent<ffxSetDefaultText>(),
        E.SetParticle => g.AddComponent<ffxSetParticlePlus>(), E.EmitParticle => g.AddComponent<ffxEmitParticlePlus>(),
        E.PlaySound => g.AddComponent<ffxPlaySound>(), E.KillPlayer => g.AddComponent<ffxKillPlayer>(),
        E.ScalePlanets => g.AddComponent<ffxScalePlanetsPlus>(), E.CallMethod => g.AddComponent<ffxCallMethod>(),
        _ => throw new NotSupportedException(type.ToString())
    };

    private static void Image(ffxCustomBackgroundPlus fx, LevelEvent e)
    {
        fx.color = e.GetColor("color");
        fx.filePath = e.GetString("bgImage");
        fx.imageColor = e.GetColor("imageColor");
        fx.parallax = e.info.propertiesInfo["parallax"].CheckIfEnabled(e, null) ? e.Get<Vector2>("parallax") / 100f : Vector2.one;
        var mode = e.Get<BgDisplayMode>("bgDisplayMode");
        fx.tiled = mode == BgDisplayMode.Tiled;
        fx.fitScreen = mode != BgDisplayMode.Unscaled;
        fx.scalingRatio = e.GetInt("scalingRatio") / 100f;
        fx.originalSize = e.Get<Vector2>("originalSize");
        fx.looping = e.GetBool("loopBG");
        fx.lockRot = e.GetBool("lockRot");
        fx.imageSmoothing = e.GetBool("imageSmoothing");
    }

    internal void RefreshTimes()
    {
        foreach (var e in Store.Commands)
            if (Hosted(e.Key, out var fx)) fx.startTime = e.StartTime;
    }

    private bool Hosted(long key, out ffxPlusBase fx)
    {
        fx = null;
        return (hosted[key >> 5] & 1u << (int)key) != 0 && native.TryGetValue(key, out fx);
    }

    internal void Prepare(int id)
    {
        scrVfxPlus.instance.Reset();
        checkpoint = -1;
        StartId = id;
        foreach (var f in Pool.Residents) ClearBuckets(f);
        foreach (int host in hosts) Store.Dispatch(host, VirtualPhase.Prepare, this);
        if (id == 0)
        {
            // Start_Rewind follows at once. In the editor it completes every running tween.
            landing = ADOBase.isLevelEditor;
            try { scrVfxPlus.instance.ScrubToTime(0); }
            finally { landing = false; }
        }
        else if (checkpoint >= 0)
            foreach (var fx in Pool.Slots[checkpoint].onCheckpointEffects) fx.triggered = false;
    }

    public bool Allows(in VirtualEvent item, VirtualPhase phase)
    {
        if (phase is not (VirtualPhase.Timed or VirtualPhase.Scrub)) return true;
        if (!settingsReady) VisualSettings();
        var c = controller;
        var quality = full ? VisualQuality.High : c.visualQuality;
        var effects = full || phase == VirtualPhase.Scrub && !Persistence.forceVisualSettings ? VisualEffects.Full : c.visualEffects;
        bool play = phase == VirtualPhase.Scrub || !GCS.practiceMode || c.currentState < States.Fail;
        bool effect = Hosted(item.Key, out var fx);
        if (phase == VirtualPhase.Timed) timedEffect = fx;
        if (effect)
        {
            if (fx.triggered || fx.runManually && item.ConditionalMask == 0) return false;
            if (play && fx.IsAllowedByVisualSettings(quality, effects)) return true;
            if (phase == VirtualPhase.Timed) fx.triggered = true;
            return false;
        }
        return play && (!item.Hifi || quality == VisualQuality.High) &&
            (!item.DisableIfMin || effects != VisualEffects.Minimum) && (!item.DisableIfMax || effects != VisualEffects.Full);
    }

    public void Emit(in VirtualEvent item, VirtualPhase phase)
    {
        if (Scheduled(item.Type) && phase is VirtualPhase.Timed or VirtualPhase.Scrub)
        {
            if (phase == VirtualPhase.Scrub && item.StartTime > time) return;
            StartData(item, item.StartTime, false, phase == VirtualPhase.Scrub ? time : null);
            if (phase == VirtualPhase.Timed && timedEffect is VirtualDataEffect) timedEffect.triggered = true;
            return;
        }
        // Deliver calls Allows immediately before Emit. Timed ranges activate directly in the store.
        ffxPlusBase fx;
        if (phase == VirtualPhase.Timed)
        {
            fx = timedEffect;
            if (ReferenceEquals(fx, null)) return;
            if ((nested.Count == 0 || !nested.ContainsKey(item.Key)) && now >= fx.startTime + fx.duration * pitch &&
                Defer(fx)) return;
            Flush();
        }
        else if (!Hosted(item.Key, out fx)) return;
        if (nested.Count != 0 && nested.TryGetValue(item.Key, out var inner) && !inner.runOnHit) Run(inner, phase);
        if (phase == VirtualPhase.Prepare)
        {
            for (int b = 0; b < 9; b++)
                if ((item.ConditionalMask & (1 << b)) != 0)
                {
                    Bucket(fx.floor, b).Add(fx);
                    if (b == 8 && item.FloorId <= StartId) checkpoint = item.FloorId;
                }
            fx.triggered = item.ConditionalMask != 0 || fx.runManually;
        }
        Run(fx, phase);
    }

    internal void CollectFilters(HashSet<MonoBehaviour> found) => filters?.Collect(Filters, found);

    internal void Advance(double song)
    {
        now = song;
        // forceVisualSettings queries the platform branch. Only read it on event frames.
        settingsReady = false;
        Store.Advance(song, this);
        Flush();
        Tick();
    }

    // The game's own tweens follow the frame time, as the camera does. The song time stands still whenever the audio clock
    // corrects itself, which shook decorations that move along with the camera.
    internal void Tick()
    {
        double clock = Store.TweenClock;
        decorations?.Tick(clock);
        filters?.Tick(clock);
    }

    internal void StartData(in VirtualEvent item, double start, bool manual, float? scrub = null)
    {
        float duration = item.Duration;
        double clock = Store.TweenClock;
        if (scrub.HasValue && duration > 0)
        {
            // ffxPlusBase tests the unscaled end first, then seeks in calibrated tween seconds.
            float t = scrub.Value;
            double end = start + item.Duration;
            if (landing || t >= end || Mathf.Approximately(t, (float)end)) duration = 0;
            else clock -= Math.Max(0, (t - (float)start) / pitch - scrConductor.calibration_i);
        }
        if (item.Type == E.MoveDecorations) decorations.Start(index[item.Key], clock, duration);
        else filters.Start(index[item.Key], clock, duration);
        if (manual) Tick();
    }

    private void VisualSettings()
    {
        settingsReady = true;
        pitch = ADOBase.conductor.song.pitch;
        controller = ADOBase.controller;
        full = !ADOBase.isOfficialLevel && !Persistence.forceVisualSettings;
    }

    // Only complete, absolute writes can replace one another. A relative move, partial
    // axis, or unrelated native effect may read the previous result and must see it.
    internal bool Defer(ffxPlusBase fx)
    {
        if (fx is ffxFlashPlus flash)
        {
            if (ffxFlashPlus.legacyFlash && !flash.FG && controller.visualQuality == VisualQuality.Low)
            {
                fx.triggered = true;
                return true;
            }
            if (flash.FG || ffxFlashPlus.legacyFlash) front = flash;
            else back = flash;
        }
        else if (fx is ffxCameraPlus move)
        {
            if (!ReferenceEquals(camera, null) && (!Absolute(camera) || !Absolute(move) || camera.movementType != move.movementType))
                Flush();
            camera = move;
        }
        else return false;
        fx.triggered = true;
        return true;
    }

    private static bool Absolute(ffxCameraPlus m) =>
        m.movementTypeUsed && !m.movementTypeIsLastPosition && m.positionUsed && m.rotationUsed && m.zoomUsed &&
        float.IsFinite(m.targetPos.x) && float.IsFinite(m.targetPos.y);

    private void Flush()
    {
        if (!ReferenceEquals(camera, null))
        {
            finishing = camera;
            camera = null;
            try { finishing.StartEffect(); }
            finally { finishing = null; }
        }
        if (!ReferenceEquals(front, null)) { FinishFlash(front); front = null; }
        if (!ReferenceEquals(back, null)) { FinishFlash(back); back = null; }
    }

    private static void FinishFlash(ffxFlashPlus flash)
    {
        var c = ADOBase.controller;
        if (c.visualEffects == VisualEffects.Minimum || c.visualQuality == VisualQuality.Low && !flash.FG) return;
        if (!FlashMaterial(flash)) flash.FlashSetup();
        if (ffxFlashPlus.legacyFlash) UpdateLayer(flash);
        var material = FlashMaterial(flash);
        DOTween.Kill(material, complete: true);
        material.color = flash.endColor;
    }

    // Keep the game's camera mode changes, tween cancellation and relative-position math.
    // Intercept only the final tween creation for an already completed virtual move.
    internal static IEnumerable<CodeInstruction> CameraIL(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        int at = code.FindIndex(c => c.StoresField(AccessTools.Field(typeof(scrCamera), "lastUsedMovementType"))) + 1;
        if (at <= 0 || at + 1 >= code.Count || !code[at].IsLdarg(0) ||
            !code[at + 1].LoadsField(AccessTools.Field(typeof(ffxCameraPlus), "positionUsed"))) return code;
        var resume = generator.DefineLabel();
        var first = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[at]);
        code[at].labels.Add(resume);
        code.InsertRange(at, new[] { first, new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(ffxCameraPlus), "camParent")),
            CodeInstruction.Call(typeof(VirtualEventHost), nameof(FinishCamera)),
            new CodeInstruction(OpCodes.Brfalse, resume), new CodeInstruction(OpCodes.Ret) });
        return code;
    }

    private static bool FinishCamera(ffxCameraPlus move, Transform parent)
    {
        if (!ReferenceEquals(Events?.finishing, move)) return false;
        if (move.positionUsed || move.movementTypeUsed)
        {
            var position = parent.position;
            if (!float.IsNaN(move.finalPos.x)) position.x = move.finalPos.x;
            if (!float.IsNaN(move.finalPos.y)) position.y = move.finalPos.y;
            parent.position = position;
        }
        if (move.rotationUsed || move.movementTypeUsed && move.movementTypeIsLastPosition)
        {
            bool relative = (move.movementTypeUsed || !ffxCameraPlus.legacyRelativeTo) &&
                move.cam.lastUsedMovementType == CamMovementType.LastPosition;
            move.vfx.camAngle = move.targetRot + (relative ? move.vfx.camAngle : 0);
        }
        if (move.zoomUsed) move.cam.zoomSize = move.targetZoom;
        return true;
    }

    private void Run(ffxPlusBase fx, VirtualPhase phase)
    {
        switch (phase)
        {
            case VirtualPhase.Prepare: fx.PrepVfx(); break;
            case VirtualPhase.Scrub: if (!FinishShake(fx)) fx.ScrubToTime(time); break;
            case VirtualPhase.Timed: fx.StartEffect(); fx.triggered = true; break;
            default: fx.StartEffect(ADOBase.controller.chosenPlanet); break;
        }
    }

    // A scrub builds a shake's random path and completes it at once, which only leaves the camera at rest.
    private bool FinishShake(ffxPlusBase fx)
    {
        if (fx is not ffxShakeScreenPlus shake) return false;
        double end = shake.startTime + shake.duration;
        if (time < shake.startTime || time < end && !Mathf.Approximately(time, (float)end)) return false;
        ShakeTween()?.Kill(complete: true);
        if (shake.duration != 0 && ADOBase.controller.visualEffects != VisualEffects.Minimum) shake.cam.shake = Vector3.zero;
        shake.triggered = true;
        return true;
    }

    internal void Seek(float t)
    {
        time = t;
        VisualSettings();
        decorations?.Reset(true);
        filters?.Reset();
        // Direct scrubs can precede the first Update, when no frame has supplied calibration yet.
        Store.Seek(StartId, t, this, scrConductor.calibration_i, Time.time, landing);
        Store.Anchor(Time.timeAsDouble);
        Tick();
        Pool.UpdatePoses(t);
    }

    internal void Delay(ffxPlusBase fx, scrPlanet planet)
    {
        var c = ADOBase.conductor;
        float delay = 60f / c.bpm / c.song.pitch * fx.floor.speed * (fx.degreeOffset / 180f);
        DOVirtual.DelayedCall(delay, () =>
        {
            if (this == Events && fx && !ADOBase.controller.paused) fx.StartEffect(planet);
        }, false).SetTarget(this);
    }

    internal void Reset()
    {
        decorations?.Reset(false);
        filters?.Reset();
        front = back = null;
        camera = finishing = null;
        DOTween.Kill(this);
        foreach (var fx in native.Values)
        {
            if (!fx) continue;
            fx.triggered = false;
            if (fx is ffxPlaySound sound) sound.startEffectOffset = 1;
        }
        foreach (var fx in nested.Values) if (fx) fx.triggered = false;
    }

    public void Dispose()
    {
        filters?.Reset(true);
        filters = null;
        Reset();
        foreach (var f in Pool.Residents)
        {
            ClearBuckets(f);
            f.plusEffects.Clear();
        }
        foreach (var fx in nested.Values) Destroy(fx);
        bool scaled = false;
        foreach (var fx in native.Values)
        {
            if (fx is ffxScalePlanetsPlus)
            {
                scaled = true;
                if (fx) Object.DestroyImmediate(fx);
            }
            else Destroy(fx);
        }
        // ScalePlanets shares the planets' handles. Its Kill dereferences player one
        // even when Unity already tore down the controller during scene unload.
        if (scaled && ADOBase.playerManager?.players is { } players)
            foreach (var player in players)
                if (player?.planetarySystem?.allPlanets is { } planets)
                    foreach (var planet in planets)
                        if (planet) planet.scaleTween.Kill();
        if (root) Object.Destroy(root);
        native.Clear();
        nested.Clear();
    }

    private static void Destroy(ffxPlusBase fx)
    {
        if (!fx) return;
        fx.Kill();
        Object.DestroyImmediate(fx);
    }
}
