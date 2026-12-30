using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using static Potato.LogicalSelection;

namespace Potato;

internal sealed partial class EditorView : IEditorView
{
    private static readonly ConditionalWeakTable<IEditorSession, EditorView> Views = new();
    private static readonly AccessTools.FieldRef<scnEditor, scrFloor> Last =
        AccessTools.FieldRefAccess<scnEditor, scrFloor>("lastSelectedFloor");
    private static readonly AccessTools.FieldRef<scnEditor, int> LastCount =
        AccessTools.FieldRefAccess<scnEditor, int>("lastSelectedFloorsCount");
    private static readonly Func<scnEditor, scrFloor, bool> Midspin =
        AccessTools.MethodDelegate<Func<scnEditor, scrFloor, bool>>(AccessTools.DeclaredMethod(typeof(scnEditor), "FloorIsMidspinOr360"));
    private readonly IEditorSession session;
    private readonly EditorPins pins;
    private VirtualFloorRenderer renderer;
    private EditorSelection selection = Empty;
    private scrFloor pointer, neighbor;
    private int previous = -1;
    private int jumpOnPublish = -1;
    private int frozenDraws;
    private bool lod;
    private bool suspended = true, publishing, disposed;
    private float pulse, flashUntil;
    private EditorSelection flash;
    private int pendingJump = -1;
    private bool buttonsDirty;
    private DG.Tweening.Core.TweenerCore<Vector3, Vector3, DG.Tweening.Plugins.Options.VectorOptions> cameraMove;
    internal KeyCode RepeatKey;
    internal float RepeatAt;
    internal scnEditor Editor => session.Editor;
    internal IEditorDocument Document => session.Document;
    internal bool Editing => !disposed && !suspended && session.Stage == EditorStage.Editing;
    internal int First => Math.Min(selection.Anchor, selection.Focus);
    internal int LastId => Math.Max(selection.Anchor, selection.Focus);
    internal int Count => selection.Count;
    internal int SelectionRevision { get; private set; }
    internal bool CanReplay => !moving && !boxing && !free && flashUntil == 0;
    internal bool Pulsing(int id) => Contains(selection, id) ||
        Count == 0 && previous == id && selection.DecorationKeys?.Length > 0;

    internal void WarmAhead() => Editor.StartCoroutine(renderer.WarmAhead());

    internal EditorView(IEditorSession session)
    {
        this.session = session;
        pins = new EditorPins(session);
        Views.Add(session, this);
    }

    internal static bool Try(scnEditor editor, out EditorView view)
    {
        view = null;
        return !ReferenceEquals(editor, null) && VirtualEditor.TryGet(editor, out var s) &&
            s.Owns(editor) && Views.TryGetValue(s, out view) && !view.disposed;
    }

    internal int Id(scrFloor floor)
    {
        if (ReferenceEquals(floor, null)) return -1;
        int id = floor.seqID;
        var slots = Editor.floors;
        return (uint)id < slots.Count && ReferenceEquals(slots[id], floor) ? id : -1;
    }

    private void Release(ref scrFloor floor)
    {
        if (!ReferenceEquals(floor, null)) session.Release(floor);
        floor = null;
    }

    internal scrFloor Proxy(int id, bool mouse = false)
    {
        if ((uint)id >= Document.Count) return null;
        ref var held = ref (mouse ? ref pointer : ref neighbor);
        if (Id(held) != id)
        {
            // Release drops a lease; Window actually recycles old pointer and neighbor proxies.
            if (ReferenceEquals(Editor.floors[id], null)) session.Window(Array.Empty<int>(), 0);
            var next = session.Pin(id);
            Release(ref held);
            held = next;
        }
        return held;
    }

    public EditorSelection Capture() => selection;

    public void Publish(in EditImpact impact, in EditorSelection after)
    {
        if (disposed) return;
        Unfreeze();
        renderer ??= new VirtualFloorRenderer(Document.Store, unchecked((int)session.Epoch));
        renderer.Publish(this, impact);
        suspended = false;
        if (impact.OldCount != impact.NewCount) previous = -1;
        if (impact.Mask != Dirty.None)
        {
            cursor = null;
            pointerGeneration++;
        }
        else if (cursor.HasValue) key.Revision = Document.Revision;
        ClearInputs();
        var panel = Editor.settingsPanel;
        foreach (var setting in Document.Facade.settings)
        {
            if (panel && panel.selectedEvent?.eventType == setting.eventType &&
                (panel.selectedEvent != setting || (impact.Mask & Dirty.Path) != 0))
            {
                panel.selectedEvent = setting;
                panel.GetPanelOfType(setting)?.SetProperties(setting);
            }
            TrackSettings(setting);
        }
        bool jump = session.Stage == EditorStage.Installing || jumpOnPublish >= 0 && jumpOnPublish == after.Focus;
        jumpOnPublish = -1;
        SetSelection(after, jump);
        if (Editor.propertyControlEventsList) Editor.propertyControlEventsList.OnEventsUpdate();
        if (Editor.propertyControlDecorationsList && (impact.Mask & Dirty.Decorations) != 0)
            Editor.propertyControlDecorationsList.OnDecorationUpdate();
    }

    public bool Select(int floor, bool extend, bool cameraJump)
    {
        if ((uint)floor >= Document.Count || suspended || disposed) return false;
        var next = Range(extend && Count > 0 ? selection.Anchor : floor, floor);
        return ChangeSelection(next, cameraJump);
    }

    internal bool ChangeSelection(EditorSelection next, bool jump = false)
    {
        if (publishing || flushing || suspended || disposed || !Editing && session.Stage is not (EditorStage.Installing or EditorStage.Returning))
            return false;
        if (Count == 0 && next.Count == 0)
        {
            HideIndicators();
            return true;
        }
        if (Count == 1 && next.Count == 1 && next.Focus == selection.Focus && next.EventKey == 0 &&
            Editor.selectedDecorations.Count == 0)
        {
            if (jump) Jump(next.Focus);
            return true;
        }
        if (Editing && Editor.changingState == 0 && Document is EditorDocument doc &&
            selection.Runs == null && selection.Bits == null && selection.DecorationKeys == null &&
            next.Count > 0 && next.Runs == null && next.Bits == null && next.DecorationKeys == null &&
            Editor.selectedDecorations.Count == 0)
            return Navigate(doc, next, jump);
        return SubmitSelection(next, jump);
    }

    private bool Navigate(EditorDocument doc, EditorSelection next, bool jump)
    {
        IEditorEdit edit = null;
        try
        {
            WriteInputs(ref edit);
            if (edit != null)
            {
                // Commit pending properties and the requested destination together.
                edit.Select(next);
                jumpOnPublish = jump ? next.Focus : -1;
                var submitted = edit;
                edit = null;
                session.Submit(submitted);
                return true;
            }
            doc.RecordSelection(selection, next);
        }
        catch (Exception ex) { jumpOnPublish = -1; RejectInputs(ex); return false; }
        finally { edit?.Dispose(); }
        if (cursor?.Floor != next.Focus) cursor = null;
        else key.Revision = doc.Revision;
        bool reuse = RebindInspector(doc, ref next);
        // Nested stock ShowPanel scopes must not enqueue a second selection in LateUpdate.
        Editor.changingState++;
        try { SetSelection(next, jump, true, reuse); }
        finally { Editor.changingState--; }
        return true;
    }

    private bool SubmitSelection(EditorSelection next, bool jump)
    {
        if (Editing && Editor.changingState == 0)
        {
            jumpOnPublish = jump ? next.Focus : -1;
            if (Command(edit => edit.Select(next), false)) return true;
            jumpOnPublish = -1;
            return false;
        }
        if (Editing && !FlushInputs()) return false;
        ClearInputs();
        foreach (var setting in Document.Facade.settings) TrackSettings(setting);
        SetSelection(next, jump);
        return true;
    }

    private void SetSelection(EditorSelection next, bool jump, bool navigating = false, bool reuse = false)
    {
        if (next.Count == 0) { next.Anchor = next.Focus = -1; next.Runs = Array.Empty<EditSpan>(); }
        else if ((uint)next.Anchor >= Document.Count || (uint)next.Focus >= Document.Count)
            throw new ArgumentOutOfRangeException(nameof(next));
        bool single = navigating && Count == 1 && next.Count == 1 && First != 0 && next.Focus != 0;
        bool multi = navigating && Count > 1 && next.Count > 1;
        int prior = next.Count == 1 ? next.Focus : Count == 1 && selection.Focus < Document.Count ? selection.Focus : previous;
        pins.Set(next, Document.Count, prior);
        publishing = true;
        try
        {
            CancelPointer();
            var editor = Editor;
            // Deselecting closes the old inspector and can reset its tab index.
            if (editor.selectedDecorations.Count != 0) editor.DeselectAllDecorations();
            selection = next;
            // HideIndicators checks the new count to hide the entire floor-button canvas.
            if (!reuse) HideIndicators();
            SelectionRevision++;
            previous = prior;
            var slots = editor.floors;
            var list = editor.selectedFloors;
            list.Clear();
            if (Count != 0) list.Add(slots[First]);
            if (Count > 1) list.Add(slots[LastId]);
            editor.multiSelectPoint = Count > 0 ? slots[next.Anchor] : null;
            editor.selectedFloorCached = Math.Max(0, next.Focus);
            Last(editor) = (uint)previous < slots.Count ? slots[previous] : null;
            LastCount(editor) = list.Count;
            scnEditor.selectingFloorID = false;
            if (!navigating || editor.findFloorPanel.activeSelf) Info();
            pendingJump = -1;
            if (single)
            {
                if (!reuse)
                {
                    Tabs(editor.levelEventsPanel, First);
                    ShowIndicators(list[0]);
                }
                editor.floorButtonCanvas.transform.position = list[0].transform.position;
                buttonsDirty = true;
                editor.ClearPopupBlocker();
            }
            else if (!multi)
            {
                RestoreButtonLabels();
                buttonsDirty = false;
                // History can restore both a floor and decorations. Avoid opening the
                // floor panel and activating indicators just to hide them again.
                if (Count != 1) editor.OnSelectedFloorChange();
                RestoreDecorations(next.DecorationKeys);
                if (Count == 1 && editor.selectedDecorations.Count == 0) editor.OnSelectedFloorChange();
            }
            if (jump && single) pendingJump = next.Focus;
            else if (jump) Jump(next.Focus);
        }
        finally { publishing = false; }
    }

    internal void HideFloorControls()
    {
        pendingJump = -1;
        buttonsDirty = false;
        HideIndicators();
        if (Count != 1) return;
        // Modifier selection keeps the floor anchor while decorations own the inspector.
        if (Editor.floorButtonCanvas) Editor.floorButtonCanvas.gameObject.SetActive(false);
        RestoreButtonLabels();
    }

    // Indexed by FloorDirectionButtonType. Space and Tab never delete.
    private static readonly int[] ButtonDegrees =
        { 0, 90, 180, 270, 45, 135, 225, 315, 60, 240, 120, 300, 150, 30, 210, 330,
          75, 255, 105, 285, 165, 15, 195, 345 };

    // Re-registering TMP labels on every turn rebuilds the canvas during held arrows.
    private readonly Dictionary<RectTransform, Vector3> labelScales = new();

    private void ButtonLabel(RectTransform label, bool show)
    {
        if (!labelScales.TryGetValue(label, out var scale))
            labelScales.Add(label, scale = label.localScale);
        label.localScale = show ? scale : Vector3.zero;
        if (show && !label.gameObject.activeSelf) label.gameObject.SetActive(true);
    }

    private void RestoreButtonLabels()
    {
        foreach (var pair in labelScales)
        {
            var label = pair.Key;
            if (!label) continue;
            if (label.localScale == Vector3.zero) label.gameObject.SetActive(false);
            label.localScale = pair.Value;
        }
        labelScales.Clear();
    }

    // Several actions can run before a single UI layout/camera update.
    internal void FinishNavigation()
    {
        if (!Editing) return;
        if (buttonsDirty)
        {
            buttonsDirty = false;
            var floor = Editor.selectedFloors[0];
            float angle = Midspin(Editor, floor) ? -1 : Mathf.Abs(450f - (float)(floor.entryangle * Mathf.Rad2Deg)) % 360f;
            foreach (var btn in Editor.floorDirectionButtons)
            {
                if (ReferenceEquals(btn, null)) continue;
                int index = (int)btn.btnType;
                bool delete = (uint)index < ButtonDegrees.Length && Mathf.Approximately(angle, ButtonDegrees[index]);
                if (btn.delete == delete) continue;
                // Only the delete state changes. Init also rewrites every key label and rotation.
                btn.delete = delete;
                var colors = btn.button.colors;
                var graphic = btn.button.image;
                colors.normalColor = delete ? btn.colorDeleteIdle : btn.colorNormalIdle;
                colors.highlightedColor = delete ? btn.colorDeleteHover : btn.colorNormalHover;
                colors.pressedColor = delete ? btn.colorDeletePressed : btn.colorNormalPressed;
                // Settle idle tint before the setter starts an allocating UI fade coroutine.
                if (btn.button.transition == UnityEngine.UI.Selectable.Transition.ColorTint)
                    graphic.canvasRenderer.SetColor(colors.normalColor * colors.colorMultiplier);
                btn.button.colors = colors;
                graphic.sprite = delete ? btn.spriteButtonLong : btn.spriteButtonShort;
                btn.hitbox.anchoredPosition = new Vector2(delete ? 8.52f : .826f, 0);
                btn.hitbox.sizeDelta = new Vector2(delete ? 111.38f : 96f, 66f);
                ButtonLabel(btn.text.rectTransform, !delete);
                ButtonLabel(btn.textShifted.rectTransform, delete);
                ButtonLabel(btn.deleteIcon.rectTransform, delete);
            }
        }
        if (pendingJump >= 0) Jump(pendingJump);
    }

    internal void Info()
    {
        if (Editor.findFloorSelectedInfo)
            Editor.findFloorSelectedInfo.text = RDString.Get("editor.findFloor.currFloor", new Dictionary<string, object>
                { { "seqID", Count > 1 ? $"{First}–{LastId}" : Count == 1 ? First.ToString() : "None" },
                  { "floorCount", Count } }) + (lod ? " · LOD" : "");
    }

    public void Jump(int id, float duration = .4f, Ease ease = Ease.OutCubic)
    {
        pendingJump = -1;
        if ((uint)id >= Document.Count) return;
        Document.ReadEditor(id, LevelEventType.None, out var v);
        var t = Editor.camera.transform;
        var from = t.position;
        var to = new Vector3(v.Pose.Position.x, v.Pose.Position.y, -10);
        if (Vector2.Distance(from, to) <= 3)
        {
            if (cameraMove != null && cameraMove.active) cameraMove.Pause();
            return;
        }
        if (cameraMove != null && cameraMove.active && ReferenceEquals(cameraMove.target, t))
            cameraMove.ChangeValues(from, to, duration).SetEase(ease).Play();
        else
        {
            t.DOKill();
            cameraMove = t.DOMove(to, duration).SetAutoKill(false).SetRecyclable(false)
                .SetUpdate(true).SetEase(ease);
        }
    }

    public int Priorities(int[] destination)
    {
        int n = 0;
        void Add(int id)
        {
            if ((uint)id >= Document.Count || n >= destination.Length || n >= VirtualRenderLimits.Priority) return;
            for (int j = 0; j < n; j++) if (destination[j] == id) return;
            destination[n++] = id;
        }
        Add(selection.Focus);
        Add(selection.Anchor);
        if (Count != 0)
        {
            Add(First - 1);
            Add(LastId + 1);
            for (int i = 1; i <= 2; i++) { Add(selection.Focus - i); Add(selection.Focus + i); }
        }
        Add(previous);
        for (int i = 0; i < visibleCount; i++) if (Contains(selection, visibleSelected[i])) Add(visibleSelected[i]);
        visibleCount = 0;
        return n;
    }

    private readonly int[] visibleSelected = new int[48];
    private int visibleCount;

    internal void Visible(int id)
    {
        if (visibleCount < visibleSelected.Length && Contains(selection, id)) visibleSelected[visibleCount++] = id;
    }

    private static float Overlay(float a, float b) => a < .5f ? 2 * a * b : 1 - 2 * (1 - a) * (1 - b);

    internal void Sample(int id, out EditorVisual v)
    {
        Document.ReadEditor(id, GCS.filteredEvent, out v);
        ref var p = ref v.Pose;
        bool selected = Contains(selection, id);
        Preview(id, selected, ref v);
        if (selected || Count == 0 && previous == id && selection.DecorationKeys?.Length > 0)
        {
            var original = p.Color;
            Color.RGBToHSV(original, out float h, out float s, out float value);
            h = (h + .25f) % 1;
            value = Mathf.Clamp01(value * 1.2f);
            var a = Color.HSVToRGB(h, s, value);
            var b = Color.HSVToRGB(h, Mathf.Clamp01(s + .5f), value > .75f ? value - .25f : value + .25f);
            if (!selected)
            {
                b.a = .5f;
                a = Blend(original, a);
                b = Blend(original, b);
            }
            p.Color = Color.Lerp(a, b, pulse);
        }
        p.Top = p.Bottom = false;
        if (flashUntil > 0 && Contains(flash, id)) p.Flash = Mathf.Clamp01((flashUntil - Time.unscaledTime) * 4);
    }

    private static Color Blend(Color a, Color b) => new(Overlay(a.r, b.r), Overlay(a.g, b.g),
        Overlay(a.b, b.b), Overlay(a.a, b.a));

    // VirtualTileRuntime owns the single pre-cull dispatch for both cameras.
    public void Draw(Camera camera, int frame, int pass)
    {
        if (suspended || disposed || session.Stage is not (EditorStage.Editing or EditorStage.Opening or EditorStage.Saving)
            || !camera || camera != Editor.camera || !session.Owns(Editor)) return;
        pulse = .5f - .5f * Mathf.Cos(Mathf.PI * Time.unscaledTime);
        if (flashUntil < Time.unscaledTime) { flashUntil = 0; flash = default; }
        renderer.Draw(camera, 0, frame, pass);
        if (lod != renderer.LodEngaged)
        {
            lod = renderer.LodEngaged;
            Info();
        }
    }

    private void FrozenFrame(Camera camera)
    {
        if (session.Stage == EditorStage.Rebuilding && session.Owns(Editor) && camera == Editor.camera)
            renderer.Replay(camera, frozenDraws);
    }

    private void Unfreeze()
    {
        if (frozenDraws == 0) return;
        Camera.onPreCull -= FrozenFrame;
        frozenDraws = 0;
    }

    public void Suspend()
    {
        if (suspended) return;
        suspended = true;
        if (cameraMove != null && cameraMove.active) cameraMove.Kill();
        cameraMove = null;
        RepeatKey = KeyCode.None;
        buttonsDirty = false;
        pendingJump = -1;
        RestoreButtonLabels();
        CancelPointer();
        HideIndicators();
        EndCamera();
        if (session.Stage == EditorStage.Rebuilding && renderer?.LastDraws > 0)
        {
            frozenDraws = renderer.LastDraws;
            Camera.onPreCull += FrozenFrame;
        }
        renderer?.ResetAttempt();
        Release(ref neighbor);
        pins.Dispose();
        ClearInputs();
    }

    public void Dispose()
    {
        if (disposed) return;
        Suspend();
        Unfreeze();
        disposed = true;
        Views.Remove(session);
        renderer?.Dispose();
        DisposeAuxiliary();
    }
}
