using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.ModuleOptimizer;

/// <summary>Why the Optimize pill is recessed (one muted reason line under it), or <see cref="None"/> when it can run.</summary>
internal enum OptimizeBlock
{
    None,
    Calculating,
    NotInWorld,
    NoTargets,
    NoCategories,
    NotEnoughModules,
}

/// <summary>
/// Pure, UnityEngine-free decisions and number formatting behind the redesigned windows, kept out of the
/// <see cref="Plugin"/> partials so they are unit-tested without a live host (same isolation as
/// <see cref="ModuleOptimizerEngine"/>). Every formatter uses the invariant culture: the numbers sit inside
/// translated templates, and "1,638" must read the same in every language the plugin ships.
/// </summary>
internal static class OptimizerText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// The reason Optimize can't run right now, first match wins: a running search, then not in the world, no target
    /// attribute, no category turned on, and too few modules in the chosen categories.
    /// </summary>
    internal static OptimizeBlock PickBlock(bool searching, bool inWorld, int targetCount, int categoryMask,
        int modulesInMask, int slotCount)
    {
        if (searching) return OptimizeBlock.Calculating;
        if (!inWorld) return OptimizeBlock.NotInWorld;
        if (targetCount <= 0) return OptimizeBlock.NoTargets;
        if ((categoryMask & 7) == 0) return OptimizeBlock.NoCategories;
        if (modulesInMask < slotCount) return OptimizeBlock.NotEnoughModules;
        return OptimizeBlock.None;
    }

    /// <summary>A grouped count: 276363 → "276,363".</summary>
    internal static string Count(long n) => n.ToString("N0", Inv);

    /// <summary>
    /// A signed difference with an ASCII sign: +757, -3, +0. The game font draws the typographic minus (U+2212) blank,
    /// so the invariant "-" is used on purpose.
    /// </summary>
    internal static string Signed(long n) => n >= 0 ? "+" + n.ToString("N0", Inv) : n.ToString("N0", Inv);

    /// <summary>
    /// Progress percent, floored so it never shows 100% before the end. The exact search's fraction is an estimate
    /// (pruned branches finish instantly), so it is prefixed "~".
    /// </summary>
    internal static string Percent(float fraction01, bool estimate)
    {
        if (float.IsNaN(fraction01)) fraction01 = 0f;
        var pct = (int)MathF.Floor(Math.Clamp(fraction01, 0f, 1f) * 100f);
        return (estimate ? "~" : "") + pct.ToString(Inv) + "%";
    }

    /// <summary>Elapsed seconds with one decimal: 0.3, 12.0.</summary>
    internal static string Seconds(double seconds) => Math.Max(0d, seconds).ToString("0.0", Inv);

    /// <summary>Whole seconds left of a countdown, rounded UP so "cancels in 1 s" shows until the very end.</summary>
    internal static int CountdownSeconds(float window, float elapsed)
        => (int)MathF.Ceiling(MathF.Max(0f, window - elapsed));

    /// <summary>
    /// Estimated drawn width of one line of the 14 px body font, for packing attribute tags into rows. Coarse on
    /// purpose (the toolkit has no text measuring for plugins): Latin ≈ 8 px, CJK / Hangul ≈ 14 px, combining marks 0.
    /// Over-estimating only wraps a tag one row early; the row width budget keeps slack for the error.
    /// </summary>
    internal static float EstimateTextWidth(string text)
    {
        float w = 0f;
        foreach (var ch in text)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark) continue;
            w += ch >= 0x2E80 ? 14f : ch == ' ' ? 4f : 8f;
        }
        return w;
    }

    // ---- "No minimum" hint (Setup TARGETS) -----------------------------------
    // Scoring counts every attribute the same, so a target with no minimum does not steer the result (the #1 set can
    // show it at 0). The user kept the scoring and asked for the UI to say so (approved prototype modopt-targets-hint).

    /// <summary>
    /// Fills <paramref name="into"/> with the targets that have no minimum (absent, or 0 / negative), in target order,
    /// and returns how many there are.
    /// </summary>
    internal static int CollectTargetsWithoutMinimum(IReadOnlyList<int> targets, IReadOnlyDictionary<int, int> minSums,
        List<int> into)
    {
        into.Clear();
        foreach (var id in targets)
        {
            if (HasNoMinimum(minSums, id)) into.Add(id);
        }
        return into.Count;
    }

    /// <summary>True when <paramref name="attrId"/> has no minimum: no entry, or 0 / negative (= no floor).</summary>
    internal static bool HasNoMinimum(IReadOnlyDictionary<int, int> minSums, int attrId)
        => !minSums.TryGetValue(attrId, out var floor) || floor <= 0;

    /// <summary>The hint's catalog key for <paramref name="count"/> targets without a minimum; null = no hint.</summary>
    internal static string? NoMinimumHintKey(int count) => count switch
    {
        <= 0 => null,
        1 => "mo.targets.noMinimum.one",
        _ => "mo.targets.noMinimum.many",
    };

    // ---- "Also" chips (result cards) -----------------------------------------

    /// <summary>Lowest total an "Also" chip shows: rung 5 (16) — rungs 5 / 6 carry most of a set's score.</summary>
    internal static int AlsoMinTotal => CombatPower.AttrThresholds[4];

    /// <summary>
    /// The card's "Also" chips: the combo's NON-target attributes whose total is at least <see cref="AlsoMinTotal"/>,
    /// higher rung first, then higher total, then lower attr id; at most <paramref name="outIds"/>.Length of them.
    /// Writes ids and totals to the out arrays and returns the count.
    /// </summary>
    internal static int PickAlsoAttrs(IReadOnlyDictionary<int, int> totals, IReadOnlyCollection<int> targetIds,
        int[] outIds, int[] outTotals)
    {
        var count = 0;
        foreach (var kv in totals)
        {
            if (kv.Value < AlsoMinTotal || Contains(targetIds, kv.Key)) continue;
            // Insertion into the small sorted prefix; an item that sorts past the last kept slot is dropped.
            var pos = count;
            while (pos > 0 && AlsoBefore(kv.Key, kv.Value, outIds[pos - 1], outTotals[pos - 1])) pos--;
            if (pos >= outIds.Length) continue;
            var last = Math.Min(count, outIds.Length - 1);
            for (var j = last; j > pos; j--) { outIds[j] = outIds[j - 1]; outTotals[j] = outTotals[j - 1]; }
            outIds[pos] = kv.Key;
            outTotals[pos] = kv.Value;
            if (count < outIds.Length) count++;
        }
        return count;
    }

    private static bool AlsoBefore(int idA, int totalA, int idB, int totalB)
    {
        int rungA = CombatPower.LevelFor(totalA), rungB = CombatPower.LevelFor(totalB);
        if (rungA != rungB) return rungA > rungB;
        if (totalA != totalB) return totalA > totalB;
        return idA < idB;
    }

    private static bool Contains(IReadOnlyCollection<int> ids, int id)
    {
        foreach (var x in ids) if (x == id) return true;
        return false;
    }

    /// <summary>
    /// Greedy left-to-right packing of item widths into rows of at most <paramref name="maxWidth"/> (items separated
    /// by <paramref name="gap"/>), at most <paramref name="maxPerRow"/> per row and <paramref name="rowStart"/>.Length
    /// rows. Writes each row's first item index and item count; returns the number of rows used. An item wider than a
    /// row still gets a row of its own. Items past the last row are dropped.
    /// </summary>
    internal static int PackRows(IReadOnlyList<float> widths, float maxWidth, float gap, int maxPerRow,
        int[] rowStart, int[] rowCount)
    {
        var rows = 0;
        var used = 0f;
        for (var i = 0; i < widths.Count; i++)
        {
            var w = widths[i];
            var fits = rows > 0 && rowCount[rows - 1] < maxPerRow && used + gap + w <= maxWidth;
            if (fits)
            {
                rowCount[rows - 1]++;
                used += gap + w;
                continue;
            }
            if (rows == rowStart.Length) break;
            rowStart[rows] = i;
            rowCount[rows] = 1;
            used = w;
            rows++;
        }
        for (var r = rows; r < rowStart.Length; r++) { rowStart[r] = 0; rowCount[r] = 0; }
        return rows;
    }
}
