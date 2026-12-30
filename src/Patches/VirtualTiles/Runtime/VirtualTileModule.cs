using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using ADOFAI;
using GDMiniJSON;
using HarmonyLib;
using UnityEngine;
using static Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class VirtualTileModule : IPotatoModule
{
    public string Id => nameof(VirtualTileModule);
    public bool IsEnabled(PotatoSettings settings) => settings.VirtualTileMode != VirtualTileMode.Off;
    public void OnResetCaches() { } // Decoration resets share the registry; only scene teardown owns the store.

    private static readonly Type[] loadArgs = { typeof(string), typeof(LoadResult).MakeByRefType() };
    internal static bool installed;
    private static bool loading;
    private static HarmonyMethod Hook(string name) => new(typeof(VirtualTileModule), name);
    private static HarmonyMethod First(string name) => new(typeof(VirtualTileModule), name) { priority = Priority.First };
    private static MethodInfo Target(Type type, string name, params Type[] args) =>
        AccessTools.DeclaredMethod(type, name, args.Length == 0 ? null : args) ?? throw new MissingMethodException(type.FullName, name);

    internal static void InstallLoadGate(Harmony h)
    {
        installed = false;
        Reason = null;
        if (Main.Settings.VirtualTileMode == VirtualTileMode.Off) return;
        // Keep this guard even if another required patch fails and the registry rolls the module back.
        h.Patch(Target(typeof(scnGame), "LoadLevel", loadArgs), transpiler: Hook(nameof(LoadCall)));
        var play = Target(typeof(scnGame), "LoadAndPlayLevel", typeof(string));
        originalPlay ??= Harmony.ReversePatch(play, Hook(nameof(OriginalPlay)));
        h.Patch(play, prefix: First(nameof(LoadAndPlay)), finalizer: Hook(nameof(EndLoad)));
        var editor = Target(typeof(scnEditor), "OpenLevelCo", typeof(string));
        EditorSession.InstallGate(h, editor);
        try
        {
            var next = AccessTools.EnumeratorMoveNext(editor);
            if (next?.ReturnType != typeof(bool) || next.IsStatic || editor.ReturnType != typeof(System.Collections.IEnumerator) ||
                editor.IsStatic || !Target(typeof(scnGame), "LoadLevel", loadArgs).GetParameters()[1].IsOut)
                throw new InvalidOperationException("Unexpected editor iterator contract");
            h.Patch(next, transpiler: new HarmonyMethod(typeof(VirtualTileModule), nameof(EditorLoad)) { priority = Priority.Last });
            EditorSession.GateReady = true;
        }
        catch (Exception ex) { Main.Error(Reason = "Editor gate unavailable: " + ex.GetBaseException().Message); }
        h.Patch(Target(typeof(LevelData), "GetCustomLevelName", typeof(string)), prefix: First(nameof(LevelName)));
        var readers = typeof(scnCLS).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Append(typeof(scnCLS)).SelectMany(AccessTools.GetDeclaredMethods)
            .Where(m => m.Name.StartsWith("<Awake>g__DecodeFeaturedLevel|", StringComparison.Ordinal) ||
                m.Name.StartsWith("<ScanLevels>b__", StringComparison.Ordinal) &&
                m.ReturnType == typeof(Dictionary<string, object>)).ToArray();
        if (readers.Length != 2) throw new InvalidOperationException("CLS readers changed");
        foreach (var reader in readers) h.Patch(reader, transpiler: Hook(nameof(Metadata)));
    }

    public void Apply(Harmony h, PotatoContext ctx)
    {
        var game = typeof(scnGame);
        var maker = typeof(scrLevelMaker);
        var ctrl = typeof(scrController);
        var player = typeof(scrPlayer);
        var planet = typeof(scrPlanet);
        var cond = typeof(scrConductor);
        void Prefix(Type t, string method, string callback) => h.Patch(Target(t, method), prefix: First(callback));
        void Rewrite(MethodInfo method, string callback) =>
            h.Patch(method, transpiler: new HarmonyMethod(typeof(VirtualTileModule), callback) { priority = Priority.Last });
        foreach (var name in new[] { "Start", "Update", "LateUpdate", "OnBecameVisible", "OnBecameInvisible", "Reset" })
            Prefix(typeof(scrFloor), name, nameof(NotProxy));
        Prefix(maker, "MakeLevel", nameof(Make));
        Prefix(maker, "CalculateFloorEntryTimes", nameof(EntryTimes));
        foreach (string name in new[] { "UpdatePlayerHitFloors", "RefreshAngles", "FixListFloors",
            "InstantiateFloatFloors", "InstantiateStringFloors", "DrawFreeroam" }) Prefix(maker, name, nameof(NotMaker));
        Prefix(maker, "CalculateFloorAngleLengths", nameof(Angles));
        h.Patch(Target(maker, "DrawHolds"), prefix: new HarmonyMethod(typeof(VirtualAttachmentsBridge), nameof(VirtualAttachmentsBridge.DrawHolds)));
        Rewrite(Target(maker, "DrawMultiPlanet"), nameof(Project));
        h.Patch(LevelLifecycle.Prepare, prefix: First(nameof(ApplyEvents)));
        h.Patch(Target(game, "PrepVfx", typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool)),
            prefix: First(nameof(Prep)));
        Prefix(game, "Play", nameof(Play));
        Prefix(typeof(VirtualFloorStore), "CompileEvents", nameof(Compile));
        h.Patch(Target(typeof(TextureManager), "MarkAllUnused"), postfix:
            new HarmonyMethod(typeof(EditorSession), nameof(EditorSession.RetainSprites)));
        h.Patch(Target(typeof(scrDecorationManager), "ResetDecorations"),
            prefix: new HarmonyMethod(typeof(EditorSession), nameof(EditorSession.BeforeReset)),
            transpiler: Hook(nameof(ResetRows)));
        Rewrite(Target(game, "FinishCustomLevelLoading"), nameof(Project));
        Rewrite(Target(game, "ResetScene"), nameof(Project));
        Rewrite(Target(ctrl, "Awake_Rewind"), nameof(Project));
        Rewrite(Target(ctrl, "Start_Rewind"), nameof(Project));
        h.Patch(Target(ctrl, "Start_Rewind"), postfix: Hook(nameof(Summary)));
        foreach (string iterator in new[] { "WaitForStartCo", "ResetCustomLevel" })
        {
            var moveNext = AccessTools.EnumeratorMoveNext(Target(ctrl, iterator));
            Rewrite(moveNext, nameof(Project));
            h.Patch(moveNext, finalizer: Hook(nameof(EndIteration)));
        }
        Rewrite(Target(planet, "MoveToNextFloor"), nameof(Project));
        h.Patch(Target(planet, "MoveToNextFloor"), prefix: new HarmonyMethod(typeof(VirtualGameplayStep), nameof(VirtualGameplayStep.Arrive)),
            postfix: new HarmonyMethod(typeof(VirtualGameplayStep), nameof(VirtualGameplayStep.Landed)));
        h.Patch(Target(player, "OttoHoldHit"), prefix: new HarmonyMethod(typeof(VirtualGameplayStep), nameof(VirtualGameplayStep.Otto)));
        h.Patch(Target(player, "Simulated_PlayerControl_Update"),
            prefix: new HarmonyMethod(typeof(VirtualTileRuntime), nameof(BeginSimulation)),
            transpiler: new HarmonyMethod(typeof(VirtualGameplayStep), nameof(VirtualGameplayStep.LookaheadIL)),
            finalizer: new HarmonyMethod(typeof(VirtualTileRuntime), nameof(EndSimulation)));
        Prefix(player, "Revive", nameof(Focus));
        h.Patch(Target(ctrl, "Scrub"), prefix: First(nameof(Scrub)), finalizer: Hook(nameof(EndScrub)));
        Prefix(ctrl, "FindScrubStart", nameof(Find));
        Prefix(ctrl, "GetFloorByTime", nameof(ByTime));
        Prefix(typeof(PracticeTimeline), "TimeToFloor", nameof(PracticeFloor));
        Prefix(typeof(PracticeTimeline), "FloorToTime", nameof(PracticeTime));
        Rewrite(Target(typeof(PracticeTimeline), "Init"), nameof(Timeline));
        foreach (string method in new[] { "PlaySong", "SongUpdate", "SetPositions" })
            Rewrite(Target(typeof(PracticeTimeline), method), nameof(Access));
        Rewrite(Target(typeof(PauseMedals), "WarpToSection"), nameof(Access));
        foreach (var method in new[] { "Appear", "Update" }) Rewrite(Target(typeof(PlayerBubble), method), nameof(Access));
        Prefix(typeof(scrDecoration), "Start", nameof(DecorationStart));
        Rewrite(Target(typeof(scrDecoration), "Setup"), nameof(SetupRows));
        Rewrite(Target(typeof(scrDecoration), "SetPlacementType"), nameof(TilePosition));
        Rewrite(Target(typeof(scnEditor), "DragDecorations"), nameof(TilePosition));
        foreach (var method in new[] { "SetRotation", "SetScale", "UpdatePosition" })
            Rewrite(Target(typeof(scrDecoration), method), nameof(ParentReads));
        Rewrite(Target(typeof(scrVisualDecoration), "ApplyColor"), nameof(ParentReads));
        foreach (var type in new[] { typeof(scrVisualDecoration), typeof(scrObjectDecoration) })
            Rewrite(Target(type, "SetDepth"), nameof(ParentReads));
        Rewrite(Target(typeof(scrFloor), "UpdateIconSprite"), nameof(Access));
        h.Patch(Target(typeof(PlanetarySystem), "ScrubToFloorNumber"),
            prefix: new HarmonyMethod(typeof(VirtualAttachmentsBridge), nameof(VirtualAttachmentsBridge.SystemScrub)));
        Prefix(planet, "ScrubToFloorNumber", nameof(Focus));
        Rewrite(Target(planet, "ScrubToFloorNumber"), nameof(PlanetSeek));
        Prefix(typeof(scrMarginTracker), "RegisterDeadTiles", nameof(Dead));
        h.Patch(Target(typeof(scrMarginTracker), "Reset"), postfix: Hook(nameof(Reserve)));
        h.Patch(Target(typeof(scrVfxPlus), "Update"), prefix: First(nameof(Vfx)), finalizer: Hook(nameof(EndFrame)));
        Prefix(typeof(scrVfxPlus), "ScrubToTime", nameof(Seek));
        Prefix(typeof(ffxPlusBase), "StartEffectWithOffset", nameof(Delay));
        Rewrite(Target(typeof(ffxCameraPlus), "Awake"), nameof(CameraReads));
        h.Patch(Target(typeof(ffxCameraPlus), "Decode"), postfix: Hook(nameof(CameraDecoded)));
        Rewrite(Target(typeof(ffxCameraPlus), "StartEffect", typeof(scrPlanet)), nameof(CameraReads));
        h.Patch(Target(typeof(ffxCameraPlus), "StartEffect", typeof(scrPlanet)),
            transpiler: new HarmonyMethod(typeof(VirtualEventHost), nameof(VirtualEventHost.CameraIL)));
        h.Patch(Target(cond, "PlayHitTimes"), prefix: new HarmonyMethod(typeof(VirtualAudioBridge), nameof(VirtualAudioBridge.Schedule)));
        h.Patch(Target(cond, "GetCountdownTime"), prefix: new HarmonyMethod(typeof(VirtualAudioBridge), nameof(VirtualAudioBridge.Countdown)));
        h.Patch(Target(cond, "Update"), transpiler: new HarmonyMethod(typeof(VirtualAudioBridge), nameof(VirtualAudioBridge.Update)));
        Rewrite(Target(cond, "ScrubMusicToTile"), nameof(Access));
        if (!ctx.Registry.Applied.Any(m => m is BeatAndFloorFastPathModule))
            Rewrite(Target(cond, "PropagateOnBeat"), nameof(Beat));
        Prefix(game, "SetFxPlusFromComponents", nameof(Components));
        Rewrite(Target(typeof(DetailedResults), "GenerateResults", typeof(scrMarginTracker)), nameof(Results));
        EditorSession.Install(h);
        EditorHooks.Install(h);
        installed = EditorSession.GateReady;
    }

    private static IEnumerable<CodeInstruction> ResetRows(IEnumerable<CodeInstruction> instructions) =>
        instructions.MethodReplacer(Target(typeof(scrDecoration), "Setup"), Target(typeof(EditorSession), nameof(EditorSession.ResetRow)));

    private static IEnumerable<CodeInstruction> SetupRows(IEnumerable<CodeInstruction> instructions) =>
        DecorationSetup(instructions).MethodReplacer(Target(typeof(GameObject), "AddComponent", typeof(Type)),
            Target(typeof(EditorSession), nameof(EditorSession.DecorationComponent)));

    private static IEnumerable<CodeInstruction> LoadCall(IEnumerable<CodeInstruction> instructions)
    {
        var source = Target(typeof(LevelData), "LoadLevel", loadArgs);
        int found = 0;
        foreach (var c in instructions)
        {
            if (c.Calls(source))
            {
                found++;
                c.opcode = OpCodes.Call;
                c.operand = Target(typeof(VirtualTileModule), nameof(Load));
            }
            yield return c;
        }
        if (found != 1) throw new InvalidOperationException("Unexpected chart loader");
    }

    internal static bool Eligible => LevelLifecycle.MainThread && ADOBase.isScnGame && !ADOBase.isLevelEditor &&
        !ADOBase.isInternalLevel && !ADOBase.isBundleLevel && Main.Settings.VirtualTileMode != VirtualTileMode.Off;

    private const int StandaloneBytes = 16 << 20;

    // The stock loader builds a full JSON tree and one object for each tile. Zero means the count is unknown.
    internal static bool StockCanLoad(string path, int floors) =>
        floors <= 100000 && File.Exists(path) && new FileInfo(path).Length < StandaloneBytes;

    internal static string LocalPath(string path, bool dialog = false)
    {
        if (path?.StartsWith("file:", StringComparison.OrdinalIgnoreCase) != true)
            return dialog ? Uri.UnescapeDataString(path) : path;
        // Mono rejects the file:/ form returned by some versions of the file picker.
        return Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile
            ? uri.LocalPath : Uri.UnescapeDataString(path.Substring(5));
    }

    private static string DialogPath(scnEditor _, string path) => LocalPath(path, dialog: true);

    private static IEnumerable<CodeInstruction> EditorLoad(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = instructions.ToList();
        var load = Target(typeof(scnGame), "LoadLevel", loadArgs);
        var path = AccessTools.DeclaredField(typeof(scnGame), nameof(scnGame.levelPath));
        var sanitize = Target(typeof(scnEditor), "SanitizeLevelPath", typeof(string));
        // Stock destroys floor connectors and clears history before PickFile. Defer all three until paths converge.
        var offsets = Target(typeof(scnEditor), "ClearAllFloorOffsets");
        var clear = Target(typeof(List<scnEditor.LevelState>), "Clear");
        var deaths = AccessTools.Field(typeof(scrController), nameof(scrController.deaths));
        int start = code.FindIndex(c => c.Calls(offsets)) - 1;
        int join = code.FindIndex(c => c.StoresField(deaths)) - 1;
        if (start < 0 || join <= start + 8 || !code[start].IsLdloc() ||
            !code[start + 3].LoadsField(AccessTools.Field(typeof(scnEditor), nameof(scnEditor.redoStates))) ||
            !code[start + 6].LoadsField(AccessTools.Field(typeof(scnEditor), nameof(scnEditor.undoStates))) ||
            !code[start + 4].Calls(clear) || !code[start + 7].Calls(clear) || !code[join - 1].StoresField(path))
            throw new InvalidOperationException("Unexpected editor history reset");
        var reset = code.GetRange(start, 8);
        if (reset.Any(c => c.blocks.Count != 0 || c.labels.Count != 0))
            throw new InvalidOperationException("Unexpected branch into editor history reset");
        reset[0].MoveLabelsFrom(code[join]);
        code.InsertRange(join, reset);
        code.RemoveRange(start, reset.Count);
        if (path?.FieldType != typeof(string) || path.IsStatic || sanitize.IsStatic || sanitize.ReturnType != typeof(string) ||
            code.Count(c => c.Calls(sanitize)) != 1 || code.Count(c => c.Calls(offsets)) != 1 ||
            code.Count(c => c.Calls(clear)) != 2 || code[join].blocks.Count != 0)
            throw new InvalidOperationException("Editor path or reset contract changed");
        int paths = 0, loads = 0, archives = 0, picks = 0, depth = 0;
        for (int i = 0; i < code.Count; i++)
        {
            var c = code[i];
            foreach (var block in c.blocks)
                if (block.blockType == ExceptionBlockType.BeginExceptionBlock) depth++;
            if (c.Calls(load)) loads++;
            if (c.operand is MethodInfo { Name: "PickFile", ReturnType: var result } && result == typeof(string))
            {
                picks++;
                yield return c;
                yield return new CodeInstruction(OpCodes.Call, Target(typeof(EditorSession), nameof(EditorSession.PickedPath)));
                continue;
            }
            // Route archives through the bounded extractor, never through the adjacent-directory stock unzip.
            if (loads == 0 && c.operand is MethodInfo contains && contains.DeclaringType == typeof(Enumerable) &&
                contains.Name == "Contains" && contains.GetParameters().Length == 2 && contains.GetGenericArguments()[0] == typeof(string))
            {
                Replace(c, nameof(UseStockUnzip));
                archives++;
            }
            if (c.Calls(sanitize)) Replace(c, nameof(DialogPath));
            // Guard dialog, extracted archive and explicit paths before editor autosave can see the new filename.
            if (loads == 0 && c.StoresField(path))
            {
                paths++;
                if (depth != 0 || c.blocks.Count != 0 || code[i + 1].blocks.Count != 0 || c.labels.Count != 0)
                    throw new InvalidOperationException("Unexpected protected editor path store");
                c.opcode = OpCodes.Call;
                c.operand = Target(typeof(VirtualEditor), nameof(VirtualEditor.Route), typeof(scnGame), typeof(string));
                var resume = generator.DefineLabel();
                code[i + 1].labels.Add(resume);
                yield return c;
                yield return new CodeInstruction(OpCodes.Brfalse, resume);
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                yield return new CodeInstruction(OpCodes.Ret);
            }
            else yield return c;
            foreach (var block in c.blocks)
                if (block.blockType == ExceptionBlockType.EndExceptionBlock) depth--;
        }
        if (paths != 3 || loads != 1 || archives != 1 || picks != 1 || depth != 0)
            throw new InvalidOperationException("Unexpected editor chart loader");
    }

    private static bool UseStockUnzip(IEnumerable<string> extensions, string extension) => false;

    // LoadAndPlayLevel returns bool. Another loader can start a full-file coroutine before LoadLevel.
    // Copy only the outer stock method; its calls to LoadLevel, Play and other hooks remain patched.
    private static MethodInfo originalPlay;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool OriginalPlay(scnGame instance, string path) => throw new NotSupportedException();

    private static bool LoadAndPlay(scnGame __instance, string __0, ref bool __result)
    {
        if (!Eligible || !ReferenceEquals(__instance, ADOBase.customLevel) ||
            !EditorSession.Candidate(__0) && (!File.Exists(__0) || new FileInfo(__0).Length < StandaloneBytes)) return true;
        __result = OriginalPlay(__instance, __0);
        return false;
    }

    private static bool Load(LevelData original, string path, out LoadResult status)
    {
        if (VirtualEditor.Owns(original))
        {
            status = LoadResult.Error;
            return Refuse("Use the editor open command to replace a virtual chart");
        }
        if (!Eligible || !LevelLifecycle.Loading(ADOBase.customLevel) || !ReferenceEquals(ADOBase.customLevel.levelData, original))
            return original.LoadLevel(path, out status);
        status = LoadResult.Error;
        if (loading) return Refuse("Recursive load");
        if (LoadVirtual(path, out status, out int floors)) return true;
        if (!StockCanLoad(path, floors)) return false;
        // The virtual state is closed again, so this chart plays as with Virtual Tiles off.
        Main.Warn("VirtualTiles: using the stock loader for this chart");
        return original.LoadLevel(path, out status);
    }

    private static bool LoadVirtual(string path, out LoadResult status, out int count)
    {
        status = LoadResult.Error;
        count = 0;
        loading = true;
        VirtualFloorStore store = null;
        try
        {
            Close();
            Reason = null;
            using var draft = StreamingChartLoader.Scan(path, CancellationToken.None);
            count = draft.LogicalFloorCount;
            if (draft.UseStock) return Refuse(draft.Reason);
            if (draft.Status != LoadResult.Successful) { status = draft.Status; return Refuse(draft.Reason); }
            if (!installed) return Refuse("Virtual patches unavailable");
            if (!ADOBase.lm || !ADOBase.lm.meshFloor || !ADOBase.lm.lm2) return Refuse("Missing mesh floor maker");
            if (ADOBase.customLevel.forceOldLevelStyle) return Refuse("Legacy floor style");
            if (!Shader.Find("ADOFAI/FloorMesh") || !Shader.Find("Sprites/Default")) return Refuse("Missing floor or sprite shader");
            if (!scrCamera.instance || !scrCamera.instance.camobj) return Refuse("Missing gameplay camera");
            if ((long)count * 84 > 850L * 1024 * 1024) return Refuse("Floor memory budget exceeded");
            TexturePrefetch.Start(path, draft);
            var data = new LevelData();
            store = FloorCompiler.Bind(draft, data, out status);
            if (store == null) return Refuse(draft.Reason ?? status.ToString());
            TexturePrefetch.Swaps(path, store);
            draft.Dispose();
            if (!string.IsNullOrEmpty(data.miscSettings.GetString("customClass"))) throw new FormatException("Custom level script");
            float pitch = data.pitch * .01f * GCS.currentSpeedTrial;
            store.BuildPath(ADOBase.controller.tileSize);
            store.SetGameWorld(true);
            var clock = new EditorClock { GameWorld = true, TileSize = ADOBase.controller.tileSize,
                Bpm = data.bpm, SongPitch = pitch,
                EffectPitch = pitch * (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying ? GCS.currentSpeedTrial : 1),
                AdjustedTicks = data.countdownTicks / ADOBase.conductor.countdownSpeedMultiplier, Crotchet = 60f / data.bpm };
            store.Apply(clock.Bpm, pitch, clock.EffectPitch, clock.AdjustedTicks, clock.Crotchet);
            VirtualEventHost.Validate(store, data, pitch);
            DecoStore.CapturePreflight(store);
            store.SaveProgram(-1, clock, GCS.filteredEvent);
            Open(ADOBase.customLevel, data, store);
            store = null;
            status = LoadResult.Successful;
            Main.Log($"VirtualTiles: admitted {count} floors");
            return true;
        }
        catch (Exception ex)
        {
            if (Active) { Close(); store = null; }
            status = LoadResult.Error;
            return Refuse(ex.Message);
        }
        finally
        {
            if (store != null) { VirtualAttachmentsBridge.ReleaseIndex(); store.Dispose(); }
            loading = false;
        }
    }

    private static bool Refuse(string reason)
    {
        Main.Error(Reason = $"VirtualTiles: declined ({reason})");
        return false;
    }

    private static bool Compile(VirtualFloorStore __instance)
    {
        if (!ReferenceEquals(__instance, Store) || Borrower != null || !Live || !LevelLifecycle.Loading(Game)) return true;
        var c = ADOBase.conductor;
        float pitch = c.song.pitch;
        var clock = new EditorClock { GameWorld = ADOBase.controller.gameworld, TileSize = ADOBase.controller.tileSize,
            Bpm = Game.levelData.bpm, SongPitch = pitch, EffectPitch = pitch *
                (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying ? GCS.currentSpeedTrial : 1),
            AdjustedTicks = c.adjustedCountdownTicks, Crotchet = c.crotchetAtStart };
        return !__instance.RestoreProgram(-1, clock, GCS.filteredEvent);
    }

    private static Exception EndLoad(Exception __exception, scnGame __instance, ref bool __result)
    {
        TexturePrefetch.Stop();
        if (__exception == null || !ReferenceEquals(Game, __instance)) return __exception;
        Abort(__exception);
        __result = false;
        return null;
    }

    private static Exception EndIteration(Exception __exception, ref bool __result)
    {
        if (__exception == null || !Live) return __exception;
        __result = false;
        Abort(__exception);
        return null;
    }

    private static Exception EndFrame(Exception __exception)
    {
        if (__exception == null || !Live) return __exception;
        Abort(__exception);
        return null;
    }

    private static IEnumerable<CodeInstruction> Metadata(IEnumerable<CodeInstruction> instructions)
    {
        int count = 0;
        foreach (var c in instructions)
        {
            if (c.operand is MethodInfo m && m.DeclaringType == typeof(RDFile) && m.Name == "ReadAllText" &&
                m.GetParameters().Length == 2)
            {
                Replace(c, nameof(ReadMetadata));
                count++;
            }
            yield return c;
        }
        if (count != 1) throw new InvalidOperationException("CLS metadata load changed");
    }

    private static bool LargeFile(string path) => File.Exists(path) && new FileInfo(path).Length >= 1 << 20;

    // Like the loader, leave a chart that the scan refuses to the game's reader. It accepts bytes that are not UTF-8.
    internal static Dictionary<string, object> Settings(string path)
    {
        try { return StreamingChartLoader.ScanSettingsOnly(path); }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException or ArgumentException && StockCanLoad(path, 0))
        {
            if (Json.DeserializePartially(RDFile.ReadAllText(path), "actions") is Dictionary<string, object> root &&
                root.TryGetValue("settings", out var value) && value is Dictionary<string, object> settings) return settings;
            throw;
        }
    }

    private static string ReadMetadata(string path, System.Text.Encoding encoding)
    {
        if (encoding != null || !LargeFile(path)) return RDFile.ReadAllText(path, encoding);
        // LevelDataCLS.Decode consumes only settings. The library worker must never read the entire chart.
        return Json.Serialize(new Dictionary<string, object> { ["settings"] = Settings(path) });
    }

    private static bool LevelName(string __0, ref string __result)
    {
        if (Main.Settings.VirtualTileMode == VirtualTileMode.Off) return true;
        __0 = LocalPath(__0);
        if (LevelLifecycle.MainThread && File.Exists(__0) ? !EditorSession.Candidate(__0) : !LargeFile(__0)) return true;
        Dictionary<string, object> settings;
        try { settings = Settings(__0); }
        catch (Exception ex)
        {
            Main.Warn("Chart metadata: " + ex.Message);
            __result = System.IO.Path.GetFileNameWithoutExtension(__0);
            return false;
        }
        settings.TryGetValue("song", out var title);
        settings.TryGetValue("artist", out var author);
        string song = title as string, artist = (author as string)?.Trim();
        if (artist?.EndsWith(")") == true && artist.IndexOf('(') > 0) artist = artist.Substring(0, artist.IndexOf('(')).Trim();
        __result = RDUtils.RemoveRichTags(string.IsNullOrEmpty(song) ? "" : string.IsNullOrEmpty(artist) ? song : artist + " - " + song);
        return false;
    }

    private static bool NotProxy(scrFloor __instance) => !Active || __instance && !Pool.Owns(__instance) &&
        !(__instance.freeroamGenerated && Pool.Owns(__instance.prevfloor));
    private static bool NotMaker(scrLevelMaker __instance) => !Active || !ReferenceEquals(__instance, Maker);
    private static bool EntryTimes(scrLevelMaker __instance)
    {
        if (NotMaker(__instance)) return true;
        if (Live && Running) ImportTiming();
        return false;
    }
    private static bool Make(scrLevelMaker __instance, ref List<scrFloor> __result)
    {
        if (NotMaker(__instance)) return true;
        Path();
        __result = Pool.Slots;
        return false;
    }
    private static bool Angles(scrLevelMaker __instance)
    {
        if (NotMaker(__instance)) return true;
        if (Borrower != null && !Ready) return false;
        Store.RewindAngle(ADOBase.conductor.adjustedCountdownTicks);
        Pool.Refresh(0);
        return false;
    }
    private static bool ApplyEvents(List<scrFloor> __0, LevelData __1, scrLevelMaker __2)
    {
        if (!Owns(__0)) return true;
        if (!Live || !ReferenceEquals(__1, Game.levelData) || !ReferenceEquals(__2, Maker))
            throw new InvalidOperationException("Stale virtual level");
        VirtualTileRuntime.Apply();
        return false;
    }
    private static bool Prep(List<scrFloor> __0, int __1)
    {
        if (!Owns(__0)) return true;
        if (Ready) Events.Prepare(__1);
        return false;
    }
    private static bool Components(List<scrFloor> __0) => !Owns(__0);
    private static bool Play(scnGame __instance, int __0, bool __1)
    {
        if (!ReferenceEquals(Game, __instance)) return true;
        if ((uint)__0 >= Store.Count) return false;
        VirtualModCompat.RefreshOwners();
        if (Borrower != null) return Live && Borrower.BeginPlay(__0, __1);
        StartId = __0;
        RetimeIfNeeded();
        Practice();
        Window(__0);
        VirtualAttachmentsBridge.SyncGrid(__0);
        return true;
    }
    private static void Summary(scrController __instance, ref int ___numFastPresses, ref bool ___recommendsTwoFingers)
    {
        if (!Live || !Ready || __instance != ADOBase.controller) return;
        __instance.safetyTilesArePresent |= VirtualAttachmentsBridge.Safe >= 0;
        ___numFastPresses = VirtualAttachmentsBridge.FastPresses;
        ___recommendsTwoFingers = ___numFastPresses > 20 || ___numFastPresses > Store.Count / 10f;
        if (GCS.checkpointNum == 0) VirtualGameplayStep.Prepare();
    }
    private static bool Delay(ffxPlusBase __instance, scrPlanet __0)
    {
        if (!Live || !Pool.Owns(__instance.floor)) return true;
        if (!Running) return false;
        Events.Delay(__instance, __0);
        return false;
    }
    private static void Vfx(scrVfxPlus __instance)
    {
        if (!Live || !Running || __instance != scrVfxPlus.instance) return;
        Frame();
        if (!ADOBase.controller.paused)
            if (ADOBase.conductor.hasSongStarted) Events.Advance(ADOBase.conductor.songposition_minusi);
            else Events.Tick();
        Pool.UpdatePoses(TimeNow);
        VirtualAttachmentsBridge.UpdateGrid();
        // Prep leaves the stock queue empty. Update still owns its video tail.
    }
    private static bool Seek(scrVfxPlus __instance, float __0)
    {
        if (!Live || __instance != scrVfxPlus.instance) return true;
        if (!Running) return false;
        Events.Seek(__0);
        return false;
    }
}
