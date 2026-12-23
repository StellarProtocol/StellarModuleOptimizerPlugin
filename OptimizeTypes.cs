using System.Collections.Generic;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>Search strategy for <see cref="ModuleOptimizerEngine.Run"/>.</summary>
internal enum OptimizeMode
{
    /// <summary>Prefilter to a 40-module pool, then brute-force every 5-combo of it.</summary>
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
    OptimizeMode ModeUsed);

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

    /// <summary>Normal: C(pool, 5). Exact: -1 (unknown up front).</summary>
    public long Total => Volatile.Read(ref _total);

    /// <summary>Combinations that met every floor so far in the current phase.</summary>
    public int Matches => Volatile.Read(ref _matches);

    /// <summary>
    /// 0..1. Normal: Checked / Total. Exact: share of the unpruned search space
    /// already finished, counted per first-pick branch (an estimate — pruned
    /// branches finish instantly, so it moves in uneven steps).
    /// </summary>
    public float Fraction01 => Volatile.Read(ref _fraction);

    /// <summary>True while the exact phase runs; false for Normal and after a fallback starts.</summary>
    public bool IsExact => Volatile.Read(ref _isExact) != 0;

    /// <summary>Starts a phase: zeroes the counters and sets its total + kind.</summary>
    internal void Begin(long total, bool isExact)
    {
        Volatile.Write(ref _checked, 0);
        Volatile.Write(ref _matches, 0);
        Volatile.Write(ref _fraction, 0f);
        Volatile.Write(ref _total, total);
        Volatile.Write(ref _isExact, isExact ? 1 : 0);
    }

    /// <summary>Publishes a batch of worker-side counters.</summary>
    internal void Report(long checkedCount, int matches, float fraction01)
    {
        Volatile.Write(ref _checked, checkedCount);
        Volatile.Write(ref _matches, matches);
        Volatile.Write(ref _fraction, fraction01);
    }
}
