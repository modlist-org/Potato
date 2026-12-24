namespace Potato;

public sealed partial class PatchRegistry
{
    partial void RegisterRenderingBatchAndCull()
    {
        Register(new StaticRenderBatchModule());
        Register(new RenderCullingModule());
    }
}
