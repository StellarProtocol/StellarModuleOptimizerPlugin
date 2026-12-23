using Xunit;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Unit tests for <see cref="OptimizerText"/> — the pure decisions and number formatting behind the redesigned
/// windows: which reason line the recessed Optimize pill shows, the CALCULATING panel's percent / counts, the signed
/// gains (ASCII minus: the game font draws U+2212 blank), the countdown rounding, and the tag-row packing.
/// </summary>
public class OptimizerTextTests
{
    private const int Slots = 5;

    [Fact]
    public void PickBlock_none_when_everything_is_ready()
        => Assert.Equal(OptimizeBlock.None, OptimizerText.PickBlock(false, true, 2, 7, 40, Slots));

    [Fact]
    public void PickBlock_calculating_wins_over_everything()
        => Assert.Equal(OptimizeBlock.Calculating, OptimizerText.PickBlock(true, false, 0, 0, 0, Slots));

    [Fact]
    public void PickBlock_order_is_world_then_targets_then_categories_then_modules()
    {
        Assert.Equal(OptimizeBlock.NotInWorld, OptimizerText.PickBlock(false, false, 0, 0, 0, Slots));
        Assert.Equal(OptimizeBlock.NoTargets, OptimizerText.PickBlock(false, true, 0, 0, 0, Slots));
        Assert.Equal(OptimizeBlock.NoCategories, OptimizerText.PickBlock(false, true, 1, 0, 0, Slots));
        Assert.Equal(OptimizeBlock.NotEnoughModules, OptimizerText.PickBlock(false, true, 1, 1, 4, Slots));
    }

    [Fact]
    public void PickBlock_exactly_slot_count_modules_is_enough()
        => Assert.Equal(OptimizeBlock.None, OptimizerText.PickBlock(false, true, 1, 4, Slots, Slots));

    [Fact]
    public void PickBlock_ignores_unknown_mask_bits()
        => Assert.Equal(OptimizeBlock.NoCategories, OptimizerText.PickBlock(false, true, 1, 8, 40, Slots));

    [Theory]
    [InlineData(0f, false, "0%")]
    [InlineData(0.42f, false, "42%")]
    [InlineData(0.999f, false, "99%")]
    [InlineData(1f, false, "100%")]
    [InlineData(0.18f, true, "~18%")]
    [InlineData(-0.5f, false, "0%")]
    [InlineData(1.5f, true, "~100%")]
    [InlineData(float.NaN, false, "0%")]
    public void Percent_floors_clamps_and_marks_estimates(float fraction, bool estimate, string expected)
        => Assert.Equal(expected, OptimizerText.Percent(fraction, estimate));

    [Theory]
    [InlineData(0L, "0")]
    [InlineData(658008L, "658,008")]
    [InlineData(12480112L, "12,480,112")]
    public void Count_groups_thousands_invariantly(long n, string expected)
        => Assert.Equal(expected, OptimizerText.Count(n));

    [Theory]
    [InlineData(757L, "+757")]
    [InlineData(0L, "+0")]
    [InlineData(-3L, "-3")]
    [InlineData(-1234L, "-1,234")]
    public void Signed_uses_an_ascii_sign(long n, string expected)
        => Assert.Equal(expected, OptimizerText.Signed(n));

    [Theory]
    [InlineData(0.3, "0.3")]
    [InlineData(12.04, "12.0")]
    [InlineData(-1.0, "0.0")]
    public void Seconds_has_one_decimal(double s, string expected)
        => Assert.Equal(expected, OptimizerText.Seconds(s));

    [Theory]
    [InlineData(3f, 0f, 3)]
    [InlineData(3f, 0.1f, 3)]
    [InlineData(3f, 2.01f, 1)]
    [InlineData(3f, 3f, 0)]
    [InlineData(3f, 9f, 0)]
    public void CountdownSeconds_rounds_up(float window, float elapsed, int expected)
        => Assert.Equal(expected, OptimizerText.CountdownSeconds(window, elapsed));

    [Fact]
    public void EstimateTextWidth_weighs_cjk_wider_and_skips_combining_marks()
    {
        Assert.Equal(16f, OptimizerText.EstimateTextWidth("ab"));
        Assert.Equal(28f, OptimizerText.EstimateTextWidth("攻撃"));
        // Thai "กิ" = a base letter + a combining vowel mark: only the base takes width.
        Assert.Equal(8f, OptimizerText.EstimateTextWidth("กิ"));
    }

    [Fact]
    public void PackRows_fills_rows_greedily()
    {
        var start = new int[4];
        var count = new int[4];
        var rows = OptimizerText.PackRows(new[] { 100f, 100f, 100f, 100f, 100f }, 310f, 4f, 8, start, count);
        Assert.Equal(2, rows);
        Assert.Equal(new[] { 0, 3, 0, 0 }, start);
        Assert.Equal(new[] { 3, 2, 0, 0 }, count);
    }

    [Fact]
    public void PackRows_respects_max_per_row_and_oversized_items()
    {
        var start = new int[4];
        var count = new int[4];
        var rows = OptimizerText.PackRows(new[] { 10f, 10f, 10f, 900f, 10f }, 300f, 4f, 2, start, count);
        Assert.Equal(4, rows);
        Assert.Equal(new[] { 2, 1, 1, 1 }, count);   // [10 10] [10] [900 on its own] [10]
        Assert.Equal(new[] { 0, 2, 3, 4 }, start);
    }

    [Fact]
    public void PackRows_drops_items_past_the_last_row()
    {
        var start = new int[2];
        var count = new int[2];
        var rows = OptimizerText.PackRows(new[] { 200f, 200f, 200f }, 250f, 4f, 8, start, count);
        Assert.Equal(2, rows);
        Assert.Equal(new[] { 1, 1 }, count);
    }

    [Fact]
    public void PackRows_empty_input_clears_the_layout()
    {
        var start = new[] { 5, 5 };
        var count = new[] { 5, 5 };
        Assert.Equal(0, OptimizerText.PackRows(new float[0], 300f, 4f, 8, start, count));
        Assert.Equal(new[] { 0, 0 }, count);
    }
}
