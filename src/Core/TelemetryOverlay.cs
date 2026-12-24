using UnityEngine;
using UnityEngine.UI;

namespace Potato;

// A canvas is redrawn from cached geometry. IMGUI would lay out and rebuild the bar every frame.
internal static class TelemetryOverlay
{
    private static GameObject root;
    private static Text label;
    private static string shown;

    internal static void Show(string text)
    {
        if (ReferenceEquals(text, shown)) return;
        shown = text;
        if (!label) Create();
        if (label.text != text) label.text = text;
    }

    internal static void Clear()
    {
        if (shown == null) return;
        shown = null;
        if (root) Object.Destroy(root);
        root = null;
        label = null;
    }

    private static void Create()
    {
        root = new GameObject("Potato telemetry");
        Object.DontDestroyOnLoad(root);
        var canvas = root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = short.MaxValue;

        var panel = new GameObject("Panel").AddComponent<Image>();
        panel.transform.SetParent(root.transform, false);
        panel.color = new Color(0, 0, 0, .7f);
        panel.raycastTarget = false;
        var rect = panel.rectTransform;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
        rect.anchoredPosition = new Vector2(12, -12);
        rect.sizeDelta = new Vector2(680, 28);

        label = new GameObject("Text").AddComponent<Text>();
        label.transform.SetParent(rect, false);
        // Built into the player, so it is ready before the game loads its own fonts.
        label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        label.fontSize = 14;
        label.color = Color.white;
        label.alignment = TextAnchor.MiddleCenter;
        label.horizontalOverflow = HorizontalWrapMode.Overflow;
        label.raycastTarget = false;
        rect = label.rectTransform;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.sizeDelta = Vector2.zero;
    }
}
