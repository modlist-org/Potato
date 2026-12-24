using Potato;

internal sealed partial class VirtualFixture
{
    internal static void Decorations43()
    {
        var store = new DecoStore(28835);
        Burst44(store);
        for (int i = 0; i < store.Count; i++) store.Index(i, i < 14269 ? "a b" : "c");
        var ids = store.Resolve("a b");
        Check(ids.Length == 14269, "tag union");
        Warm("4.3 28,835 rows / cached tag union + unbound color marks", () =>
        {
            Check(ReferenceEquals(ids, store.Resolve("a b")), "uncached union");
            for (int i = 0; i < store.Count; i++) store.Mark(i, DecoDirty.Color);
        }, 100);
    }
}
