using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Regression coverage for the multi-attr prefilter fix. Real modules carry 2-3
/// attrs, and a demanding set of floors (Life Wave 20 / Crit Focus 20 /
/// Intellect Boost 16 / Attack SPD 16 = 72 points from 5 modules) can only be
/// met by modules carrying SEVERAL target attrs at moderate values. Those are
/// never top-10 in any single attr out of a large inventory, so a prefilter
/// that spends the whole pool on per-attr reservations (4 floors x 10 = 40)
/// never lets them in and reports "no combination" for a set the player is
/// literally wearing. See ModuleOptimizerEngine.Prefilter.
/// </summary>
public class PrefilterMultiAttrTests
{
    private const int AllCategories = 7;

    // Real module-attr ids (Plugin.AttrNames.cs).
    internal const int LifeWave = 2404;
    internal const int CritFocus = 1409;
    internal const int IntellectBoost = 1112;
    internal const int AttackSpd = 1408;
    internal const int StrengthBoost = 1110; // non-target junk
    internal const int EliteStrike = 1114;   // non-target junk
    internal const int Armor = 1308;         // non-target junk

    internal static readonly int[] Targets = { LifeWave, CritFocus, IntellectBoost, AttackSpd };

    internal static Dictionary<int, int> UserFloors() => new()
    {
        [LifeWave] = 20, [CritFocus] = 20, [IntellectBoost] = 16, [AttackSpd] = 16,
    };

    // 15 decoys per target attr: the max part value (10) in ONE target attr
    // plus non-target junk. They own the top of every single-attr ranking, but
    // 5 of them reach at most 10 in each of 4 attrs needing 20/20/16/16 —
    // decoys alone (or mixed into the hidden set) can never clear the floors.
    internal static List<ModuleInfo> Decoys()
    {
        var junk = new[] { StrengthBoost, EliteStrike, Armor };
        var decoys = new List<ModuleInfo>();
        foreach (var attr in Targets)
        {
            for (var i = 0; i < 15; i++)
            {
                var j1 = junk[i % 3];
                var j2 = junk[(i + 1) % 3];
                decoys.Add(i % 2 == 0
                    ? TestModules.Mod(parts: new[] { (attr, 10), (j1, 8) })
                    : TestModules.Mod(parts: new[] { (attr, 10), (j1, 6), (j2, 4) }));
            }
        }
        return decoys;
    }

    // The hidden set: five 3-attr modules summing to EXACTLY the floors
    // (LW 20, CF 20, Int 16, ASPD 16). Each contributes to 3 target attrs and
    // a decoy only to 1, so swapping any hidden module for a decoy drops at
    // least two attrs below their floor — this set is the ONLY qualifying combo.
    internal static ModuleInfo[] HiddenSet() => new[]
    {
        TestModules.Mod(parts: new[] { (LifeWave, 5), (CritFocus, 5), (IntellectBoost, 4) }),
        TestModules.Mod(parts: new[] { (LifeWave, 5), (CritFocus, 5), (AttackSpd, 6) }),
        TestModules.Mod(parts: new[] { (LifeWave, 5), (IntellectBoost, 4), (AttackSpd, 5) }),
        TestModules.Mod(parts: new[] { (CritFocus, 5), (IntellectBoost, 4), (AttackSpd, 5) }),
        TestModules.Mod(parts: new[] { (LifeWave, 5), (CritFocus, 5), (IntellectBoost, 4) }),
    };

    // --- RED repro of the user's report ------------------------------------
    // Pre-fix: 4 floors x FloorReserveCount(10) = 40 reservations fill the
    // whole pool with single-attr decoys, the combined-sum fill never runs,
    // and Optimize returns empty. Post-fix: the hidden set is found.
    [Fact]
    public void Optimize_finds_multi_attr_set_hidden_behind_single_attr_decoys()
    {
        var hidden = HiddenSet();
        // Hidden set first (lowest uuids) so a Uuid-desc tiebreak can't favour it.
        var all = hidden.Concat(Decoys())
            .Concat(Enumerable.Range(0, 100).Select(i => TestModules.Mod(parts: new[] { (StrengthBoost, 1 + i % 10), (Armor, 1 + i % 7) })))
            .ToArray();

        var combos = ModuleOptimizerEngine.Optimize(
            TestModules.Snap(all), Targets, AllCategories, topN: 100, UserFloors());

        Assert.NotEmpty(combos);
        var top = combos[0];
        Assert.True(ModuleOptimizerEngine.MeetsMinSums(top.ProjectedAttrTotals, UserFloors()));
        Assert.Equal(
            hidden.Select(m => m.Uuid).OrderBy(u => u),
            top.Modules.Select(m => m.Uuid).OrderBy(u => u));
    }

    // --- Reservation tiebreak ----------------------------------------------
    // Many modules tie at the max part value (10) on a floored attr. The tie
    // must break toward modules that ALSO carry other floored attrs, not toward
    // the newest uuid. Here an unfloored target attr (huge value) owns the
    // whole combined-sum fill, so the dual-attr modules can only get in through
    // the floor reservations — and floors A>=30, B>=30 need at least one dual.
    [Fact]
    public void Optimize_reservation_ties_prefer_modules_carrying_other_floored_attrs()
    {
        const int attrA = LifeWave;
        const int attrB = CritFocus;
        const int crowdAttr = IntellectBoost; // targeted, unfloored

        // Duals minted FIRST (lowest uuids) so Uuid-desc alone would rank them last.
        var duals = Enumerable.Range(0, 3)
            .Select(_ => TestModules.Mod(parts: new[] { (attrA, 10), (attrB, 10) })).ToArray();
        var aOnly = Enumerable.Range(0, 15).Select(_ => TestModules.Mod(parts: (attrA, 10)));
        var bOnly = Enumerable.Range(0, 15).Select(_ => TestModules.Mod(parts: (attrB, 10)));
        var crowders = Enumerable.Range(0, 40).Select(_ => TestModules.Mod(parts: (crowdAttr, 100)));
        var snap = TestModules.Snap(duals.Concat(aOnly).Concat(bOnly).Concat(crowders).ToArray());

        var targets = new List<int> { attrA, attrB, crowdAttr };
        var floors = new Dictionary<int, int> { [attrA] = 30, [attrB] = 30 };

        var combos = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 100, floors);

        Assert.NotEmpty(combos);
        var dualUuids = duals.Select(m => m.Uuid).ToHashSet();
        Assert.All(combos, c =>
        {
            Assert.True(ModuleOptimizerEngine.MeetsMinSums(c.ProjectedAttrTotals, floors));
            Assert.Contains(c.Modules, m => dualUuids.Contains(m.Uuid));
        });
    }

    // --- Equipped seeds -----------------------------------------------------
    // The worn set (5 x LW5/CF5 = exactly 25/25) is out-ranked in both floor
    // reservations by single-attr value-6 decoys and in the value fill by
    // unfloored crowders. Passed as seeds it must be in the pool and found; a
    // Defend-category seed (outside the Attack-only mask) that WOULD qualify,
    // and a uuid not in the inventory, must both be ignored. (Before the
    // whole-inventory local search this test also asserted that WITHOUT seeds
    // nothing qualified; now Normal finds the set either way, which is the
    // point — so that half asserts it is found.)
    [Fact]
    public void Optimize_seeds_put_the_worn_set_in_the_pool_and_respect_the_mask()
    {
        const int attackOnly = 1;
        var worn = Enumerable.Range(0, 5)
            .Select(_ => TestModules.Mod(parts: new[] { (LifeWave, 5), (CritFocus, 5) })).ToArray();
        var offMaskSeed = TestModules.Mod(ModuleCategory.Defend, (LifeWave, 20), (CritFocus, 20));
        var decoys = Enumerable.Range(0, 20).Select(_ => TestModules.Mod(parts: (LifeWave, 6)))
            .Concat(Enumerable.Range(0, 20).Select(_ => TestModules.Mod(parts: (CritFocus, 6))));
        var crowders = Enumerable.Range(0, 40).Select(_ => TestModules.Mod(parts: (IntellectBoost, 100)));
        var snap = TestModules.Snap(worn.Append(offMaskSeed).Concat(decoys).Concat(crowders).ToArray());

        var targets = new List<int> { LifeWave, CritFocus, IntellectBoost };
        var floors = new Dictionary<int, int> { [LifeWave] = 25, [CritFocus] = 25 };
        var wornUuids = worn.Select(m => m.Uuid).OrderBy(u => u).ToArray();

        var unseeded = ModuleOptimizerEngine.Optimize(snap, targets, attackOnly, topN: 100, floors);
        Assert.NotEmpty(unseeded);
        Assert.Equal(wornUuids, unseeded[0].Modules.Select(m => m.Uuid).OrderBy(u => u));

        var seeds = worn.Select(m => m.Uuid).Append(offMaskSeed.Uuid).Append(long.MaxValue).ToList();
        var candidates = snap.Modules.Where(m => m.Category == ModuleCategory.Attack).ToList();
        var req = new OptimizeRequest(snap.Modules, targets, attackOnly, 100, floors, seeds, OptimizeMode.Normal, 0);
        var pool = PoolBuilder.Build(candidates, req, NormalTuning.Default);
        Assert.Equal(wornUuids, pool.Take(5).Select(i => candidates[i].Uuid).OrderBy(u => u));

        var combos = ModuleOptimizerEngine.Optimize(snap, targets, attackOnly, topN: 100, floors, seeds);
        Assert.NotEmpty(combos);
        Assert.Equal(wornUuids, combos[0].Modules.Select(m => m.Uuid).OrderBy(u => u));
        Assert.All(combos, c => Assert.DoesNotContain(c.Modules, m => m.Uuid == offMaskSeed.Uuid));
    }

    // Seeds count toward the pool size: 60 seeds still yield a PoolSize pool,
    // made of the first PoolSize seeds in the caller's order.
    [Fact]
    public void Seeds_never_grow_the_pool_past_its_size()
    {
        var modules = Enumerable.Range(0, 60)
            .Select(i => TestModules.Mod(parts: (StrengthBoost, 1 + i % 10))).ToList();
        var seeds = modules.Select(m => m.Uuid).ToList();
        var req = new OptimizeRequest(modules, new List<int>(), AllCategories, 10, new Dictionary<int, int>(), seeds,
            OptimizeMode.Normal, 0);

        var pool = PoolBuilder.Build(modules, req, NormalTuning.Default);

        Assert.Equal(NormalTuning.Default.PoolSize, pool.Count);
        Assert.Equal(Enumerable.Range(0, NormalTuning.Default.PoolSize), pool);
    }
}
