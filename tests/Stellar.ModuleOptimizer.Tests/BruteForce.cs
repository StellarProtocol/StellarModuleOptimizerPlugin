using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// The reference the proof tests compare Normal against: EVERY C(n, 5) set of an inventory, scored through one
/// <see cref="ComboEvaluator"/> (pinned to <see cref="CombatPower"/> by
/// <c>ComboEvaluator_matches_combat_power_and_floor_gate</c>). One pass serves several cases (target/floor sets):
/// the score does not depend on the targets, only the floor gate does, so each leaf is scored once and gated per case.
/// Floors are read against the case's TARGET totals, as <see cref="ModuleOptimizerEngine.MeetsMinSums"/> does.
/// Plain nested loops (one Add per level) and a score-before-floors reject keep it at a few ns per set.
/// </summary>
internal static class BruteForce
{
    /// <summary>Per case, the best <paramref name="topK"/> scores among floor-meeting sets, desc (empty = none).</summary>
    internal static int[][] TopScores(List<ModuleInfo> mods, NormalVsBruteForceTests.Case[] cases, int topK)
        => Run(mods, cases, topK, out _);

    /// <summary>As <see cref="TopScores"/>, plus per case one best set (module indices; null when none).</summary>
    internal static int[][] Run(List<ModuleInfo> mods, NormalVsBruteForceTests.Case[] cases, int topK, out int[]?[] bestSets)
    {
        var union = cases.SelectMany(c => c.Targets).Distinct().ToArray();
        var eval = new ComboEvaluator(mods, union, null);
        var caseCount = cases.Length;

        // Flat floor table: case c's floors are [floorStart[c], floorStart[c+1]).
        var slots = new List<int>();
        var values = new List<int>();
        var floorStart = new int[caseCount + 1];
        for (var c = 0; c < caseCount; c++)
        {
            floorStart[c] = slots.Count;
            foreach (var kv in cases[c].Floors.Where(kv => kv.Value > 0))
            {
                // A floor on a non-target attr reads as 0 (slot -1).
                slots.Add(cases[c].Targets.Contains(kv.Key) ? eval.TargetSlots[Array.IndexOf(eval.TargetIds, kv.Key)] : -1);
                values.Add(kv.Value);
            }
        }
        floorStart[caseCount] = slots.Count;
        var floorSlot = slots.ToArray();
        var floorValue = values.ToArray();
        // floorOf[f * n + m] = module m's value in flat floor f's attr: the last pick is only read (ScoreWith).
        var n = mods.Count;
        var floorOf = new int[floorSlot.Length * n];
        for (var f = 0; f < floorSlot.Length; f++)
        {
            for (var m = 0; m < n; m++) floorOf[f * n + m] = eval.ValueAt(m, floorSlot[f]);
        }

        var tops = new int[caseCount * topK];
        var counts = new int[caseCount];
        var best = new int[caseCount][];
        var bestScore = new int[caseCount];
        Array.Fill(bestScore, int.MinValue);
        var pick = new int[5];
        var minKept = int.MaxValue;   // lowest 10th-best over the FULL cases (MaxValue while none is full)

        for (var a = 0; a < n - 4; a++)
        {
            eval.Add(a);
            pick[0] = a;
            for (var b = a + 1; b < n - 3; b++)
            {
                eval.Add(b);
                pick[1] = b;
                for (var c = b + 1; c < n - 2; c++)
                {
                    eval.Add(c);
                    pick[2] = c;
                    for (var d = c + 1; d < n - 1; d++)
                    {
                        eval.Add(d);
                        pick[3] = d;
                        for (var e = d + 1; e < n; e++)
                        {
                            pick[4] = e;
                            var score = eval.ScoreWith(e);
                            // Fast path: at or below every FULL case's 10th best, only cases still filling are gated.
                            var high = score > minKept;
                            for (var k = 0; k < caseCount; k++)
                            {
                                var full = counts[k] == topK;
                                var row = k * topK;
                                if (full && (!high || score <= tops[row + topK - 1])) continue;
                                var ok = true;
                                for (var f = floorStart[k]; f < floorStart[k + 1] && ok; f++)
                                {
                                    ok = eval.SumAt(floorSlot[f]) + floorOf[f * n + e] >= floorValue[f];
                                }
                                if (!ok) continue;
                                var pos = full ? topK - 1 : counts[k]++;
                                while (pos > 0 && tops[row + pos - 1] < score)
                                {
                                    tops[row + pos] = tops[row + pos - 1];
                                    pos--;
                                }
                                tops[row + pos] = score;
                                minKept = MinKept(tops, counts, topK);
                                if (score > bestScore[k])
                                {
                                    bestScore[k] = score;
                                    best[k] = (int[])pick.Clone();
                                }
                            }
                        }
                        eval.Remove(d);
                    }
                    eval.Remove(c);
                }
                eval.Remove(b);
            }
            eval.Remove(a);
        }

        bestSets = best;
        var result = new int[caseCount][];
        for (var k = 0; k < caseCount; k++) result[k] = tops.Skip(k * topK).Take(counts[k]).ToArray();
        return result;
    }

    private static int MinKept(int[] tops, int[] counts, int topK)
    {
        var min = int.MaxValue;
        for (var k = 0; k < counts.Length; k++)
        {
            if (counts[k] < topK) continue;
            min = Math.Min(min, tops[k * topK + topK - 1]);
        }
        return min;
    }
}
