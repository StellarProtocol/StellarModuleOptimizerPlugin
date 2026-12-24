using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Extra local-search starts for <see cref="NormalSearch"/>, one per FOCUS: every attr present, and every pair of
/// attrs present. A focus start is the 5 best carriers of that attr (pair: of the two attrs' summed value), ties by
/// the module's total value, then candidate index.
///
/// Why: the score jumps when an attr total reaches 16 or 20 (rung 5/6 = 167-448), so the best sets are organised
/// around the one or two attrs they push that far. Starts taken only from the pool's best sets all share the same
/// focus and climb to the same few local optima; the best set is often around a different focus, three or more
/// swaps away. One start per focus gives the climb a foothold in every region of the space. 21 attrs make 231
/// starts — ~0.1 s of climbing on a 1,900-module inventory.
/// </summary>
internal static class FocusStarts
{
    private const int K = ModuleOptimizerEngine.SlotCount;

    /// <summary>
    /// Appends a start per single attr and per attr pair to <paramref name="starts"/>, skipping any set already in
    /// it. Candidate indices; deterministic (attrs ascending, then pairs in lexicographic order).
    /// </summary>
    internal static void AddTo(List<int[]> starts, List<ModuleInfo> candidates, int level)
    {
        var n = candidates.Count;
        if (n < K || level <= 0) return;
        var attrIds = candidates.SelectMany(m => m.Parts).Select(p => p.AttrId).Distinct().OrderBy(id => id).ToArray();
        var column = new Dictionary<int, int>(attrIds.Length);
        for (var a = 0; a < attrIds.Length; a++) column[attrIds[a]] = a;

        // values[a * n + m] = module m's value in attr a; total[m] = all parts.
        var values = new int[attrIds.Length * n];
        var total = new int[n];
        for (var m = 0; m < n; m++)
        {
            foreach (var part in candidates[m].Parts)
            {
                values[column[part.AttrId] * n + m] += part.Value;
                total[m] += part.Value;
            }
        }

        var seen = new HashSet<(long, long)>();
        foreach (var start in starts) seen.Add(Key(start));
        var best = new int[K];
        var keyOf = new int[K];
        for (var a = 0; a < attrIds.Length; a++)
        {
            for (var b = a; b < (level >= 2 ? attrIds.Length : a + 1); b++)
            {
                // b == a: the single-attr focus.
                var count = 0;
                for (var m = 0; m < n; m++)
                {
                    var v = values[a * n + m] + (b == a ? 0 : values[b * n + m]);
                    if (v <= 0) continue;
                    // Insertion into the K best by (focus value, total) desc; index asc on ties (m rises).
                    if (count == K && !Better(v, total[m], keyOf[K - 1], total[best[K - 1]])) continue;
                    var pos = count < K ? count++ : K - 1;
                    while (pos > 0 && Better(v, total[m], keyOf[pos - 1], total[best[pos - 1]]))
                    {
                        best[pos] = best[pos - 1];
                        keyOf[pos] = keyOf[pos - 1];
                        pos--;
                    }
                    best[pos] = m;
                    keyOf[pos] = v;
                }
                if (count < K) continue;   // fewer than K carriers: no full set to start from
                var start = (int[])best.Clone();
                if (seen.Add(Key(start))) starts.Add(start);
            }
        }
    }

    private static bool Better(int value, int total, int otherValue, int otherTotal)
        => value > otherValue || (value == otherValue && total > otherTotal);

    private static (long, long) Key(int[] picks)
    {
        var sorted = (int[])picks.Clone();
        Array.Sort(sorted);
        long a = 0, b = 0;
        for (var i = 0; i < sorted.Length; i++)
        {
            if (i < 4) a |= (long)(ushort)sorted[i] << (16 * i);
            else b |= (long)(ushort)sorted[i] << (16 * (i - 4));
        }
        return (a, b);
    }
}
