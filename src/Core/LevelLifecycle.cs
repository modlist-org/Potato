using System;
using System.Collections.Generic;
using ADOFAI;
using HarmonyLib;

namespace Potato;

public static class LevelLifecycle
{
    public static int LevelGeneration { get; private set; }
    public static int FloorGeneration { get; private set; }
    public static int DecorationGeneration { get; private set; }
    public static int AudioGeneration { get; private set; }
    private static int mainThread;
    internal static bool MainThread => Environment.CurrentManagedThreadId == mainThread;
    internal static readonly System.Reflection.MethodInfo Prepare = AccessTools.DeclaredMethod(typeof(scnGame),
        "ApplyEventsToFloors", new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) });
    [ThreadStatic] private static scnGame loading;
    internal static bool Loading(scnGame game) => game != null && ReferenceEquals(loading, game);
    internal static int LoadNumber { get; private set; }
    private static void BeginGame(scnGame __instance)
    {
        if (!MainThread) return;
        loading = __instance;
        LoadNumber++;
    }
    private static void EndGame(bool __runOriginal)
    {
        loading = null;
        if (__runOriginal && MainThread && Main.Settings.VirtualTileMode == VirtualTileMode.Off &&
            ADOBase.isCLSLevel && !ADOBase.isBundleLevel) Main.Log("VirtualTiles: declined (mode Off)");
    }

    internal static bool CustomLoad(List<scrFloor> floors, LevelData data) =>
        MainThread && ReferenceEquals(loading, ADOBase.customLevel) && ADOBase.isCLSLevel && !ADOBase.isBundleLevel && !ADOBase.isCLS &&
        ADOBase.customLevel.isLoading && data != null && ReferenceEquals(data, ADOBase.customLevel.levelData) &&
        floors != null && ADOBase.lm && ReferenceEquals(floors, ADOBase.lm.listFloors) &&
        ADOBase.conductor && !ADOBase.conductor.hasSongStarted &&
        (!ADOBase.conductor.song || !ADOBase.conductor.song.isPlaying) && RenderGuard.Exclusive(Prepare);

    internal static void RefreshOwners()
    {
        VirtualModCompat.RefreshOwners();
        if (Main.Settings.BeatAndFloorFastPath) BeatAndFloorFastPathModule.CheckOwners();
        if (Main.Settings.DecorationRuntimeFastPath) DecorationRuntimeFastPathModule.CheckOwners();
        if (Main.Settings.GcAndResourceSweepOpt) GcStutterManagerModule.CheckOwners();
    }

    internal static void Apply(Harmony harmony)
    {
        mainThread = Environment.CurrentManagedThreadId;
        VirtualTileModule.InstallLoadGate(harmony);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "LoadAndPlayLevel", new[] { typeof(string) }),
            prefix: new HarmonyMethod(typeof(LevelLifecycle), nameof(BeginGame)) { priority = Priority.First + 1 },
            finalizer: new HarmonyMethod(typeof(LevelLifecycle), nameof(EndGame)));
        harmony.Patch(Prepare, prefix: new HarmonyMethod(typeof(LevelLifecycle), nameof(RefreshOwners)));
        var scene = new HarmonyMethod(typeof(LevelLifecycle), nameof(ResetLevel));
        var floors = new HarmonyMethod(typeof(LevelLifecycle), nameof(ResetFloors));
        var decorations = new HarmonyMethod(typeof(LevelLifecycle), nameof(ResetDecorations));
        var boolean = new[] { typeof(bool) };
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), nameof(scnGame.ResetScene), boolean), postfix: scene);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "OnDestroy", Type.EmptyTypes),
            finalizer: new HarmonyMethod(typeof(LevelLifecycle), nameof(DestroyGame)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrLevelMaker), nameof(scrLevelMaker.MakeLevel), Type.EmptyTypes), postfix: floors);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrDecorationManager), nameof(scrDecorationManager.ClearDecorations), Type.EmptyTypes), postfix: decorations);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrDecorationManager), nameof(scrDecorationManager.ResetDecorations), Type.EmptyTypes), postfix: decorations);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(TextureManager), nameof(TextureManager.Unload), boolean), postfix: decorations);
    }

    private static void DestroyGame(scnGame __instance)
    {
        EditorSession.Destroy(__instance);
        if (ReferenceEquals(VirtualTileRuntime.Game, __instance)) VirtualTileRuntime.Close();
        ResetLevel();
    }

    internal static void ResetLevel()
    {
        if (VirtualTileRuntime.Borrower == null) VirtualTileRuntime.ResetAttempt();
        LevelGeneration++;
        AudioGeneration++;
        ResetFloors();
    }

    private static void ResetFloors()
    {
        if (Main.Context.Registry.Applied.Count > 0) RefreshOwners();
        FloorGeneration++;
        ResetDecorations();
    }

    private static void ResetDecorations()
    {
        DecorationGeneration++;
        Main.Context.Registry.ResetAllCaches();
    }
}
