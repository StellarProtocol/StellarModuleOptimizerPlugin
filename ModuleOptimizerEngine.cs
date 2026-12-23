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
/// best individual modules. Normal mode (<see cref="NormalSearch"/>) brute-forces
/// a score-aware pool (<see cref="PoolBuilder"/>: the worn set, floor carriers,
/// the best carriers of every attr, then the highest-value modules), then runs
/// swap-based local search over the WHOLE inventory from the best pool sets —
/// matching a full search on every synthetic case we test against.
/// <see cref="Run"/> is the worker-thread entry point (progress,
/// cancellation, and the opt-in floor-pruned <see cref="ExactSearch"/> over the
/// whole inventory); <see cref="Optimize"/> is its synchronous Normal wrapper.
///
/// A static, UnityEngine-free type (not a <c>Plugin</c> partial) so the algorithm
/// is independently unit-testable.
/// </summary>
internal static class ModuleOptimizerEngine
{
    internal const int SlotCount = 5;

    /// <summary>
    /// Runs the optimizer in Normal mode (<see cref="NormalSearch"/>): filter by
    /// category mask, drop sets that fail the min-attr-sum floors, and return
    /// the top <paramref name="topN"/> distinct sets by combat power (desc;
    /// ties in discovery order). An empty list means either too few candidates
    /// or no set cleared the floors.
    /// </summary>
    /// <param name="seedUuids">
    /// Modules always placed in the pool (the caller passes the currently
    /// equipped set), so a worn set that already clears the floors can never be
    /// reported as impossible. Uuids missing from the inventory or outside
    /// <paramref name="categoryMask"/> are ignored; seeds count toward the pool size.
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
    /// polls it. Normal mode is <see cref="NormalSearch"/>. Exact
    /// mode (see <see cref="ExactSearch"/>) searches every category-filtered
    /// module, falling back to Normal when there are no floors to prune on or
    /// when it runs past <see cref="OptimizeRequest.ExactTimeLimitSeconds"/>.
    /// A cancelled <paramref name="ct"/> ends either phase within a few ms with
    /// <see cref="OptimizeOutcome.Cancelled"/> and an empty list.
    /// </summary>
    /// <param name="tuning">Normal-mode knobs; null = <see cref="NormalTuning.Default"/> (tests pass a scaled-down set).</param>
    internal static OptimizeResult Run(OptimizeRequest req, OptimizeProgress progress, CancellationToken ct,
        NormalTuning? tuning = null)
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

        return NormalSearch.Run(candidates, req, progress, ct, started, outcome, tuning ?? NormalTuning.Default);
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
