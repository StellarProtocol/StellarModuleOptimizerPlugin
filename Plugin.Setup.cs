using System.Collections.Generic;
using System.Text;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Domain.Inventory;
using Stellar.Abstractions.Services;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Setup window ("Module Optimizer") — approved prototype A, state 1 + 2. ToolHeader with the live inventory status,
/// then three SectionPanels: CATEGORIES (three on/off chips), TARGETS (one tile row per target attribute: name, an
/// optional minimum-total box, a round ✕; "+ Add attribute" opens an inline search + list), RESULTS (combos to show,
/// round -/+), and the full-width Primary Optimize pill — recessed with one muted reason line when it can't run
/// (<see cref="OptimizerText.PickBlock"/>). Built ONCE; element Funcs read cached state.
/// </summary>
public sealed partial class Plugin
{
    private const float MinSumInputW  = 44f;
    private const int   PickerRows    = 4;      // visible picker rows before it scrolls (prototype)
    // Label boxes, sized for the longest label in any shipped locale (R10; estimated at ~8 px per bold-13 Latin char,
    // check in game): "+ Dagdag katangian" (fil) / "+ Tambah atribut" (id) / "+ Add attribute".
    private const float AddAttrLabelW = 134f;
    private const float PickerAddW    = 64f;    // the muted "Add" at the right of a picker row ("Idagdag", "Tambah")

    // ---- Picker state -------------------------------------------------------
    private bool _pickerOpen;
    private string _pickerSearch = string.Empty;

    // Picker visible list: inventory AttrIds minus current targets, name-sorted, filtered by the search box. Rebuilt
    // on inventory change / target edit / search keystroke (Plugin.AttrNames.cs) so the picker Funcs index a cached
    // list rather than scanning + filtering the inventory each poll.
    private readonly List<int> _pickerVisible = new();

    private readonly HoverSlots _targetHover = new(MaxAttrSlots);
    private readonly HoverSlots _pickerHover = new(MaxAttrSlots);

    private TextCache? _setupStatus, _notEnoughText, _noMatchText, _noMinHint;

    // "No minimum" hint (approved prototype modopt-targets-hint): scoring counts every attribute, so a target with no
    // minimum doesn't steer the result. Rebuilt only when the targets / language (_uiGen) or a minimum (_minSumGen,
    // bumped by SetMinSum) change; the poll reads the cached string, "" = hidden.
    private int _minSumGen;
    private readonly List<int> _noMinTargets = new();

    private HudElement BuildSetupRoot()
    {
        _noMinHint = new TextCache(BuildNoMinimumHint);
        _setupStatus = new TextCache(() => _invAvailable
            ? _loc.TFormat("mo.setup.status", OptimizerText.Count(_invModuleCount), _invEquippedSlotCount, SlotCount)
            : _loc.T("mo.setup.notInWorld"));
        _notEnoughText = new TextCache(() => _loc.TFormat("mo.block.notEnough", SlotCount));
        _noMatchText = new TextCache(() => _loc.TFormat("mo.noMatch", _pickerSearch.Trim()));

        return new ColumnElement(new HudElement[]
        {
            ToolHeader(() => _loc.T("mo.window.title"), () => _setupStatus.Get(_uiGen),
                () => _invAvailable ? SuccessColor() : MutedColor()),
            SectionPanel(() => _loc.T("mo.cat.caption"), () => _loc.T("mo.cat.hint"),
                new RowElement(new HudElement[]
                {
                    CategoryChip("mo.cat.attack", ModuleCategory.Attack),
                    CategoryChip("mo.cat.assist", ModuleCategory.Assistant),
                    CategoryChip("mo.cat.defend", ModuleCategory.Defend),
                    new SpacerElement(0f),
                }, Gap: 6f)),
            SectionPanel(() => _loc.T("mo.targets.caption"), () => _loc.T("mo.targets.hint"), BuildTargetsBody()),
            SectionPanel(() => _loc.T("mo.resultsPanel.caption"), null,
                new RowElement(new HudElement[]
                {
                    FillEllipsized(new TextElement(() => _loc.T("mo.combosToShow"), Color: () => TextColor())),
                    RoundIconButton("-", () => SetTopN(_topN - 1)),
                    new TextElement(() => NumText(_topN), Color: () => TextColor(), Width: 26f, Align: TextAlign.Center,
                        NoWrap: true, FontSize: 14) { Bold = true, CenterCaps = true },
                    RoundIconButton("+", () => SetTopN(_topN + 1)),
                }, Gap: 6f)),
            PrimaryButton(() => _loc.T("mo.optimize"), StartSearch, 0f, () => CurrentBlock() == OptimizeBlock.None),
            new ConditionalElement(() => CurrentBlock() != OptimizeBlock.None,
                MutedLine(BlockReason, TextAlign.Center)),
        }, Gap: 8f);
    }

    private HudElement CategoryChip(string key, ModuleCategory category)
    {
        var bit = 1 << ((int)category - 1);
        return ToggleChip(() => _loc.T(key), () => (_categoryMask & bit) != 0,
            () => SetCategoryMaskBit(category, (_categoryMask & bit) == 0));
    }

    private string BlockReason() => CurrentBlock() switch
    {
        OptimizeBlock.Calculating => _loc.T("mo.block.calculating"),
        OptimizeBlock.NotInWorld => _loc.T("mo.block.notInWorld"),
        OptimizeBlock.NoTargets => _loc.T("mo.block.noTargets"),
        OptimizeBlock.NoCategories => _loc.T("mo.block.noCategories"),
        OptimizeBlock.NotEnoughModules => _notEnoughText!.Get(_uiGen),
        _ => string.Empty,
    };

    // ---- TARGETS ------------------------------------------------------------

    private HudElement BuildTargetsBody() => new ColumnElement(new HudElement[]
    {
        new ConditionalElement(() => !_invAvailable, MutedLine(() => _loc.T("mo.notInWorld"))),
        new ConditionalElement(() => _invAvailable && _invModuleCount == 0, new ColumnElement(new HudElement[]
        {
            MutedLine(() => _loc.T("mo.noModules")),
            MutedLine(() => _loc.T("mo.noModules.hint")),
        }, Gap: 2f)),
        new ConditionalElement(() => _invAvailable && _invModuleCount > 0, new ColumnElement(new HudElement[]
        {
            new ListElement(() => _targetIds.Count, BuildTargetRows()) { Gap = ListRowGap },
            // Theme Caution (amber) text, wrapping, between the rows and "+ Add attribute"; gone once every target has one.
            new ConditionalElement(() => NoMinimumHint().Length > 0,
                new TextElement(NoMinimumHint, Color: () => CautionTextOnPanel())),
            PillRow(OpenToggleButton(() => _loc.T(_pickerOpen ? "mo.addAttr.close" : "mo.addAttr.open"),
                () => _pickerOpen, TogglePicker, AddAttrLabelW)),
            new ConditionalElement(() => _pickerOpen, BuildPickerPanel()),
        }, Gap: 6f)),
    }, Gap: 6f);

    // One 28 px tile per target: [name … | min box | ✕]. The box keeps the RAW digits the player typed (Get returns the
    // cached number string, which equals what was typed once parsed), "min" placeholder when there is no floor.
    private HudElement[] BuildTargetRows()
    {
        var slots = new HudElement[MaxAttrSlots];
        for (var i = 0; i < MaxAttrSlots; i++)
        {
            var idx = i;
            int Id() => idx < _targetIds.Count ? _targetIds[idx] : 0;
            slots[i] = Tile(new RowElement(new HudElement[]
            {
                new SpacerElement(2f, TargetTileHeight),   // + the row gap = the 8 px left inset
                FillEllipsized(new TextElement(() => idx < _targetIds.Count ? ResolveAttrNameOrId(_targetIds[idx]) : "",
                    Color: () => TextColor())),
                new InputElement(
                    () => idx < _targetIds.Count ? MinSumDisplay(_targetIds[idx]) : "",
                    _ => { },
                    MinSumInputW,
                    OnChange: s => { if (idx < _targetIds.Count) SetMinSum(_targetIds[idx], ParseNonNegative(s)); })
                    { Placeholder = () => _loc.T("mo.targets.minPlaceholder") },
                RemoveIcon(_targetHover, idx, Id, () => { if (idx < _targetIds.Count) RemoveTarget(_targetIds[idx]); }),
            }, Gap: 6f));
        }
        return slots;
    }

    private string NoMinimumHint() => _noMinHint!.Get(_uiGen, _minSumGen);

    // "Life Wave has no minimum, …" / "Life Wave, Elite Strike have no minimum, …" — names joined with ", ".
    private string BuildNoMinimumHint()
    {
        var count = OptimizerText.CollectTargetsWithoutMinimum(_targetIds, _minSums, _noMinTargets);
        var key = OptimizerText.NoMinimumHintKey(count);
        if (key is null) return string.Empty;
        var names = new StringBuilder();
        foreach (var id in _noMinTargets)
        {
            if (names.Length > 0) names.Append(", ");
            names.Append(ResolveAttrNameOrId(id));
        }
        return _loc.TFormat(key, names.ToString());
    }

    // Current floor as display text ("" when none) — seeds the min-sum field. Cached number strings (no per-poll alloc).
    private string MinSumDisplay(int attrId)
        => _minSums.TryGetValue(attrId, out var v) && v > 0 ? NumText(v) : string.Empty;

    // Keep digits only; empty (or all-non-digit) → 0 (clears the floor).
    private static int ParseNonNegative(string s)
    {
        long value = 0;
        var any = false;
        foreach (var ch in s)
        {
            if (ch < '0' || ch > '9') continue;
            any = true;
            value = value * 10 + (ch - '0');
            if (value > int.MaxValue) return int.MaxValue;
        }
        return any ? (int)value : 0;
    }

    private void TogglePicker()
    {
        _pickerOpen = !_pickerOpen;
        if (_pickerOpen) _pickerSearch = string.Empty;
        RebuildPickerSource();
        BumpUi();
    }

    // Inline picker: search field, then up to PickerRows 26 px rows (scrolls past that; the viewport keeps its height
    // so the window doesn't jump while typing, R14). Click a row to add that attribute as a target.
    private HudElement BuildPickerPanel()
    {
        var slots = new HudElement[MaxAttrSlots];
        for (var i = 0; i < MaxAttrSlots; i++)
        {
            var idx = i;
            int Id() => idx < _pickerVisible.Count ? _pickerVisible[idx] : 0;
            slots[i] = new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
                {
                    new SpacerElement(2f, ListTileHeight),
                    FillEllipsized(new TextElement(() => idx < _pickerVisible.Count ? ResolveAttrNameOrId(_pickerVisible[idx]) : "",
                        Color: () => TextColor())),
                    new TextElement(() => _loc.T("mo.picker.add"), Color: () => MutedColor(), Width: PickerAddW,
                        Align: TextAlign.Right, NoWrap: true) { Ellipsize = true },
                    new SpacerElement(2f, ListTileHeight),
                }, Gap: 6f),
                OnClick: () => { if (idx < _pickerVisible.Count) AddTarget(_pickerVisible[idx]); })
                { Bare = true, OnHover = over => _pickerHover.Set(idx, Id(), over) })
            {
                FillColorFn = () => Fill(_pickerHover.Get(idx, Id()) ? HoverTileColor() : TileColor()),
                CornerRadius = TileRadius, PaddingX = 0f, PaddingY = 0f,
            };
        }

        return new ColumnElement(new HudElement[]
        {
            new RowElement(new HudElement[]
            {
                new CellElement(new InputElement(() => _pickerSearch, _ => { }, 200f,
                        OnChange: s => { _pickerSearch = s; RebuildPickerSource(); BumpUi(); })
                    { Placeholder = () => _loc.T("mo.search.placeholder") }, Weight: 1f),
            }, Gap: 0.01f),
            new ConditionalElement(() => !_services.GameData.IsAvailable, MutedLine(() => _loc.T("mo.loading"))),
            new ConditionalElement(() => _services.GameData.IsAvailable,
                new ScrollElement(new ListElement(() => _pickerVisible.Count, slots) { Gap = ListRowGap },
                    ListHeight(PickerRows)) { FixedHeight = true }),
            new ConditionalElement(() => _services.GameData.IsAvailable && _pickerVisible.Count == 0,
                MutedLine(() => _pickerSearch.Trim().Length > 0 ? _noMatchText!.Get(_uiGen) : _loc.T("mo.noAttrs"))),
        }, Gap: 6f);
    }
}
