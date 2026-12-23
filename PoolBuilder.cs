using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Normal mode's candidate pool (see <see cref="NormalSearch"/>): the category-filtered inventory narrowed to
/// <see cref="NormalTuning.PoolSize"/> modules whose every 5-combination is enumerated. The pool only has to put
/// the search NEAR the best sets — local search over the whole inventory finishes the job — but the better it is,
/// the fewer swaps that takes.
///
/// ⚠️ The score (<see cref="CombatPower"/>) counts EVERY attr on the picked modules, not just the targets: a rung-5/6
/// total on any attr is worth 167-448. The old pool ranked only by target-attr sums, so modules whose value sits in
/// non-target attrs never got in, and in game Normal returned the worn set (1,451) while ten sets up to 1,574 existed
/// (Exact proved it). This pool ranks by ALL parts and reserves the best carriers of EVERY attr present.
/// </summary>
internal static class PoolBuilder
{
    // Per floored attr, at most this many carriers (ranked by that attr, then
    // by their other floored/target attrs) are reserved ahead of everything
    // but the seeds. A floor can be cleared by at most SlotCount modules, so
    // 10 leaves slack for ties/near-misses.
    private const int FloorReserveCount = 10;

    /// <summary>
    /// Four-phase pool build, never exceeding <see cref="NormalTuning.PoolSize"/>; returns indices into
    /// <paramref name="candidates"/>, in pool order (that order decides enumeration order, so ties):
    /// (1) seeds — the worn set, in the caller's order (uuids outside the mask/inventory are ignored);
    /// (2) floor reservations, round-robin per floored attr, capped at a third of the pool;
    /// (3) attr reservations: the best <see cref="NormalTuning.AttrReserve"/> carriers of EVERY attr present,
    ///     round-robin, capped at a third of the pool — the sets that win push some attr to 16/20, and the
    ///     modules that can do it are the top carriers of that attr whatever the targets are;
    /// (4) fill by the module's summed part value (ALL parts: total power is ~6 per point and every part counts).
    /// The reservation caps keep the multi-attr lesson of PrefilterMultiAttrTests: reservations alone must never
    /// fill the pool, or the moderate multi-attr modules that meet demanding floors never get in.
    /// Uuid desc is the final tiebreak everywhere, so the pool is deterministic. Runs once per Optimize on the
    /// worker thread, so the LINQ here is fine; the hot paths are the enumeration and the swaps.
    /// </summary>
    internal static List<int> Build(List<ModuleInfo> candidates, OptimizeRequest req, NormalTuning tuning)
    {
        var count = Math.Min(tuning.PoolSize, candidates.Count);
        var pool = new List<int>(count);
        var inPool = new bool[candidates.Count];
        var targetSet = req.TargetIds.Count > 0 ? new HashSet<int>(req.TargetIds) : null;
        var reserveCap = Math.Max(1, count / 3);

        AddSeeds(candidates, req.SeedUuids, count, pool, inPool);
        Reserve(FloorRankings(candidates, req.MinSums, targetSet), Math.Min(reserveCap, count - pool.Count), pool, inPool);
        Reserve(AttrRankings(candidates, tuning.AttrReserve), Math.Min(reserveCap, count - pool.Count), pool, inPool);

        var remaining = count - pool.Count;
        if (remaining <= 0) return pool;
        pool.AddRange(Enumerable.Range(0, candidates.Count)
            .Where(i => !inPool[i])
            .OrderByDescending(i => SumForPrefilter(candidates[i], null))
            .ThenByDescending(i => candidates[i].Uuid)
            .Take(remaining));
        return pool;
    }

    // Seeds are a handful (the 5 worn modules), so a linear scan per seed
    // beats building a uuid index over the whole inventory.
    private static void AddSeeds(
        List<ModuleInfo> candidates, IReadOnlyCollection<long>? seedUuids, int count, List<int> pool, bool[] inPool)
    {
        if (seedUuids is null) return;
        foreach (var uuid in seedUuids)
        {
            if (pool.Count >= count) return;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Uuid != uuid) continue;
                if (inPool[i]) break;
                inPool[i] = true;
                pool.Add(i);
                break;
            }
        }
    }

    // One ranked list per floored attr (minSums value > 0; ascending attrId so
    // truncation never depends on Dictionary insertion order): carriers of that
    // attr by its value desc, then the module's sum over ALL floored attrs desc,
    // then its target-attr sum desc, then Uuid desc. The tiebreaks matter: many
    // modules tie at the max part value, and the one that also carries other
    // floored/target attrs is the useful one.
    private static List<int>[] FloorRankings(
        List<ModuleInfo> candidates, IReadOnlyDictionary<int, int>? minSums, HashSet<int>? targetSet)
    {
        if (minSums is null) return Array.Empty<List<int>>();
        var flooredIds = minSums.Where(kv => kv.Value > 0).Select(kv => kv.Key).OrderBy(id => id).ToArray();
        var flooredSet = new HashSet<int>(flooredIds);
        return flooredIds.Select(attrId => Enumerable.Range(0, candidates.Count)
                .Where(i => AttrValue(candidates[i], attrId) > 0)
                .OrderByDescending(i => AttrValue(candidates[i], attrId))
                .ThenByDescending(i => SumForPrefilter(candidates[i], flooredSet))
                .ThenByDescending(i => SumForPrefilter(candidates[i], targetSet))
                .ThenByDescending(i => candidates[i].Uuid)
                .Take(FloorReserveCount)
                .ToList())
            .ToArray();
    }

    // One ranked list per attr present in the candidates (ascending attrId):
    // its best `perAttr` carriers by that attr's value desc, then the module's
    // summed part value desc (a carrier that also brings more total is worth
    // more), then Uuid desc.
    private static List<int>[] AttrRankings(List<ModuleInfo> candidates, int perAttr)
    {
        if (perAttr <= 0) return Array.Empty<List<int>>();
        var attrIds = candidates.SelectMany(m => m.Parts).Select(p => p.AttrId).Distinct().OrderBy(id => id).ToArray();
        return attrIds.Select(attrId => Enumerable.Range(0, candidates.Count)
                .Where(i => AttrValue(candidates[i], attrId) > 0)
                .OrderByDescending(i => AttrValue(candidates[i], attrId))
                .ThenByDescending(i => SumForPrefilter(candidates[i], null))
                .ThenByDescending(i => candidates[i].Uuid)
                .Take(perAttr)
                .ToList())
            .ToArray();
    }

    // Picks are taken rank by rank — 1st of every list, then 2nd of every
    // list, ... — so hitting `cap` truncates evenly instead of starving the
    // last list. A pick already in the pool is skipped, not replaced.
    private static void Reserve(List<int>[] ranked, int cap, List<int> pool, bool[] inPool)
    {
        if (cap <= 0 || ranked.Length == 0) return;
        var added = 0;
        var depth = ranked.Max(list => list.Count);
        for (var rank = 0; rank < depth; rank++)
        {
            foreach (var list in ranked)
            {
                if (added >= cap) return;
                if (rank >= list.Count) continue;
                var i = list[rank];
                if (inPool[i]) continue;
                inPool[i] = true;
                pool.Add(i);
                added++;
            }
        }
    }

    // Sum of the module's parts whose attr is in `attrSet` (every part when
    // `attrSet` is null). Exact mode sorts by the target-attr sum.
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
