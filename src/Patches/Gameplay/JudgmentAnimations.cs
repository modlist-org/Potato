using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using static Potato.GameplayIL;

namespace Potato;

public sealed partial class DOTweenBatchAndHudHandlesModule
{
    private static readonly AccessTools.FieldRef<scrHitTextMesh, Vector3> TextPosition =
        AccessTools.FieldRefAccess<scrHitTextMesh, Vector3>("textPos");
    private static readonly AccessTools.FieldRef<TMP_Text, Color> FontColor =
        AccessTools.FieldRefAccess<TMP_Text, Color>("m_fontColor");
    private static readonly AccessTools.FieldRef<TMP_Text, Color32> FontColor32 =
        AccessTools.FieldRefAccess<TMP_Text, Color32>("m_fontColor32");

    // The manager already has 100 objects per margin. TMP's text setter checks equality;
    // the color setter and re-enabling the object both invalidate the entire layout.
    private static bool Simple(TMP_Text text) => !text.havePropertiesChanged && !text.enableVertexGradient &&
        text.textInfo is { materialCount: 1, meshInfo: { Length: > 0 } meshes } && meshes[0].vertexCount > 0 &&
        text.textPreprocessor == null && text.text is string value && value.IndexOf('<') < 0;

    private static void LabelColor(TMP_Text text, Color color)
    {
        if (text.color == color) return;
        Color32 value = color;
        // TMP keeps the packed color of the built vertices, for the label and its border alike.
        if (Same(FontColor32(text), value)) { FontColor(text) = color; return; }
        if (!Simple(text)) { text.color = color; return; }
        FontColor(text) = color;
        FontColor32(text) = value;
        var info = text.textInfo.meshInfo[0];
        for (int i = 0; i < info.vertexCount; i++) info.colors32[i] = value;
        // Bounds and layout stay, so no renderer has to hear about it.
        info.mesh.SetColors(info.colors32, 0, info.colors32.Length, MeshUpdateFlags.DontNotifyMeshUsers |
            MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
    }

    // TextMeshPro checks the scale of every registered text each frame, seen or not. A label's scale only changes here.
    private static readonly Action<TMP_Text> Unregister = (Action<TMP_Text>)AccessTools.DeclaredMethod(typeof(TMP_UpdateManager),
        "UnRegisterTextObjectForUpdate", new[] { typeof(TMP_Text) }).CreateDelegate(typeof(Action<TMP_Text>));
    private static readonly Action<TMP_Text> Register3D = (Action<TMP_Text>)AccessTools.DeclaredMethod(typeof(TMP_UpdateManager),
        "RegisterTextObjectForUpdate", new[] { typeof(TMP_Text) }).CreateDelegate(typeof(Action<TMP_Text>));
    private static readonly Action<TMP_Text> CheckScale = (Action<TMP_Text>)AccessTools.DeclaredMethod(typeof(TMP_Text),
        "InternalUpdate", Type.EmptyTypes).CreateDelegate(typeof(Action<TMP_Text>));
    private static readonly AccessTools.FieldRef<scrHitTextMesh, bool> OnScreen =
        AccessTools.FieldRefAccess<scrHitTextMesh, bool>("forceOnScreen");
    private static readonly AccessTools.FieldRef<scrHitTextMesh, float> Timer =
        AccessTools.FieldRefAccess<scrHitTextMesh, float>("timer");
    private static bool stockUpdate;

    internal static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

    internal sealed class Label
    {
        internal int slot = -1;
        internal bool bordered;
        internal scrHitTextMesh mesh;
        internal Transform transform;
        internal float age, delay, fade, fadeAge, alpha, duration;
        internal Vector3 scale, punch;
        internal int steps;
        internal float elasticity, interval;
        internal bool parked, owned;

        // Animate then does the work of the label's own Update and of TextMeshPro's scale check.
        internal void Own(bool own)
        {
            if (owned == own) return;
            owned = own;
            mesh.enabled = !own && !parked;
            var update = own ? Unregister : Register3D;
            if (own || mesh.text.isActiveAndEnabled) update(mesh.text);
            if (own || mesh.xPerfectBorder.isActiveAndEnabled) update(mesh.xPerfectBorder);
        }

        internal void Rescale()
        {
            if (!owned) return;
            CheckScale(mesh.text);
            if (bordered) CheckScale(mesh.xPerfectBorder);
        }

        // DOPunchScale uses successively longer OutQuad segments and alternating,
        // shrinking displacements. Retain the parameters instead of three arrays.
        internal Vector3 ScaleAt(float elapsed)
        {
            if (elapsed >= duration) return scale;
            float total = 0, amplitude = punch.magnitude, decrement = amplitude / steps;
            Vector3 from = scale;
            for (int i = 0; i < steps; ++i)
            {
                float length = duration * ((float)(i + 1) / steps) * interval;
                Vector3 to = scale + (i == steps - 1 ? Vector3.zero : i == 0 ? punch :
                    (i & 1) != 0 ? -Vector3.ClampMagnitude(punch, amplitude * elasticity) :
                    Vector3.ClampMagnitude(punch, amplitude));
                if (elapsed <= total + length)
                {
                    float t = (elapsed - total) / length;
                    return from + (to - from) * (-t * (t - 2));
                }
                from = to;
                total += length;
                amplitude -= decrement;
            }
            return scale;
        }

        internal void Park(bool hide)
        {
            if (parked == hide) return;
            parked = hide;
            mesh.enabled = !hide && !owned;
            mesh.text.renderer.forceRenderingOff = hide;
            mesh.xPerfectBorder.renderer.forceRenderingOff = hide;
        }
    }

    private static readonly Dictionary<scrHitTextMesh, Label> pooled = new();
    internal static readonly List<Label> playing = new(100);
    internal static void Play(Label label)
    {
        if (label.slot >= 0) return;
        label.slot = playing.Count;
        playing.Add(label);
    }

    internal static void StopAt(int i)
    {
        int last = playing.Count - 1;
        playing[i].slot = -1;
        if (i != last) (playing[i] = playing[last]).slot = i;
        playing.RemoveAt(last);
    }

    private static scrHitTextMesh[] framePool;

    private static void Sleep(GameObject go, scrHitTextMesh mesh)
    {
        if (pooled.TryGetValue(mesh, out var label) && Simple(mesh.text) &&
            (!mesh.xPerfectBorder.gameObject.activeSelf || Simple(mesh.xPerfectBorder)) &&
            (!mesh.xPerfectParticle || !mesh.xPerfectParticle.IsAlive()) && !mesh.text.renderer.forceRenderingOff &&
            !mesh.xPerfectBorder.renderer.forceRenderingOff)
            label.Park(true);
        else go.SetActive(false);
    }

    private static void FadePair(scrHitTextMesh mesh)
    {
        Kill(mesh.text, false);
        Kill(mesh.xPerfectBorder, false);
        LabelColor(mesh.xPerfectBorder, LastColor(mesh));
    }

    private static void Punch(Transform transform, Vector3 punch, float duration, int vibrato, float elasticity,
        scrHitTextMesh mesh, float speed)
    {
        if (!pooled.TryGetValue(mesh, out var label))
            pooled.Add(mesh, label = new Label { mesh = mesh, transform = transform });
        label.Park(false);
        // Show has already set the border's visibility.
        label.bordered = mesh.xPerfectBorder.gameObject.activeSelf;
        label.Own(!stockUpdate && !OnScreen(mesh) && !scrController.coopMode);
        label.Rescale();
        label.age = label.fadeAge = 0;
        label.delay = .5f / speed;
        label.fade = .7f / speed;
        label.scale = transform.localScale;
        label.duration = duration;
        label.steps = Math.Max(2, (int)(vibrato * duration));
        label.punch = punch;
        label.elasticity = Mathf.Clamp01(elasticity);
        float sum = 0;
        for (int i = 1; i <= label.steps; ++i) sum += duration * ((float)i / label.steps);
        label.interval = duration / sum;
        Play(label);
    }

    private static void Rotate(Transform target, Vector3 degrees, float duration, RotateMode mode)
    {
        // Solo hits pass zero. Keep native relative rotation for co-op offsets.
        if (degrees.z != 0) Track(target.DOLocalRotate(degrees, duration, mode));
    }

    internal struct TickFade
    {
        internal ErrorMeterTick tick;
        internal float elapsed, duration;
        internal Color color;
        internal Color32 shown;
        internal byte edge;
        internal bool outlined;

        internal void Clear()
        {
            if (!tick) return;
            tick.tick.color = Color.clear;
            tick.tickOutline.color = new Color(1, 1, 1, 0);
        }
    }

    private sealed class ByReference : IEqualityComparer<ErrorMeterTick>
    {
        public bool Equals(ErrorMeterTick a, ErrorMeterTick b) => ReferenceEquals(a, b);
        public int GetHashCode(ErrorMeterTick tick) => RuntimeHelpers.GetHashCode(tick);
    }

    internal static readonly List<TickFade> fading = new(60);
    internal static readonly Dictionary<ErrorMeterTick, int> fadeSlots = new(60, new ByReference());
    internal static void Fade(in TickFade fade)
    {
        if (fadeSlots.TryGetValue(fade.tick, out int slot)) { fading[slot] = fade; return; }
        fadeSlots.Add(fade.tick, fading.Count);
        fading.Add(fade);
    }

    internal static void EndFade(int i)
    {
        int last = fading.Count - 1;
        fadeSlots.Remove(fading[i].tick);
        if (i != last) fadeSlots[(fading[i] = fading[last]).tick] = i;
        fading.RemoveAt(last);
    }

    private static bool ShowTick(ErrorMeterTick __instance, HitMargin __0, Color? __1, float __3,
        ref ColourSchemeHitMargin ____hitMarginColors)
    {
        var preset = Persistence.hitMarginPerfectTick;
        bool perfect = __0 == HitMargin.XPerfect;
        bool outline = perfect && preset == HitMarginPerfectTickPreset.ShowXPerfect;
        ____hitMarginColors ??= RDConstants.data.hitMarginColoursUI;
        Color color = __1 ?? ____hitMarginColors.SelectByHitMargin(perfect && !preset.IsShowXPerfect()
            ? HitMargin.PerfectMinus : __0);
        __instance.tick.color = color;
        __instance.tickOutline.color = new Color(1, 1, 1, outline ? 1 : 0);
        Fade(new TickFade { tick = __instance, duration = __3, color = color, shown = color, edge = 255, outlined = outline });
        return false;
    }

    private struct HandMotion
    {
        internal RectTransform target;
        internal Quaternion rotation, startRotation;
        internal Vector2 position, startPosition;
        internal float elapsed;
        internal bool curved;
    }

    private static readonly List<HandMotion> hands = new(32);
    private static void Curve(RectTransform target, Quaternion rotation, float duration) =>
        hands.Add(new HandMotion { target = target, rotation = rotation, curved = true });
    private static void Straight(RectTransform target, Vector2 position, float duration, bool snapping) =>
        hands.Add(new HandMotion { target = target, position = position });

    private static IEnumerable<CodeInstruction> Hand(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        foreach (var method in new[] { "DORotateQuaternion", "DOAnchorPos" })
        {
            int i = c.FindIndex(op => op.operand is MethodInfo m && m.Name == method);
            Require(i > 0 && c[i+5].operand is MethodInfo { Name: "SetId" } && c[i+6].opcode == OpCodes.Pop, method);
            Replace(c, i, i+7, Call<DOTweenBatchAndHudHandlesModule>(method == "DOAnchorPos" ? nameof(Straight) : nameof(Curve)));
        }
        return c;
    }

    private static void ResetMeter()
    {
        foreach (var tick in fading) tick.Clear();
        fading.Clear();
        fadeSlots.Clear();
        hands.Clear();
        tickFrame = -1;
        frameMeter = null;
    }

    private static void ClearAnimations()
    {
        ResetMeter();
        foreach (var label in pooled.Values)
        {
            if (!label.mesh) continue;
            label.mesh.dead = true;
            label.mesh.gameObject.SetActive(false);
            label.Park(false);
            label.Own(false);
        }
        playing.Clear();
        pooled.Clear();
        textFrame = -1;
        frameText = null;
        framePool = null;
    }

    // Advance at the same point in the PlayerLoop as stock Normal tweens.
    private static void Animate()
    {
        if (playing.Count + fading.Count + hands.Count == 0) return;
        float dt = (DOTween.useSmoothDeltaTime ? Time.smoothDeltaTime : Time.deltaTime) * DOTween.timeScale;
        if (dt <= 0) return;
        for (int i = playing.Count - 1; i >= 0; --i)
        {
            var label = playing[i];
            var mesh = label.mesh;
            if (!mesh || mesh.dead) { StopAt(i); continue; }
            float age = label.age;
            label.age += dt;
            if (age < label.duration)
            {
                label.transform.localScale = label.ScaleAt(label.age);
                label.Rescale();
            }
            if (label.owned && (Timer(mesh) += Time.deltaTime) > 1.25f)
            {
                mesh.dead = true;
                Kill(label.transform, false);
                Kill(mesh.text, false);
                Sleep(mesh.gameObject, mesh);
                StopAt(i);
                continue;
            }
            if (label.age <= label.delay || label.fadeAge >= label.fade) continue;
            var color = mesh.text.color;
            if (age <= label.delay)
            {
                label.alpha = color.a;
                label.fadeAge = label.age - label.delay;
            }
            else label.fadeAge += dt;
            float t = Mathf.Min(1, label.fadeAge / label.fade);
            float ease = -t * (t - 2);
            color.a = label.alpha - label.alpha * ease;
            LabelColor(mesh.text, color);
            if (label.bordered)
            {
                var border = LastColor(mesh);
                LabelColor(mesh.xPerfectBorder, border.WithAlpha(border.a - border.a * ease));
            }
            if (t == 1 && label.age >= label.duration && !label.owned) StopAt(i);
        }
        for (int i = fading.Count - 1; i >= 0; --i)
        {
            var f = fading[i];
            f.elapsed += dt;
            if (!f.tick || f.elapsed >= f.duration)
            {
                f.Clear();
                EndFade(i);
                continue;
            }
            float t = f.elapsed / f.duration;
            var color = f.color.WithAlpha(f.color.a * (1 - t * t));
            Color32 packed = color;
            // UI vertices store packed colors. Assigning an equal one would still rebuild the canvas.
            if (!Same(f.shown, packed)) f.tick.tick.color = color;
            f.shown = packed;
            if (f.outlined)
            {
                var edge = Color.white.WithAlpha(1 - t * t);
                packed = edge;
                if (packed.a != f.edge) f.tick.tickOutline.color = edge;
                f.edge = packed.a;
            }
            fading[i] = f;
        }
        // Older hand motions write before the next one samples its starting position.
        for (int i = 0; i < hands.Count; ++i)
        {
            var h = hands[i];
            if (!h.target) { hands.RemoveAt(i--); continue; }
            if (h.elapsed == 0)
            {
                if (h.curved) h.startRotation = h.target.rotation;
                else h.startPosition = h.target.anchoredPosition;
            }
            h.elapsed += dt;
            float u = Mathf.Min(h.elapsed * 4, 1) - 1;
            float t = u * u * u + 1;
            if (h.curved) h.target.rotation = Quaternion.Slerp(h.startRotation, h.rotation, t);
            else h.target.anchoredPosition = h.startPosition + (h.position - h.startPosition) * t;
            // Once the next motion samples this write it owns every remaining frame of the same 0.25 s interval.
            if (u == 0 || i + 1 < hands.Count && ReferenceEquals(h.target, hands[i + 1].target) && h.curved == hands[i + 1].curved)
                hands.RemoveAt(i--);
            else hands[i] = h;
        }
    }
}
