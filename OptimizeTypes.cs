using System;
using System.Collections.Generic;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>Search strategy for <see cref="ModuleOptimizerEngine.Run"/>.</summary>
internal enum OptimizeMode
{
    /// <summary>Every 5-combo of a score-aware pool, then swap-based local search over the whole inventory.</summary>
    Normal,

    /// <summary>
    /// Opt-in: depth-first over EVERY category-filtered module, pruning on the
    /// min-attr-sum floors. Needs at least one floor (otherwise nothing prunes);
    /// gives up after <see cref="OptimizeRequest.ExactTimeLimitSeconds"/>.
    /// </summary>
    Exact,
}

/// <summary>How a <see cref="ModuleOptimizerEngine.Run"/> call ended.</summary>
internal enum OptimizeOutcome
{
    /// <summary>The requested mode ran to the end.</summary>
    Completed,

    /// <summary>The token was cancelled; the result list is empty.</summary>
    Cancelled,

    /// <summary>Exact search ran past its time limit and Normal ran instead.</summary>
    ExactLimitFellBack,

    /// <summary>Exact was requested with no floor &gt; 0, so Normal ran instead.</summary>
    ExactNoFloorsFellBack,
}

/// <summary>
/// One optimizer run's inputs. The engine only reads these, from a worker
/// thread, so the caller must hand over collections it will not mutate while
/// the run is in flight (a snapshot list and copied dictionaries).
/// </summary>
internal sealed record OptimizeRequest(
    IReadOnlyList<ModuleInfo> Modules,
    IReadOnlyList<int> TargetIds,
    int CategoryMask,
    int TopN,
    IReadOnlyDictionary<int, int> MinSums,
    IReadOnlyCollection<long> SeedUuids,
    OptimizeMode Mode,
    double ExactTimeLimitSeconds);

/// <summary>
/// Final outcome of a run. <see cref="Checked"/> and <see cref="ModeUsed"/>
/// describe the phase that produced <see cref="Combos"/> (Normal after a
/// fallback); <see cref="ElapsedSeconds"/> covers the whole call, including an
/// abandoned exact phase.
/// </summary>
internal sealed record OptimizeResult(
    List<ModuleCombo> Combos,
    OptimizeOutcome Outcome,
    long Checked,
    double ElapsedSeconds,
    OptimizeMode ModeUsed)
{
    /// <summary>Per-phase counters of the Normal search that produced the list (null for Exact / cancelled).</summary>
    public NormalStats? Normal { get; init; }
}

/// <summary>
/// Knobs of <see cref="NormalSearch"/>. <see cref="Default"/> is what ships; the proof tests also run a scaled-down
/// set (a pool far smaller than the inventory) so the local search, not the pool, has to find the best set.
/// Default measured on a synthetic 1,900-module bag (Release, one core, box ~75% busy with other work): all 1,900
/// in the mask 0.4-0.5 s with floors, ~0.8 s without; Attack mask only (635 candidates) 0.1-0.26 s. The polish
/// budget is what keeps the all-categories case near a second: a whole-inventory pair round is 10 x C(n,2) sets
/// (18M at 1,900), so past ~1,100 candidates the polish narrows its first incoming module (see PolishWidthFor).
/// </summary>
internal sealed record NormalTuning(
    int PoolSize,         // modules whose every 5-combination is enumerated
    int AttrReserve,      // best carriers of EVERY attr present, reserved in the pool
    int StartCount,       // best distinct pool combos the local search starts from
    int ShortlistSize,    // modules tried in pairs when no single swap improves
    int PolishCount,      // best local optima polished with pair swaps reaching the WHOLE inventory
    long PolishBudget,    // polish: sets per pair round. Every pair of the inventory while 10 x C(n,2) fits; past
                          // that, the first incoming module comes from the best budget/(10n) single-swap candidates
    int FocusLevel = 2)   // focus starts: 0 none, 1 one per attr, 2 also one per attr pair
{
    internal static readonly NormalTuning Default = new(
        PoolSize: 48, AttrReserve: 3, StartCount: 24, ShortlistSize: 32, PolishCount: 2, PolishBudget: 6_000_000);
}

/// <summary>What a Normal search did, per phase — logged on one line by <c>LogOptimize</c>.</summary>
internal sealed record NormalStats(
    int Candidates,
    int PoolSize,
    long PoolLeaves,
    int Starts,
    long SwapEvals,
    int Improvements,
    long PolishEvals,
    int PolishImprovements,
    double PoolMs,
    double SwapMs,
    double PolishMs);

/// <summary>
/// Live progress of a run: written by the worker thread in batches, read by
/// the UI thread (~5 Hz). Every field is a single Volatile read/write, so
/// there are no locks on the search's hot path. The fields are published
/// separately, so a reader may see e.g. a new <see cref="Checked"/> next to an
/// older <see cref="Matches"/> for one frame; that is fine for a progress bar.
/// </summary>
internal sealed class OptimizeProgress
{
    private long _checked;
    private long _total;
    private int _matches;
    private float _fraction;
    private int _isExact;

    /// <summary>Combinations (5-module leaves) examined so far in the current phase.</summary>
    public long Checked => Volatile.Read(ref _checked);

    /// <summary>
    /// Normal: C(pool, 5) plus an estimate of the sets the swaps will score (raised if the count passes it).
    /// Exact: -1 (unknown up front).
    /// </summary>
    public long Total => Volatile.Read(ref _total);

    /// <summary>Combinations that met every floor so far in the current phase.</summary>
    public int Matches => Volatile.Read(ref _matches);

    /// <summary>
    /// 0..1. Normal: by phase (pool 0-0.5 by sets enumerated, climbs 0.5-0.8 by starts done, then polish +
    /// harvest). Exact: share of the unpruned search space
    /// already finished, counted per first-pick branch (an estimate — pruned
    /// branches finish instantly, so it moves in uneven steps).
    /// </summary>
    public float Fraction01 => Volatile.Read(ref _fraction);

    /// <summary>True while the exact phase runs; false for Normal and after a fallback starts.</summary>
    public bool IsExact => Volatile.Read(ref _isExact) != 0;

    /// <summary>
    /// Test-only: called on the search thread after each <see cref="Report"/> with (checked, fraction), so a test can
    /// cancel at an exact point of the search instead of racing it from another thread (a poll lost that race on a
    /// busy CI runner: the run finished first and came back Completed). Null in the plugin, so a publish costs one
    /// null check — and publishes run every few thousand sets, never per set.
    /// </summary>
    internal Action<long, float>? ReportObserver { get; init; }

    /// <summary>Starts a phase: zeroes the counters and sets its total + kind.</summary>
    internal void Begin(long total, bool isExact)
    {
        Volatile.Write(ref _checked, 0);
        Volatile.Write(ref _matches, 0);
        Volatile.Write(ref _fraction, 0f);
        Volatile.Write(ref _total, total);
        Volatile.Write(ref _isExact, isExact ? 1 : 0);
    }

    /// <summary>
    /// Publishes a batch of worker-side counters. Normal's total is an estimate (local search stops when nothing
    /// improves), so a count past it raises the total instead of showing "120 / 100".
    /// </summary>
    internal void Report(long checkedCount, int matches, float fraction01)
    {
        if (checkedCount > Volatile.Read(ref _total) && Volatile.Read(ref _total) >= 0) Volatile.Write(ref _total, checkedCount);
        Volatile.Write(ref _checked, checkedCount);
        Volatile.Write(ref _matches, matches);
        Volatile.Write(ref _fraction, fraction01);
        ReportObserver?.Invoke(checkedCount, fraction01);
    }
}
