using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;
using static Stellar.ModuleOptimizer.Tests.PrefilterMultiAttrTests;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Plumbing of the Normal search (<see cref="NormalSearch"/>) and the pieces it leans on: the read-only "what if
/// added" evaluator queries, the de-duplicating collector, determinism and cancellation mid-run.
/// Whether it finds the BEST set is <see cref="NormalVsBruteForceTests"/>.
/// </summary>
public class NormalSearchTests
{
    private const int AllCategories = 7;

    private static OptimizeRequest Req(IReadOnlyList<ModuleInfo> mods, IReadOnlyList<int> targets,
        Dictionary<int, int> floors, int topN = 10)
        => new(mods, targets, AllCategories, topN, floors, Array.Empty<long>(), OptimizeMode.Normal, 0);

    // ScoreWith / MeetsFloorsWith / DeficitWith read "current picks + module"
    // without writing; they must equal Add + Score/MeetsFloors + Remove, and
    // a long random walk of swaps (what local search does) must keep the
    // running sums exact. Includes modules carrying the same attr twice (the
    // evaluator merges those parts) and a floor on a non-target attr.
    [Fact]
    public void Read_only_queries_match_add_score_remove_over_a_random_swap_walk()
    {
        var rnd = new Random(11);
        var mods = SyntheticInventory.Generate(rnd, 60);
        mods.Add(TestModules.Mod(parts: new[] { (LifeWave, 9), (LifeWave, 8), (CritFocus, 3) }));
        mods.Add(TestModules.Mod(parts: new[] { (AttackSpd, 10), (AttackSpd, 10) }));
        var targets = new[] { LifeWave, CritFocus, AttackSpd };
        var floors = new Dictionary<int, int> { [LifeWave] = 9, [CritFocus] = 5, [StrengthBoost] = 0 };
        var eval = new ComboEvaluator(mods, targets, floors);
        var offTarget = new ComboEvaluator(mods, targets, new Dictionary<int, int> { [Armor] = 1 });

        var cur = Enumerable.Range(0, 5).ToArray();
        foreach (var i in cur) eval.Add(i);
        for (var step = 0; step < 3000; step++)
        {
            var p = rnd.Next(5);
            var j = rnd.Next(mods.Count);
            if (cur.Contains(j)) continue;
            eval.Remove(cur[p]);
            var with = (Score: eval.ScoreWith(j), Floors: eval.MeetsFloorsWith(j), Deficit: eval.DeficitWith(j));
            eval.Add(j);
            cur[p] = j;

            var picked = cur.Select(i => mods[i]).ToArray();
            var totals = targets.ToDictionary(t => t, t => picked.SelectMany(m => m.Parts).Where(x => x.AttrId == t).Sum(x => x.Value));
            Assert.Equal(CombatPower.ScoreCombo(picked), eval.Score());
            Assert.Equal(eval.Score(), with.Score);
            Assert.Equal(ModuleOptimizerEngine.MeetsMinSums(totals, floors), eval.MeetsFloors());
            Assert.Equal(eval.MeetsFloors(), with.Floors);
            Assert.Equal(eval.DeficitWith(-1), with.Deficit);
            Assert.Equal(with.Floors, with.Deficit == 0);
        }

        for (var i = 0; i < 4; i++) offTarget.Add(i);
        Assert.False(offTarget.MeetsFloorsWith(4));
        Assert.Equal(1, offTarget.DeficitWith(4));
    }

    // Unique mode drops a set offered again in another order; the plain mode
    // (brute-force enumeration never repeats) keeps both.
    [Fact]
    public void Unique_collector_keeps_each_set_once()
    {
        var mods = Enumerable.Range(0, 8).Select(i => TestModules.Mod(parts: (StrengthBoost, i + 1))).ToArray();
        var eval = new ComboEvaluator(mods, new[] { StrengthBoost }, null);
        var unique = new TopComboCollector(10, 5, 1, unique: true);
        var plain = new TopComboCollector(10, 5, 1);
        foreach (var picks in new[] { new[] { 0, 1, 2, 3, 4 }, new[] { 4, 3, 2, 1, 0 }, new[] { 2, 0, 4, 1, 3 }, new[] { 0, 1, 2, 3, 5 } })
        {
            foreach (var i in picks) eval.Add(i);
            unique.Offer(eval.Score(), picks, eval);
            plain.Offer(eval.Score(), picks, eval);
            foreach (var i in picks) eval.Remove(i);
        }
        Assert.Equal(2, unique.Count);
        Assert.Equal(4, plain.Count);
        var kept = unique.ToCombos(mods, eval.TargetIds);
        Assert.Equal(new[] { 16, 15 }, kept.Select(c => c.ProjectedAttrTotals[StrengthBoost]));
    }

    // Same request twice (and floors inserted in the opposite order) → the
    // same list, set for set, in the same order.
    [Fact]
    public void Normal_is_deterministic()
    {
        var mods = SyntheticInventory.Generate(new Random(5), 300);
        var targets = new[] { LifeWave, CritFocus, AttackSpd };
        var up = new Dictionary<int, int> { [LifeWave] = 10, [CritFocus] = 8 };
        var down = new Dictionary<int, int> { [CritFocus] = 8, [LifeWave] = 10 };

        var a = ModuleOptimizerEngine.Run(Req(mods, targets, up), new OptimizeProgress(), CancellationToken.None);
        var b = ModuleOptimizerEngine.Run(Req(mods, targets, down), new OptimizeProgress(), CancellationToken.None);

        Assert.NotEmpty(a.Combos);
        Assert.Equal(a.Checked, b.Checked);
        Assert.Equal(Keys(a.Combos), Keys(b.Combos));
        Assert.Equal(a.Combos.Count, Keys(a.Combos).Distinct().Count());
    }

    // Cancel while the swaps run on a real-size inventory: the run ends
    // Cancelled, with no combos and the sets already scored, well before it
    // would have finished. The cancel comes from the search's own progress
    // publish once it is past the pool phase (0-0.5), so the point it lands at
    // is fixed: a test-thread poll raced the run, and on a slow or busy CI
    // runner the search finished before the poll saw 0.55 (Completed).
    [Fact]
    public void Cancel_mid_normal_search_returns_cancelled_promptly()
    {
        var mods = SyntheticInventory.Generate(new Random(9), 1900);
        using var cts = new CancellationTokenSource();
        long seen = 0, cancelledAt = 0;
        var cancelledFraction = 0f;
        var progress = new OptimizeProgress
        {
            ReportObserver = (checkedCount, fraction) =>
            {
                if (cts.IsCancellationRequested || fraction < 0.55f) return;
                seen = checkedCount;
                cancelledFraction = fraction;
                cancelledAt = Stopwatch.GetTimestamp();
                cts.Cancel();
            },
        };

        var result = ModuleOptimizerEngine.Run(
            Req(mods, new[] { LifeWave }, new Dictionary<int, int>()), progress, cts.Token);
        // Taken on the search thread, so only the engine's own cancel latency is measured, not test scheduling.
        var returnedAt = Stopwatch.GetTimestamp();

        Assert.True(cancelledAt != 0, "the search never published progress past 0.55");
        Assert.True(cancelledFraction < 1f, $"the first publish past 0.55 was the final one ({cancelledFraction})");
        Assert.Equal(OptimizeOutcome.Cancelled, result.Outcome);
        Assert.Empty(result.Combos);
        Assert.True(result.Checked >= seen && seen > 0, $"checked={result.Checked}, progress showed {seen}");
        var lagMs = (returnedAt - cancelledAt) * 1000d / Stopwatch.Frequency;
        Assert.True(lagMs < 500, $"cancel took {lagMs:F0} ms to land");
    }

    private static List<string> Keys(List<ModuleCombo> combos)
        => combos.Select(c => $"{c.Score}:{string.Join(",", c.Modules.Select(m => m.Uuid).OrderBy(u => u))}").ToList();
}
