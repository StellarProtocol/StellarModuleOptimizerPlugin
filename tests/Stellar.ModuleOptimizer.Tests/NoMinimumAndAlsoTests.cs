using System.Collections.Generic;
using Xunit;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// The pure parts of the "targets without a minimum" explanation (approved prototype modopt-targets-hint):
/// which targets the Setup hint names and whether it reads singular or plural, and which non-target attributes a
/// result card shows in its "Also" row (threshold 16 = rung 5, order rung → total → id, cap 3, targets excluded).
/// </summary>
public class NoMinimumAndAlsoTests
{
    // ---- Setup hint -----------------------------------------------------------

    [Fact]
    public void Targets_without_minimum_are_the_absent_or_zero_floors_in_target_order()
    {
        var targets = new List<int> { 2404, 1114, 1409, 1410 };
        var mins = new Dictionary<int, int> { [1114] = 20, [1409] = 0, [1410] = -3 };
        var into = new List<int> { 999 };   // stale content is cleared

        var n = OptimizerText.CollectTargetsWithoutMinimum(targets, mins, into);

        Assert.Equal(3, n);
        Assert.Equal(new[] { 2404, 1409, 1410 }, into);
    }

    [Fact]
    public void Every_target_with_a_minimum_gives_no_hint()
    {
        var targets = new List<int> { 2404, 1114 };
        var mins = new Dictionary<int, int> { [2404] = 16, [1114] = 20 };
        var into = new List<int>();

        Assert.Equal(0, OptimizerText.CollectTargetsWithoutMinimum(targets, mins, into));
        Assert.Empty(into);
        Assert.Null(OptimizerText.NoMinimumHintKey(0));
    }

    [Fact]
    public void A_floor_for_a_non_target_does_not_count()
    {
        var into = new List<int>();
        var n = OptimizerText.CollectTargetsWithoutMinimum(new List<int> { 2404 },
            new Dictionary<int, int> { [1114] = 20 }, into);
        Assert.Equal(1, n);
        Assert.Equal(new[] { 2404 }, into);
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, null)]
    [InlineData(1, "mo.targets.noMinimum.one")]
    [InlineData(2, "mo.targets.noMinimum.many")]
    [InlineData(7, "mo.targets.noMinimum.many")]
    public void Hint_key_is_singular_for_one_and_plural_for_more(int count, string? key)
        => Assert.Equal(key, OptimizerText.NoMinimumHintKey(count));

    [Fact]
    public void HasNoMinimum_matches_the_floor_semantics()
    {
        var mins = new Dictionary<int, int> { [1] = 5, [2] = 0 };
        Assert.False(OptimizerText.HasNoMinimum(mins, 1));
        Assert.True(OptimizerText.HasNoMinimum(mins, 2));
        Assert.True(OptimizerText.HasNoMinimum(mins, 3));
    }

    // ---- "Also" chips ---------------------------------------------------------

    private static (int Count, int[] Ids, int[] Totals) Pick(Dictionary<int, int> totals, params int[] targets)
    {
        var ids = new int[3];
        var values = new int[3];
        var n = OptimizerText.PickAlsoAttrs(totals, targets, ids, values);
        return (n, ids[..n], values[..n]);
    }

    [Fact]
    public void Threshold_is_rung_5()
    {
        Assert.Equal(16, OptimizerText.AlsoMinTotal);
        var r = Pick(new Dictionary<int, int> { [1409] = 15, [1410] = 16, [1408] = 1 });
        Assert.Equal(1, r.Count);
        Assert.Equal(new[] { 1410 }, r.Ids);
        Assert.Equal(new[] { 16 }, r.Totals);
    }

    [Fact]
    public void Targets_are_excluded_even_when_strong()
    {
        var r = Pick(new Dictionary<int, int> { [2404] = 24, [1114] = 22, [1409] = 20 }, 2404, 1114);
        Assert.Equal(new[] { 1409 }, r.Ids);
    }

    [Fact]
    public void Order_is_rung_then_total_then_id()
    {
        // Rung 6 (≥20) beats rung 5 (16–19) even with a lower id; within a rung the higher total first, ties by id.
        var r = Pick(new Dictionary<int, int> { [1110] = 19, [1410] = 20, [2104] = 16, [1408] = 16 });
        Assert.Equal(3, r.Count);
        Assert.Equal(new[] { 1410, 1110, 1408 }, r.Ids);
        Assert.Equal(new[] { 20, 19, 16 }, r.Totals);
    }

    [Fact]
    public void Higher_total_within_rung_6_comes_first()
    {
        var r = Pick(new Dictionary<int, int> { [1409] = 20, [1410] = 26, [1408] = 22 });
        Assert.Equal(new[] { 1410, 1408, 1409 }, r.Ids);
    }

    [Fact]
    public void Capped_at_three_keeping_the_best()
    {
        var totals = new Dictionary<int, int>
        {
            [1110] = 16, [1111] = 17, [1112] = 18, [1113] = 20, [1205] = 21, [1206] = 16,
        };
        var r = Pick(totals);
        Assert.Equal(3, r.Count);
        Assert.Equal(new[] { 1205, 1113, 1112 }, r.Ids);
    }

    [Fact]
    public void No_strong_non_target_gives_no_chips()
    {
        var r = Pick(new Dictionary<int, int> { [2404] = 24, [1409] = 12 }, 2404);
        Assert.Equal(0, r.Count);
    }
}
