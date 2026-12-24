using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Normal mode of <see cref="ModuleOptimizerEngine.Run"/>: finds the best sets by combat power in well under a second
/// on a ~1,900-module inventory, matching a full search on every synthetic case we test (NormalVsBruteForceTests:
/// 800 cases, #1 and the whole top-10). Four phases on the caller's worker thread, all scoring through ONE
/// <see cref="ComboEvaluator"/> over the whole category-filtered inventory (indices are candidate indices
/// everywhere), with no allocation per scored set:
///
///   1. Pool — every 5-combination of a score-aware pool (<see cref="PoolBuilder.Build"/>), depth-first; the last
///      pick is only read (ScoreWith), so a leaf costs a few array reads. Every floor-passing leaf is offered to the
///      result; the best <see cref="NormalTuning.StartCount"/> are kept as starts.
///   2. Climb — from each pool start and from one FOCUS start per attr and per attr pair (<see cref="FocusStarts"/>),
///      best-improvement local search over the WHOLE inventory: swap one module for any other (5 x n sets); when no
///      single swap improves, swap two for a pair from a shortlist. Floors hold throughout (a set that misses one is
///      never accepted; a start that misses one is first repaired). A climb that reaches a set an earlier climb
///      stood on stops (it would retrace that climb).
///   3. Polish — the best <see cref="NormalTuning.PolishCount"/> local optima get a pair swap over the whole
///      inventory (two out, ANY two in: 10 x C(n, 2) sets — narrowed past ~1,100 candidates by
///      <see cref="NormalTuning.PolishBudget"/>), climbing again while it improves.
///   4. Harvest — the best kept sets get their single and pair neighbourhoods scored (nothing moves), so the list
///      holds the near-best sets around the best one, not only what the climbs passed.
///
/// The focus starts are what make it right (measured: without them a 16-module pool missed #1 in 26 of 800 cases,
/// with them 0): the score jumps when an attr total reaches 16/20, so the best sets are organised around the attrs
/// they push that far, and the pool's own best sets all share one focus. Every floor-passing set scored in ANY
/// phase is offered to a de-duplicating top-N. Swaps, shortlists and ties all walk indices in order, so the output
/// is deterministic. Cancellation is polled every ~4k scored sets (well under a millisecond).
/// </summary>
internal sealed partial class NormalSearch
{
    private const int K = ModuleOptimizerEngine.SlotCount;

    // Scored sets between cancellation checks / progress publishes.
    private const int CheckEvery = 4096;

    // C(K, 2): the pick pairs a pair swap takes out.
    private const long PairOuts = K * (K - 1) / 2;

    // Share of the progress bar per phase: the pool, then the climbs; polish + harvest get the rest.
    private const float PoolShare = 0.5f;
    private const float ClimbShare = 0.3f;

    private readonly List<ModuleInfo> _candidates;
    private readonly ComboEvaluator _eval;
    private readonly TopComboCollector _top;
    private readonly NormalTuning _tuning;
    private readonly OptimizeProgress _progress;
    private readonly CancellationToken _ct;
    private readonly int _n;

    private readonly int[] _cur = new int[K];   // the set being scored / climbed, candidate indices
    private readonly bool[] _inCombo;          // _inCombo[j]: j is in the climbed set
    private int[] _pool = Array.Empty<int>();
    private readonly int _polishWidth;        // see PolishWidthFor

    // Least-deficit pool set, the repair start when no pool set meets the floors.
    private readonly int[] _nearPicks = new int[K];
    private int _nearDeficit = int.MaxValue;

    private long _evals;           // sets scored in every phase = OptimizeResult.Checked
    private long _matches;         // of those, sets meeting every floor
    private long _nextCheck = CheckEvery;
    private bool _cancelled;
    private float _phaseBase;
    private float _phaseSpan;
    private double _phaseDone;     // 0..1 within the current phase

    private NormalSearch(List<ModuleInfo> candidates, OptimizeRequest req, OptimizeProgress progress,
        CancellationToken ct, NormalTuning tuning)
    {
        _candidates = candidates;
        _n = candidates.Count;
        _eval = new ComboEvaluator(candidates, req.TargetIds, req.MinSums);
        _top = new TopComboCollector(req.TopN, K, _eval.TargetIds.Length, unique: true);
        _tuning = tuning;
        _progress = progress;
        _ct = ct;
        _inCombo = new bool[_n];
        _swapBest = new int[_n];
        _polishWidth = PolishWidthFor(_n, tuning.PolishBudget);
        _shortlist = new int[Math.Max(K, Math.Min(_n, Math.Max(tuning.ShortlistSize, _polishWidth)))];
    }

    /// <summary>
    /// Runs the three phases over the already category-filtered <paramref name="candidates"/> (at least
    /// <see cref="K"/>). <paramref name="outcome"/> is passed through (Completed, or the Exact fallback reason).
    /// </summary>
    internal static OptimizeResult Run(List<ModuleInfo> candidates, OptimizeRequest req, OptimizeProgress progress,
        CancellationToken ct, long started, OptimizeOutcome outcome, NormalTuning tuning)
    {
        var search = new NormalSearch(candidates, req, progress, ct, tuning);
        var t0 = Stopwatch.GetTimestamp();
        search._pool = PoolBuilder.Build(candidates, req, tuning).ToArray();
        var poolLeaves = ModuleOptimizerEngine.Choose(search._pool.Length, K);
        progress.Begin(poolLeaves + search.EstimateSwapEvals(), isExact: false);

        // Phase 1: every set of the pool.
        var starts = new TopComboCollector(tuning.StartCount, K, search._eval.TargetIds.Length);
        search.BeginPhase(0f, PoolShare);
        search.PoolDfs(0, 0, starts, poolLeaves);
        if (search._cancelled) return ModuleOptimizerEngine.Cancelled(started, OptimizeMode.Normal, search._evals);
        var t1 = Stopwatch.GetTimestamp();

        // Phase 2: climb from the best pool sets — or, when none meets the floors, from the pool set closest to
        // meeting them, after a repair climb (a floor the inventory can reach must never come back "impossible").
        var startPicks = new List<int[]>(starts.PicksBestFirst());
        if (startPicks.Count == 0 && search._nearDeficit < int.MaxValue) startPicks.Add((int[])search._nearPicks.Clone());
        FocusStarts.AddTo(startPicks, candidates, tuning.FocusLevel);
        var optima = new TopComboCollector(tuning.PolishCount, K, search._eval.TargetIds.Length, unique: true);
        var climbEvals = search._evals;
        search.BeginPhase(PoolShare, ClimbShare);
        for (var s = 0; s < startPicks.Count && !search._cancelled; s++)
        {
            search._phaseDone = (double)s / startPicks.Count;
            search.ClimbFrom(startPicks[s], optima);
        }
        if (search._cancelled) return ModuleOptimizerEngine.Cancelled(started, OptimizeMode.Normal, search._evals);
        climbEvals = search._evals - climbEvals;
        var t2 = Stopwatch.GetTimestamp();

        // Phase 3: polish the best local optima with pair swaps over the whole inventory.
        var polishStarts = optima.PicksBestFirst();
        var polishEvals = search._evals;
        search.BeginPhase(PoolShare + ClimbShare, 1f - PoolShare - ClimbShare);
        for (var s = 0; s < polishStarts.Length && !search._cancelled; s++)
        {
            search._phaseDone = (double)s / polishStarts.Length;
            search.PolishFrom(polishStarts[s]);
        }
        if (!search._cancelled)
        {
            search._phaseDone = 0.9;
            search.Harvest();
        }
        if (search._cancelled) return ModuleOptimizerEngine.Cancelled(started, OptimizeMode.Normal, search._evals);
        polishEvals = search._evals - polishEvals;
        var t3 = Stopwatch.GetTimestamp();

        progress.Report(search._evals, ModuleOptimizerEngine.ClampToInt(search._matches), 1f);
        var stats = new NormalStats(
            candidates.Count, search._pool.Length, poolLeaves, startPicks.Count,
            climbEvals, search._improvements, polishEvals, search._polishImprovements,
            Ms(t0, t1), Ms(t1, t2), Ms(t2, t3));
        return new OptimizeResult(
            search._top.ToCombos(candidates, search._eval.TargetIds), outcome, search._evals,
            ModuleOptimizerEngine.ElapsedSeconds(started), OptimizeMode.Normal) { Normal = stats };
    }

    // Phase 1 walk: picks pool positions in increasing order (leaves in
    // lexicographic order over the pool), adding each pick into the running
    // sums once per node; the last pick is only read (MeetsFloorsWith /
    // ScoreWith), so a leaf writes nothing unless it is good enough to keep.
    private void PoolDfs(int depth, int start, TopComboCollector starts, long poolLeaves)
    {
        var last = _pool.Length - (K - depth);
        if (depth == K - 1)
        {
            for (var i = start; i <= last; i++)
            {
                var m = _pool[i];
                _evals++;
                if (_eval.MeetsFloorsWith(m))
                {
                    _matches++;
                    var score = _eval.ScoreWith(m);
                    if (score > _top.Threshold || score > starts.Threshold)
                    {
                        _cur[depth] = m;
                        _eval.Add(m);
                        _top.Offer(score, _cur, _eval);
                        starts.Offer(score, _cur, _eval);
                        _eval.Remove(m);
                    }
                }
                else if (_eval.FloorSlots.Length > 0)
                {
                    TrackNearMiss(depth, m);
                }
                if (_evals >= _nextCheck)
                {
                    _phaseDone = (double)_evals / poolLeaves;
                    Tick();
                    if (_cancelled) return;
                }
            }
            return;
        }

        for (var i = start; i <= last; i++)
        {
            var m = _pool[i];
            _cur[depth] = m;
            _eval.Add(m);
            PoolDfs(depth + 1, i + 1, starts, poolLeaves);
            _eval.Remove(m);
            if (_cancelled) return;
        }
    }

    // Floors missed by the current set + `m`: keep it if its summed shortfall
    // is the smallest so far (first one wins ties — enumeration order).
    private void TrackNearMiss(int depth, int m)
    {
        var deficit = _eval.DeficitWith(m);
        if (deficit >= _nearDeficit) return;
        _nearDeficit = deficit;
        Array.Copy(_cur, _nearPicks, K);
        _nearPicks[depth] = m;
    }

    private void BeginPhase(float start, float span)
    {
        _phaseBase = start;
        _phaseSpan = span;
        _phaseDone = 0;
    }

    // Cancellation + a progress publish; callers gate it on _nextCheck so it
    // runs every ~4k scored sets, never per set.
    private void Tick()
    {
        _nextCheck = _evals + CheckEvery;
        if (_ct.IsCancellationRequested)
        {
            _cancelled = true;
            return;
        }
        var fraction = _phaseBase + _phaseSpan * Math.Min(1.0, _phaseDone);
        _progress.Report(_evals, ModuleOptimizerEngine.ClampToInt(_matches), (float)fraction);
    }

    // Rough size of phases 2-3 for the progress total (it is raised if the
    // count passes it; the bar itself moves by phase, not by this): ~3 single-
    // swap rounds per start — pool starts plus up to 231 focus starts (21
    // attrs) — and one single + one pair round per polished optimum.
    private long EstimateSwapEvals()
    {
        long n = _n;
        var focus = _tuning.FocusLevel >= 2 ? 231 : _tuning.FocusLevel == 1 ? 21 : 0;
        var climbs = (long)(_tuning.StartCount + focus) * 3 * K * n;
        var polish = (long)_tuning.PolishCount * (K * n + Math.Min(_tuning.PolishBudget, PairOuts * n * (n - 1) / 2));
        return climbs + polish;
    }

    // Polish width for an n-module inventory: every pair (n) while the C(K,2) x C(n,2) sets of a whole-inventory
    // pair round fit the budget, else the most first-in candidates the budget pays for (each costs C(K,2) x n sets).
    // 6M sets: every pair up to ~1,100 modules (a one-category bag); ~315 first-in candidates at 1,900.
    internal static int PolishWidthFor(int n, long budget)
    {
        if (n <= K || PairOuts * n * (n - 1) / 2 <= budget) return n;
        return (int)Math.Clamp(budget / (PairOuts * n), K, n);
    }

    private static double Ms(long from, long to) => (to - from) * 1000d / Stopwatch.Frequency;
}
