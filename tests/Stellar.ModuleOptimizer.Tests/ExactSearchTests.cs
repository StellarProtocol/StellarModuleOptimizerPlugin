using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;
using Xunit.Abstractions;
using static Stellar.ModuleOptimizer.Tests.PrefilterMultiAttrTests;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Exact mode of <see cref="ModuleOptimizerEngine.Run"/>: a floor-pruned
/// depth-first search over EVERY category-filtered module (no candidate pool),
/// keeping the top-N by combat power. Checked against a brute-force reference,
/// against a case the old Normal pool provably missed, and for its timing on a
/// realistic-size inventory.
/// </summary>
public class ExactSearchTests
{
    private const int AllCategories = 7;
    private readonly ITestOutputHelper _out;

    public ExactSearchTests(ITestOutputHelper output) => _out = output;

    internal static OptimizeRequest Req(
        IReadOnlyList<ModuleInfo> modules, IReadOnlyList<int> targets, Dictionary<int, int> floors,
        int topN, OptimizeMode mode, double limitSeconds = 30, IReadOnlyCollection<long>? seeds = null)
        => new(modules, targets, AllCategories, topN, floors, seeds ?? Array.Empty<long>(), mode, limitSeconds);

    [Fact]
    public void Exact_finds_the_hidden_multi_attr_set_from_the_realistic_repro()
    {
        var hidden = HiddenSet();
        var all = hidden.Concat(Decoys())
            .Concat(Enumerable.Range(0, 100).Select(i => TestModules.Mod(parts: new[] { (StrengthBoost, 1 + i % 10), (Armor, 1 + i % 7) })))
            .ToArray();
        var progress = new OptimizeProgress();

        var result = ModuleOptimizerEngine.Run(
            Req(all, Targets, UserFloors(), 100, OptimizeMode.Exact), progress, CancellationToken.None);

        Assert.Equal(OptimizeOutcome.Completed, result.Outcome);
        Assert.Equal(OptimizeMode.Exact, result.ModeUsed);
        Assert.NotEmpty(result.Combos);
        Assert.Equal(
            hidden.Select(m => m.Uuid).OrderBy(u => u),
            result.Combos[0].Modules.Select(m => m.Uuid).OrderBy(u => u));
        Assert.True(progress.IsExact);
        Assert.Equal(-1, progress.Total);
        Assert.Equal(1f, progress.Fraction01);
        Assert.Equal(result.Combos.Count, progress.Matches);
        Assert.Equal(result.Checked, progress.Checked);
    }

    // The case the OLD Normal pool (40 = 20 floor reservations + 20 by
    // combined target sum) provably missed: 12 single-attr decoys per floored
    // attr (value 5) out-ranked the hidden modules (4/4) in both floor
    // rankings, and 25 crowders (unfloored target, value 100) out-ranked them
    // in the combined fill, so the hidden set never entered the pool and
    // Normal returned nothing. No decoy set can qualify: a decoys need a+b=5
    // with 5a>=20 AND 5b>=20. Exact searches everything and finds the one
    // qualifying set — and now so does Normal, whose swaps reach the whole
    // inventory (this test used to assert Normal came back empty).
    [Fact]
    public void Exact_and_normal_find_a_set_the_old_40_pool_missed()
    {
        const int attrA = LifeWave, attrB = CritFocus, crowdAttr = IntellectBoost;
        var hidden = Enumerable.Range(0, 5)
            .Select(_ => TestModules.Mod(parts: new[] { (attrA, 4), (attrB, 4) })).ToArray();
        var aDecoys = Enumerable.Range(0, 12).Select(_ => TestModules.Mod(parts: (attrA, 5)));
        var bDecoys = Enumerable.Range(0, 12).Select(_ => TestModules.Mod(parts: (attrB, 5)));
        var crowders = Enumerable.Range(0, 25).Select(_ => TestModules.Mod(parts: (crowdAttr, 100)));
        var all = hidden.Concat(aDecoys).Concat(bDecoys).Concat(crowders).ToArray();
        var targets = new[] { attrA, attrB, crowdAttr };
        var floors = new Dictionary<int, int> { [attrA] = 20, [attrB] = 20 };

        foreach (var mode in new[] { OptimizeMode.Exact, OptimizeMode.Normal })
        {
            var result = ModuleOptimizerEngine.Run(
                Req(all, targets, floors, 100, mode), new OptimizeProgress(), CancellationToken.None);
            Assert.Equal(OptimizeOutcome.Completed, result.Outcome);
            Assert.Equal(mode, result.ModeUsed);
            var only = Assert.Single(result.Combos);
            Assert.Equal(hidden.Select(m => m.Uuid).OrderBy(u => u), only.Modules.Select(m => m.Uuid).OrderBy(u => u));
            Assert.Equal(20, only.ProjectedAttrTotals[attrA]);
            Assert.Equal(20, only.ProjectedAttrTotals[attrB]);
            Assert.Equal(0, only.ProjectedAttrTotals[crowdAttr]);
        }
    }

    // Reference: every 5-combo of the inventory, in lexicographic order over
    // the modules sorted the way Exact sorts them (combined target-attr sum
    // desc, Uuid desc) — that IS Exact's depth-first visiting order, so a
    // stable score-desc sort reproduces its tie order too.
    [Theory]
    [InlineData(11, 3)]
    [InlineData(11, 10)]
    [InlineData(11, 1000)]
    [InlineData(77, 7)]
    [InlineData(2026, 25)]
    public void Exact_top_n_equals_brute_force_reference(int seed, int topN)
    {
        var rnd = new Random(seed);
        var attrs = new[] { LifeWave, CritFocus, AttackSpd, StrengthBoost, Armor };
        var mods = Enumerable.Range(0, 14).Select(_ =>
        {
            var parts = attrs.OrderBy(_ => rnd.Next()).Take(rnd.Next(1, 4))
                .Select(a => (a, rnd.Next(1, 11))).ToArray();
            return TestModules.Mod(parts: parts);
        }).ToArray();
        var targets = new[] { LifeWave, CritFocus, AttackSpd };
        var floors = new Dictionary<int, int> { [LifeWave] = 8, [CritFocus] = 8 };

        var expected = BruteForce(mods, targets, floors, topN);
        Assert.True(expected.Count >= 3, $"fixture too strict: {expected.Count} matches");

        var result = ModuleOptimizerEngine.Run(
            Req(mods, targets, floors, topN, OptimizeMode.Exact), new OptimizeProgress(), CancellationToken.None);

        Assert.Equal(OptimizeOutcome.Completed, result.Outcome);
        Assert.Equal(expected.Count, result.Combos.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Uuids, result.Combos[i].Modules.Select(m => m.Uuid));
            Assert.Equal(expected[i].Score, result.Combos[i].Score);
            Assert.Equal(expected[i].Totals, result.Combos[i].ProjectedAttrTotals.OrderBy(kv => kv.Key));
        }
    }

    private static List<(long[] Uuids, int Score, KeyValuePair<int, int>[] Totals)> BruteForce(
        ModuleInfo[] mods, int[] targets, Dictionary<int, int> floors, int topN)
    {
        var targetSet = new HashSet<int>(targets);
        var sorted = mods
            .OrderByDescending(m => m.Parts.Where(p => targetSet.Contains(p.AttrId)).Sum(p => p.Value))
            .ThenByDescending(m => m.Uuid)
            .ToArray();
        var found = new List<(long[], int, KeyValuePair<int, int>[])>();
        var n = sorted.Length;
        for (var a = 0; a < n; a++)
        for (var b = a + 1; b < n; b++)
        for (var c = b + 1; c < n; c++)
        for (var d = c + 1; d < n; d++)
        for (var e = d + 1; e < n; e++)
        {
            var pick = new[] { sorted[a], sorted[b], sorted[c], sorted[d], sorted[e] };
            var totals = targetSet.ToDictionary(
                t => t, t => pick.SelectMany(m => m.Parts).Where(p => p.AttrId == t).Sum(p => p.Value));
            if (!ModuleOptimizerEngine.MeetsMinSums(totals, floors)) continue;
            found.Add((pick.Select(m => m.Uuid).ToArray(), CombatPower.ScoreCombo(pick),
                totals.OrderBy(kv => kv.Key).ToArray()));
        }
        return found.OrderByDescending(x => x.Item2).Take(topN).ToList();
    }

    // Rough timing on a realistic inventory size, printed (not asserted) so the
    // speed of exact search can be compared across changes. Run with
    // `--logger "console;verbosity=detailed"` to see the output.
    [Theory]
    // Strict floors finish; loose ones prune too little and hit the limit (kept
    // short here so the suite stays fast — the shipped default is 30 s).
    [InlineData(20, 20, 16, 16, 30)]
    [InlineData(12, 12, 10, 10, 3)]
    public void Exact_timing_on_a_1600_module_inventory(int lw, int cf, int ib, int aspd, double limit)
    {
        var rnd = new Random(42);
        var attrPool = CombatPower.BasicAttrIds.Concat(CombatPower.SpecialAttrIds).OrderBy(a => a).ToArray();
        var cats = new[] { ModuleCategory.Attack, ModuleCategory.Defend, ModuleCategory.Assistant };
        var mods = Enumerable.Range(0, 1600).Select(_ =>
        {
            var parts = attrPool.OrderBy(_ => rnd.Next()).Take(rnd.Next(1, 4))
                .Select(a => (a, rnd.Next(1, 11))).ToArray();
            return TestModules.Mod(cats[rnd.Next(cats.Length)], parts);
        }).ToArray();
        var floors = new Dictionary<int, int>
        {
            [LifeWave] = lw, [CritFocus] = cf, [IntellectBoost] = ib, [AttackSpd] = aspd,
        };
        var progress = new OptimizeProgress();

        var sw = Stopwatch.StartNew();
        var result = ModuleOptimizerEngine.Run(
            Req(mods, Targets, floors, 100, OptimizeMode.Exact, limitSeconds: limit), progress, CancellationToken.None);
        sw.Stop();

        _out.WriteLine(
            $"[Timing] floors {lw}/{cf}/{ib}/{aspd}: outcome={result.Outcome} mode={result.ModeUsed} " +
            $"combos={result.Combos.Count} checked={result.Checked:N0} matches={progress.Matches:N0} " +
            $"elapsed={result.ElapsedSeconds:F2}s (wall {sw.Elapsed.TotalSeconds:F2}s) top={result.Combos.FirstOrDefault()?.Score}");
        Assert.NotEqual(OptimizeOutcome.Cancelled, result.Outcome);
    }
}
