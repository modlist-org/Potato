using System;
using System.Collections.Generic;
using ADOFAI;
using UnityEngine;
using Object = UnityEngine.Object;
using E = ADOFAI.LevelEventType;
using Property = Potato.ShaderPropertyIds;

namespace Potato;

// The hold shader deforms a zero-position strip using the previous, current and next floors.
internal struct EditorHold
{
    internal Bounds Bounds;
    internal Vector3 Start, End;
    internal int Segments;
    internal float Direction, Entry, Arc, StartSize, EndSize, StartWidth, EndWidth, StartAlpha, EndAlpha;

    internal void Bind(MaterialPropertyBlock b)
    {
        b.SetInt(Property.NumVerts, 2 + Segments * 2);
        b.SetFloat(Property.CCW, Direction);
        b.SetFloat(Property.EntryAngle, Entry);
        b.SetFloat(Property.AngleLength, Arc);
        b.SetFloat(Property.HoldWidth, .4f);
        b.SetFloat(Property.StartTileSize, StartSize);
        b.SetFloat(Property.EndTileSize, EndSize);
        b.SetVector(Property.StartPosition, Start);
        b.SetVector(Property.EndPosition, End);
        b.SetFloat(Property.StartWidth, StartWidth);
        b.SetFloat(Property.EndWidth, EndWidth);
        b.SetFloat(Property.StartAlpha, StartAlpha);
        b.SetFloat(Property.EndAlpha, EndAlpha);
        b.SetFloat(Property.Completion, 0);
    }
}

internal sealed partial class EditorView
{
    private readonly EventIndicator[] indicators = new EventIndicator[64];
    private readonly EditorRow[] indicatorRows = new EditorRow[64];
    private int indicatorCount;
    internal int PulseFocus => Count == 1 ? First : previous;

    internal void HideIndicators()
    {
        bool owns = Editor && session.Owns(Editor);
        if (owns && Editor.draggedEvIndicator && Owns(Editor.draggedEvIndicator)) Editor.draggedEvIndicator = null;
        while (indicatorCount > 0)
        {
            var item = indicators[--indicatorCount];
            if (!item) continue;
            item.evnt = null;
            item.floor = null;
            item.gameObject.SetActive(false);
            item.transform.SetParent(null, false);
        }
        if (!owns) return;
        if (Editor.EventCircle) Editor.EventCircle.gameObject.SetActive(false);
        // Playtest clears the selection directly. LateUpdate can reactivate the angle button under this canvas.
        if ((suspended || Count != 1) && Editor.floorButtonCanvas)
            Editor.floorButtonCanvas.gameObject.SetActive(false);
    }

    internal void ShowIndicators(scrFloor floor)
    {
        HideIndicators();
        if (suspended || Count != 1 || Id(floor) != First) return;
        int n = 0;
        foreach (var type in Types)
        {
            if (type == E.None || !GCS.levelEventsInfo.TryGetValue(type.ToString(), out var info) ||
                !info.propertiesInfo.ContainsKey("angleOffset")) continue;
            int count = Math.Min(indicatorRows.Length, RowCount(type));
            for (int j = 0; j < count; j++)
            {
                var row = Document.RowAt(First, type, false, j);
                int k = n;
                while (k > 0 && indicatorRows[k - 1].Order > row.Order)
                {
                    if (k < indicatorRows.Length) indicatorRows[k] = indicatorRows[k - 1];
                    k--;
                }
                if (k == indicatorRows.Length) break;
                indicatorRows[k] = row;
                if (n < indicatorRows.Length) n++;
            }
        }
        for (int i = 0; i < n; i++)
        {
            var value = Track(indicatorRows[i]);
            if (!value.ContainsKey("angleOffset")) continue;
            ref var item = ref indicators[indicatorCount];
            if (!item) item = Object.Instantiate(ADOBase.gc.prefab_eventIndicator, floor.transform).GetComponent<EventIndicator>();
            else item.transform.SetParent(floor.transform, false);
            item.gameObject.SetActive(true);
            item.circle.color = Color.white;
            item.Init(value, floor, indicatorCount++);
        }
        if (indicatorCount == 0) return;
        var circle = Editor.EventCircle;
        circle.gameObject.SetActive(true);
        circle.fillClockwise = !floor.isCCW;
        circle.transform.rotation = Quaternion.Euler(0, 0, -(float)floor.entryangle * Mathf.Rad2Deg);
        float arc = (float)scrMisc.GetAngleMoved((float)floor.entryangle, (float)floor.exitangle, !floor.isCCW);
        circle.fillAmount = Mathf.Abs(arc) <= 1e-6f ? 1 : arc / (2 * Mathf.PI);
    }

    internal bool Owns(EventIndicator indicator) => (uint)indicator.order < indicatorCount &&
        ReferenceEquals(indicators[indicator.order], indicator);

    private void DisposeAuxiliary()
    {
        foreach (var indicator in indicators) if (indicator) Object.Destroy(indicator.gameObject);
        offsets.Clear();
    }

    private struct Segment
    {
        internal Vector3 A, B;
        internal Color From, To;
        internal float Width;
    }

    private readonly Segment[] segments = new Segment[512];
    private readonly Segment[] overlay = new Segment[4];
    private readonly (int Id, Vector3 At)[] labels = new (int, Vector3)[256];
    private readonly Dictionary<long, LevelEvent> offsets = new();
    private readonly FloorTemplateCache.Template stroke = FloorTemplateCache.Quad(new Rect(-.5f, -.5f, 1, 1), new Rect(0, 0, 1, 1));
    private int lines, numbers, outline;
    private bool auxiliaryLod;
    private int holdCount;
    private static readonly byte[] Digits = { 63, 6, 91, 79, 102, 109, 125, 7, 127, 111 };
    private static readonly Vector2[] Centers = { new(0, 1), new(.5f, .5f), new(.5f, -.5f), new(0, -1),
        new(-.5f, -.5f), new(-.5f, .5f), new(0, 0) };

    internal void EndCamera()
    {
        lines = numbers = outline = holdCount = 0;
        auxiliaryLod = false;
    }

    private void Edge(Vector3 a, Vector3 b)
    {
        if (outline >= overlay.Length) { auxiliaryLod = true; return; }
        overlay[outline++] = new Segment { A = a, B = b, From = Color.white, To = Color.white, Width = .03f };
    }

    private void Line(Vector3 a, Vector3 b, Color from, Color to, float width, FrustumCull frustum)
    {
        var pad = Vector3.one * (width * .5f);
        if (frustum.Outside(Vector3.Min(a, b) - pad, Vector3.Max(a, b) + pad)) return;
        if (lines == segments.Length) { auxiliaryLod = true; return; }
        segments[lines++] = new Segment { A = a, B = b, From = from, To = to, Width = width };
    }

    internal void Auxiliary(in EditorVisual v, FrustumCull frustum)
    {
        int id = v.Floor.Id;
        var pos = v.Pose.Position;
        // Ten digits plus stroke caps. A tile center can be offscreen with its label still visible.
        if (Editor.showFloorNums && !frustum.Outside(pos + new Vector3(-.56f, .22f), pos + new Vector3(.56f, .46f)))
        {
            if (numbers < labels.Length) labels[numbers++] = (id, pos);
            else auxiliaryLod = true;
        }
        if (lines == segments.Length) return;
        int offsetsHere = id > 0 ? Document.CountRows(id, E.PositionTrack, false) : 0;
        if (offsetsHere == 0 && v.Floor.NumPlanets <= 2) return;
        EditorVisual prev = default;
        if (id > 0) Sample(id - 1, out prev);
        float tile = ADOBase.controller.tileSize;
        if (offsetsHere > 0 && prev.Floor.HoldLength < 0)
        {
            float a = (float)prev.Floor.ExitAngle;
            Vector3 at = prev.Pose.Position + ADOBase.controller.baseFloorDimensions.x * new Vector3(Mathf.Sin(a), Mathf.Cos(a));
            for (int i = 0; i < offsetsHere && lines < segments.Length; i++)
            {
                var row = Document.RowAt(id, E.PositionTrack, false, i);
                if (!offsets.TryGetValue(row.Key, out var value))
                {
                    if (offsets.Count >= 1024) offsets.Clear();
                    offsets[row.Key] = value = Document.EditCopy(row.Key);
                }
                if (!value.active || value.GetBool("justThisTile")) continue;
                var end = at + (Vector3)value.Get<Vector2>("positionOffset") * tile;
                if ((end - at).sqrMagnitude < .0025f) continue;
                bool local = value.GetBool("editorOnly");
                Line(at, end, local ? new Color(.4f, 1, .4f) : new Color(.75f, .5f, 1),
                    local ? new Color(1, 1, .4f) : new Color(.4f, .4f, 1), .1f, frustum);
                at = end;
            }
        }
        int planets = v.Floor.NumPlanets;
        if (planets <= Math.Max(2, prev.Floor.NumPlanets) || RDC.hideTaroGimmicks) return;
        float sign = v.Floor.CCW ^ GCS.FOOL_SWIRL ? -1 : 1;
        float theta = (float)v.Floor.EntryAngle + sign * (float)scrMisc.GetInverseAnglePerBeatMultiplanet(planets) / 2;
        float radius = tile / (2 * Mathf.Sin(Mathf.PI / planets));
        var rotation = Quaternion.Euler(v.Pose.Euler);
        Vector3 origin = pos;
        Vector3 center = radius * new Vector3(Mathf.Sin(theta), Mathf.Cos(theta));
        var tint = ADOBase.controller.lineColor;
        tint.a = .5f * v.Pose.Opacity;
        for (int j = 1; j <= planets && lines < segments.Length; j++)
        {
            float a = theta + Mathf.PI * (1 - sign * 2 * j / planets);
            var end = origin + rotation * (center + radius * new Vector3(Mathf.Sin(a), Mathf.Cos(a)));
            Line(pos, end, tint, tint, .05f, frustum);
            pos = end;
        }
    }

    internal void Hold(in EditorVisual visual, FrustumCull frustum, VirtualDrawBuffers buffers)
    {
        ref readonly var f = ref visual.Floor;
        if (f.MidSpin || f.Id + 1 >= Document.Count || RDC.hideTaroGimmicks) return;
        Sample(Math.Max(0, f.Id - 1), out var head);
        Sample(f.Id + 1, out var tail);
        if ((head.Pose.Opacity <= 0 || head.Pose.Scale.x <= 0) &&
            (tail.Pose.Opacity <= 0 || tail.Pose.Scale.x <= 0)) return;
        float tile = ADOBase.controller.tileSize;
        var h = new EditorHold
        {
            Start = visual.Pose.Position, Entry = (float)f.EntryAngle,
            Direction = f.CCW ^ GCS.FOOL_SWIRL ? -1 : 1, StartSize = tile * f.RadiusScale,
            EndSize = tile * tail.Floor.RadiusScale, StartWidth = head.Pose.Scale.x, EndWidth = tail.Pose.Scale.x,
            StartAlpha = head.Pose.Opacity, EndAlpha = tail.Pose.Opacity
        };
        h.End = tail.Pose.Position - h.EndSize * new Vector3(Mathf.Sin((float)f.ExitAngle), Mathf.Cos((float)f.ExitAngle));
        h.Bounds = new Bounds(h.Start, Vector3.zero);
        h.Bounds.Encapsulate(h.End);
        h.Bounds.Expand(2 * (Math.Max(Math.Abs(h.StartSize), Math.Abs(h.EndSize)) +
            Math.Max(Math.Abs(h.StartWidth), Math.Abs(h.EndWidth))));
        if (frustum.Outside(h.Bounds.min, h.Bounds.max)) return;
        double arc = scrMisc.GetAngleMoved(f.EntryAngle, f.ExitAngle, h.Direction > 0);
        double loops = f.HoldLength;
        if (ADOBase.controller.gameworld && f.NumPlanets > 2 &&
            (float)arc - (float)scrMisc.GetInverseAnglePerBeatMultiplanet(f.NumPlanets) < .001) loops++;
        if (arc <= 1e-6f || arc >= Mathf.PI * 2 - 1e-6f) arc = Mathf.PI * 2;
        h.Arc = (float)(arc + (float)loops * Mathf.PI * 2);
        h.Segments = Mathf.FloorToInt(100 * (h.Arc / (Mathf.PI * 2)));
        if (h.Segments <= 0 || h.Segments > 32766 || holdCount >= 128 ||
            !buffers.AppendHold(h, visual.Pose.Order + 200))
        {
            auxiliaryLod = true;
            Line(h.Start, tail.Pose.Position, visual.Pose.Color, tail.Pose.Color, .25f, frustum);
        }
        else holdCount++;
    }

    // Batch both pools into the same vertex/index and draw budgets as the track.
    internal bool FlushAuxiliary(VirtualDrawBuffers buffers, int layer, int sorting)
    {
        if (boxing)
        {
            Vector2 pixel = Input.mousePosition;
            var a = World(start);
            var b = World(new Vector2(start.x, pixel.y));
            var c = World(pixel);
            var d = World(new Vector2(pixel.x, start.y));
            Edge(a, b); Edge(b, c); Edge(c, d); Edge(d, a);
        }
        if (lines == 0 && numbers == 0 && outline == 0) return !auxiliaryLod;
        var state = new VirtualDrawBuffers.State { Overlay = true, Glow = true, Main = Texture2D.whiteTexture, Color = Color.white,
            Layer = layer, SortingLayer = sorting, Order = 0 };
        for (int i = 0; i < lines + outline; i++)
        {
            if (i == lines) state.Order = int.MaxValue;
            ref var s = ref (i < lines ? ref segments[i] : ref overlay[i - lines]);
            var d = s.B - s.A;
            if (d.sqrMagnitude < 1e-9f) continue;
            var m = Matrix4x4.identity;
            var normal = new Vector3(-d.y, d.x) * (s.Width / d.magnitude);
            m.SetColumn(0, d);
            m.SetColumn(1, normal);
            var c = (s.A + s.B) * .5f;
            m.SetColumn(3, new Vector4(c.x, c.y, c.z, 1));
            stroke.Colors[0] = stroke.Colors[3] = s.To;
            stroke.Colors[1] = stroke.Colors[2] = s.From;
            if (!buffers.Append(stroke, m, state)) return false;
        }
        state.Order = int.MaxValue;
        for (int i = 0; i < 4; i++) stroke.Colors[i] = Color.white;
        for (int i = 0; i < numbers; i++)
        {
            var (id, pos) = labels[i];
            int digits = 1;
            for (int n = id; n >= 10; n /= 10) digits++;
            float x = pos.x + (digits - 1) * .055f;
            do
            {
                int bits = Digits[id % 10];
                for (int j = 0; j < 7; j++)
                {
                    if ((bits & 1 << j) == 0) continue;
                    bool horizontal = j % 3 == 0;
                    var m = Matrix4x4.identity;
                    m.m00 = horizontal ? .08f : .016f;
                    m.m11 = horizontal ? .016f : .08f;
                    m.m03 = x + Centers[j].x * .07f;
                    m.m13 = pos.y + .34f + Centers[j].y * .07f;
                    m.m23 = pos.z;
                    if (!buffers.Append(stroke, m, state)) return false;
                }
                x -= .11f;
                id /= 10;
            } while (id != 0);
        }
        return !auxiliaryLod;
    }
}
