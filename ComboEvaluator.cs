using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Allocation-free leaf evaluation for the optimizer's search loops. Every
/// attr id seen in the module list (plus every target) gets a dense SLOT, each
/// module's parts are flattened to (slot, value) arrays once, and a running
/// per-slot sum is kept with <see cref="Add"/> / <see cref="Remove"/>. A leaf
/// then reads floors and scores straight from the int array — no Dictionary
/// per combination, which mattered in the old loop (two dictionary rebuilds
/// per leaf) and matters far more in Exact mode (millions of leaves).
///
/// The threshold power and the grand total are kept RUNNING as well: Add and
/// Remove adjust them for the (at most 3) slots a module touches, so
/// <see cref="Score"/> is O(1) instead of a walk over every attr slot. The
/// read-only <see cref="ScoreWith"/> / <see cref="MeetsFloorsWith"/> answer
/// "what if this module were added" without writing anything, which is how
/// the search loops score their innermost pick (about half the cost of
/// Add + Score + Remove). Together these let Normal enumerate a bigger pool
/// and run local search over the whole inventory inside the same budget.
///
/// Must stay result-identical to <see cref="CombatPower.Score"/> and
/// <see cref="ModuleOptimizerEngine.MeetsMinSums"/>; pinned by
/// <c>ComboEvaluator_matches_combat_power_and_floor_gate</c>.
/// One instance per run, used by one thread.
/// </summary>
internal sealed class ComboEvaluator
{
    // CombatPower's total map flattened to an array: index = total value. A
    // missing key reads as 0, exactly like the TryGetValue miss in
    // CombatPower.Score (incl. the 9-17 / 107-112 gaps and totals > 120).
    private static readonly int[] TotalAward = ToArray(CombatPower.TotalAttrPowerMap);

    // Threshold power by attr SUM (not rung): index 0..LadderTop, where
    // LadderTop is the last threshold (20) — every sum at or above it is
    // rung 6. Basic ladder at [0..LadderTop], special at [LadderLen..]. Sums
    // are clamped into range (a negative sum is rung 0 in LevelFor too).
    private static readonly int LadderTop = CombatPower.AttrThresholds[CombatPower.AttrThresholds.Length - 1];
    private static readonly int LadderLen = LadderTop + 1;
    private static readonly int[] Ladder = BuildLadder();

    // Module m's parts are [_partStart[m], _partStart[m+1]). Parts of one
    // module on the SAME attr are merged into one entry at build time (sums
    // are identical), so ScoreWith can read each slot's sum once.
    private readonly int[] _partStart;
    private readonly int[] _partSlot;
    private readonly int[] _partValue;
    private readonly int[] _partLadder;  // 0 (basic) or LadderLen (special), per part
    private readonly int[] _sums;        // running per-slot sum; the last slot is a never-touched 0
    private readonly int[] _modFloor;    // _modFloor[m * F + f] = module m's value in floor f's attr
    private readonly int[] _floorRead;   // slot each floor reads (the 0 slot for a non-target floor)
    private int _thresholdPower;         // running Σ ladder(sum) over all slots
    private int _total;                  // running grand total of every part value

    /// <summary>Slot of each DISTINCT target attr, in first-seen <c>targetIds</c> order.</summary>
    internal readonly int[] TargetSlots;

    /// <summary>The distinct target attr ids matching <see cref="TargetSlots"/>.</summary>
    internal readonly int[] TargetIds;

    /// <summary>
    /// Active floors (minSums value &gt; 0), ascending attr id. A floored attr
    /// that is not a target has slot -1 and reads as 0 — MeetsMinSums checks
    /// floors against the TARGET totals only.
    /// </summary>
    internal readonly int[] FloorSlots;

    /// <summary>Floor value per entry of <see cref="FloorSlots"/>.</summary>
    internal readonly int[] FloorValues;

    internal ComboEvaluator(IReadOnlyList<ModuleInfo> modules, IReadOnlyList<int> targetIds,
        IReadOnlyDictionary<int, int>? minSums)
    {
        var slotOf = new Dictionary<int, int>();
        var targets = new List<int>();
        foreach (var id in targetIds)
        {
            if (slotOf.ContainsKey(id)) continue;
            slotOf[id] = slotOf.Count;
            targets.Add(id);
        }

        var partCount = 0;
        foreach (var module in modules) partCount += module.Parts.Count;
        _partStart = new int[modules.Count + 1];
        var partSlot = new int[partCount];
        var partValue = new int[partCount];
        var p = 0;
        for (var m = 0; m < modules.Count; m++)
        {
            _partStart[m] = p;
            foreach (var part in modules[m].Parts)
            {
                if (!slotOf.TryGetValue(part.AttrId, out var slot))
                {
                    slot = slotOf.Count;
                    slotOf[part.AttrId] = slot;
                }
                var merged = false;
                for (var q = _partStart[m]; q < p && !merged; q++)
                {
                    if (partSlot[q] != slot) continue;
                    partValue[q] += part.Value;
                    merged = true;
                }
                if (merged) continue;
                partSlot[p] = slot;
                partValue[p] = part.Value;
                p++;
            }
        }
        _partStart[modules.Count] = p;
        _partSlot = partSlot[..p];
        _partValue = partValue[..p];

        var zeroSlot = slotOf.Count;
        _sums = new int[zeroSlot + 1];
        var slotLadder = new int[zeroSlot];
        foreach (var kv in slotOf) slotLadder[kv.Value] = CombatPower.SpecialAttrIds.Contains(kv.Key) ? LadderLen : 0;
        _partLadder = _partSlot.Select(slot => slotLadder[slot]).ToArray();

        TargetIds = targets.ToArray();
        TargetSlots = targets.Select(id => slotOf[id]).ToArray();

        var floors = minSums is null
            ? Array.Empty<KeyValuePair<int, int>>()
            : minSums.Where(kv => kv.Value > 0).OrderBy(kv => kv.Key).ToArray();
        FloorSlots = new int[floors.Length];
        FloorValues = new int[floors.Length];
        _floorRead = new int[floors.Length];
        var targetSet = new HashSet<int>(targets);
        for (var f = 0; f < floors.Length; f++)
        {
            FloorSlots[f] = targetSet.Contains(floors[f].Key) ? slotOf[floors[f].Key] : -1;
            FloorValues[f] = floors[f].Value;
            _floorRead[f] = FloorSlots[f] < 0 ? zeroSlot : FloorSlots[f];
        }
        _modFloor = new int[modules.Count * floors.Length];
        for (var m = 0; m < modules.Count; m++)
        {
            for (var f = 0; f < floors.Length; f++) _modFloor[m * floors.Length + f] = ValueAt(m, FloorSlots[f]);
        }
    }

    internal int ModuleCount => _partStart.Length - 1;

    /// <summary>Running sum for <paramref name="slot"/> (-1 reads as 0).</summary>
    internal int SumAt(int slot) => slot < 0 ? 0 : _sums[slot];

    /// <summary>Module <paramref name="module"/>'s value in <paramref name="slot"/> (-1 reads as 0).</summary>
    internal int ValueAt(int module, int slot)
    {
        if (slot < 0) return 0;
        var v = 0;
        for (var p = _partStart[module]; p < _partStart[module + 1]; p++)
        {
            if (_partSlot[p] == slot) v += _partValue[p];
        }
        return v;
    }

    internal void Add(int module)
    {
        var end = _partStart[module + 1];
        for (var p = _partStart[module]; p < end; p++)
        {
            var s = _partSlot[p];
            var v = _partValue[p];
            var ladder = _partLadder[p];
            var before = _sums[s];
            var after = before + v;
            _sums[s] = after;
            _thresholdPower += Ladder[ladder + Rung(after)] - Ladder[ladder + Rung(before)];
            _total += v;
        }
    }

    internal void Remove(int module)
    {
        var end = _partStart[module + 1];
        for (var p = _partStart[module]; p < end; p++)
        {
            var s = _partSlot[p];
            var v = _partValue[p];
            var ladder = _partLadder[p];
            var before = _sums[s];
            var after = before - v;
            _sums[s] = after;
            _thresholdPower += Ladder[ladder + Rung(after)] - Ladder[ladder + Rung(before)];
            _total -= v;
        }
    }

    /// <summary>MeetsMinSums over the current picks.</summary>
    internal bool MeetsFloors()
    {
        for (var f = 0; f < _floorRead.Length; f++)
        {
            if (_sums[_floorRead[f]] < FloorValues[f]) return false;
        }
        return true;
    }

    /// <summary>MeetsMinSums over the current picks plus <paramref name="module"/> (nothing is written).</summary>
    internal bool MeetsFloorsWith(int module)
    {
        var row = module * _floorRead.Length;
        for (var f = 0; f < _floorRead.Length; f++)
        {
            if (_sums[_floorRead[f]] + _modFloor[row + f] < FloorValues[f]) return false;
        }
        return true;
    }

    /// <summary>
    /// Summed floor shortfall over the current picks plus <paramref name="module"/>
    /// (-1 = none): 0 means every floor is met.
    /// </summary>
    internal int DeficitWith(int module)
    {
        var deficit = 0;
        var row = module < 0 ? -1 : module * _floorRead.Length;
        for (var f = 0; f < _floorRead.Length; f++)
        {
            var need = FloorValues[f] - _sums[_floorRead[f]] - (row < 0 ? 0 : _modFloor[row + f]);
            if (need > 0) deficit += need;
        }
        return deficit;
    }

    /// <summary>
    /// CombatPower.Score over the current picks, from the running threshold
    /// power and grand total (a slot whose sum is 0 contributes 0 to both, as
    /// in CombatPower.Score).
    /// </summary>
    internal int Score() => _thresholdPower + TotalPower(_total);

    /// <summary>
    /// <see cref="Score"/> as if <paramref name="module"/> were added, without
    /// adding it. Exact because a module's parts touch distinct slots (merged
    /// at build time).
    /// </summary>
    internal int ScoreWith(int module)
    {
        var power = _thresholdPower;
        var total = _total;
        var end = _partStart[module + 1];
        for (var p = _partStart[module]; p < end; p++)
        {
            var v = _partValue[p];
            var ladder = _partLadder[p];
            var before = _sums[_partSlot[p]];
            power += Ladder[ladder + Rung(before + v)] - Ladder[ladder + Rung(before)];
            total += v;
        }
        return power + TotalPower(total);
    }

    /// <summary>Copies the current target totals into <paramref name="dest"/> at <paramref name="offset"/>.</summary>
    internal void CopyTargetTotals(int[] dest, int offset)
    {
        for (var t = 0; t < TargetSlots.Length; t++) dest[offset + t] = _sums[TargetSlots[t]];
    }

    private static int TotalPower(int total) => (uint)total < (uint)TotalAward.Length ? TotalAward[total] : 0;

    // Sum → ladder index: below 0 reads as 0, at or above the top threshold
    // as the top (LevelFor is 6 for every sum >= 20).
    private static int Rung(int sum) => sum <= 0 ? 0 : sum >= LadderTop ? LadderTop : sum;

    private static int[] BuildLadder()
    {
        var ladder = new int[LadderLen * 2];
        for (var sum = 0; sum <= LadderTop; sum++)
        {
            var level = CombatPower.LevelFor(sum);
            if (level <= 0) continue;
            CombatPower.BasicAttrPowerMap.TryGetValue(level, out ladder[sum]);
            CombatPower.SpecialAttrPowerMap.TryGetValue(level, out ladder[LadderLen + sum]);
        }
        return ladder;
    }

    private static int[] ToArray(IReadOnlyDictionary<int, int> map)
    {
        var arr = new int[map.Keys.Max() + 1];
        foreach (var kv in map)
        {
            if (kv.Key >= 0) arr[kv.Key] = kv.Value;
        }
        return arr;
    }
}
