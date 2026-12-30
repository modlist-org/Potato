using UnityEngine;
using UnityEngine.Rendering;

namespace Potato;

// Shows the camera texture right after the main camera, without the culling and setup of a camera of its own.
// Uses the overlay camera's quad, material and matrices. Any other full-screen copy samples slightly different
// positions far from the origin, which changes pixels by 1/255.
internal static class ScreenCopy
{
    private const CameraEvent Last = CameraEvent.AfterEverything;
    private static CommandBuffer commands;
    private static Camera attached;
    private static Matrix4x4 view, projection;
    private static Color background;
    private static Renderer shown;
    private static Material material;

    internal static void Show(Camera main, Camera overlay, Renderer quad)
    {
        commands ??= new CommandBuffer { name = "Potato screen copy" };
        Matrix4x4 newView = overlay.worldToCameraMatrix, newProjection = overlay.projectionMatrix;
        var newMaterial = quad.sharedMaterial;
        if (!ReferenceEquals(shown, quad) || !ReferenceEquals(material, newMaterial) || background != overlay.backgroundColor ||
            !newView.Equals(view) || !newProjection.Equals(projection))
        {
            view = newView;
            projection = newProjection;
            shown = quad;
            material = newMaterial;
            background = overlay.backgroundColor;
            commands.Clear();
            commands.SetRenderTarget(Display.main.colorBuffer, Display.main.depthBuffer);
            commands.ClearRenderTarget(true, true, background);
            commands.SetViewProjectionMatrices(view, projection);
            commands.DrawRenderer(quad, material, 0, 0);
        }
        main.AddCommandBuffer(Last, commands);
        attached = main;
    }

    internal static void Hide()
    {
        if (attached) attached.RemoveCommandBuffer(Last, commands);
        attached = null;
    }

    internal static void Release()
    {
        Hide();
        commands?.Release();
        commands = null;
        shown = null;
        material = null;
    }
}
