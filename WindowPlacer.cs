using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.ModuleOptimizer;

// Started as a copy of StellarMultiToolPlugin WindowCenterer.cs (house OpenCentred, SDL §5), generalised from "centre
// on a point" to "place at a computed top-left". Bounded "re-place until laid out" for a hidden, auto-height window:
// Open() shows it, fronts it, then places it for a short per-tick window and stops by itself.
//
// Placement rule here = SIDE BY SIDE, not centred (user request 2026-12-23, in-game test: Results opened centred on
// Setup and covered it completely; the two windows must never sit on top of each other). Results opens to the RIGHT of
// Setup, Setup (re-opened from Results via "Adjust targets") to the LEFT of Results, top edges aligned, Gap apart; the
// other side when the preferred one does not fit the canvas, and only when neither side fits does it overlap (preferred
// side, clamped into the canvas). See Beside(). CentreOf() is kept for a future centred child.
//
// Manual placement, NOT WindowAnchor.*: the framework's anchor uses the DECLARED DefaultRect height, and these are
// auto-height (Height 0) windows. Place from the window's actual laid-out win.Rect instead, in CANVAS units
// (IFramework.CanvasWidth/Height — ScreenWidth is physical px and is off by the UI scaleFactor away from native res).
// WindowBuilder-Patterns.md §"Centering a plugin window correctly".
//
// Why a short per-tick window instead of one SetRect: right after SetVisible(true) the rect can be 0 / stale (not laid
// out yet), and the height can change a tick later (e.g. a title wrapping once a name resolves). So keep re-placing
// while the computed rect moves (own size OR the anchor), and stop once it has held for StableTicks (or the budget runs
// out). Bounded on purpose: SetRect auto-persists, so it must not run every tick for the dialog's lifetime (KB §"A
// Draggable window = Anchor + PersistIfSettled"), and after it stops the user's drag is left alone until the next Open().
internal sealed class WindowPlacer
{
    private const int Budget      = 30;   // give up after this many ticks (layout normally settles in 1–3)
    private const int StableTicks = 3;    // done once the placed rect has held this many ticks
    internal const float Gap      = 8f;   // canvas units between two side-by-side windows

    private readonly IFramework     _fw;
    private readonly IWindowControl _win;
    // Top-left in CANVAS units for a window of laid-out size (w, h) on a (cw, ch) canvas, or null when not resolvable
    // this tick (skip, keep trying). Args: (cw, ch, w, h).
    private readonly Func<float, float, float, float, (float X, float Y)?> _place;

    private int   _ticks, _held;
    private float _lastX = float.NaN, _lastY = float.NaN, _lastW, _lastH;
    private bool  _subscribed;
    private bool  _seenShown;   // IsShown has been true at least once since Begin() (i.e. the window has mounted)

    public WindowPlacer(IFramework fw, IWindowControl win, Func<float, float, float, float, (float X, float Y)?> place)
    {
        _fw = fw; _win = win; _place = place;
    }

    // Centred on `parent`'s CURRENT rect (canvas units), or null while it isn't shown / laid out so the placer keeps
    // trying. For a child dialog that opens centred on the window it was opened from.
    public static Func<float, float, float, float, (float X, float Y)?> CentreOf(IWindowControl parent) => (_, _, w, h) =>
    {
        if (!parent.IsShown) return null;
        var r = parent.Rect;
        if (r.Width <= 1f || r.Height <= 1f) return null;
        return (r.X + r.Width / 2f - w / 2f, r.Y + r.Height / 2f - h / 2f);
    };

    // Next to `anchor`'s CURRENT rect (canvas units), on the preferred side if it fits (see Beside), or null while the
    // anchor isn't shown / laid out.
    public static Func<float, float, float, float, (float X, float Y)?> BesideOf(IWindowControl anchor, bool preferRight)
        => (cw, ch, w, h) =>
        {
            if (!anchor.IsShown) return null;
            var r = anchor.Rect;
            if (r.Width <= 1f || r.Height <= 1f) return null;
            return Beside(r.X, r.Y, r.Width, cw, ch, w, h, preferRight);
        };

    // Pure side-by-side math (unit-tested). Anchor at (ax, ay) of width aw; window of size (w, h); canvas (cw, ch).
    // Right slot = anchor's right edge + Gap, left slot = anchor's left edge - Gap - w, both top-aligned with the
    // anchor. Preferred side if it fits the canvas, else the other side, else the preferred slot clamped into the
    // canvas (the only case where the windows overlap). y is always clamped so the window stays on the canvas; a window
    // larger than the canvas pins to the top-left (low bound last).
    internal static (float X, float Y) Beside(
        float ax, float ay, float aw, float cw, float ch, float w, float h, bool preferRight)
    {
        float right = ax + aw + Gap;
        float left  = ax - Gap - w;
        bool fitsRight = right + w <= cw;
        bool fitsLeft  = left >= 0f;

        float x;
        if (preferRight) x = fitsRight ? right : fitsLeft ? left : right;
        else             x = fitsLeft ? left : fitsRight ? right : left;

        x = MathF.Max(0f, MathF.Min(x, cw - w));
        float y = MathF.Max(0f, MathF.Min(ay, ch - h));
        return (x, y);
    }

    // THE way a child window is opened from its parent (house OpenCentred habit, SDL §5): show it, front it, then
    // place it. On fw >= 2.30 stacking is non-sticky, so the front is harmless rather than required; it is kept because
    // the child can open while ALREADY visible behind a newer parent (CLAUDE.md Rule 5 exception, 2026-10-29). A front
    // on a not-yet-mounted window is applied at mount (pending flag).
    public void Open()
    {
        _win.SetVisible(true);
        _win.BringToFront();
        Begin();
    }

    public void Begin()
    {
        _ticks = Budget;
        _held  = 0;
        _lastX = _lastY = float.NaN;   // force a placement even if the rect matches the previous open
        _seenShown = false;
        if (!_subscribed) { _fw.Update += OnTick; _subscribed = true; }
    }

    public void Stop()
    {
        if (_subscribed) { try { _fw.Update -= OnTick; } catch { } }
        _subscribed = false;
        _ticks = 0;
    }

    private void OnTick(float _)
    {
        if (--_ticks < 0) { Stop(); return; }

        // IsShown = "mounted AND Visible". On a window's FIRST open it is not mounted yet: SetVisible(true) only sets
        // the flag, and WindowService mounts it in the framework's Band 3 (global-rate) tick — which runs AFTER the
        // plugin Update band (Band 2) in the same beat. So the first OnTick(s) after Begin() see IsShown == false for
        // a window that IS opening. Stopping on that (the old `|| !IsShown`) killed the placer before it ever ran →
        // the window stayed at its DefaultRect / saved rect. Later opens dodged it only because a hidden window stays
        // mounted (parked), and SetRect auto-persists the placed pose. So: wait (within the budget) until it mounts,
        // and only treat "not shown" as "closed mid-settle → stop" once it has actually been seen shown.
        if (!_win.IsShown) { if (_seenShown) Stop(); return; }
        _seenShown = true;

        var r = _win.Rect;
        if (r.Width <= 1f || r.Height <= 1f) return;                     // not laid out yet
        float cw = _fw.CanvasWidth, ch = _fw.CanvasHeight;
        if (cw <= 1f || ch <= 1f) return;                                // canvas metrics not ready
        if (_place(cw, ch, r.Width, r.Height) is not { } p) return;      // anchor not resolvable yet

        // Clamp to the canvas whatever the placement returned: low bound last so a window larger than the canvas pins
        // to the top-left.
        float x = MathF.Max(0f, MathF.Min(p.X, cw - r.Width));
        float y = MathF.Max(0f, MathF.Min(p.Y, ch - r.Height));

        if (x == _lastX && y == _lastY && r.Width == _lastW && r.Height == _lastH)
        {
            if (++_held >= StableTicks) Stop();
            return;
        }
        _win.SetRect(new WindowRect(x, y, r.Width, r.Height));
        _lastX = x; _lastY = y; _lastW = r.Width; _lastH = r.Height;
        _held = 0;
    }
}
