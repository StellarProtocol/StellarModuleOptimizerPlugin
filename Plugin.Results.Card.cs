using System.Collections.Generic;
using System.Text;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Domain.Inventory;
using Stellar.Abstractions.Services;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// One result card (Card colour, it sits on the window — R6): [#rank  score  gain … Details  Apply] over the card's
/// target-total tags (outlined green where that attribute has a minimum and reaches it; muted text for a no-minimum
/// target the set doesn't carry) and the "Also" row of strong non-target attributes. Details opens ONE card at a
/// time: the 5 modules as 26 px tiles, then a Now / New / Change table of every attribute the swap changes (this
/// replaces the old shared Preview panel and its "→", which the game font draws blank). The set you already wear shows
/// a check-mark picture + "Equipped" instead of Apply. Each card is wrapped in a lazily built Conditional, so only the
/// cards actually shown are ever built (top-N default 10 of 50 slots), and each Details block only once it is opened.
/// </summary>
public sealed partial class Plugin
{
    private const int MaxDetailRows = 24;          // attribute rows in the Details table (module attrs are ~21)
    private const float DetailsLabelW = 76f;       // "Details" / "รายละเอียด" / "Detalye"
    private const float ApplyLabelW = 84f;         // "Apply" / "Confirm" / "Kumpirmahin" (fil)
    private const float ApplyAreaW = ApplyLabelW + 2f * PillPadX;
    private const float NumColW = 64f;             // Now / New / Change columns, right-aligned

    private int _detailsRow = -1;                  // the card whose Details is open (-1 = none)

    // Details snapshot (rebuilt on open / inventory change / language change).
    private readonly string[] _detailSlot = new string[SlotCount];
    private readonly string[] _detailName = new string[SlotCount];
    private readonly string[] _detailParts = new string[SlotCount];
    private int _detailModCount;
    private readonly List<(string Name, string Now, string New, string Change, int Sign)> _detailRows = new();

    private HudElement[] BuildCards()
    {
        var slots = new HudElement[MaxComboSlots];
        for (var i = 0; i < MaxComboSlots; i++)
        {
            var idx = i;
            slots[i] = new ConditionalElement(() => idx < _combos.Count, new BubbleElement(new ColumnElement(new HudElement[]
            {
                new RowElement(new HudElement[]
                {
                    new TextElement(() => CardRank(idx), Color: () => TextColor(), Width: 30f, NoWrap: true, FontSize: 14)
                        { Bold = true },
                    new TextElement(() => CardScore(idx), Color: () => TextColor(), NoWrap: true, FontSize: 14) { Bold = true },
                    new TextElement(() => CardGain(idx), Color: () => GainColor(CardGainSign(idx), CardColor()),
                        NoWrap: true, FontSize: 14) { Bold = true },
                    new SpacerElement(0f),
                    OpenToggleButton(() => _loc.T("mo.card.details"), () => _detailsRow == idx, () => ToggleDetails(idx),
                        DetailsLabelW),
                    ApplyArea(idx),
                }, Gap: 8f),
                // Tags, then the "Also" row 4 px under them (hidden when the set has no strong non-target attribute, so
                // card heights differ — the list is a ListElement of Conditionals, not a fixed-pitch virtual list).
                new ColumnElement(new HudElement[]
                {
                    TagRows(_runTags, () => _runTags.Rows, t => CardTag(idx, t), t => CardTagMet(idx, t),
                        t => CardTagDim(idx, t)),
                    new ConditionalElement(() => CardAlsoCount(idx) > 0, AlsoRow(idx)),
                }, Gap: TagGap),
                new ConditionalElement(() => _detailsRow == idx, BuildDetails()),
            }, Gap: 6f))
            {
                FillColorFn = () => Fill(CardColor()), CornerRadius = TileRadius, PaddingX = 9f, PaddingY = 7f,
            });
        }
        return slots;
    }

    // [Also | chip chip chip]: a small regular muted label in a fixed 38 px box (RichEmoji = the regular TMP face, the
    // only regular-weight path that honours FontSize on Menu windows), then the chips (Plugin.Style.Blocks.cs AlsoChip).
    private HudElement AlsoRow(int idx)
    {
        var chips = new HudElement[MaxAlsoChips];
        for (var c = 0; c < MaxAlsoChips; c++)
        {
            var col = c;
            chips[c] = AlsoChip(() => CardAlso(idx, col));
        }
        return new RowElement(new HudElement[]
        {
            new TextElement(() => _loc.T("mo.card.also"), Color: () => MutedColor(), Width: AlsoLabelW, NoWrap: true,
                FontSize: 12) { RichEmoji = true, Ellipsize = true, CenterCaps = true },
            new ListElement(() => CardAlsoCount(idx), chips) { Horizontal = true, Gap = TagGap },
            new SpacerElement(0f),   // flexible: keeps the chips left-aligned
        }, Gap: TagGap);
    }

    private ColorRgba GainColor(int sign, ColorRgba surface) => sign > 0 ? Readable(SuccessColor(), surface)
        : sign < 0 ? Readable(ProblemText, surface) : MutedColor();

    // Apply (Primary; "Confirm" on the row being confirmed, recessed while another apply runs) or, for the set you
    // already wear, a check-mark dot + "Equipped" in green. Same fixed width either way, so nothing moves.
    private HudElement ApplyArea(int idx) => new CellElement(new ConditionalElement(
        () => IsAlreadyEquippedRow(idx) && !IsConfirmRow(idx),
        new RowElement(new HudElement[]
        {
            new SpacerElement(0f, PillHeight),
            CheckDot(),
            new TextElement(() => _loc.T("mo.card.equipped"), Color: () => Readable(SuccessColor(), CardColor()),
                NoWrap: true, FontSize: 13) { Bold = true, CenterCaps = true, Ellipsize = true },
        }, Gap: 4f, Justify: RowJustify.Center),
        PrimaryButton(() => _loc.T(IsConfirmRow(idx) ? "mo.confirm" : "mo.card.apply"),
            () => { if (idx < _combos.Count) OnApplyClicked(idx, _combos[idx]); }, ApplyLabelW,
            () => ApplyButtonEnabled(idx))), Width: ApplyAreaW);

    private bool IsConfirmRow(int idx) => _applyState == ApplyState.Confirm && _applyComboIndex == idx;

    // Every card freezes while an apply is being confirmed or running, except the row being confirmed.
    private bool ApplyButtonEnabled(int idx)
    {
        if (idx >= _combos.Count) return false;
        if (IsConfirmRow(idx)) return true;
        if (IsAlreadyEquipped(_combos[idx])) return false;
        var applyActive = _applyState is ApplyState.Confirm or ApplyState.Running;
        return !applyActive && _services.ModuleEquip.IsAvailable && _services.Inventory.IsAvailable;
    }

    // ---- Details ------------------------------------------------------------

    private void ToggleDetails(int idx)
    {
        _detailsRow = _detailsRow == idx ? -1 : idx;
        RebuildDetails();
    }

    // Built once per card (lazily, on its first open); reads the shared snapshot of whichever card is open.
    private HudElement BuildDetails()
    {
        var mods = new HudElement[SlotCount];
        for (var s = 0; s < SlotCount; s++)
        {
            var si = s;
            mods[s] = Tile(new RowElement(new HudElement[]
            {
                new SpacerElement(2f, ListTileHeight),
                // 66: "スロット 5" (ja) at bold 13.
                new TextElement(() => _detailSlot[si] ?? "", Color: () => MutedColor(), Width: 66f, NoWrap: true,
                    FontSize: 13) { Bold = true, Ellipsize = true },
                new TextElement(() => _detailName[si] ?? "", Color: () => TextColor(), NoWrap: true),
                FillEllipsized(new TextElement(() => _detailParts[si] ?? "", Color: () => MutedColor())),
                new SpacerElement(2f, ListTileHeight),
            }, Gap: 6f));
        }

        var rows = new HudElement[MaxDetailRows];
        for (var k = 0; k < MaxDetailRows; k++)
        {
            var ki = k;
            rows[k] = Tile(DetailRow(
                FillEllipsized(new TextElement(() => ki < _detailRows.Count ? _detailRows[ki].Name : "", Color: () => TextColor())),
                () => ki < _detailRows.Count ? _detailRows[ki].Now : "",
                () => ki < _detailRows.Count ? _detailRows[ki].New : "",
                () => ki < _detailRows.Count ? _detailRows[ki].Change : "",
                () => TextColor(),
                () => GainColor(ki < _detailRows.Count ? _detailRows[ki].Sign : 0, TileColor()), false));
        }

        return new ColumnElement(new HudElement[]
        {
            new ListElement(() => _detailModCount, mods) { Gap = ListRowGap },
            new ConditionalElement(() => _detailRows.Count > 0, new ColumnElement(new HudElement[]
            {
                DetailRow(FillEllipsized(new TextElement(() => _loc.T("mo.attribute"), Color: () => MutedColor(),
                        FontSize: 12) { Bold = true }),
                    () => _loc.T("mo.details.now"), () => _loc.T("mo.details.new"), () => _loc.T("mo.details.change"),
                    () => MutedColor(), () => MutedColor(), true),
                new ListElement(() => _detailRows.Count, rows) { Gap = ListRowGap },
            }, Gap: 2f)),
        }, Gap: 6f);
    }

    // [name … | Now | New | Change] with right-aligned fixed number columns; the header row is bold 12 muted text.
    private static HudElement DetailRow(HudElement name, System.Func<string> now, System.Func<string> nu,
        System.Func<string> change, System.Func<ColorRgba> valueColor, System.Func<ColorRgba> changeColor, bool header)
    {
        float h = header ? 18f : ListTileHeight;
        TextElement Num(System.Func<string> text, System.Func<ColorRgba> color, bool bold) =>
            new TextElement(text, Color: () => color(), Width: NumColW, Align: TextAlign.Right, NoWrap: true,
                FontSize: header ? 12 : 14) { Bold = bold || header };
        return new RowElement(new HudElement[]
        {
            new SpacerElement(2f, h),
            name,
            Num(now, valueColor, false),
            Num(nu, valueColor, false),
            Num(change, changeColor, true),
            new SpacerElement(2f, h),
        }, Gap: 6f);
    }

    private void RebuildDetails()
    {
        _detailRows.Clear();
        _detailModCount = 0;
        if (_detailsRow < 0 || _detailsRow >= _combos.Count) return;
        RebuildEquippedCacheIfNeeded();
        var combo = _combos[_detailsRow];

        _detailModCount = System.Math.Min(SlotCount, combo.Modules.Count);
        for (var s = 0; s < _detailModCount; s++)
        {
            var m = combo.Modules[s];
            _detailSlot[s] = _loc.TFormat("mo.details.slot", s + 1);
            _detailName[s] = ModuleLabel(m);
            _detailParts[s] = PartsLine(m);
        }

        // Attributes the swap changes: the search's targets first (in their order), then the rest by id.
        var projected = new Dictionary<int, int>();
        AddParts(projected, combo.Modules);
        var ids = new List<int>(_runTargetIds);
        var rest = new SortedSet<int>(_equippedTotals.Keys);
        rest.UnionWith(projected.Keys);
        foreach (var id in rest) if (!ids.Contains(id)) ids.Add(id);
        foreach (var id in ids)
        {
            var now = _equippedTotals.TryGetValue(id, out var c) ? c : 0;
            var nu = projected.TryGetValue(id, out var p) ? p : 0;
            if (now == nu) continue;
            _detailRows.Add((ResolveAttrNameOrId(id), NumText(now), NumText(nu), OptimizerText.Signed(nu - now),
                nu > now ? 1 : -1));
            if (_detailRows.Count >= MaxDetailRows) break;
        }
        BumpUi();
    }

    // Game modules usually carry an empty Name — fall back to the category ("Attack Module").
    private string ModuleLabel(ModuleInfo m)
    {
        if (!string.IsNullOrEmpty(m.Name)) return m.Name;
        return m.Category switch
        {
            ModuleCategory.Attack => _loc.T("mo.module.attack"),
            ModuleCategory.Assistant => _loc.T("mo.module.assist"),
            _ => _loc.T("mo.module.defend"),
        };
    }

    // Apply-plan label (Plugin.Apply.cs BuildPlan) for a module with no name: its parts, so the EQUIPPING line still
    // tells two modules of the same category apart.
    private string DescribeModule(ModuleInfo module) => PartsLine(module);

    // "Life Wave 10 · Crit Focus 6" — every part of the module.
    private string PartsLine(ModuleInfo module)
    {
        var sb = new StringBuilder();
        foreach (var part in module.Parts)
        {
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(ResolveAttrShort(part.AttrId)).Append(' ').Append(part.Value);
        }
        return sb.ToString();
    }
}
