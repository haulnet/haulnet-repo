using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Haulnet;

/// <summary>
/// Keeps the region page's list where the player scrolled it. The game measures a list once, when it is complete;
/// with Haulnet's tabs it is measured again whenever rows arrive, move or change tabs, while the player may already
/// be scrolling (haulnet-repo #46, #69).
/// </summary>
/// <remarks>
/// Hook (game code): <c>MenuScrollBox.RecalculateScrollHeight</c>, called by the box's own <c>Start</c>, by
/// <c>MenuPageRegions.GetRegions</c> after the last Photon row and by Haulnet. It always jumps to the top and, when the
/// game calls it, counts inactive rows too, i.e. those of the hidden tab. For the region page's box only, the
/// prefix leaves inactive rows out and the postfix puts the scroll position back. Every other scroll box of the game
/// is untouched. Without the hook the list still scrolls, but jumps to the top when it is measured.
/// </remarks>
internal static class RegionScroll
{
    private const string WhatIsOff = "the region page's list jumps to the top while its rows load";

    private static readonly MethodInfo? RecalculateHeight = AccessTools.Method(typeof(MenuScrollBox), "RecalculateScrollHeight");
    private static readonly AccessTools.FieldRef<MenuScrollBox, float>? HandleTarget =
        GameAccess.FieldRef<MenuScrollBox, float>("scrollHandleTargetPosition", WhatIsOff);
    // Where the list stands when scrolled to its end and to its top. The game's names are the other way round.
    private static readonly AccessTools.FieldRef<MenuScrollBox, float>? ListAtEnd =
        GameAccess.FieldRef<MenuScrollBox, float>("scrollerStartPosition", WhatIsOff);
    private static readonly AccessTools.FieldRef<MenuScrollBox, float>? ListAtTop =
        GameAccess.FieldRef<MenuScrollBox, float>("scrollerEndPosition", WhatIsOff);

    private static MenuScrollBox? _box;
    private static bool _hooked;
    // The box reads the list's top position in its Start; measuring or moving the list before that would spoil it.
    private static bool _started;
    private static bool _ownCall;
    private static bool _toTop;

    public static void Apply(Harmony harmony)
    {
        if (RecalculateHeight == null || HandleTarget == null || ListAtEnd == null || ListAtTop == null)
        {
            Plugin.Log.LogWarning($"MenuScrollBox.RecalculateScrollHeight or its fields not found (game update?); {WhatIsOff}.");
            return;
        }

        harmony.Patch(RecalculateHeight,
            prefix: new HarmonyMethod(typeof(RegionScroll), nameof(BeforeRecalculate)),
            postfix: new HarmonyMethod(typeof(RegionScroll), nameof(AfterRecalculate)));
        _hooked = true;
    }

    /// <summary>
    /// Takes over the page's scroll box and lets it scroll now. <c>MenuPageRegions.GetRegions</c> enables it only after
    /// the Photon rows are in; until then its Update does not run and the HAULNET list could not scroll (#46). The
    /// game's own enable later changes nothing.
    /// </summary>
    public static void Attach(MenuScrollBox? box)
    {
        _box = box;
        _started = !_hooked || (box != null && box.enabled);
        if (box != null)
        {
            // The box may switch rows on and off by visibility; the tabs decide visibility on this page.
            box.disableHiddenChildren = false;
            box.enabled = true; // Its Start runs on the next frame and measures the list.
        }
    }

    /// <summary>Measures the visible rows again after they changed.</summary>
    /// <param name="toTop">True when the player opened another list; otherwise the scroll position stays.</param>
    public static void Recalculate(bool toTop = false)
    {
        if (_box == null || RecalculateHeight == null || !_started)
        {
            return; // Not started: its Start measures the rows as they are then.
        }

        _ownCall = true;
        _toTop = toTop;
        try
        {
            RecalculateHeight.Invoke(_box, new object[] { false });
        }
        catch (Exception e)
        {
            Plugin.Log.LogDebug($"Scroll height not recalculated: {e.Message}");
        }
        finally
        {
            _ownCall = false;
            _toTop = false;
        }
    }

    private static void BeforeRecalculate(MenuScrollBox __instance, ref bool includeInactive, out Position? __state)
    {
        __state = null;
        if (_box == null || __instance != _box)
        {
            return;
        }

        if (!_ownCall)
        {
            _started = true; // The game's first call comes from the box's Start.
        }

        includeInactive = false;
        var (low, high) = HandleRange(__instance);
        var range = ListAtEnd!(__instance) - ListAtTop!(__instance);
        __state = _toTop
            ? new Position(0f, 0f)
            : new Position(
                ScrollMath.Offset(__instance.scrollHandle.localPosition.y, low, high, range),
                ScrollMath.Offset(HandleTarget!(__instance), low, high, range));
    }

    private static void AfterRecalculate(MenuScrollBox __instance, bool __result, Position? __state)
    {
        if (__state is not { } before)
        {
            return;
        }

        var list = __instance.scroller.localPosition;
        var top = ListAtTop!(__instance);
        var range = ListAtEnd!(__instance) - top;
        if (!__result || range <= 0f)
        {
            // Every row fits. For a list of three or four rows the game shows the bar all the same, and scrolling down
            // would push the list down. Without the bar the game's Update does not move the list, so bring it back up.
            __instance.scrollBar.SetActive(false);
            __instance.scroller.localPosition = new Vector3(list.x, top, list.z);
            return;
        }

        var (low, high) = HandleRange(__instance);
        var handle = __instance.scrollHandle.localPosition;
        handle.y = ScrollMath.Handle(before.Now, low, high, range);
        __instance.scrollHandle.localPosition = handle;
        HandleTarget!(__instance) = ScrollMath.Handle(before.Target, low, high, range);
        __instance.scroller.localPosition = new Vector3(list.x, top + ScrollMath.Offset(handle.y, low, high, range), list.z);
    }

    private static (float Low, float High) HandleRange(MenuScrollBox box)
    {
        var half = box.scrollHandle.sizeDelta.y / 2f;
        return (half, box.scrollBarBackground.rect.height - half);
    }

    /// <summary>Distance scrolled from the top: where the list is, and where its smooth movement is heading.</summary>
    private readonly struct Position
    {
        public Position(float now, float target)
        {
            Now = now;
            Target = target;
        }

        public float Now { get; }

        public float Target { get; }
    }
}
