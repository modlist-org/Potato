namespace Potato;

public sealed partial class PatchRegistry
{
    partial void RegisterAudioAndGc()
    {
        Register(new AudioAndHitsoundOptModule());
        Register(new GcStutterManagerModule());
    }
}
