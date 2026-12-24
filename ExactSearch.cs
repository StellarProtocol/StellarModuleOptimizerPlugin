using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Exact mode of <see cref="ModuleOptimizerEngine.Run"/>: finds the true
/// top-N (by combat power) of EVERY floor-meeting 5-combination of the
/// category-filtered inventory. Normal (pool + local search, see
/// <see cref="NormalSearch"/>) is a heuristic that matches a full search on
/// every case we test; this is the proof, at the price of minutes on loose floors.
///
/// Depth-first over the modules sorted by combined target-attr sum desc
/// (Uuid desc tiebreak), picking indices in increasing order, so leaves are
/// visited in lexicographic order over that sort (ties keep that order — see
/// <see cref="TopComboCollector"/>). A branch is cut as soon as, for some
/// floored attr, <c>current sum + best possible from the remaining picks &lt;
/// floor</c>. "Best possible" is the sum of the top-r values of that attr among
/// modules[i..n), precomputed per index (suffix top-k), so the bound is O(1)
/// per floor. Because that bound only shrinks as i grows, a failed bound ends
/// the whole loop at that depth, not just one branch.
///
/// Scoring is NOT used to prune (combat power is non-separable), so loose
/// floors leave a huge space: the caller's time limit then hands over to
/// Normal. Without any floor nothing prunes at all, which Run handles before
/// getting here.
/// </summary>
internal sealed class ExactSearch
{
    private const int K = ModuleOptimizerEngine.SlotCount;

    // Nodes between cancellation / time-limit checks and progress publishes.
    // 65,536 nodes is ~1 ms of search, so Cancel still feels instant.
    private const int CheckMask = 65536 - 1;

    private readonly ComboEvaluator _eval;
    private readonly TopComboCollector _top;
    private readonly int _n;
    private readonly int[] _floorSlots;
    private readonly int[] _floorValues;

    // Upper bounds per row group g, start index i, picks left r:
    // _bestFrom[g * _stride + i * (K + 1) + r] = sum of the r largest values
    // among modules[i.._n) — of floored attr g for g < F, of the combined
    // floored value for g == F (see BuildBestFrom).
    private readonly int[] _bestFrom;
    private readonly int _stride;   // (_n + 1) * (K + 1)

    // _modFloor[j * F + f] = module j's value in floored attr f. The last
    // pick reads its floors from here, so the ~99.99% of leaves that miss a
    // floor never touch the running sums (no Add/Remove over their parts).
    private readonly int[] _modFloor;

    private readonly int[] _picks = new int[K];
    private readonly OptimizeProgress _progress;
    private readonly CancellationToken _ct;
    private readonly long _deadline;
    private readonly double _branchDenominator;

    private long _nodes;
    private long _leaves;
    private long _matches;
    private double _fraction;
    private bool _stop;
    private bool _cancelled;

    private ExactSearch(List<ModuleInfo> sorted, OptimizeRequest req, OptimizeProgress progress,
        CancellationToken ct, long started)
    {
        _n = sorted.Count;
        _eval = new ComboEvaluator(sorted, req.TargetIds, req.MinSums);
        _top = new TopComboCollector(req.TopN, K, _eval.TargetIds.Length);
        _floorSlots = _eval.FloorSlots;
        _floorValues = _eval.FloorValues;
        _modFloor = new int[_n * _floorSlots.Length];
        for (var j = 0; j < _n; j++)
        {
            for (var f = 0; f < _floorSlots.Length; f++)
            {
                _modFloor[j * _floorSlots.Length + f] = _eval.ValueAt(j, _floorSlots[f]);
            }
        }
        _stride = (_n + 1) * (K + 1);
        _bestFrom = BuildBestFrom();
        _progress = progress;
        _ct = ct;
        _deadline = Deadline(started, req.ExactTimeLimitSeconds);
        _branchDenominator = ChooseD(_n, K);
    }

    /// <summary>
    /// Runs the exact search over the already category-filtered
    /// <paramref name="candidates"/>. Returns the result (Completed or
    /// Cancelled), or null when the time limit ran out — the caller then
    /// falls back to Normal.
    /// </summary>
    internal static OptimizeResult? Run(List<ModuleInfo> candidates, OptimizeRequest req,
        OptimizeProgress progress, CancellationToken ct, long started)
    {
        progress.Begin(-1, isExact: true);

        var targetSet = req.TargetIds.Count > 0 ? new HashSet<int>(req.TargetIds) : null;
        var sorted = candidates
            .OrderByDescending(m => PoolBuilder.SumForPrefilter(m, targetSet))
            .ThenByDescending(m => m.Uuid)
            .ToList();

        var search = new ExactSearch(sorted, req, progress, ct, started);
        if (sorted.Count >= K) search.Dfs(0, 0);

        if (search._cancelled) return ModuleOptimizerEngine.Cancelled(started, OptimizeMode.Exact, search._leaves);
        if (search._stop) return null;

        progress.Report(search._leaves, ModuleOptimizerEngine.ClampToInt(search._matches), 1f);
        return new OptimizeResult(
            search._top.ToCombos(sorted, search._eval.TargetIds), OptimizeOutcome.Completed,
            search._leaves, ModuleOptimizerEngine.ElapsedSeconds(started), OptimizeMode.Exact);
    }

    // Picks slot `depth` from [start, _n - r] where r = picks left including
    // this one. Recursion depth is K (5), and every array it touches is
    // preallocated, so a node costs no allocation.
    private void Dfs(int depth, int start)
    {
        var r = K - depth;
        var last = _n - r;
        for (var j = start; j <= last; j++)
        {
            if (!BoundHolds(j, r)) break;
            if ((_nodes++ & CheckMask) == 0 && ShouldStop()) return;

            _picks[depth] = j;
            if (r == 1)
            {
                Leaf(j);
                continue;
            }
            _eval.Add(j);
            Dfs(depth + 1, j + 1);
            _eval.Remove(j);
            if (_stop) return;

            if (depth == 0)
            {
                // First pick j is finished: its whole unpruned subtree,
                // C(n-1-j, K-1) of the C(n, K) leaves, is done.
                _fraction += ChooseD(_n - 1 - j, K - 1) / _branchDenominator;
                _progress.Report(_leaves, ModuleOptimizerEngine.ClampToInt(_matches), (float)Math.Min(1.0, _fraction));
            }
        }
    }

    // Last pick j on top of the 4 already in the running sums. Floors are
    // checked from _modFloor first; only a floor-meeting combo is added into
    // the sums to be scored (same result as Add + MeetsFloors, far cheaper).
    private void Leaf(int j)
    {
        _leaves++;
        var row = j * _floorSlots.Length;
        for (var f = 0; f < _floorSlots.Length; f++)
        {
            if (_eval.SumAt(_floorSlots[f]) + _modFloor[row + f] < _floorValues[f]) return;
        }

        _matches++;
        _eval.Add(j);
        _top.Offer(_eval.Score(), _picks, _eval);
        _eval.Remove(j);
    }

    // Can r more picks from modules[i..n) still lift every floored attr to
    // its floor? Two O(1)-per-floor tests: (1) each attr alone — its deficit
    // must fit in the r best values of that attr; (2) all attrs together — the
    // summed deficit must fit in the r best COMBINED floored values. (2) is
    // what makes the search fast: per-attr bests usually come from different
    // modules, and (1) alone assumes one pick can supply all of them at once.
    // A floor on a non-target attr (slot -1) has nothing to gain and fails.
    private bool BoundHolds(int i, int r)
    {
        var col = i * (K + 1) + r;
        var deficit = 0;
        for (var f = 0; f < _floorSlots.Length; f++)
        {
            var need = _floorValues[f] - _eval.SumAt(_floorSlots[f]);
            if (need > _bestFrom[f * _stride + col]) return false;
            if (need > 0) deficit += need;
        }
        return deficit <= _bestFrom[_floorSlots.Length * _stride + col];
    }

    private bool ShouldStop()
    {
        if (_ct.IsCancellationRequested)
        {
            _cancelled = true;
            _stop = true;
            return true;
        }
        if (Stopwatch.GetTimestamp() >= _deadline)
        {
            _stop = true;
            return true;
        }
        _progress.Report(_leaves, ModuleOptimizerEngine.ClampToInt(_matches), (float)Math.Min(1.0, _fraction));
        return false;
    }

    // One row group per floored attr f (value = the module's f value) plus a
    // last group g == F for the combined bound (value = the module's floored
    // values summed, each clipped at its floor — anything above a floor can
    // never cover another attr's deficit). Built backward: walking i from n-1
    // down to 0, keep the K largest values seen so far (sorted desc, seeded
    // with 0 — 0 never makes the bound too low, so it stays a valid upper
    // bound), and store their prefix sums for r = 0..K at row i.
    private int[] BuildBestFrom()
    {
        var floors = _floorSlots.Length;
        var best = new int[(floors + 1) * _stride];
        var topK = new int[K];
        for (var g = 0; g <= floors; g++)
        {
            Array.Clear(topK, 0, K);
            for (var i = _n - 1; i >= 0; i--)
            {
                var v = 0;
                if (g < floors)
                {
                    v = _modFloor[i * floors + g];
                }
                else
                {
                    for (var f = 0; f < floors; f++) v += Math.Min(_modFloor[i * floors + f], _floorValues[f]);
                }

                if (v > topK[K - 1])
                {
                    var pos = K - 1;
                    while (pos > 0 && topK[pos - 1] < v)
                    {
                        topK[pos] = topK[pos - 1];
                        pos--;
                    }
                    topK[pos] = v;
                }

                var row = g * _stride + i * (K + 1);
                for (var r = 1; r <= K; r++) best[row + r] = best[row + r - 1] + topK[r - 1];
            }
        }
        return best;
    }

    private static long Deadline(long started, double limitSeconds)
    {
        if (!(limitSeconds > 0)) return started; // 0, negative or NaN: stop at the first check
        var ticks = limitSeconds * Stopwatch.Frequency;
        return ticks >= long.MaxValue / 2.0 ? long.MaxValue : started + (long)ticks;
    }

    // C(n, k) as a double — C(1600, 5) ~ 8.7e13 is past what the progress
    // math needs exactly, and a double never overflows here.
    private static double ChooseD(int n, int k)
    {
        if (k < 0 || k > n) return 0;
        var result = 1.0;
        for (var i = 1; i <= k; i++) result = result * (n - k + i) / i;
        return result;
    }
}
