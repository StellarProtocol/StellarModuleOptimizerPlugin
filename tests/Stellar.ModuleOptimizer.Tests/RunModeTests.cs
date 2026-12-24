using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;
using static Stellar.ModuleOptimizer.Tests.ExactSearchTests;
using static Stellar.ModuleOptimizer.Tests.PrefilterMultiAttrTests;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// <see cref="ModuleOptimizerEngine.Run"/> plumbing shared by both modes:
/// fallbacks, cancellation, progress publishing, and the array-based
/// <see cref="ComboEvaluator"/> staying identical to <see cref="CombatPower"/>.
/// </summary>
public class RunModeTests
{
    private static ModuleInfo[] Repro()
        => HiddenSet().Concat(Decoys())
            .Concat(Enumerable.Range(0, 100).Select(i => TestModules.Mod(parts: new[] { (StrengthBoost, 1 + i % 10), (Armor, 1 + i % 7) })))
            .ToArray();

    private static void AssertSameCombos(List<ModuleCombo> expected, List<ModuleCombo> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Modules.Select(m => m.Uuid), actual[i].Modules.Select(m => m.Uuid));
            Assert.Equal(expected[i].Score, actual[i].Score);
            Assert.Equal(expected[i].ProjectedAttrTotals, actual[i].ProjectedAttrTotals);
        }
    }

    [Fact]
    public void Exact_without_floors_falls_back_to_normal()
    {
        var mods = Repro();
        var normal = ModuleOptimizerEngine.Run(
            Req(mods, Targets, new Dictionary<int, int>(), 50, OptimizeMode.Normal), new OptimizeProgress(), CancellationToken.None);
        Assert.NotEmpty(normal.Combos);

        foreach (var floors in new[] { new Dictionary<int, int>(), new Dictionary<int, int> { [LifeWave] = 0 } })
        {
            var progress = new OptimizeProgress();
            var exact = ModuleOptimizerEngine.Run(
                Req(mods, Targets, floors, 50, OptimizeMode.Exact), progress, CancellationToken.None);

            Assert.Equal(OptimizeOutcome.ExactNoFloorsFellBack, exact.Outcome);
            Assert.Equal(OptimizeMode.Normal, exact.ModeUsed);
            Assert.False(progress.IsExact);
            AssertSameCombos(normal.Combos, exact.Combos);
        }
    }

    [Fact]
    public void Exact_past_its_time_limit_falls_back_to_normal()
    {
        var mods = Repro();
        var normal = ModuleOptimizerEngine.Run(
            Req(mods, Targets, UserFloors(), 50, OptimizeMode.Normal), new OptimizeProgress(), CancellationToken.None);
        Assert.NotEmpty(normal.Combos);

        var progress = new OptimizeProgress();
        var exact = ModuleOptimizerEngine.Run(
            Req(mods, Targets, UserFloors(), 50, OptimizeMode.Exact, limitSeconds: 0), progress, CancellationToken.None);

        Assert.Equal(OptimizeOutcome.ExactLimitFellBack, exact.Outcome);
        Assert.Equal(OptimizeMode.Normal, exact.ModeUsed);
        Assert.False(progress.IsExact);
        // The Normal phase's own counters (Begin resets them when it takes over): it ran to the end.
        Assert.Equal(exact.Checked, progress.Checked);
        Assert.True(progress.Total >= progress.Checked);
        Assert.Equal(1f, progress.Fraction01);
        AssertSameCombos(normal.Combos, exact.Combos);
    }

    [Theory]
    // int, not OptimizeMode: a public test method cannot take an internal enum.
    [InlineData(0)]
    [InlineData(1)]
    public void Cancelled_token_returns_cancelled_with_no_combos(int modeValue)
    {
        var mode = (OptimizeMode)modeValue;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = ModuleOptimizerEngine.Run(
            Req(Repro(), Targets, UserFloors(), 50, mode), new OptimizeProgress(), cts.Token);

        Assert.Equal(OptimizeOutcome.Cancelled, result.Outcome);
        Assert.Empty(result.Combos);
    }

    [Fact]
    public void Cancel_mid_exact_search_reports_the_leaves_already_checked()
    {
        // Regression: a cancelled exact search logged checked=0 although the progress UI had shown ~590M checked.
        // Every module carries LifeWave, so a LifeWave >= 1 floor never prunes: C(200, 5) ~ 2.5e9 leaves, far more
        // than the search can finish before the cancel below lands. The cancel comes from the search's first
        // publish with leaves counted (not a test-thread poll, which a starved CI runner could lose to the 30 s
        // limit — a Normal fallback — or to its own 10 s wait with nothing seen).
        var mods = Enumerable.Range(0, 200).Select(i => TestModules.Mod(parts: (LifeWave, 1 + i % 10))).ToArray();
        using var cts = new CancellationTokenSource();
        long seen = 0;
        var progress = new OptimizeProgress
        {
            ReportObserver = (checkedCount, _) =>
            {
                if (cts.IsCancellationRequested || checkedCount == 0) return;
                seen = checkedCount;
                cts.Cancel();
            },
        };

        var result = ModuleOptimizerEngine.Run(
            Req(mods, Targets, new Dictionary<int, int> { [LifeWave] = 1 }, 10, OptimizeMode.Exact), progress, cts.Token);

        Assert.Equal(OptimizeOutcome.Cancelled, result.Outcome);
        Assert.Equal(OptimizeMode.Exact, result.ModeUsed);
        Assert.True(seen > 0, "the search never published progress");
        Assert.True(result.Checked >= seen, $"checked={result.Checked} < progress {seen}");
    }

    // Normal publishes one running count across its phases (pool sets, then
    // every set the swaps score) and ends at fraction 1 with that count. The
    // total is an estimate up front and is raised if the count passes it, so
    // it never reads below the count. With no floors every scored set matches.
    [Fact]
    public void Normal_progress_ends_at_one_with_every_scored_set_counted()
    {
        var mods = Enumerable.Range(0, 60).Select(i => TestModules.Mod(parts: (StrengthBoost, i + 1))).ToArray();
        var progress = new OptimizeProgress();

        var result = ModuleOptimizerEngine.Run(
            Req(mods, new List<int>(), new Dictionary<int, int>(), 5, OptimizeMode.Normal), progress, CancellationToken.None);

        var poolSets = TestModules.Choose(NormalTuning.Default.PoolSize, ModuleOptimizerEngine.SlotCount);
        Assert.Equal(OptimizeOutcome.Completed, result.Outcome);
        Assert.Equal(OptimizeMode.Normal, result.ModeUsed);
        Assert.Equal(poolSets, result.Normal!.PoolLeaves);
        Assert.True(result.Checked > poolSets, $"checked {result.Checked} <= pool sets {poolSets}: no local search ran");
        Assert.Equal(result.Checked, progress.Checked);
        Assert.True(progress.Total >= progress.Checked);
        Assert.Equal((int)result.Checked, progress.Matches);
        Assert.Equal(1f, progress.Fraction01);
        Assert.False(progress.IsExact);
        Assert.Equal(5, result.Combos.Count);
    }

    [Fact]
    public void Optimize_wrapper_matches_run_in_normal_mode()
    {
        var mods = Repro();
        var seeds = new[] { mods[7].Uuid, mods[30].Uuid };
        var viaRun = ModuleOptimizerEngine.Run(
            Req(mods, Targets, UserFloors(), 40, OptimizeMode.Normal, seeds: seeds), new OptimizeProgress(), CancellationToken.None);
        var viaOptimize = ModuleOptimizerEngine.Optimize(
            TestModules.Snap(mods), Targets, 7, 40, UserFloors(), seeds);
        AssertSameCombos(viaRun.Combos, viaOptimize);
    }

    // The search scores leaves with slot arrays instead of a Dictionary; it
    // must agree with CombatPower.Score and MeetsMinSums exactly — including
    // special attrs, the 9-17 / 107-112 total-map gaps and totals above 120.
    [Fact]
    public void ComboEvaluator_matches_combat_power_and_floor_gate()
    {
        var rnd = new Random(5);
        var attrPool = CombatPower.BasicAttrIds.Concat(CombatPower.SpecialAttrIds).OrderBy(a => a).ToArray();
        var mods = Enumerable.Range(0, 30).Select(_ =>
        {
            var parts = attrPool.OrderBy(_ => rnd.Next()).Take(rnd.Next(1, 4))
                .Select(a => (a, rnd.Next(1, 3) == 1 ? rnd.Next(1, 4) : rnd.Next(1, 30))).ToArray();
            return TestModules.Mod(parts: parts);
        }).ToArray();
        var targets = new[] { LifeWave, CritFocus, IntellectBoost, AttackSpd };
        var floors = new Dictionary<int, int> { [LifeWave] = 6, [CritFocus] = 4, [AttackSpd] = 0 };
        var eval = new ComboEvaluator(mods, targets, floors);
        var sawPass = false;
        var sawFail = false;

        for (var trial = 0; trial < 2000; trial++)
        {
            var pick = Enumerable.Range(0, mods.Length).OrderBy(_ => rnd.Next()).Take(5).ToArray();
            foreach (var i in pick) eval.Add(i);
            var modules = pick.Select(i => mods[i]).ToArray();
            var totals = targets.ToDictionary(
                t => t, t => modules.SelectMany(m => m.Parts).Where(p => p.AttrId == t).Sum(p => p.Value));
            var expectedPass = ModuleOptimizerEngine.MeetsMinSums(totals, floors);

            Assert.Equal(CombatPower.ScoreCombo(modules), eval.Score());
            Assert.Equal(expectedPass, eval.MeetsFloors());
            sawPass |= expectedPass;
            sawFail |= !expectedPass;
            foreach (var i in pick) eval.Remove(i);
        }
        Assert.True(sawPass && sawFail);

        // A floor on an attr that is not a target counts as 0 (MeetsMinSums
        // semantics), so nothing can pass.
        var offTarget = new ComboEvaluator(mods, targets, new Dictionary<int, int> { [StrengthBoost] = 1 });
        for (var i = 0; i < 5; i++) offTarget.Add(i);
        Assert.False(offTarget.MeetsFloors());
    }
}
