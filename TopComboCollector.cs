using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Keeps the best <c>topN</c> combinations seen so far without storing every
/// match: a binary min-heap whose root is the WORST kept entry. Order is score
/// desc, then discovery order asc — so the result equals
/// <c>matches.OrderByDescending(score).Take(topN)</c> over the matches in the
/// order they were offered (LINQ's OrderBy is stable), which is what the old
/// collect-everything loop returned.
///
/// Entries live in flat, growable arrays (picks as module indices, target
/// totals as ints); <see cref="ModuleCombo"/> objects are only built once, in
/// <see cref="ToCombos"/>. A full collector rejects an offer with a single
/// compare and no writes, so the hot path allocates nothing. In unique mode
/// (Normal's local search reaches the same set from different starts) an
/// accepted offer is also keyed by its sorted picks and a repeat is dropped;
/// the key work only happens for offers that would be kept.
/// One instance per run, used by one thread.
/// </summary>
internal sealed class TopComboCollector
{
    private const int InitialCapacity = 64;

    private readonly int _topN;
    private readonly int _k;
    private readonly int _targetCount;
    private int _capacity;
    private int _count;
    private long _nextSeq;

    // Entry storage, indexed by entry id (0.._count-1); the heap orders ids.
    private int[] _scores;
    private long[] _seqs;
    private int[] _picks;    // _k per entry
    private int[] _totals;   // _targetCount per entry
    private int[] _heap;

    // Unique mode (Normal's local search re-visits the same 5-set from
    // different starts): the canonical (sorted) key of every ACCEPTED entry.
    // An evicted key may stay here — harmless, since the kept-worst score
    // only ever rises, so an evicted set can never be accepted again anyway.
    private readonly HashSet<ComboKey>? _seen;
    private readonly int[] _canon;

    internal TopComboCollector(int topN, int k, int targetCount, bool unique = false)
    {
        if (unique && k > 8) throw new ArgumentOutOfRangeException(nameof(k), "unique keys pack at most 8 picks");
        _seen = unique ? new HashSet<ComboKey>() : null;
        _canon = new int[k];
        _topN = Math.Max(0, topN);
        _k = k;
        _targetCount = targetCount;
        _capacity = Math.Min(_topN, InitialCapacity);
        _scores = new int[_capacity];
        _seqs = new long[_capacity];
        _picks = new int[_capacity * k];
        _totals = new int[_capacity * targetCount];
        _heap = new int[_capacity];
    }

    /// <summary>
    /// Offers a floor-passing combination. <paramref name="picks"/> holds the
    /// first <c>k</c> module indices; target totals are copied from
    /// <paramref name="eval"/>. Every offer consumes a discovery sequence
    /// number, kept or not, so tie order follows offer order.
    /// </summary>
    internal void Offer(int score, int[] picks, ComboEvaluator eval)
    {
        var seq = _nextSeq++;
        if (_topN == 0) return;

        // Full: a later offer never beats an equal score (its seq is larger),
        // so it must score strictly higher than the worst kept entry. This
        // single compare is the whole cost of a rejected offer.
        var full = _count >= _topN;
        if (full && score <= _scores[_heap[0]]) return;

        // Unique mode stores the sorted picks, so equal sets compare equal.
        if (_seen is not null)
        {
            Array.Copy(picks, _canon, _k);
            for (var i = 1; i < _k; i++)
            {
                var v = _canon[i];
                var j = i - 1;
                while (j >= 0 && _canon[j] > v) { _canon[j + 1] = _canon[j]; j--; }
                _canon[j + 1] = v;
            }
            if (!_seen.Add(KeyOf(_canon))) return;
            picks = _canon;
        }

        int id;
        if (!full)
        {
            if (_count == _capacity) Grow();
            id = _count;
            _heap[_count] = id;
            _count++;
            Write(id, score, seq, picks, eval);
            SiftUp(_count - 1);
            return;
        }

        id = _heap[0];
        Write(id, score, seq, picks, eval);
        SiftDown(0);
    }

    /// <summary>Kept entries so far.</summary>
    internal int Count => _count;

    /// <summary>
    /// Score a new offer must BEAT to be kept: the worst kept score once full,
    /// <see cref="int.MinValue"/> while there is still room.
    /// </summary>
    internal int Threshold => _count >= _topN && _topN > 0 ? _scores[_heap[0]] : int.MinValue;

    /// <summary>
    /// The kept entries' picks, best first, into a fresh <c>count x k</c>
    /// array (local-search starts; built once per run, not per leaf).
    /// </summary>
    internal int[][] PicksBestFirst(int max = int.MaxValue)
    {
        var order = SortedIds();
        var result = new int[Math.Min(order.Length, Math.Max(0, max))][];
        for (var r = 0; r < result.Length; r++)
        {
            result[r] = new int[_k];
            Array.Copy(_picks, order[r] * _k, result[r], 0, _k);
        }
        return result;
    }

    // Packs up to 8 sorted indices (each < 65,536 — far above any inventory)
    // into two longs.
    private static ComboKey KeyOf(int[] sorted)
    {
        long a = 0, b = 0;
        for (var i = 0; i < sorted.Length; i++)
        {
            var v = (long)(ushort)sorted[i];
            if (i < 4) a |= v << (16 * i);
            else b |= v << (16 * (i - 4));
        }
        return new ComboKey(a, b);
    }

    private readonly record struct ComboKey(long A, long B);

    private int[] SortedIds()
    {
        var order = new int[_count];
        for (var i = 0; i < _count; i++) order[i] = i;
        Array.Sort(order, (a, b) => IsWorse(a, b) ? 1 : IsWorse(b, a) ? -1 : 0);
        return order;
    }

    /// <summary>Materializes the kept entries, best first.</summary>
    internal List<ModuleCombo> ToCombos(IReadOnlyList<ModuleInfo> modules, int[] targetIds)
    {
        var order = SortedIds();
        var combos = new List<ModuleCombo>(_count);
        foreach (var id in order)
        {
            var picked = new ModuleInfo[_k];
            for (var i = 0; i < _k; i++) picked[i] = modules[_picks[id * _k + i]];
            var totals = new Dictionary<int, int>(_targetCount);
            for (var t = 0; t < _targetCount; t++) totals[targetIds[t]] = _totals[id * _targetCount + t];
            combos.Add(new ModuleCombo(picked, _scores[id], totals));
        }
        return combos;
    }

    private void Write(int id, int score, long seq, int[] picks, ComboEvaluator eval)
    {
        _scores[id] = score;
        _seqs[id] = seq;
        Array.Copy(picks, 0, _picks, id * _k, _k);
        eval.CopyTargetTotals(_totals, id * _targetCount);
    }

    // a ranks below b: lower score, or equal score and discovered later.
    private bool IsWorse(int a, int b)
        => _scores[a] < _scores[b] || (_scores[a] == _scores[b] && _seqs[a] > _seqs[b]);

    private void SiftUp(int i)
    {
        while (i > 0)
        {
            var parent = (i - 1) / 2;
            if (!IsWorse(_heap[i], _heap[parent])) return;
            (_heap[i], _heap[parent]) = (_heap[parent], _heap[i]);
            i = parent;
        }
    }

    private void SiftDown(int i)
    {
        while (true)
        {
            var worst = i;
            var left = 2 * i + 1;
            var right = left + 1;
            if (left < _count && IsWorse(_heap[left], _heap[worst])) worst = left;
            if (right < _count && IsWorse(_heap[right], _heap[worst])) worst = right;
            if (worst == i) return;
            (_heap[i], _heap[worst]) = (_heap[worst], _heap[i]);
            i = worst;
        }
    }

    // Doubling growth, capped at topN, so a huge topN (tests use 1,000,000)
    // costs memory only for entries that actually arrive.
    private void Grow()
    {
        _capacity = (int)Math.Min(_topN, Math.Max(InitialCapacity, (long)_capacity * 2));
        Array.Resize(ref _scores, _capacity);
        Array.Resize(ref _seqs, _capacity);
        Array.Resize(ref _picks, _capacity * _k);
        Array.Resize(ref _totals, _capacity * _targetCount);
        Array.Resize(ref _heap, _capacity);
    }
}
