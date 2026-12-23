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
/// Must stay result-identical to <see cref="CombatPower.Score"/> and
/// <see cref="ModuleOptimizerEngine.MeetsMinSums"/>; pinned by
/// <c>ComboEvaluator_matches_combat_power_and_floor_gate</c>.
/// One instance per run, used by one thread.
/// </summary>
internal sealed class ComboEvaluator
{
    // CombatPower's maps flattened to arrays: index = rung (1..6) or total
    // value. A missing key reads as 0, exactly like the TryGetValue miss in
    // CombatPower.Score (incl. the 9-17 / 107-112 gaps and totals > 120).
    private static readonly int[] BasicAward = ToArray(CombatPower.BasicAttrPowerMap);
    private static readonly int[] SpecialAward = ToArray(CombatPower.SpecialAttrPowerMap);
    private static readonly int[] TotalAward = ToArray(CombatPower.TotalAttrPowerMap);

    private readonly int[] _partStart;   // module m's parts are [_partStart[m], _partStart[m+1])
    private readonly int[] _partSlot;
    private readonly int[] _partValue;
    private readonly bool[] _slotSpecial;
    private readonly int[] _sums;        // running per-slot sum of the picked modules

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
        _partSlot = new int[partCount];
        _partValue = new int[partCount];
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
                _partSlot[p] = slot;
                _partValue[p] = part.Value;
                p++;
            }
        }
        _partStart[modules.Count] = p;

        _sums = new int[slotOf.Count];
        _slotSpecial = new bool[slotOf.Count];
        foreach (var kv in slotOf) _slotSpecial[kv.Value] = CombatPower.SpecialAttrIds.Contains(kv.Key);

        TargetIds = targets.ToArray();
        TargetSlots = targets.Select(id => slotOf[id]).ToArray();

        var floors = minSums is null
            ? Array.Empty<KeyValuePair<int, int>>()
            : minSums.Where(kv => kv.Value > 0).OrderBy(kv => kv.Key).ToArray();
        FloorSlots = new int[floors.Length];
        FloorValues = new int[floors.Length];
        var targetSet = new HashSet<int>(targets);
        for (var f = 0; f < floors.Length; f++)
        {
            FloorSlots[f] = targetSet.Contains(floors[f].Key) ? slotOf[floors[f].Key] : -1;
            FloorValues[f] = floors[f].Value;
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
        for (var p = _partStart[module]; p < _partStart[module + 1]; p++) _sums[_partSlot[p]] += _partValue[p];
    }

    internal void Remove(int module)
    {
        for (var p = _partStart[module]; p < _partStart[module + 1]; p++) _sums[_partSlot[p]] -= _partValue[p];
    }

    /// <summary>MeetsMinSums over the current picks.</summary>
    internal bool MeetsFloors()
    {
        for (var f = 0; f < FloorSlots.Length; f++)
        {
            if (SumAt(FloorSlots[f]) < FloorValues[f]) return false;
        }
        return true;
    }

    /// <summary>
    /// CombatPower.Score over the current picks. A slot whose sum is 0 adds
    /// nothing there either (rung 0, +0 to the total), so skipping it is exact.
    /// </summary>
    internal int Score()
    {
        var thresholdPower = 0;
        var total = 0;
        for (var s = 0; s < _sums.Length; s++)
        {
            var v = _sums[s];
            if (v == 0) continue;
            total += v;
            var level = CombatPower.LevelFor(v);
            if (level > 0) thresholdPower += (_slotSpecial[s] ? SpecialAward : BasicAward)[level];
        }
        var totalPower = total >= 0 && total < TotalAward.Length ? TotalAward[total] : 0;
        return thresholdPower + totalPower;
    }

    /// <summary>Copies the current target totals into <paramref name="dest"/> at <paramref name="offset"/>.</summary>
    internal void CopyTargetTotals(int[] dest, int offset)
    {
        for (var t = 0; t < TargetSlots.Length; t++) dest[offset + t] = _sums[TargetSlots[t]];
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
