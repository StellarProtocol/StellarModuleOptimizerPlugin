using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Display names for the module-attribute ID namespace (the IDs carried in
/// <c>ModNewAttr.ModParts</c> / <c>Mod.ModInfos[*].PartIds</c>). These IDs are
/// not present in the game's combat-attribute table (<c>IGameDataCombat</c>),
/// so the optimizer carries its own labels — mirroring the reference tool
/// StarResonanceAutoMod (<c>module_types.py</c> <c>MODULE_ATTR_NAMES_EN</c>).
/// <see cref="ResolveAttrName"/>/<see cref="ResolveAttrShort"/> consult the
/// game-data lookups first and fall back here; unmapped IDs render as
/// <c>#&lt;id&gt;</c>.
/// </summary>
public sealed partial class Plugin
{
    private static readonly IReadOnlyDictionary<int, string> ModuleAttrNames = new Dictionary<int, string>
    {
        [1110] = "Strength Boost",
        [1111] = "Agility Boost",
        [1112] = "Intellect Boost",
        [1113] = "Special Attack",
        [1114] = "Elite Strike",
        [1205] = "Healing Boost",
        [1206] = "Healing Enhance",
        [1307] = "Resistance",
        [1308] = "Armor",
        [1407] = "Cast Focus",
        [1408] = "Attack SPD",
        [1409] = "Crit Focus",
        [1410] = "Luck Focus",
        [2104] = "DMG Stack",
        [2105] = "Agile",
        [2204] = "Life Condense",
        [2205] = "First Aid",
        [2304] = "Final Protection",
        [2404] = "Life Wave",
        [2405] = "Life Steal",
        [2406] = "Team Luck&Crit",
    };

    // Module-attribute display name, or null if the ID is not a known module attr.
    private static string? ModuleAttrName(int attrId)
        => ModuleAttrNames.TryGetValue(attrId, out var name) ? name : null;

    // ---- Shared attribute-name helpers ---------------------------------------

    private string? ResolveAttrName(int attrId)
    {
        var name = _services.GameData.Combat.GetAttribute(attrId)?.Name;
        if (!string.IsNullOrEmpty(name)) return name;
        name = _services.GameData.Combat.GetAttributeProfile(attrId)?.Name;
        if (!string.IsNullOrEmpty(name)) return name;
        return ModuleAttrName(attrId);
    }

    // Compact attribute label for module part lines — short name if available.
    private string ResolveAttrShort(int attrId)
    {
        var info = _services.GameData.Combat.GetAttribute(attrId);
        if (info is { ShortName: { Length: > 0 } sn }) return sn;
        var name = info?.Name ?? _services.GameData.Combat.GetAttributeProfile(attrId)?.Name;
        if (string.IsNullOrEmpty(name)) name = ModuleAttrName(attrId);
        return string.IsNullOrEmpty(name) ? "#" + attrId.ToString(CultureInfo.InvariantCulture) : name!;
    }

    private string ResolveAttrNameOrId(int attrId)
    {
        var name = ResolveAttrName(attrId);
        if (!string.IsNullOrEmpty(name)) return name!;
        LogOrphanAttr(attrId);
        return "#" + attrId.ToString(CultureInfo.InvariantCulture);
    }

    // Union of all AttrIds in the inventory snapshot minus current targets, sorted
    // by resolved name and filtered by the search box. Cached in _pickerVisible;
    // rebuilt on inventory/target change + each search keystroke.
    private void RebuildPickerSource()
    {
        _pickerVisible.Clear();
        var seen = new HashSet<int>();
        var snap = _services.Inventory.GetModules();
        if (snap is not null)
        {
            foreach (var m in snap.Modules)
            {
                foreach (var p in m.Parts) seen.Add(p.AttrId);
            }
        }
        if (seen.Count == 0)
        {
            foreach (var id in _targetIds) seen.Add(id);
        }
        var trimmed = (_pickerSearch ?? string.Empty).Trim();
        foreach (var id in seen)
        {
            if (_targetIds.Contains(id)) continue;   // already a target
            if (trimmed.Length > 0)
            {
                var name = ResolveAttrName(id) ?? "#" + id.ToString(CultureInfo.InvariantCulture);
                if (name.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) < 0) continue;
            }
            _pickerVisible.Add(id);
        }
        _pickerVisible.Sort((a, b) => string.Compare(
            ResolveAttrName(a) ?? "#" + a, ResolveAttrName(b) ?? "#" + b,
            StringComparison.OrdinalIgnoreCase));
    }
}
