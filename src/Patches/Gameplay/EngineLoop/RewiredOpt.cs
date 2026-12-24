using System;
using HarmonyLib;
using Rewired;
using Rewired.Integration.UnityUI;
using UnityEngine;
using UnityEngine.EventSystems;
using static Potato.GameplayIL;

namespace Potato;

// The game reads only joysticks through Rewired. Without one, poll just often enough to notice a new one.
// Never disable the manager itself: its OnDisable shuts ReInput down. Installed by InputAndPlayerZeroAllocModule.
internal static class RewiredOpt
{
    private const float PollInterval = 0.25f;
    private static readonly AccessTools.FieldRef<scrController> controller =
        AccessTools.StaticFieldRefAccess<scrController>(AccessTools.Field(typeof(scrController), "_instance"));
    private static readonly AccessTools.FieldRef<PauseMenu, PlayerSelect> playerSelect =
        AccessTools.FieldRefAccess<PauseMenu, PlayerSelect>("playerSelect");
    private static float nextPoll, nextLook;
    private static EventSystem events;
    private static RewiredStandaloneInputModule module;

    internal static bool Skipping { get; private set; }
    private static bool Disabled => Potato.Main.Settings.DisableRewired;

    internal static void Install(Harmony harmony)
    {
        Skipping = false;
        static HarmonyMethod Hook(string name) => new(typeof(RewiredOpt), name);
        var update = Method<InputManager_Base>("Update");
        var main = Method<RDInputType_Joystick>("Main", typeof(ButtonState));
        var action = Method<RDInputType_Joystick>("GetActionState", typeof(string), typeof(ButtonState));
        if (!RenderGuard.Exclusive(update) || !RenderGuard.Exclusive(main) || !RenderGuard.Exclusive(action)) return;
        harmony.Patch(update, prefix: Hook(nameof(Before)), postfix: Hook(nameof(After)));
        harmony.Patch(action, prefix: Hook(nameof(Action)));
    }

    private static bool Before(out bool __state)
    {
        __state = false;
        bool disabled = Disabled;
        if (!ReInput.isReady || UsedByUi() || !disabled && SelectingPlayers()) { Skipping = false; return true; }
        if (disabled) { Skip(); return false; }
        if (Skipping && Time.unscaledTime < nextPoll) return false;
        nextPoll = Time.unscaledTime + PollInterval;
        return __state = true;
    }

    // Decide after polling, so a new gamepad already works in the frame that finds it.
    private static void After(bool __state)
    {
        if (!__state) return;
        if (ReInput.isReady && !AnyJoystick()) Skip();
        else Skipping = false;
    }

    private static void Skip()
    {
        if (Skipping) return;
        Skipping = true;
        if (RDInput.joystickInputs == null) return;
        // GetStateKeys reads these lists even when Main returns 0.
        foreach (var input in RDInput.joystickInputs)
        {
            input.pressCount.keys.Clear();
            input.heldCount.keys.Clear();
            input.releaseCount.keys.Clear();
        }
    }

    private static bool UsedByUi()
    {
        // No game scene has this module, so a full lookup every frame would be waste.
        var current = EventSystem.current;
        if (!ReferenceEquals(current, events) || Time.unscaledTime >= nextLook)
        {
            nextLook = Time.unscaledTime + PollInterval;
            events = current;
            module = null;
            if (current) current.TryGetComponent(out module);
        }
        return module is not null && module && module.isActiveAndEnabled;
    }

    private static bool SelectingPlayers()
    {
        var c = controller();
        if (!c || !c.pauseMenu) return false;
        var select = playerSelect(c.pauseMenu);
        return select && select.gameObject.activeInHierarchy;
    }

    private static bool AnyJoystick()
    {
        var joysticks = ReInput.controllers.Joysticks;
        // Co-op can assign any listed device to a player.
        if (scrPlayerManager.playerCount != 1) return joysticks.Count != 0;
        for (int i = 0; i < joysticks.Count; i++)
            if (!PhantomMouse(joysticks[i])) return true;
        return false;
    }

    // Linux also exposes absolute mice, such as Sunshine's, as joysticks. Rewired has no hardware map for them.
    internal static bool PhantomMouse(Joystick joystick) => Application.platform == RuntimePlatform.LinuxPlayer &&
        joystick.hardwareTypeGuid == Guid.Empty && MouseName(joystick.hardwareName);

    internal static bool MouseName(string name) => name != null && name.IndexOf("mouse", StringComparison.OrdinalIgnoreCase) >= 0;

    // Stock reports every action as up while nothing is pressed.
    private static bool Action(RDInputType_Joystick __instance, ButtonState __1, ref bool __result)
    {
        if (!Skipping) return true;
        __result = __1 == ButtonState.IsUp && __instance.isActive;
        return false;
    }
}
