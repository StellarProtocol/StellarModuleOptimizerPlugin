using System.Collections.Generic;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Results-window data snapshots, so element Funcs index cached strings instead of scanning the inventory or
/// formatting numbers on every poll: the equipped-set cache (score, per-attribute totals, worn uuids), the per-card
/// strings (rank, score, gain, target-total tags) built once per search, the tag row packing, and the one open card's
/// Details (module rows + Now / New / Change table).
/// </summary>
public sealed partial class Plugin
{
    // ---- Equipped-snapshot cache (no per-poll inventory scan) ---------------
    private bool _equippedCacheDirty = true;
    private int _equippedGen;                        // bumped on every rebuild → card gains re-derive
    private readonly Dictionary<long, ModuleInfo> _moduleByUuid = new();
    private readonly HashSet<long> _equippedUuids = new();
    private readonly Dictionary<int, int> _equippedTotals = new();   // every attr of the worn set
    private int _cachedEquippedSlotCount;
    private int _cachedEquippedScore;

    // Whether the last search ran with at least one active min-sum floor (picks the empty-state variant).
    private bool _hadMinSumFloors;

    private void RebuildEquippedCacheIfNeeded()
    {
        if (!_equippedCacheDirty) return;
        _equippedCacheDirty = false;
        _equippedGen++;
        BumpUi();

        _moduleByUuid.Clear();
        _equippedUuids.Clear();
        _equippedTotals.Clear();
        _cachedEquippedSlotCount = 0;
        _cachedEquippedScore = 0;

        var snap = _services.Inventory.GetModules();
        if (snap is not null)
        {
            foreach (var m in snap.Modules) _moduleByUuid[m.Uuid] = m;
        }

        var equipped = _services.Inventory.GetEquipped();
        if (equipped is null) return;
        _cachedEquippedSlotCount = equipped.ModuleUuidsBySlot.Count;
        var equippedModules = new List<ModuleInfo>(equipped.ModuleUuidsBySlot.Count);
        foreach (var uuid in equipped.ModuleUuidsBySlot.Values)
        {
            _equippedUuids.Add(uuid);
            if (_moduleByUuid.TryGetValue(uuid, out var mod)) equippedModules.Add(mod);
        }
        _cachedEquippedScore = CombatPower.ScoreCombo(equippedModules);
        AddParts(_equippedTotals, equippedModules);
    }

    private static void AddParts(Dictionary<int, int> totals, IEnumerable<ModuleInfo> modules)
    {
        foreach (var module in modules)
        {
            foreach (var part in module.Parts)
                totals[part.AttrId] = totals.TryGetValue(part.AttrId, out var v) ? v + part.Value : part.Value;
        }
    }

    private int ComputeEquippedScore()
    {
        RebuildEquippedCacheIfNeeded();
        return _cachedEquippedScore;
    }

    private bool IsAlreadyEquipped(ModuleCombo combo)
    {
        RebuildEquippedCacheIfNeeded();
        if (_cachedEquippedSlotCount == 0) return false;
        if (_cachedEquippedSlotCount != combo.Modules.Count) return false;
        foreach (var m in combo.Modules)
        {
            if (!_equippedUuids.Contains(m.Uuid)) return false;
        }
        return true;
    }

    private bool IsAlreadyEquippedRow(int idx) => idx < _combos.Count && IsAlreadyEquipped(_combos[idx]);

    // ---- Attribute tags: names packed into rows once, values per card -------
    // The toolkit has no wrapping flow layout, so the tags of a card are laid out as up to MaxTagRows horizontal lists.
    // Every card shows the SAME attributes (the search's targets) in the same order, so the packing is computed once per
    // search from the names (plus room for a 3-digit value) and shared by all cards; EQUIPPED NOW packs the live targets.
    private const int MaxTagRows = 8;
    private const int MaxTagsPerRow = 8;
    private const float TagRowWidth = 480f;   // card inner width ≈ 560 − 24 window pad − 18 card pad − scrollbar, + slack
    private const float TagGap = 4f;

    private sealed class TagLayout
    {
        public readonly int[] RowStart = new int[MaxTagRows];
        public readonly int[] RowCount = new int[MaxTagRows];
        public int Rows;
    }

    private readonly TagLayout _runTags = new();    // result cards (the search's target ids)
    private readonly TagLayout _liveTags = new();   // EQUIPPED NOW (the current target ids)
    private int _liveTagsGen = -1;
    private string[] _equippedTagText = System.Array.Empty<string>();

    private void PackTags(TagLayout layout, IReadOnlyList<int> ids)
    {
        var widths = new List<float>(ids.Count);
        foreach (var id in ids)
            widths.Add(OptimizerText.EstimateTextWidth(ResolveAttrNameOrId(id) + " 999") + 2f * 7f);
        layout.Rows = OptimizerText.PackRows(widths, TagRowWidth, TagGap, MaxTagsPerRow, layout.RowStart, layout.RowCount);
    }

    // EQUIPPED NOW tags follow the live targets + the worn set; re-derived when either (or the language) changes.
    private void EnsureLiveTags()
    {
        RebuildEquippedCacheIfNeeded();
        if (_liveTagsGen == _uiGen) return;
        _liveTagsGen = _uiGen;
        PackTags(_liveTags, _targetIds);
        _equippedTagText = new string[_targetIds.Count];
        for (var t = 0; t < _targetIds.Count; t++)
        {
            var id = _targetIds[t];
            _equippedTagText[t] = ResolveAttrNameOrId(id) + " " + NumText(_equippedTotals.TryGetValue(id, out var v) ? v : 0);
        }
    }

    // ---- Per-card strings (built once per search; gains re-derived when the worn set changes) ----
    private string[] _cardRank = System.Array.Empty<string>();
    private string[] _cardScore = System.Array.Empty<string>();
    private string[] _cardGain = System.Array.Empty<string>();
    private int[] _cardGainSign = System.Array.Empty<int>();
    private string[][] _cardTagText = System.Array.Empty<string[]>();
    private bool[][] _cardTagMet = System.Array.Empty<bool[]>();
    private int _cardGainGen = -1;

    private void SnapshotComboStrings()
    {
        var n = _combos.Count;
        _cardRank = new string[n];
        _cardScore = new string[n];
        _cardTagText = new string[n][];
        _cardTagMet = new bool[n][];
        PackTags(_runTags, _runTargetIds);
        for (var i = 0; i < n; i++)
        {
            var combo = _combos[i];
            _cardRank[i] = "#" + NumText(i + 1);
            _cardScore[i] = OptimizerText.Count(combo.Score);
            var tags = new string[_runTargetIds.Length];
            var met = new bool[_runTargetIds.Length];
            for (var t = 0; t < _runTargetIds.Length; t++)
            {
                var id = _runTargetIds[t];
                var value = combo.ProjectedAttrTotals.TryGetValue(id, out var v) ? v : 0;
                tags[t] = ResolveAttrNameOrId(id) + " " + NumText(value);
                met[t] = _runMinSums.TryGetValue(id, out var floor) && floor > 0 && value >= floor;
            }
            _cardTagText[i] = tags;
            _cardTagMet[i] = met;
        }
        _cardGainGen = -1;
        BumpUi();
    }

    private void EnsureCardGains()
    {
        RebuildEquippedCacheIfNeeded();
        if (_cardGainGen == _equippedGen && _cardGain.Length == _combos.Count) return;
        _cardGainGen = _equippedGen;
        var n = _combos.Count;
        _cardGain = new string[n];
        _cardGainSign = new int[n];
        for (var i = 0; i < n; i++)
        {
            var gain = _combos[i].Score - _cachedEquippedScore;
            _cardGain[i] = OptimizerText.Signed(gain);
            _cardGainSign[i] = gain > 0 ? 1 : gain < 0 ? -1 : 0;
        }
    }

    private string CardRank(int i) => i < _cardRank.Length ? _cardRank[i] : "";
    private string CardScore(int i) => i < _cardScore.Length ? _cardScore[i] : "";
    private string CardGain(int i) { EnsureCardGains(); return i < _cardGain.Length ? _cardGain[i] : ""; }
    private int CardGainSign(int i) { EnsureCardGains(); return i < _cardGainSign.Length ? _cardGainSign[i] : 0; }

    private string CardTag(int i, int t)
        => i < _cardTagText.Length && t < _cardTagText[i].Length ? _cardTagText[i][t] : "";

    private bool CardTagMet(int i, int t)
        => i < _cardTagMet.Length && t < _cardTagMet[i].Length && _cardTagMet[i][t];

    private string EquippedTag(int t) { EnsureLiveTags(); return t < _equippedTagText.Length ? _equippedTagText[t] : ""; }
}
