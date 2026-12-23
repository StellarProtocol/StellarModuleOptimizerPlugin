using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// A candidate equip combination: the picked modules, the combat-power score,
/// and the per-target-attr projected totals (summed across the picked modules,
/// used by the Preview overlay and the min-attr-sum gate). Top-level + free of
/// UnityEngine so it (and <see cref="ModuleOptimizerEngine"/>) can be unit-tested
/// without a live IL2CPP host — the same isolation <see cref="CombatPower"/> has.
/// </summary>
internal sealed class ModuleCombo
{
    public ModuleCombo(IReadOnlyList<ModuleInfo> modules, int score,
        IReadOnlyDictionary<int, int> projectedAttrTotals)
    {
        Modules = modules;
        Score = score;
        ProjectedAttrTotals = projectedAttrTotals;
    }

    public IReadOnlyList<ModuleInfo> Modules { get; }
    public int Score { get; }
    public IReadOnlyDictionary<int, int> ProjectedAttrTotals { get; }
}

/// <summary>
/// Selection logic for the optimizer, ported from StarResonanceAutoMod. Scoring
/// is the combat-power model in <see cref="CombatPower"/>: threshold-based on
/// per-attribute SUMS, so it is NOT separable — the best 5-subset is not the 5
/// best individual modules. We therefore prefilter to a small candidate pool
/// (mirroring AutoMod's <c>_prefilter_modules_by_total_scores</c>, extended with
/// caller seeds (the worn set) and a capped, multi-attr-aware per-floor
/// reservation — see <see cref="Prefilter"/> — so a scarce floored attr
/// (AutoMod's <c>-mas</c>; see <see cref="MeetsMinSums"/>) can't be starved out
/// by an unrelated target attr dominating the combined ranking, while modules
/// carrying SEVERAL target attrs still get in) and then brute-force every
/// SlotCount-combination of that pool, scoring each by combat power.
/// C(<see cref="PrefilterCount"/>=40, 5) = 658,008 combos — still trivial on a
/// click.
///
/// A static, UnityEngine-free type (not a <c>Plugin</c> partial) so the algorithm
/// is independently unit-testable.
/// </summary>
internal static class ModuleOptimizerEngine
{
    internal const int SlotCount = 5;

    // Candidate pool size after the total-score prefilter (AutoMod uses a tunable
    // enumeration count). 40 keeps C(40,5)=658,008 cheap (~sub-second). NOTE: a
    // combined-sum-only ranking is NOT sufficient on its own to satisfy floors —
    // an abundant/high-rolling target attr can dominate the combined ranking and
    // starve a scarcer floored attr out of the pool entirely (task-8). Prefilter
    // therefore reserves room per floored attr (see FloorReserveCount) BEFORE
    // filling the remaining slots by combined-sum, so the pool can satisfy any
    // floor the inventory can actually reach.
    private const int PrefilterCount = 40;

    // Per floored attr, at most this many candidates (ranked by that attr, then
    // by their other floored/target attrs) are reserved ahead of the ordinary
    // combined-sum fill. A floor can be cleared by at most SlotCount modules,
    // so 10 leaves slack for ties/near-misses. Upper bound only — the total is
    // further capped by MaxFloorReservations.
    private const int FloorReserveCount = 10;

    // Total floor reservations never exceed half the pool. Without this cap,
    // 4 floors x FloorReserveCount = 40 = the whole pool, the combined-sum fill
    // never runs, and the modules carrying SEVERAL target attrs — the only way
    // to meet demanding multi-attr floors (e.g. 20/20/16/16 from 5 modules),
    // never top-10 in any single attr — never enter the pool, so "no
    // combination" is reported for a set the player is wearing.
    private const int MaxFloorReservations = PrefilterCount / 2;

    /// <summary>
    /// Runs the optimizer: filter by category mask, prefilter to at most
    /// <see cref="PrefilterCount"/> candidates — <paramref name="seedUuids"/>
    /// first, then a capped round-robin reservation per floored attr in
    /// <paramref name="minSums"/>, then the rest by summed target-attr value
    /// (see <see cref="Prefilter"/>) — enumerate all SlotCount-combinations of
    /// that pool, drop any that fail the min-attr-sum floors, score the
    /// survivors by combat power, and return the top <paramref name="topN"/> by
    /// score (desc, stable). An empty list means either too few candidates or no
    /// combo cleared the floors.
    /// </summary>
    /// <param name="seedUuids">
    /// Modules always placed in the pool (the caller passes the currently
    /// equipped set), so a worn set that already clears the floors can never be
    /// reported as impossible. Uuids missing from the inventory or outside
    /// <paramref name="categoryMask"/> are ignored; seeds count toward
    /// PrefilterCount.
    /// </param>
    internal static List<ModuleCombo> Optimize(
        ModuleSnapshot inventory,
        IReadOnlyList<int> targetIds,
        int categoryMask,
        int topN,
        IReadOnlyDictionary<int, int>? minSums = null,
        IReadOnlyCollection<long>? seedUuids = null)
    {
        var candidates = inventory.Modules
            .Where(m => CategoryInMask(m.Category, categoryMask))
            .ToList();
        if (candidates.Count < SlotCount)
        {
            return new List<ModuleCombo>();
        }

        var pool = Prefilter(candidates, targetIds, PrefilterCount, minSums, seedUuids);
        return EnumerateTopCombos(pool, targetIds, topN, minSums);
    }

    internal static OptimizeResult Run(OptimizeRequest req, OptimizeProgress progress, System.Threading.CancellationToken ct)
        => throw new NotImplementedException();

    private static bool CategoryInMask(ModuleCategory category, int mask)
        => (mask & (1 << ((int)category - 1))) != 0;

    // Three-phase pool build, never exceeding `count`:
    // (1) seeds — caller-supplied uuids (the worn set) that survived the
    //     category filter, in the caller's order;
    // (2) floor reservations (ReserveFloorCandidates), capped at
    //     MaxFloorReservations so at least half the pool is always left for
    // (3) the ordinary combined-sum-of-target-attrs fill (or all parts when no
    //     targets are selected — AutoMod's no-target fallback) — the only
    //     ranking that rewards modules carrying SEVERAL target attrs —
    //     skipping anything already in the pool.
    // With no seeds and no floored attrs, phases 1-2 add nothing and this is
    // byte-identical to the original single-phase ranking. Uuid desc is the
    // final tiebreak everywhere so the pool is deterministic. Runs once per
    // Optimize click (not per frame), so the LINQ here is fine; the hot path is
    // EnumerateTopCombos.
    private static List<ModuleInfo> Prefilter(
        List<ModuleInfo> candidates, IReadOnlyList<int> targetIds, int count,
        IReadOnlyDictionary<int, int>? minSums, IReadOnlyCollection<long>? seedUuids)
    {
        var targetSet = targetIds.Count > 0 ? new HashSet<int>(targetIds) : null;
        var pool = new List<ModuleInfo>(count);
        var inPool = new HashSet<long>();

        AddSeeds(candidates, seedUuids, count, pool, inPool);
        ReserveFloorCandidates(candidates, minSums, targetSet,
            Math.Min(MaxFloorReservations, count - pool.Count), pool, inPool);

        var remaining = count - pool.Count;
        if (remaining <= 0) return pool;

        pool.AddRange(candidates
            .Where(m => !inPool.Contains(m.Uuid))
            .OrderByDescending(m => SumForPrefilter(m, targetSet))
            .ThenByDescending(m => m.Uuid)
            .Take(remaining));
        return pool;
    }

    // `candidates` is already category-filtered, so a seed outside the mask (or
    // no longer in the inventory) simply finds no match and is ignored. Seeds
    // are a handful (the 5 worn modules), so a linear scan per seed beats
    // building a uuid index over the whole inventory.
    private static void AddSeeds(
        List<ModuleInfo> candidates, IReadOnlyCollection<long>? seedUuids, int count,
        List<ModuleInfo> pool, HashSet<long> inPool)
    {
        if (seedUuids is null) return;
        foreach (var uuid in seedUuids)
        {
            if (pool.Count >= count) return;
            if (inPool.Contains(uuid)) continue;
            foreach (var module in candidates)
            {
                if (module.Uuid != uuid) continue;
                inPool.Add(uuid);
                pool.Add(module);
                break;
            }
        }
    }

    // Floor reservation, round-robin across floored attrs (minSums value > 0;
    // ascending attrId so truncation never depends on Dictionary insertion
    // order). Each attr's list holds up to FloorReserveCount candidates carrying
    // that attr, ranked by: that attr's value desc, then the module's sum over
    // ALL floored attrs desc, then its combined target-attr sum desc, then Uuid
    // desc. The tiebreaks matter: many modules tie at the max part value, and
    // the one that also carries other floored/target attrs is the useful one
    // (Uuid desc alone ~ "newest item"). Picks are taken rank by rank — 1st of
    // every attr, then 2nd of every attr, ... — so hitting `cap` truncates
    // evenly instead of starving the last attr. A pick already in the pool
    // (a seed, or reserved by another attr) is skipped, not replaced.
    private static void ReserveFloorCandidates(
        List<ModuleInfo> candidates, IReadOnlyDictionary<int, int>? minSums,
        HashSet<int>? targetSet, int cap, List<ModuleInfo> pool, HashSet<long> inPool)
    {
        if (minSums is null || cap <= 0) return;
        var flooredIds = minSums.Where(kv => kv.Value > 0).Select(kv => kv.Key).OrderBy(id => id).ToArray();
        if (flooredIds.Length == 0) return;
        var flooredSet = new HashSet<int>(flooredIds);

        var ranked = new List<ModuleInfo>[flooredIds.Length];
        for (var a = 0; a < flooredIds.Length; a++)
        {
            var attrId = flooredIds[a];
            ranked[a] = candidates
                .Where(m => AttrValue(m, attrId) > 0)
                .OrderByDescending(m => AttrValue(m, attrId))
                .ThenByDescending(m => SumForPrefilter(m, flooredSet))
                .ThenByDescending(m => SumForPrefilter(m, targetSet))
                .ThenByDescending(m => m.Uuid)
                .Take(FloorReserveCount)
                .ToList();
        }

        var added = 0;
        for (var rank = 0; rank < FloorReserveCount; rank++)
        {
            foreach (var list in ranked)
            {
                if (added >= cap) return;
                if (rank >= list.Count) continue;
                var module = list[rank];
                if (!inPool.Add(module.Uuid)) continue;
                pool.Add(module);
                added++;
            }
        }
    }

    // Sum of the module's parts whose attr is in `attrSet` (every part when
    // `attrSet` is null — the no-target fallback).
    private static int SumForPrefilter(ModuleInfo module, HashSet<int>? attrSet)
    {
        var sum = 0;
        foreach (var part in module.Parts)
        {
            if (attrSet is null || attrSet.Contains(part.AttrId)) sum += part.Value;
        }
        return sum;
    }

    private static int AttrValue(ModuleInfo module, int attrId)
    {
        var sum = 0;
        foreach (var part in module.Parts)
        {
            if (part.AttrId == attrId) sum += part.Value;
        }
        return sum;
    }

    // Enumerate every SlotCount-combination of the prefiltered pool via an
    // iterative lexicographic index array (replaces the former literal 4-deep
    // nested loops, so the slot count lives in exactly one constant). Attr sums
    // are accumulated into two REUSED dictionaries per candidate; scoring and
    // ModuleCombo materialization happen only for combos that clear the
    // min-attr-sum floors — not for all C(n,k) candidates. OrderByDescending is
    // stable, so ties preserve enumeration order (index-ascending over the pool).
    private static List<ModuleCombo> EnumerateTopCombos(
        List<ModuleInfo> pool,
        IReadOnlyList<int> targetIds,
        int topN,
        IReadOnlyDictionary<int, int>? minSums)
    {
        var combos = new List<ModuleCombo>();
        var n = pool.Count;
        var k = SlotCount;
        var idx = new int[k];
        for (var i = 0; i < k; i++) idx[i] = i;
        var breakdown = new Dictionary<int, int>();              // all attrs — combat-power input
        var totals = new Dictionary<int, int>(targetIds.Count);  // target attrs — floor gate + preview

        while (true)
        {
            AccumulateSums(pool, idx, targetIds, breakdown, totals);
            if (MeetsMinSums(totals, minSums))
            {
                var modules = new ModuleInfo[k];
                for (var i = 0; i < k; i++) modules[i] = pool[idx[i]];
                combos.Add(new ModuleCombo(
                    modules, CombatPower.Score(breakdown), new Dictionary<int, int>(totals)));
            }

            // Advance to the next lexicographic combination; done when the
            // leftmost index can no longer move.
            var pos = k - 1;
            while (pos >= 0 && idx[pos] == n - k + pos) pos--;
            if (pos < 0) break;
            idx[pos]++;
            for (var i = pos + 1; i < k; i++) idx[i] = idx[i - 1] + 1;
        }

        return combos
            .OrderByDescending(combo => combo.Score)
            .Take(topN)
            .ToList();
    }

    // Recompute the per-attr sums for the candidate at `idx`: `breakdown` gets
    // every attr (combat-power input), `totals` only the target attrs (floor
    // gate + ProjectedAttrTotals). Both are cleared and refilled — reused
    // across candidates to avoid per-candidate garbage.
    private static void AccumulateSums(
        List<ModuleInfo> pool, int[] idx, IReadOnlyList<int> targetIds,
        Dictionary<int, int> breakdown, Dictionary<int, int> totals)
    {
        breakdown.Clear();
        totals.Clear();
        foreach (var id in targetIds) totals[id] = 0;
        for (var i = 0; i < idx.Length; i++)
        {
            foreach (var part in pool[idx[i]].Parts)
            {
                breakdown.TryGetValue(part.AttrId, out var prev);
                breakdown[part.AttrId] = prev + part.Value;
                if (totals.ContainsKey(part.AttrId)) totals[part.AttrId] += part.Value;
            }
        }
    }

    /// <summary>
    /// Hard min-attr-sum gate (AutoMod's <c>-mas</c> / <c>_filter_by_min_attr</c>):
    /// the combo passes iff, for EVERY attr with a floor &gt; 0, its summed total
    /// across the SlotCount picked modules is &gt;= the floor. Floors are read
    /// against the TARGET-attr totals (an attr absent from the current targets
    /// counts as 0 — unchanged semantics). A null/empty map, or all-zero floors,
    /// means no constraint. This is a FILTER only — the score is unaffected.
    /// </summary>
    internal static bool MeetsMinSums(
        IReadOnlyDictionary<int, int> totals, IReadOnlyDictionary<int, int>? minSums)
    {
        if (minSums is null) return true;
        foreach (var kv in minSums)
        {
            if (kv.Value <= 0) continue;
            totals.TryGetValue(kv.Key, out var total);
            if (total < kv.Value) return false;
        }
        return true;
    }
}
