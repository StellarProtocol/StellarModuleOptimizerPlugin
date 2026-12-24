using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Seeded, realistic-looking module inventories for the Normal-vs-brute-force proof tests and the timing runs.
/// Modules have 1-3 parts on distinct attrs drawn from <see cref="CombatPower.BasicAttrIds"/> ∪
/// <see cref="CombatPower.SpecialAttrIds"/>; each category has a few "home" attrs that are 5x as common as the rest,
/// so some attrs are plentiful and others scarce (as in a real bag). Part values are 1..10 skewed low (mean ~4.6),
/// like real module rolls. Same seed → same inventory, byte for byte.
/// </summary>
internal static class SyntheticInventory
{
    internal static readonly ModuleCategory[] Categories =
        { ModuleCategory.Attack, ModuleCategory.Assistant, ModuleCategory.Defend };

    // Home attrs per category (index matches Categories).
    private static readonly int[][] Home =
    {
        new[] { 1110, 1114, 1408, 1409, 2104, 2404 },
        new[] { 1112, 1205, 1206, 1407, 2205, 2406 },
        new[] { 1111, 1307, 1308, 1410, 2204, 2304 },
    };

    internal static readonly int[] AllAttrs =
        CombatPower.BasicAttrIds.Concat(CombatPower.SpecialAttrIds).OrderBy(a => a).ToArray();

    private const int HomeWeight = 5;

    /// <summary>
    /// <paramref name="count"/> modules from <paramref name="rnd"/>. Uuids start at <paramref name="firstUuid"/>
    /// and rise by one, so the snapshot is independent of other tests minting uuids in parallel.
    /// </summary>
    internal static List<ModuleInfo> Generate(Random rnd, int count, long firstUuid = 1, ModuleCategory[]? categories = null)
    {
        var cats = categories ?? Categories;
        var mods = new List<ModuleInfo>(count);
        for (var i = 0; i < count; i++)
        {
            var cat = cats[rnd.Next(cats.Length)];
            var home = Home[Array.IndexOf(Categories, cat)];
            var roll = rnd.NextDouble();
            var partCount = roll < 0.15 ? 1 : roll < 0.5 ? 2 : 3;
            var parts = new List<ModulePart>(partCount);
            var used = new HashSet<int>();
            while (parts.Count < partCount)
            {
                var attr = PickAttr(rnd, home);
                if (!used.Add(attr)) continue;
                parts.Add(new ModulePart(attr, $"attr{attr}", Value(rnd)));
            }
            var uuid = firstUuid + i;
            mods.Add(new ModuleInfo(uuid, 1000, $"m{uuid}", 5, cat, parts));
        }
        return mods;
    }

    private static int PickAttr(Random rnd, int[] home)
    {
        var total = AllAttrs.Length + home.Length * (HomeWeight - 1);
        var pick = rnd.Next(total);
        if (pick < AllAttrs.Length) return AllAttrs[pick];
        return home[(pick - AllAttrs.Length) / (HomeWeight - 1)];
    }

    // 1..10, skewed low: high rolls are rare, as on real modules.
    private static int Value(Random rnd) => Math.Min(10, 1 + (int)(10 * Math.Pow(rnd.NextDouble(), 1.4)));
}
