using System;
using System.Collections.Generic;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Phases 2-4 of <see cref="NormalSearch"/>: best-improvement swaps over the whole inventory. Every move keeps the
/// running sums of <see cref="_eval"/> in step with <see cref="_cur"/>; the incoming module of a trial swap is only
/// read (ScoreWith / MeetsFloorsWith), so a scored set costs a few array reads and allocates nothing.
///
/// Why swaps and not a bigger pool: the score jumps at attr totals 16 and 20 (rung 5/6 = 167-448), so the best set
/// is often the pool's best set with one or two modules exchanged for carriers that finish some attr — modules that
/// rank nowhere in a pool-sized cut of 1,900. A single swap tries all of them (5 x n sets); a pair swap catches the
/// case where two new carriers are needed together to cross a rung (neither helps alone).
/// </summary>
internal sealed partial class NormalSearch
{
    // A climb stops after this many improving moves even if it could go on —
    // a guard, never reached in practice (each move strictly raises the score).
    private const int MaxMoves = 64;

    // Polish rounds per polished optimum (each round that improves climbs again).
    private const int MaxPolishRounds = 4;

    // Harvest: the best this-many kept sets get their neighbourhoods scored,
    // for at most this many passes (the list rarely changes after the first).
    // Capped so a huge topN (tests ask for 1,000,000) cannot blow the budget.
    private const int HarvestSets = 20;
    private const int MaxHarvestPasses = 4;

    private readonly int[] _swapBest;    // per candidate: best score seen swapping it in (this round)
    private readonly int[] _shortlist;   // pair-swap candidates, filled per round
    private int _shortCount;
    private int _improvements;
    private int _polishImprovements;

    // Every set a climb has stood on (start, then after each move). Best-
    // improvement moves depend only on the set, so a climb that reaches one of
    // these would retrace an earlier climb to the same optimum: it stops there.
    // Many focus starts converge, so this saves most of their final (failing,
    // most expensive) single + pair rounds.
    private readonly HashSet<(long, long)> _visited = new();
    private readonly int[] _keyBuf = new int[K];

    // Climb from `start`, then remember the local optimum for the polish.
    private void ClimbFrom(int[] start, TopComboCollector optima)
    {
        var score = Load(start);
        if (!_eval.MeetsFloors() && !Repair(ref score))
        {
            Unload();
            return;
        }
        if (Seen())
        {
            Unload();
            return;
        }
        _top.Offer(score, _cur, _eval);
        if (Climb(ref score) && !_cancelled) optima.Offer(score, _cur, _eval);
        Unload();
    }

    // Polish: single swaps (they also rank the candidates), then pair swaps
    // with one incoming module from the PolishWidth best single-swap
    // candidates and the other from the WHOLE inventory; climb again after
    // any improvement.
    private void PolishFrom(int[] start)
    {
        var score = Load(start);
        for (var round = 0; round < MaxPolishRounds && !_cancelled; round++)
        {
            if (SingleSwap(ref score))
            {
                _polishImprovements++;
                continue;
            }
            if (_cancelled) break;
            // A width covering the inventory means every pair (each scored once).
            var whole = _tuning.PolishWidth >= _n;
            if (!whole) BuildShortlist(_tuning.PolishWidth);
            if (!PairSwap(ref score, innerAll: true, outerAll: whole)) break;
            _polishImprovements++;
        }
        Unload();
    }

    // Closes the result list under swaps: each of the best HarvestSets kept
    // sets gets its single-swap and shortlist pair-swap neighbourhoods scored
    // and offered (scan only — nothing moves), and again for any set that
    // enters the list, until a pass finds nothing new. The climbs only offer
    // what they pass on their way up, so a near-best set one or two swaps
    // from the BEST set (rather than on a climb path) is found here.
    private void Harvest()
    {
        var done = new HashSet<(long, long)>();
        for (var pass = 0; pass < MaxHarvestPasses && !_cancelled; pass++)
        {
            var fresh = false;
            foreach (var set in _top.PicksBestFirst(HarvestSets))
            {
                var score = Load(set);
                if (done.Add(KeyOfCurrent()))
                {
                    fresh = true;
                    SingleSwap(ref score, apply: false);
                    if (!_cancelled)
                    {
                        BuildShortlist(_tuning.ShortlistSize);
                        PairSwap(ref score, innerAll: false, apply: false);
                    }
                }
                Unload();
                if (_cancelled) return;
            }
            if (!fresh) return;
        }
    }

    // False when the climb walked into a set an earlier climb already stood on
    // (its optimum is known), or was cancelled.
    private bool Climb(ref int score)
    {
        for (var move = 0; move < MaxMoves && !_cancelled; move++)
        {
            if (SingleSwap(ref score) || (!_cancelled && ShortlistPairSwap(ref score)))
            {
                _improvements++;
                if (Seen()) return false;
                continue;
            }
            return !_cancelled;
        }
        return !_cancelled;
    }

    private bool ShortlistPairSwap(ref int score)
    {
        BuildShortlist(_tuning.ShortlistSize);
        return PairSwap(ref score, innerAll: false);
    }

    // Marks the current set visited; true when it already was.
    private bool Seen() => !_visited.Add(KeyOfCurrent());

    // The current set as an order-free key (sorted indices, 16 bits each).
    private (long, long) KeyOfCurrent()
    {
        Array.Copy(_cur, _keyBuf, K);
        Array.Sort(_keyBuf);
        long a = 0, b = 0;
        for (var i = 0; i < K; i++)
        {
            if (i < 4) a |= (long)(ushort)_keyBuf[i] << (16 * i);
            else b |= (long)(ushort)_keyBuf[i] << (16 * (i - 4));
        }
        return (a, b);
    }

    // Best single swap: each of the K picks out, every other candidate in.
    // Also records, per candidate, the best score it reached (floors or not)
    // — the pair-swap shortlist is ranked by it.
    private bool SingleSwap(ref int score, bool apply = true)
    {
        Array.Fill(_swapBest, int.MinValue);
        int bestScore = score, bestP = -1, bestJ = -1;
        for (var p = 0; p < K; p++)
        {
            var outgoing = _cur[p];
            _eval.Remove(outgoing);
            for (var j = 0; j < _n; j++)
            {
                if (_inCombo[j]) continue;
                var s = _eval.ScoreWith(j);
                _evals++;
                if (s > _swapBest[j]) _swapBest[j] = s;
                if (!_eval.MeetsFloorsWith(j)) continue;
                _matches++;
                if (s > _top.Threshold) OfferWith(p, j, s);
                if (s > bestScore) { bestScore = s; bestP = p; bestJ = j; }
            }
            _cur[p] = outgoing;
            _eval.Add(outgoing);
            if (_evals >= _nextCheck) Tick();
            if (_cancelled) return false;
        }
        if (bestP < 0 || !apply) return false;
        Replace(bestP, bestJ);
        score = bestScore;
        return true;
    }

    // Offers the current picks with `incoming` at position p (its slot in the
    // running sums is empty): added for real only here, because the collector
    // copies the target totals out of the sums. Callers gate on Threshold, so
    // this runs a handful of times per round, not per scored set.
    private void OfferWith(int p, int incoming, int score)
    {
        var restore = _cur[p];
        _cur[p] = incoming;
        _eval.Add(incoming);
        _top.Offer(score, _cur, _eval);
        _eval.Remove(incoming);
        _cur[p] = restore;
    }

    // Shortlist for pair swaps: the `size` candidates (outside the set) whose
    // best single swap scored highest, ties by index. One insertion pass over
    // n into a fixed array.
    private void BuildShortlist(int size)
    {
        var cap = Math.Min(size, _shortlist.Length);
        _shortCount = 0;
        if (cap <= 0) return;
        for (var j = 0; j < _n; j++)
        {
            if (_inCombo[j]) continue;
            var v = _swapBest[j];
            if (_shortCount == cap && v <= _swapBest[_shortlist[cap - 1]]) continue;
            var pos = _shortCount < cap ? _shortCount++ : cap - 1;
            while (pos > 0 && _swapBest[_shortlist[pos - 1]] < v)
            {
                _shortlist[pos] = _shortlist[pos - 1];
                pos--;
            }
            _shortlist[pos] = j;
        }
    }

    // Best pair swap: each of the C(K,2) pick pairs out, then incoming module
    // a from the shortlist and b either later in the shortlist (climb) or
    // anywhere in the inventory (polish: shortlist x n x 10 sets, ~1.2M at
    // width 64 and n = 1,900; a pair inside the shortlist is scored twice
    // there — harmless, the result collector drops the repeat).
    private bool PairSwap(ref int score, bool innerAll, bool apply = true, bool outerAll = false)
    {
        int bestScore = score, bestP = -1, bestQ = -1, bestA = -1, bestB = -1;
        for (var p = 0; p < K - 1; p++)
        {
            for (var q = p + 1; q < K; q++)
            {
                int outP = _cur[p], outQ = _cur[q];
                _eval.Remove(outP);
                _eval.Remove(outQ);
                var outerCount = outerAll ? _n : _shortCount;
                for (var ia = 0; ia < outerCount; ia++)
                {
                    var a = outerAll ? ia : _shortlist[ia];
                    if (_inCombo[a]) continue;
                    _eval.Add(a);
                    _cur[p] = a;
                    _inCombo[a] = true;
                    var count = innerAll ? _n : _shortCount;
                    for (var ib = innerAll && !outerAll ? 0 : ia + 1; ib < count; ib++)
                    {
                        var b = innerAll ? ib : _shortlist[ib];
                        if (_inCombo[b]) continue;
                        _evals++;
                        if (!_eval.MeetsFloorsWith(b)) continue;
                        _matches++;
                        var s = _eval.ScoreWith(b);
                        if (s > _top.Threshold) OfferWith(q, b, s);
                        if (s > bestScore) { bestScore = s; bestP = p; bestQ = q; bestA = a; bestB = b; }
                    }
                    _inCombo[a] = false;
                    _eval.Remove(a);
                    if (_evals >= _nextCheck) Tick();
                    if (_cancelled) break;
                }
                _cur[p] = outP;
                _cur[q] = outQ;
                _eval.Add(outP);
                _eval.Add(outQ);
                if (_cancelled) return false;
            }
        }
        if (bestP < 0 || !apply) return false;
        Replace(bestP, bestA);
        Replace(bestQ, bestB);
        score = bestScore;
        return true;
    }

    // Start set misses a floor: single swaps that shrink the summed shortfall
    // (ties: the higher score) until it meets every floor. False when it gets
    // stuck — that start is dropped.
    private bool Repair(ref int score)
    {
        var deficit = _eval.DeficitWith(-1);
        for (var move = 0; move < MaxMoves && deficit > 0 && !_cancelled; move++)
        {
            int bestDeficit = deficit, bestScore = int.MinValue, bestP = -1, bestJ = -1;
            for (var p = 0; p < K; p++)
            {
                var outgoing = _cur[p];
                _eval.Remove(outgoing);
                for (var j = 0; j < _n; j++)
                {
                    if (_inCombo[j]) continue;
                    _evals++;
                    var d = _eval.DeficitWith(j);
                    if (d > bestDeficit || (d == bestDeficit && bestP < 0)) continue;
                    var s = _eval.ScoreWith(j);
                    if (d == bestDeficit && s <= bestScore) continue;
                    bestDeficit = d;
                    bestScore = s;
                    bestP = p;
                    bestJ = j;
                }
                _eval.Add(outgoing);
                if (_evals >= _nextCheck) Tick();
            }
            if (bestP < 0) return false;
            Replace(bestP, bestJ);
            deficit = bestDeficit;
        }
        score = _eval.Score();
        return deficit == 0 && !_cancelled;
    }

    private void Replace(int p, int incoming)
    {
        _eval.Remove(_cur[p]);
        _inCombo[_cur[p]] = false;
        _cur[p] = incoming;
        _inCombo[incoming] = true;
        _eval.Add(incoming);
    }

    private int Load(int[] picks)
    {
        for (var i = 0; i < K; i++)
        {
            _cur[i] = picks[i];
            _inCombo[picks[i]] = true;
            _eval.Add(picks[i]);
        }
        return _eval.Score();
    }

    private void Unload()
    {
        for (var i = 0; i < K; i++)
        {
            _inCombo[_cur[i]] = false;
            _eval.Remove(_cur[i]);
        }
    }
}
