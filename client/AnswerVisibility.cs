using System;

namespace Desk;

// Only gates automatic refresh of a displayed answer. Explicit pause, sign-out
// and switching away from the bound window must still take effect immediately.
internal sealed class AnswerVisibility
{
    const long MinimumMs = 2000;
    long shownAt;
    bool changedLastFrame;

    public void Shown(long now)
    {
        shownAt = now;
        changedLastFrame = false;
    }

    public bool Protected(long now) => now - shownAt < MinimumMs;

    public bool ShouldRefresh(bool changed, long now)
    {
        bool refresh = changed && changedLastFrame && !Protected(now);
        changedLastFrame = changed;
        return refresh;
    }

    // BGRX, not BGRA. Ignore light hover tints, but keep even a single
    // contrasting stroke (e.g. a decimal point or a changed option number).
    public static bool SameExceptTint(ReadOnlySpan<byte> original, ReadOnlySpan<byte> next)
    {
        if (original.Length != next.Length || original.Length % 4 != 0) return false;
        for (int i = 0; i < original.Length; i += 4)
            for (int channel = i; channel < i + 3; channel++)
                if (Math.Abs(original[channel] - next[channel]) > 32) return false;
        return true;
    }
}
