using Xunit;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// <see cref="WindowPlacer.Beside"/>: the side-by-side math that keeps Results and Setup from covering each other.
/// Canvas 1920 x 1080 canvas units throughout; Gap = <see cref="WindowPlacer.Gap"/>.
/// </summary>
public class WindowPlacerTests
{
    private const float Cw = 1920f, Ch = 1080f;
    private const float G = WindowPlacer.Gap;

    [Fact]
    public void Right_fits_places_right_of_the_anchor_top_aligned()
    {
        // Anchor 100..600, window 500 wide → right slot 608..1108 fits.
        var (x, y) = WindowPlacer.Beside(100f, 200f, 500f, Cw, Ch, 500f, 400f, preferRight: true);
        Assert.Equal(600f + G, x);
        Assert.Equal(200f, y);
    }

    [Fact]
    public void Right_does_not_fit_falls_back_to_left()
    {
        // Anchor 1200..1700 → right slot 1708 + 500 > 1920; left slot 1200 - 8 - 500 = 692 fits.
        var (x, y) = WindowPlacer.Beside(1200f, 150f, 500f, Cw, Ch, 500f, 400f, preferRight: true);
        Assert.Equal(1200f - G - 500f, x);
        Assert.Equal(150f, y);
    }

    [Fact]
    public void Neither_side_fits_clamps_the_right_slot_into_the_canvas()
    {
        // Anchor 600..1400, window 700 wide: right 1408 + 700 > 1920, left 600 - 8 - 700 < 0 → right slot clamped.
        var (x, _) = WindowPlacer.Beside(600f, 100f, 800f, Cw, Ch, 700f, 400f, preferRight: true);
        Assert.Equal(Cw - 700f, x);
    }

    [Fact]
    public void Prefer_left_places_left_then_right_then_clamped_left()
    {
        // Left fits.
        Assert.Equal(1000f - G - 500f,
            WindowPlacer.Beside(1000f, 0f, 500f, Cw, Ch, 500f, 400f, preferRight: false).X);
        // Left doesn't fit (100 - 8 - 500 < 0), right does.
        Assert.Equal(600f + G,
            WindowPlacer.Beside(100f, 0f, 500f, Cw, Ch, 500f, 400f, preferRight: false).X);
        // Neither fits → left slot clamped to 0.
        Assert.Equal(0f,
            WindowPlacer.Beside(600f, 0f, 800f, Cw, Ch, 700f, 400f, preferRight: false).X);
    }

    [Fact]
    public void Y_is_clamped_into_the_canvas()
    {
        // Anchor top at 900 with a 400-tall window → pushed up to 1080 - 400.
        Assert.Equal(Ch - 400f, WindowPlacer.Beside(100f, 900f, 500f, Cw, Ch, 500f, 400f, preferRight: true).Y);
        // Anchor dragged above the canvas → pinned to 0.
        Assert.Equal(0f, WindowPlacer.Beside(100f, -50f, 500f, Cw, Ch, 500f, 400f, preferRight: true).Y);
        // Window taller than the canvas → top pinned to 0 (low bound last).
        Assert.Equal(0f, WindowPlacer.Beside(100f, 300f, 500f, Cw, Ch, 500f, 1200f, preferRight: true).Y);
    }

    [Fact]
    public void Exactly_touching_the_canvas_edge_still_fits()
    {
        // Right slot 1412 + 508 = 1920 exactly → fits on the right.
        Assert.Equal(1412f, WindowPlacer.Beside(904f, 0f, 500f, Cw, Ch, 508f, 400f, preferRight: true).X);
    }
}
