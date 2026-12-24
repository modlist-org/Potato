using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using ADOFAI;
using UnityEngine;
using HarmonyLib;

namespace Potato;

internal enum EditorStage : byte {
    None, Opening, Installing, Editing, Rebuilding, Saving,
    StartingPlay, Playing, PausedPlay, Returning, Recovery, Closing
}
internal enum OpenRoute : byte { Stock, Virtual, Reject }
internal enum SaveKind : byte { Save, SaveAs, Backup, New }
[Flags] internal enum Dirty : ushort {
    None=0, Path=1, Position=2, Timing=4, Style=8, Icons=16,
    Program=32, Assets=64, Decorations=128, Bounds=256
}
internal struct EditSpan { public int First, End; } // [First, End)
internal struct EditorSelection {
    public int Anchor, Focus, Count;
    public IReadOnlyList<EditSpan> Runs;
    public ulong[] Bits;
    public long[] DecorationKeys;
    public long EventKey;
    public LevelEventType Tab;
    public int TabIndex;
}
internal struct EditImpact {
    public long Revision;
    public int First, End, OldCount, NewCount;
    public Dirty Mask;
}
internal struct EditorClock {
    public float TileSize, Bpm, SongPitch, EffectPitch, AdjustedTicks;
    internal float CustomTileSize, CountdownSpeed;
    public double Crotchet;
    public bool GameWorld;

    internal void Apply(LevelData data, float playbackSpeed = 1f)
    {
        Bpm = data.bpm;
        Crotchet = 60f / Bpm;
        EffectPitch = SongPitch = data.pitch * .01f * playbackSpeed;
        AdjustedTicks = data.countdownTicks / (CountdownSpeed == 0 ? 1f : CountdownSpeed);
        TileSize = data.tileShape == TileShape.Long ? scrFloor.LongDimensions.x * 2f :
            data.tileShape == TileShape.Short ? scrFloor.ShortDimensions.x * 2f : CustomTileSize;
    }
}
internal struct EditorRow {
    public long Key;
    public int Floor, Order;
    public LevelEventType Type;
    public bool Decoration;
}
internal struct EditorVisual {
    public FloorSample Floor;
    public TilePose Pose;
    public LevelEventType EventIcon;
    public bool Comment;
}
internal struct EditorHit {
    public int Floor;             // -1 for a foreground object
    public int Decoration;        // Virtual decoration ID plus one, or 0
    public GameObject Foreground;
    public long Order, StableKey;
}
internal interface IEditorEdit : IDisposable {
    void Splice(int firstFloor, int removeCount, IReadOnlyList<float> angles);
    void SetAngle(int floor, float degrees);
    long Put(long key, int order, LevelEvent value, bool decoration, EditorDocument.Item source = default);
    void Remove(long key);
    void Settings(LevelEvent value);
    void Copy(in EditorSelection source, bool eventsOnly, bool sameType, bool decorations);
    void Paste(in EditorSelection target, bool eventsOnly, bool overwrite, bool decorations);
    void Select(in EditorSelection after);
}
internal interface IEditorDocument : IDisposable {
    int Count { get; }
    long Revision { get; }
    long StateId { get; }
    long SavedStateId { get; }
    LevelData Facade { get; }
    VirtualFloorStore Store { get; }
    float AngleOf(int floor);
    int CountRows(int floor, LevelEventType type, bool decoration);
    EditorRow RowAt(int floor, LevelEventType type, bool decoration, int index);
    LevelEvent EditCopy(long key);
    LevelEvent SettingsCopy(LevelEventType type);
    EditorDocument.Item DecorationSource(long key);
    int Search(string query, int offset, EditorRow[] page);
    int Bookmark(int floor, int signedSteps);
    IEditorEdit Begin(long revision, in EditorSelection before, bool clearRedo);
    IEditorEdit History(bool redo);
    IEnumerator Commit(IEditorEdit edit, EditorClock clock, CancellationToken token,
                       Action<EditImpact,EditorSelection> publish, Action<Exception> fail);
    void ReadEditor(int floor, LevelEventType filter, out EditorVisual visual);
    void LeafBounds(int first, int end, out Bounds box);
    IEnumerator Project(bool play, EditorClock clock, CancellationToken token,
                        Action<EditImpact> publish, Action<Exception> fail);
    void WriteTemp(string temp, long revision, CancellationToken token);
    void MarkSaved(long stateId);
}
internal interface IEditorLoader {
    OpenRoute Probe(string path, VirtualTileMode mode, out string reason);
    IEnumerator Open(string path, CancellationToken token, Action<IEditorDocument> ready,
                     Action<LoadResult,string> fail);
    IEditorDocument New(LevelData defaults);
}
internal interface IEditorSession {
    long Epoch { get; }
    EditorStage Stage { get; }
    scnEditor Editor { get; }
    IEditorDocument Document { get; }
    bool Owns(scnEditor editor);
    scrFloor Pin(int id);
    void Release(scrFloor floor);
    void Window(int[] ids, int count);
    void Submit(IEditorEdit edit);
    void Save(SaveKind kind, string path, Action<bool> done);
    void ReturnToEdit(Exception error);
}
internal interface IEditorView : IDisposable {
    EditorSelection Capture();
    bool FlushInputs();
    void Suspend();
    void Publish(in EditImpact impact, in EditorSelection selection);
    bool Select(int floor, bool extend, bool cameraJump);
    IEnumerator Pick(Vector2 screen, bool advance, CancellationToken token,
                     Action<EditorHit?> done);
    int Priorities(int[] destination);
    void Draw(Camera camera, int frame, int pass);
}

internal static class VirtualEditor
{
    internal static bool TryGet(scnEditor editor, out IEditorSession session)
    {
        session = EditorSession.Current;
        if (session != null && session.Owns(editor)) return true;
        session = null;
        return false;
    }

    internal static bool Route(scnGame game, string path) => EditorSession.Route(game, path);
    internal static bool Busy => EditorSession.Busy;
    internal static bool Owns(scnEditor editor) => TryGet(editor, out _);
    internal static bool Owns(LevelData data) => EditorSession.OwnsFacade(data);
}
