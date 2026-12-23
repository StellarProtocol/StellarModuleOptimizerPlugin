using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Regression coverage for the floor-aware prefilter fix (task-8): a
/// combined-sum-only prefilter can starve a scarce floored target attr out of
/// the candidate pool when an abundant/high-rolling target attr dominates the
/// ranking. See ModuleOptimizerEngine.Prefilter for the reservation algorithm.
/// </summary>
public class PrefilterFloorTests
{
    private const int AllCategories = 7;

    // --- Test 1: RED repro -------------------------------------------------
    // 60 abundant modules (EliteStrike-like attr, value 10 each) combined-sum
    // rank strictly above 8 scarce modules (LifeWave-like attr, value 9 each),
    // so a plain combined-sum prefilter fills its entire 40-slot pool from the
    // abundant attr alone and the LifeWave floor becomes unsatisfiable even
    // though 8 genuinely-qualifying modules exist. Pre-fix: Assert.NotEmpty
    // FAILS here. Post-fix: non-empty, and every combo clears the floor.
    [Fact]
    public void Optimize_floor_on_scarce_attr_survives_combined_sum_starvation()
    {
        const int eliteStrikeId = 2104; // abundant target attr — dominates the combined-sum ranking
        const int lifeWaveId = 1407;    // scarce target attr, carries the floor

        var abundantEliteStrike = Enumerable.Range(0, 60)
            .Select(_ => TestModules.Mod(parts: (eliteStrikeId, 10)))
            .ToArray();
        var scarceLifeWave = Enumerable.Range(0, 8)
            .Select(_ => TestModules.Mod(parts: (lifeWaveId, 9)))
            .ToArray();
        var snap = TestModules.Snap(abundantEliteStrike.Concat(scarceLifeWave).ToArray());

        var targets = new List<int> { eliteStrikeId, lifeWaveId };
        var floors = new Dictionary<int, int> { [lifeWaveId] = 20 };

        var combos = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 100, floors);

        Assert.NotEmpty(combos);
        Assert.All(combos, c => Assert.True(c.ProjectedAttrTotals[lifeWaveId] >= 20));
    }

    // --- Test 2: no-floor parity --------------------------------------------
    // With no floored attrs the floor reservation must contribute nothing, so
    // a null and an all-zero minSums map build the SAME pool and return the
    // same list. n = PoolSize + 1 exercises the size boundary: the attr
    // reservations take the best carriers of A and B and the value fill the
    // rest, so the pool is every module except the single lowest-value one
    // (index 0, value 1) — no ties, so the Uuid tiebreak is never exercised.
    // (Before the score-aware pool this pinned the old 40-module, target-sum
    // ranking and checked that all C(40,5) sets came back.)
    [Fact]
    public void Optimize_no_floors_matches_hand_computed_pool_for_null_and_allzero()
    {
        const int attrA = 8101;
        const int attrB = 8102;
        var n = NormalTuning.Default.PoolSize + 1;

        var modules = Enumerable.Range(0, n)
            .Select(i => TestModules.Mod(parts: (i % 2 == 0 ? attrA : attrB, i + 1)))
            .ToList();
        var expectedPoolUuids = modules.Skip(1).Select(m => m.Uuid).ToHashSet();
        var targets = new List<int> { attrA, attrB };
        var allZero = new Dictionary<int, int> { [attrA] = 0, [attrB] = 0 };

        OptimizeRequest Req(Dictionary<int, int> floors)
            => new(modules, targets, AllCategories, 50, floors, System.Array.Empty<long>(), OptimizeMode.Normal, 0);
        var poolNull = PoolBuilder.Build(modules, Req(new Dictionary<int, int>()), NormalTuning.Default);
        var poolAllZero = PoolBuilder.Build(modules, Req(allZero), NormalTuning.Default);

        Assert.Equal(poolNull, poolAllZero);
        Assert.Equal(expectedPoolUuids, poolNull.Select(i => modules[i].Uuid).ToHashSet());

        var snap = TestModules.Snap(modules.ToArray());
        var combosNull = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 50, minSums: null);
        var combosAllZero = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 50, minSums: allZero);
        Assert.Equal(50, combosNull.Count);
        Assert.Equal(
            combosNull.Select(c => string.Join(",", c.Modules.Select(m => m.Uuid))),
            combosAllZero.Select(c => string.Join(",", c.Modules.Select(m => m.Uuid))));
    }

    // --- Test 3: two floored attrs ------------------------------------------
    // A dominant, high-value target attr starves BOTH floorA and floorB out
    // of a plain combined-sum prefilter (same shape of bug as test 1, just
    // with two scarce attrs instead of one). Both must get reserved, and
    // returned combos must satisfy both floors simultaneously.
    [Fact]
    public void Optimize_two_floored_attrs_both_reserved_and_satisfied()
    {
        const int dominantId = 9001;
        const int floorAId = 9002;
        const int floorBId = 9003;

        var dominant = Enumerable.Range(0, 60)
            .Select(_ => TestModules.Mod(parts: (dominantId, 100)))
            .ToArray();
        var floorACarriers = Enumerable.Range(0, 8)
            .Select(_ => TestModules.Mod(parts: (floorAId, 10)))
            .ToArray();
        var floorBCarriers = Enumerable.Range(0, 8)
            .Select(_ => TestModules.Mod(parts: (floorBId, 10)))
            .ToArray();
        var snap = TestModules.Snap(dominant.Concat(floorACarriers).Concat(floorBCarriers).ToArray());

        var targets = new List<int> { dominantId, floorAId, floorBId };
        var floors = new Dictionary<int, int> { [floorAId] = 20, [floorBId] = 20 };

        var combos = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 100, floors);

        Assert.NotEmpty(combos);
        Assert.All(combos, c =>
        {
            Assert.True(c.ProjectedAttrTotals[floorAId] >= 20);
            Assert.True(c.ProjectedAttrTotals[floorBId] >= 20);
        });
    }

    // --- Test 4: unsatisfiable floor -----------------------------------------
    // The inventory genuinely cannot reach the floor (max any single module
    // contributes is 10, so 5 slots cap out at 50, nowhere near 1000) — the
    // fix must not manufacture false positives; empty stays reachable.
    [Fact]
    public void Optimize_unsatisfiable_floor_still_returns_empty()
    {
        const int eliteStrikeId = 2104;
        const int lifeWaveId = 1407;

        var abundantEliteStrike = Enumerable.Range(0, 60)
            .Select(_ => TestModules.Mod(parts: (eliteStrikeId, 10)))
            .ToArray();
        var scarceLifeWave = Enumerable.Range(0, 8)
            .Select(_ => TestModules.Mod(parts: (lifeWaveId, 9)))
            .ToArray();
        var snap = TestModules.Snap(abundantEliteStrike.Concat(scarceLifeWave).ToArray());

        var targets = new List<int> { eliteStrikeId, lifeWaveId };
        var floors = new Dictionary<int, int> { [lifeWaveId] = 1000 };

        var combos = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 100, floors);

        Assert.Empty(combos);
    }

    // --- Test 5: reservations can't consume the pool --------------------------
    // 4 floored attrs x FloorReserveCount(10) = 40 = the whole PrefilterCount
    // pool if uncapped. A 5th, unfloored target attr carries an enormous value
    // on 5 "decoy" modules that top the ordinary combined-sum fill ranking.
    // Reservations are capped at half the pool (round-robin: 5 per attr, the
    // value-10..6 carriers), so the combined-sum fill always runs and the
    // decoys DO enter the pool. Asserts: no exception/overflow, floors still
    // satisfied, and decoys reach the results (the old version of this test
    // asserted the opposite — the 40-slot reservation that starved multi-attr
    // modules out of real inventories).
    [Fact]
    public void Optimize_many_floors_reservations_leave_room_for_combined_fill()
    {
        var floorIds = new[] { 9101, 9102, 9103, 9104 };
        var carrierGroups = floorIds
            .Select(id => Enumerable.Range(0, 10)
                .Select(i => TestModules.Mod(parts: (id, i + 1))) // values 1..10 per group
                .ToArray())
            .ToArray();

        const int decoyId = 9105; // unfloored — tops the ordinary combined-sum fill ranking
        var decoys = Enumerable.Range(0, 5)
            .Select(_ => TestModules.Mod(parts: (decoyId, 100_000)))
            .ToArray();

        var allModules = carrierGroups.SelectMany(g => g).Concat(decoys).ToArray();
        var snap = TestModules.Snap(allModules);

        var targets = new List<int>(floorIds) { decoyId };
        var floors = floorIds.ToDictionary(id => id, _ => 10); // each satisfied by its single value=10 carrier

        var combos = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 700_000, floors);

        Assert.NotEmpty(combos);
        var decoyUuids = decoys.Select(m => m.Uuid).ToHashSet();
        // 4 value-10 carriers clear every floor, leaving the 5th slot free —
        // any decoy in the pool shows up there (topN covers every combo of 40).
        Assert.Contains(combos.SelectMany(c => c.Modules), m => decoyUuids.Contains(m.Uuid));
        Assert.All(combos, c =>
        {
            foreach (var id in floorIds)
            {
                Assert.True(c.ProjectedAttrTotals[id] >= 10);
            }
        });
    }

    // --- Test 6: five-floored overflow + determinism -------------------------
    // 5 floored attrs with 11 carriers each (55 total > PrefilterCount 40), so
    // ReserveFloorCandidates hits its MaxFloorReservations(20) cap: round-robin
    // gives each attr 4 picks and the combined-sum fill takes the other 20.
    // Whenever the cap lands mid-round, which attr is truncated depends on
    // iteration order: without canonical iteration (ascending attrId),
    // different insertion orders of the minSums dict would truncate different
    // attrs, yielding different pools and combos. With canonical order the
    // result is identical either way.
    // Asserts: (a) no exception on both insertion orders; (b) returned
    // combos (if any) satisfy all floors they can satisfy (attrs in the pool);
    // (c) determinism: both insertion orders (ascending then descending attrId)
    // yield identical combo uuid-set sequences.
    [Fact]
    public void Optimize_five_floored_attrs_overflow_and_deterministic()
    {
        var floorIds = new[] { 9201, 9202, 9203, 9204, 9205 }; // 5 attrs
        var carrierGroups = floorIds
            .Select(id => Enumerable.Range(0, 11) // 11 carriers per attr, total 55 > 40 cap
                .Select(i => TestModules.Mod(parts: (id, i + 1))) // values 1..11 per group
                .ToArray())
            .ToArray();

        var allModules = carrierGroups.SelectMany(g => g).ToArray();
        var snap = TestModules.Snap(allModules);
        var targets = new List<int>(floorIds);

        // Build floors dict with attrs in ASCENDING order.
        var floorsAscending = new Dictionary<int, int>();
        foreach (var id in floorIds.OrderBy(x => x))
        {
            floorsAscending[id] = 5; // satisfiable per-attr if that attr is in the pool
        }

        // Build floors dict with attrs in DESCENDING order.
        var floorsDescending = new Dictionary<int, int>();
        foreach (var id in floorIds.OrderByDescending(x => x))
        {
            floorsDescending[id] = 5;
        }

        // Run both.
        var combosAscending = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 1000, floorsAscending);
        var combosDescending = ModuleOptimizerEngine.Optimize(snap, targets, AllCategories, topN: 1000, floorsDescending);

        // (a) Both should complete without exception.
        // (b) All returned combos satisfy all floors they can satisfy (attrs in their module set).
        var poolAttrIdsAscending = combosAscending.SelectMany(c => c.Modules).Select(m => m.Parts.Select(p => p.AttrId)).SelectMany(x => x).Distinct().ToHashSet();
        Assert.All(combosAscending, c =>
        {
            foreach (var (id, floor) in floorsAscending)
            {
                if (poolAttrIdsAscending.Contains(id))
                {
                    Assert.True(c.ProjectedAttrTotals[id] >= floor, $"Ascending: attr {id} in pool but failed floor");
                }
            }
            Assert.Equal(ModuleOptimizerEngine.SlotCount, c.Modules.Count);
        });

        var poolAttrIdsDescending = combosDescending.SelectMany(c => c.Modules).Select(m => m.Parts.Select(p => p.AttrId)).SelectMany(x => x).Distinct().ToHashSet();
        Assert.All(combosDescending, c =>
        {
            foreach (var (id, floor) in floorsDescending)
            {
                if (poolAttrIdsDescending.Contains(id))
                {
                    Assert.True(c.ProjectedAttrTotals[id] >= floor, $"Descending: attr {id} in pool but failed floor");
                }
            }
            Assert.Equal(ModuleOptimizerEngine.SlotCount, c.Modules.Count);
        });

        // (c) Determinism: both insertion orders yield identical combo sequences
        // (same pool → same combos, regardless of dict insertion order).
        Assert.Equal(combosAscending.Count, combosDescending.Count);
        var keysAscending = combosAscending
            .Select(c => string.Join(",", c.Modules.OrderBy(m => m.Uuid).Select(m => m.Uuid)))
            .ToList();
        var keysDescending = combosDescending
            .Select(c => string.Join(",", c.Modules.OrderBy(m => m.Uuid).Select(m => m.Uuid)))
            .ToList();
        Assert.Equal(keysAscending, keysDescending);
    }
}
