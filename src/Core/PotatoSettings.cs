using System.Xml.Serialization;
using UnityModManagerNet;

namespace Potato;

public sealed class PotatoSettings : UnityModManager.ModSettings
{
    // Loading & Scrub
    [XmlIgnore]
    public VirtualTileMode VirtualTileMode = Potato.VirtualTileMode.On;

    // Read legacy Auto and Always as On without asking XmlSerializer to parse obsolete enum names.
    [XmlElement(nameof(VirtualTileMode))]
    public string VirtualTileModeXml
    {
        get => VirtualTileMode == Potato.VirtualTileMode.Off ? "Off" : "On";
        set => VirtualTileMode = string.Equals(value?.Trim(), "Off", System.StringComparison.OrdinalIgnoreCase)
            ? Potato.VirtualTileMode.Off : Potato.VirtualTileMode.On;
    }
    public bool VfxScrubCompaction = true;
    public bool MultiPlanetSeekIndex = true;
    public bool DecorationBuildQuadFix = true;
    public bool PrepVfxAndEventsFast = true;
    public bool FastJsonAndDecode = true;
    public bool CachePropertyEnums = true;
    public bool PoolChartKeys = true;
    public bool GuardBrokenSprites = true;
    public bool EditorSnapshotAndBatch = true;
    public bool ReleaseClosedEditor = true;
    public bool BulkEditorPicking = false;
    public bool PrewarmRecolorMeshes = false;
    // BC7 takes a quarter of the graphics memory. Lossy: off keeps the exact pixels, but charts with many images then run
    // at half the speed or less on a card with 8 GB.
    public bool CompressTextures = true;

    // Gameplay & VFX
    public bool VolumeTrackZeroAlloc = true;
    public bool HoldRendererDirtyCache = true;
    public bool DOTweenBatchAndHudHandles = true;
    public bool BeatAndFloorFastPath = true;
    public bool SkipIdleBeatListeners = true;
    public bool InputAndPlayerZeroAlloc = true;
    // Needs DOTweenBatchAndHudHandles. Draws the planets at an even clock. Judgement keeps the stock one.
    public bool SmoothPlanets = false;
    // Needs InputAndPlayerZeroAlloc. Off still skips Rewired while no gamepad is connected.
    public bool DisableRewired = false;

    // Rendering & Decos
    public bool DecorationRuntimeFastPath = true;
    public bool ReuseTextMeasurements = true;
    public bool FastMoveTagLookup = true;
    public bool FilterReflectionAndBlitFix = true;
    public bool CacheFilterResets = true;
    // Render counters follow EnableTelemetry.
    public bool RenderTelemetry = true;
    // Does nothing. The test runner fastverify.py finds its place in the tests by this name.
    public bool TraceCameraPasses = false;
    public bool FilterPropertyIds = true;
    // Leaves out the pass of a filter at a value that changes nothing.
    public bool RestIdleFilters = true;
    // Builds the programs of a chart's filters before it starts instead of at their first use.
    public bool PrewarmFilters = true;
    // Compiles the code of effects outside of play instead of at its first call.
    public bool PrewarmCode = true;
    // Only used after a pixel-exact comparison with the stock passes.
    public bool FastMotionBlur = true;
    // Approximate two-direction Movie blur for advanced filter events.
    public bool FastMovieBlur;
    // Lossy: an image that is mostly empty is drawn in blocks. Pixels at their edges can change by up to 2 of 255.
    public bool DrawFilledParts;
    public bool ExtraFilterLifetimeFix = true;
    // 1 = native. 0.75 and 0.5 reduce quality on camera Glow/Tilt intermediates.
    public float FilterResolutionScale = 1.0f;
    public bool RenderCulling = true;
    // Off ties a depth to its text, masks and native images, so none of its images is batched.
    public bool InterleaveNativeImages = true;

    // Audio & GC
    public bool AudioAndHitsoundOpt = true;
    public bool UseHitsoundPremixer = true;
    public bool PlayEveryHitsound = true;
    public bool PreloadBuiltInSounds = true;
    public bool GcAndResourceSweepOpt = true;
    public bool EnableGcLoadingSlice = true;
    public bool ExperimentalDeferGcInPlay = false;

    public bool EnableTelemetry = true;
    public bool RecordHitchTiles = true;
    public bool EnableTelemetryOverlay = false;

    // Files without it can be from when FastMovieBlur was on by default.
    public int Revision;

    internal void Upgrade()
    {
        if (Revision < 1) FastMovieBlur = false;
    }

    public override void Save(UnityModManager.ModEntry entry)
    {
        Revision = 1;
        Save(this, entry);
    }
}
