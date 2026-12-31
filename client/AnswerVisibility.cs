using System;

namespace Desk;

// Filter transient frame changes both before and after display. Pause, sign-out
// and switching away from the bound window must still take effect immediately.
internal sealed class AnswerVisibility
{
    int minimumMs = 2000;
    public int MinimumMs
    {
        get => minimumMs;
        set => minimumMs = Math.Clamp(value, 1000, 5000);
    }

    long shownAt;
    bool changedLastFrame;

    long? differentSince;
    public void BeginRequest() => differentSince = null;

    // While waiting for OCR or an answer, a tooltip or a blinking caret can
    // change several samples. Never display on the changed frame itself.
    public bool RequestObsolete(bool changed, long now)
    {
        if (!changed) { differentSince = null; return false; }
        differentSince ??= now;
        return now - differentSince.Value >= 1200;
    }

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
