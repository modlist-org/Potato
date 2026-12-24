using UnityModManagerNet;

namespace Potato;

public sealed class PotatoContext
{
    public UnityModManager.ModEntry Entry { get; }
    public PotatoSettings Settings { get; internal set; }
    public PatchRegistry Registry { get; } = new();

    internal PotatoContext(UnityModManager.ModEntry entry, PotatoSettings settings)
    {
        Entry = entry;
        Settings = settings;
    }
}
