using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Normal mode's candidate pool (see <see cref="ModuleOptimizerEngine.Run"/>): the category-filtered inventory
/// narrowed to at most <see cref="PrefilterCount"/> modules, whose every 5-combination is then enumerated.
/// Split out of <see cref="ModuleOptimizerEngine"/> to keep both files under the 500-line cap.
/// </summary>
internal static class PoolBuilder
{
    // Candidate pool size after the total-score prefilter (AutoMod uses a tunable
    // enumeration count). 40 keeps C(40,5)=658,008 cheap (~sub-second). NOTE: a
    // combined-sum-only ranking is NOT sufficient on its own to satisfy floors —
    // an abundant/high-rolling target attr can dominate the combined ranking and
    // starve a scarcer floored attr out of the pool entirely (task-8). Prefilter
    // therefore reserves room per floored attr (see FloorReserveCount) BEFORE
    // filling the remaining slots by combined-sum, so the pool can satisfy any
    // floor the inventory can actually reach.
    internal const int PrefilterCount = 40;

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
    internal static List<ModuleInfo> Prefilter(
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
    internal static int SumForPrefilter(ModuleInfo module, HashSet<int>? attrSet)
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
}
