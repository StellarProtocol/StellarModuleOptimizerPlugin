using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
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
/// click. <see cref="Run"/> is the worker-thread entry point (progress,
/// cancellation, and the opt-in floor-pruned <see cref="ExactSearch"/> over the
/// whole inventory); <see cref="Optimize"/> is its synchronous Normal wrapper.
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
        // Synchronous wrapper over Run (Normal mode, no progress consumer, not
        // cancellable) kept for the existing call site and tests.
        var request = new OptimizeRequest(
            inventory.Modules, targetIds, categoryMask, topN,
            minSums ?? new Dictionary<int, int>(), seedUuids ?? Array.Empty<long>(),
            OptimizeMode.Normal, ExactTimeLimitSeconds: 0);
        return Run(request, new OptimizeProgress(), CancellationToken.None).Combos;
    }

    /// <summary>
    /// Thread-safe, UnityEngine-free entry point, built to run on a worker
    /// thread: it only reads <paramref name="req"/> and writes
    /// <paramref name="progress"/> (Volatile, in batches) while the UI thread
    /// polls it. Normal mode is the <see cref="Optimize"/> algorithm. Exact
    /// mode (see <see cref="ExactSearch"/>) searches every category-filtered
    /// module, falling back to Normal when there are no floors to prune on or
    /// when it runs past <see cref="OptimizeRequest.ExactTimeLimitSeconds"/>.
    /// A cancelled <paramref name="ct"/> ends either phase within a few ms with
    /// <see cref="OptimizeOutcome.Cancelled"/> and an empty list.
    /// </summary>
    internal static OptimizeResult Run(OptimizeRequest req, OptimizeProgress progress, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (ct.IsCancellationRequested) return Cancelled(started, req.Mode, checkedCount: 0);

        var candidates = new List<ModuleInfo>(req.Modules.Count);
        foreach (var module in req.Modules)
        {
            if (CategoryInMask(module.Category, req.CategoryMask)) candidates.Add(module);
        }

        var outcome = OptimizeOutcome.Completed;
        if (req.Mode == OptimizeMode.Exact)
        {
            if (!HasActiveFloor(req.MinSums))
            {
                // Nothing to prune on: exact would walk all C(n,5) combos.
                outcome = OptimizeOutcome.ExactNoFloorsFellBack;
            }
            else
            {
                var exact = ExactSearch.Run(candidates, req, progress, ct, started);
                if (exact is not null) return exact;
                outcome = OptimizeOutcome.ExactLimitFellBack;
            }
        }

        if (candidates.Count < SlotCount)
        {
            progress.Begin(0, isExact: false);
            progress.Report(0, 0, 1f);
            return new OptimizeResult(new List<ModuleCombo>(), outcome, 0, ElapsedSeconds(started), OptimizeMode.Normal);
        }

        var pool = Prefilter(candidates, req.TargetIds, PrefilterCount, req.MinSums, req.SeedUuids);
        var combos = EnumerateTopCombos(pool, req, progress, ct, out var checkedCount);
        return combos is null
            ? Cancelled(started, OptimizeMode.Normal, checkedCount)
            : new OptimizeResult(combos, outcome, checkedCount, ElapsedSeconds(started), OptimizeMode.Normal);
    }

    // checkedCount = leaves the cancelled phase had examined, so the log shows the real work done (it used to be a
    // hardcoded 0: a cancelled exact search logged checked=0 after the progress UI had shown ~590M checked).
    internal static OptimizeResult Cancelled(long started, OptimizeMode mode, long checkedCount)
        => new(new List<ModuleCombo>(), OptimizeOutcome.Cancelled, checkedCount, ElapsedSeconds(started), mode);

    internal static double ElapsedSeconds(long startedTimestamp)
        => (Stopwatch.GetTimestamp() - startedTimestamp) / (double)Stopwatch.Frequency;

    private static bool HasActiveFloor(IReadOnlyDictionary<int, int>? minSums)
    {
        if (minSums is null) return false;
        foreach (var kv in minSums)
        {
            if (kv.Value > 0) return true;
        }
        return false;
    }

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

    // Leaves between progress publishes / cancellation checks. 4096 leaves is
    // well under a millisecond, so Cancel reacts at once while the Volatile
    // writes stay off the per-leaf path.
    private const int ProgressMask = 4096 - 1;

    // Enumerate every SlotCount-combination of the prefiltered pool via an
    // iterative lexicographic index array (the slot count lives in exactly one
    // constant). Each leaf adds its modules into the ComboEvaluator's running
    // per-slot sums, gates on the floors, scores the survivors and removes them
    // again — no per-leaf Dictionary or ModuleCombo. TopComboCollector keeps
    // the best topN with ties in enumeration order (index-ascending over the
    // pool), the same order the old collect-all + stable OrderByDescending
    // produced. Returns null when cancelled (checkedCount = the leaves examined so far).
    private static List<ModuleCombo>? EnumerateTopCombos(
        List<ModuleInfo> pool, OptimizeRequest req, OptimizeProgress progress,
        CancellationToken ct, out long checkedCount)
    {
        var n = pool.Count;
        var k = SlotCount;
        var total = Choose(n, k);
        progress.Begin(total, isExact: false);

        var eval = new ComboEvaluator(pool, req.TargetIds, req.MinSums);
        var top = new TopComboCollector(req.TopN, k, eval.TargetIds.Length);
        var idx = new int[k];
        for (var i = 0; i < k; i++) idx[i] = i;
        long leaves = 0;
        long matches = 0;
        checkedCount = 0;

        while (true)
        {
            if ((leaves & ProgressMask) == 0)
            {
                if (ct.IsCancellationRequested) { checkedCount = leaves; return null; }
                progress.Report(leaves, ClampToInt(matches), (float)((double)leaves / total));
            }

            for (var i = 0; i < k; i++) eval.Add(idx[i]);
            if (eval.MeetsFloors())
            {
                matches++;
                top.Offer(eval.Score(), idx, eval);
            }
            for (var i = 0; i < k; i++) eval.Remove(idx[i]);
            leaves++;

            // Advance to the next lexicographic combination; done when the
            // leftmost index can no longer move.
            var pos = k - 1;
            while (pos >= 0 && idx[pos] == n - k + pos) pos--;
            if (pos < 0) break;
            idx[pos]++;
            for (var i = pos + 1; i < k; i++) idx[i] = idx[i - 1] + 1;
        }

        progress.Report(leaves, ClampToInt(matches), 1f);
        checkedCount = leaves;
        return top.ToCombos(pool, eval.TargetIds);
    }

    internal static int ClampToInt(long value) => value > int.MaxValue ? int.MaxValue : (int)value;

    /// <summary>C(n, k) as a long (0 when k is out of range).</summary>
    internal static long Choose(int n, int k)
    {
        if (k < 0 || k > n) return 0;
        long result = 1;
        for (var i = 1; i <= k; i++) result = result * (n - k + i) / i;
        return result;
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
