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
    // BC3 takes a quarter of the graphics memory. Lossy: off keeps the exact pixels.
    public bool CompressTextures = true;

    // Gameplay & VFX
    public bool VolumeTrackZeroAlloc = true;
    public bool HoldRendererDirtyCache = true;
    public bool DOTweenBatchAndHudHandles = true;
    public bool BeatAndFloorFastPath = true;
    public bool SkipIdleBeatListeners = true;
    public bool InputAndPlayerZeroAlloc = true;
    // Needs InputAndPlayerZeroAlloc. Off still skips Rewired while no gamepad is connected.
    public bool DisableRewired = false;

    // Rendering & Decos
    public bool AlphaMaskObbZeroAlloc = true;
    public bool DecorationRuntimeFastPath = true;
    public bool ReuseTextMeasurements = true;
    public bool FastMoveTagLookup = true;
    public bool FilterReflectionAndBlitFix = true;
    public bool CacheFilterResets = true;
    // Render counters follow EnableTelemetry. Per-camera callbacks are opt-in.
    public bool RenderTelemetry = true;
    public bool TraceCameraPasses = false;
    // Only reuse unchanged mask outputs and audited full-overwrite filter chains.
    public bool MaskCompositeCache = true;
    public bool DecorationFilterPingPong = true;
    // Eligible chunks bake opacity and tiling into the TiledSpriteWithGap mesh.
    public bool EliminateNoneBlendGrabPass = true;
    public bool FilterPropertyIds = true;
    public bool ExtraFilterLifetimeFix = true;
    // 1 = native. 0.75 and 0.5 reduce quality on camera Glow/Tilt intermediates.
    public float FilterResolutionScale = 1.0f;
    // Requires evidence of a safe late boundary and equivalent camera inputs.
    public bool SuppressDuplicateCameraPasses = false;
    // Batch/cull only when the renderer owner proves eligibility.
    public bool FloorMeshChunks = true;
    public bool DecorationMeshChunks = true;
    public bool SharedRenderMaterials = true;
    public bool RenderCulling = true;

    // Audio & GC
    public bool AudioAndHitsoundOpt = true;
    public bool UseHitsoundPremixer = true;
    public bool PreloadBuiltInSounds = true;
    public bool GcAndResourceSweepOpt = true;
    public bool EnableGcLoadingSlice = true;
    public bool ExperimentalDeferGcInPlay = false;

    public bool EnableTelemetry = true;
    public bool RecordHitchTiles = true;
    public bool EnableTelemetryOverlay = false;

    public override void Save(UnityModManager.ModEntry entry) => Save(this, entry);
}
