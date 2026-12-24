using HarmonyLib;

namespace Potato;

public interface IPotatoModule
{
    string Id { get; }
    string DisplayName { get; }
    string Category { get; }
    bool IsEnabled(PotatoSettings settings);
    void Apply(Harmony harmony, PotatoContext ctx);
    void OnResetCaches();
}
