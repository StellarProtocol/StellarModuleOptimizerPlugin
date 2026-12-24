using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Results window ("Optimizer Results") — approved prototype A, state 3. ToolHeader with the live "best is +N over
/// what you wear" status, an EQUIPPED NOW panel (the worn set's score + its target-attribute totals as tags), then the
/// result cards in a fixed-height scroll (Plugin.Results.Card.cs), and the state panels at the bottom
/// (Plugin.Results.States.cs: calculating, cancelled, no results, and the Apply confirm / equipping / done / stopped
/// states). Built ONCE; element Funcs read cached state (Plugin.Results.Data.cs).
/// </summary>
public sealed partial class Plugin
{
    private const float CardListHeight = 380f;   // the scroll keeps this height whatever the card count (R14)

    private TextCache? _resultsStatus, _equippedHint, _fellBackText;

    // Which body the window shows. A search in flight hides the old cards; a cancelled search shows none.
    private bool ShowCards => !_searching && _haveOptimized && _combos.Count > 0;
    private bool ShowEmpty => !_searching && _haveOptimized && _combos.Count == 0;
    private bool ShowIdle => !_searching && !_searchCancelled && !_haveOptimized;

    private HudElement BuildResultsRoot()
    {
        _resultsStatus = new TextCache(ResultsStatusText);
        _equippedHint = new TextCache(() => _loc.TFormat("mo.equippedNow.hint", OptimizerText.Count(ComputeEquippedScore())));
        _fellBackText = new TextCache(() => _loc.TFormat("mo.results.exactFellBack", NumText(_runExactLimitS)));

        return new ColumnElement(new HudElement[]
        {
            ToolHeader(() => _loc.T("mo.results.header"), () => _resultsStatus.Get(_uiGen, _equippedGen),
                ResultsStatusColor),
            // Scoring counts every attribute, so a target with no minimum isn't required — say so when the shown run had
            // one (approved prototype modopt-targets-hint; the user kept the scoring and chose to explain it here).
            new ConditionalElement(() => ShowCards && _runHasFreeTarget,
                MutedLine(() => _loc.T("mo.results.rankedNote"))),
            new ConditionalElement(() => _invAvailable,
                SectionPanel(() => _loc.T("mo.equippedNow.caption"), () => _equippedHint.Get(_uiGen, _equippedGen),
                    TagRows(_liveTags, () => { EnsureLiveTags(); return _liveTags.Rows; },
                        (t) => EquippedTag(t), _ => false))),

            new ConditionalElement(() => ShowIdle,
                MutedLine(() => _loc.T("mo.results.clickOptimize"), TextAlign.Center)),
            new ConditionalElement(() => ShowCards, new ColumnElement(new HudElement[]
            {
                // Exact search ran out of time and Normal results are shown instead (amber, R8 "only my part").
                new ConditionalElement(() => _lastOutcome == OptimizeOutcome.ExactLimitFellBack,
                    new TextElement(() => _fellBackText.Get(_uiGen), Color: () => CautionTextOnPanel())),
                new ScrollElement(new ListElement(() => ShowCards ? _combos.Count : 0, BuildCards()) { Gap = 6f },
                    CardListHeight) { FixedHeight = true },
            }, Gap: 6f)),

            BuildStatePanels(),
        }, Gap: 8f);
    }

    // "● Best is +757 over what you wear · 10 combos" (green) or a muted line while there is nothing to compare.
    private string ResultsStatusText()
    {
        if (_searching) return _loc.T("mo.results.status.calculating");
        if (_searchCancelled) return _loc.T("mo.results.status.cancelled");
        if (!_haveOptimized) return _loc.T("mo.results.status.none");
        if (_combos.Count == 0) return _loc.T("mo.results.status.empty");
        var gain = _combos[0].Score - ComputeEquippedScore();
        return _loc.TFormat("mo.results.status.best", OptimizerText.Signed(gain), NumText(_combos.Count));
    }

    private ColorRgba ResultsStatusColor()
        => ShowCards && _combos[0].Score - ComputeEquippedScore() > 0 ? SuccessColor() : MutedColor();

    // Up to MaxTagRows horizontal lists of tags, packed by `layout` (Plugin.Results.Data.cs). Each row is a lazily built
    // Conditional, so a card with 3 targets builds one short row, not 8 × 8 tags.
    // `dim` (optional): that tag's text draws muted (a no-minimum target the set doesn't carry).
    private HudElement TagRows(TagLayout layout, Func<int> rows, Func<int, string> text, Func<int, bool> met,
        Func<int, bool>? dim = null)
    {
        var rowEls = new HudElement[MaxTagRows];
        for (var r = 0; r < MaxTagRows; r++)
        {
            var row = r;
            var slots = new HudElement[MaxTagsPerRow];
            for (var c = 0; c < MaxTagsPerRow; c++)
            {
                var col = c;
                slots[c] = Tag(() => text(layout.RowStart[row] + col), () => met(layout.RowStart[row] + col),
                    dim == null ? null : () => dim(layout.RowStart[row] + col));
            }
            rowEls[r] = new ConditionalElement(() => row < rows(),
                new ListElement(() => row < rows() ? layout.RowCount[row] : 0, slots) { Horizontal = true, Gap = TagGap });
        }
        return new ColumnElement(rowEls, Gap: TagGap);
    }
}
