using System;

namespace Haulnet;

/// <summary>
/// The arithmetic of the game's <c>MenuScrollBox</c>: the handle's place on the bar (low = end of the list, high =
/// top) and how far the list has moved away from its top are two views of the same scroll position.
/// </summary>
internal static class ScrollMath
{
    /// <summary>How far the list is scrolled away from its top; 0 while the box has not been measured yet.</summary>
    /// <param name="handle">Place of the handle, between <paramref name="low"/> and <paramref name="high"/>.</param>
    /// <param name="range">Distance the whole list can move.</param>
    public static float Offset(float handle, float low, float high, float range)
    {
        if (range <= 0f || high <= low)
        {
            return 0f;
        }

        return (1f - Clamp01((handle - low) / (high - low))) * range;
    }

    /// <summary>
    /// The place of the handle that shows the same rows after the list was measured again. A list that became
    /// shorter ends at its last row.
    /// </summary>
    public static float Handle(float offset, float low, float high, float range)
    {
        if (range <= 0f || high <= low)
        {
            return high;
        }

        return high - Clamp01(offset / range) * (high - low);
    }

    private static float Clamp01(float value) => Math.Max(0f, Math.Min(1f, value));
}
