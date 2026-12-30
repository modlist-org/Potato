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

    private static string plain; // the last text without tags; most labels share it

    // The manager already has 100 objects per margin. TMP's text setter checks equality;
    // the color setter and re-enabling the object both invalidate the entire layout.
    private static bool Simple(TMP_Text text) => !text.havePropertiesChanged && !text.enableVertexGradient &&
        text.textInfo is { materialCount: 1, meshInfo: { Length: > 0 } meshes } && meshes[0].vertexCount > 0 &&
        text.textPreprocessor == null && text.text is string value &&
        (ReferenceEquals(value, plain) || value.IndexOf('<') < 0 && (plain = value) != null);

    private static void LabelColor(TMP_Text text, Color color)
    {
        ref var current = ref FontColor(text);
        if (current.r == color.r && current.g == color.g && current.b == color.b && current.a == color.a) return;
        Color32 value = Scalar.PackColor32(in color);
        // TMP keeps the packed color of the built vertices, for the label and its border alike.
        if (Same(FontColor32(text), value)) { current = color; return; }
        if (!Simple(text)) { text.color = color; return; }
        current = color;
        FontColor32(text) = value;
        var info = text.textInfo.meshInfo[0];
        var colors = info.colors32;
        int n = info.vertexCount;
        for (int i = 0; i < n; i++) colors[i] = value;
        // Bounds and layout stay, so no renderer has to hear about it.
        info.mesh.SetColors(colors, 0, colors.Length, MeshUpdateFlags.DontNotifyMeshUsers |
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
        internal float elasticity, scaleU;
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

        // Closed-form DOPunchScale: segment lengths form a triangular sum T_k = duration * k*(k+1) / (N*(N+1)),
        // and every waypoint lies along punch with amplitude <= |punch|.
        internal Vector3 ScaleAt(float elapsed)
        {
            if (elapsed >= duration || elapsed <= 0) return scale;
            float u = elapsed * scaleU;
            int k = (int)Math.Ceiling((-3.0 + Math.Sqrt(1.0 + 4.0 * u)) * 0.5);
            if (k < 0) k = 0;
            else if (k >= steps) k = steps - 1;
            while (k > 0 && u <= k * (k + 1)) k--;
            while (k + 1 < steps && u > (k + 1) * (k + 2)) k++;
            float t = (u - k * (k + 1)) / (2 * (k + 1));
            float c0 = Coeff(k - 1), c1 = Coeff(k);
            float w = c0 + (c1 - c0) * (t * (2f - t));
            return new Vector3(scale.x + punch.x * w, scale.y + punch.y * w, scale.z + punch.z * w);

            float Coeff(int i)
            {
                if ((uint)i >= (uint)(steps - 1)) return 0f;
                if (i == 0) return 1f;
                float c = 1f - (float)i / steps;
                return (i & 1) != 0 ? -c * elasticity : c;
            }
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

    private static readonly Dictionary<scrHitTextMesh, Label> pooled = new(RefComparer<scrHitTextMesh>.Instance);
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
        if (mesh.xPerfectBorder.gameObject.activeSelf)
        {
            Kill(mesh.xPerfectBorder, false);
            LabelColor(mesh.xPerfectBorder, LastColor(mesh));
        }
        else if (groups.TryGetValue(mesh.xPerfectBorder, out var bg) && (bg.uncertain || bg.handles.Count != 0))
            Kill(mesh.xPerfectBorder, false);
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
        label.scaleU = duration > 0 ? (float)((double)label.steps * (label.steps + 1) / duration) : 0f;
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
            TickColors.Set(tick.tick, Color.clear);
            TickColors.Set(tick.tickOutline, new Color(1, 1, 1, 0));
        }
    }

    internal static readonly List<TickFade> fading = new(60);
    internal static readonly Dictionary<ErrorMeterTick, int> fadeSlots = new(60, RefComparer<ErrorMeterTick>.Instance);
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
        var packed = Scalar.PackColor32(in color);
        TickColors.Set(__instance.tick, color, packed, rebind: true);
        TickColors.Set(__instance.tickOutline, new Color(1, 1, 1, outline ? 1 : 0), new Color32(255, 255, 255, outline ? (byte)255 : (byte)0), rebind: outline);
        Fade(new TickFade { tick = __instance, duration = __3, color = color, shown = packed, edge = 255, outlined = outline });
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

    private static bool ResetErrorMeter(scrHitErrorMeter __instance, ErrorMeterTick[] ___cachedTicks,
        ErrorMeterShape ___meterShape, ref float ___averageAngle)
    {
        ResetMeter();
        if (!fastMeterReset || ___cachedTicks == null) return true;
        foreach (var obj in ___cachedTicks)
        {
            obj.rectTransform.rotation = Quaternion.identity;
            obj.rectTransform.anchoredPosition = Vector2.zero;
        }
        ___averageAngle = 0f;
        if (__instance.handImage)
        {
            __instance.handImage.rectTransform.rotation = Quaternion.identity;
            if (___meterShape == ErrorMeterShape.Curved)
                __instance.handImage.rectTransform.anchoredPosition = Vector2.zero;
            else if (___meterShape == ErrorMeterShape.Straight)
                __instance.handImage.rectTransform.anchoredPosition = new Vector2(0f, -62f);
        }
        return false;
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
        TickColors.Clear();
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
        float frame = Time.deltaTime;
        float dt = (DOTween.useSmoothDeltaTime ? Time.smoothDeltaTime : frame) * DOTween.timeScale;
        if (dt <= 0)
        {
            if (frame > 0)
                for (int i = playing.Count - 1; i >= 0; --i)
                {
                    var label = playing[i];
                    var mesh = label.mesh;
                    if (!mesh || mesh.dead) { StopAt(i); continue; }
                    if (label.owned && (Timer(mesh) += frame) > 1.25f)
                    {
                        mesh.dead = true;
                        Kill(label.transform, false);
                        Kill(mesh.text, false);
                        Sleep(mesh.gameObject, mesh);
                        StopAt(i);
                    }
                }
            return;
        }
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
            if (label.owned && (Timer(mesh) += frame) > 1.25f)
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
            float remain = 1f - t;
            remain *= remain;
            color.a = label.alpha * remain;
            LabelColor(mesh.text, color);
            if (label.bordered)
            {
                var border = LastColor(mesh);
                LabelColor(mesh.xPerfectBorder, border.WithAlpha(border.a * remain));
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
            float fade = 1 - t * t;
            float alpha = f.color.a * fade;
            byte a = Scalar.PackChannel(alpha);
            if (a != f.shown.a)
            {
                f.shown.a = a;
                TickColors.Set(f.tick.tick, new Color(f.color.r, f.color.g, f.color.b, alpha), f.shown);
            }
            if (f.outlined)
            {
                byte ea = Scalar.PackChannel(fade);
                if (ea != f.edge)
                {
                    f.edge = ea;
                    TickColors.Set(f.tick.tickOutline, new Color(1, 1, 1, fade), new Color32(255, 255, 255, ea));
                }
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
