using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Results-window state panels (approved prototype A, states 4–9), each a SectionPanel at the bottom of the window
/// gated on live state: CALCULATING (progress bar, ≤ 5 Hz cached text, Cancel), CANCELLED, NO RESULTS (two variants),
/// and the Apply state machine — APPLY #n confirm (auto-cancel countdown), EQUIPPING (step bar; the changed-elsewhere
/// prompt is the same panel with an amber Caution Continue), DONE (check mark), STOPPED. The state-transition logic and
/// the async apply flow stay unchanged in Plugin.Apply.cs; this file only draws them.
/// </summary>
public sealed partial class Plugin
{
    // Label boxes (R10): the longest label in any shipped locale (estimated, check in game).
    private const float CancelLabelW  = 88f;    // "Cancel" / "Kanselahin" (fil) / "Continue" / "Magpatuloy"
    private const float AdjustLabelW  = 150f;   // "Adjust targets" / "Ayusin ang target" (fil) / "Sesuaikan target" (id)
    private const float ConfirmLabelW = 88f;    // "Confirm" / "Kumpirmahin" (fil) / "Dismiss"
    private const float AgainLabelW   = 120f;   // "Optimize again" / "Optimalkan lagi" (id)

    private TextCache? _applyCaption, _countdownText, _equipHint, _equipStepLine, _foreignLine, _doneLine, _stepHint;

    private HudElement BuildStatePanels()
    {
        _applyCaption = new TextCache(() => _loc.TFormat("mo.apply.caption", _applyComboIndex + 1));
        _countdownText = new TextCache(() => _loc.TFormat("mo.state.cancelsIn", _countdownShown));
        _equipHint = new TextCache(() => _loc.TFormat("mo.state.stepOf", RunningStep(), _applyPlan.Count));
        _equipStepLine = new TextCache(RunningStepLine);
        _foreignLine = new TextCache(() => _loc.TFormat("mo.state.foreignDetected", _applyStepIndex - 1));
        _doneLine = new TextCache(DoneLine);
        _stepHint = new TextCache(() => _loc.TFormat("mo.state.stepOfStopped", _failedStepNumber, Math.Max(1, _applyPlan.Count)));
        _needAtLeastText = new TextCache(() => _loc.TFormat("mo.results.needAtLeast", SlotCount));
        _matchingText = new TextCache(() => _loc.TFormat("mo.results.matching", OptimizerText.Count(_lastCandidateCount)));

        return new ColumnElement(new HudElement[]
        {
            new ConditionalElement(() => _searching, BuildCalculatingPanel()),
            new ConditionalElement(() => !_searching && _searchCancelled, SectionPanel(
                () => _loc.T("mo.state.cancelled.caption"), null,
                BoldLine(() => _loc.T("mo.state.cancelled"), TextColor),
                MutedLine(() => _loc.T("mo.state.cancelled.hint")),
                PillRow(NeutralButton(() => _loc.T("mo.results.adjustTargets"), OpenSetupFromResults, AdjustLabelW)))),
            new ConditionalElement(() => ShowEmpty, BuildEmptyPanel()),
            new ConditionalElement(() => _applyState == ApplyState.Confirm, SectionPanel(
                () => _applyCaption!.Get(_uiGen, _applyComboIndex), () => Countdown(ConfirmTimeoutS, _applyStateChangedAt),
                MutedLine(() => _confirmSummary),
                PillRow(PrimaryButton(() => _loc.T("mo.confirm"), ConfirmFromPanel, ConfirmLabelW),
                    NeutralButton(() => _loc.T("mo.cancel"), ResetApplyState, CancelLabelW)))),
            new ConditionalElement(() => _applyState == ApplyState.Running && !_foreignPrompt, SectionPanel(
                () => _loc.T("mo.state.equipping"), () => _equipHint!.Get(_uiGen, _applyStepIndex * 64 + _applyPlan.Count),
                ProgressBar(RunningFraction),
                MutedLine(() => _equipStepLine!.Get(_uiGen, _applyStepIndex * 64 + _applyPlan.Count)),
                PillRow(NeutralButton(() => _loc.T("mo.cancel"), CancelApply, CancelLabelW)))),
            new ConditionalElement(() => _applyState == ApplyState.Running && _foreignPrompt, SectionPanel(
                () => _loc.T("mo.state.equipping"), () => Countdown(ForeignChangeTimeoutS, _foreignPromptAt),
                BoldLine(() => _loc.T("mo.state.foreignChanged"), CautionTextOnPanel),
                MutedLine(() => _foreignLine!.Get(_uiGen, _applyStepIndex)),
                PillRow(CautionButton(() => _loc.T("mo.continue"), () => ResolveForeignPrompt(true), CancelLabelW),
                    NeutralButton(() => _loc.T("mo.cancel"), () => ResolveForeignPrompt(false), CancelLabelW)))),
            new ConditionalElement(() => _applyState == ApplyState.Done, SectionPanel(
                () => _loc.T("mo.state.done"), null,
                new RowElement(new HudElement[]
                {
                    new SpacerElement(0f, 20f),
                    CheckDot(),
                    new TextElement(() => _doneLine!.Get(_uiGen, _equippedGen), Color: () => SuccessText(), NoWrap: true,
                        FontSize: 14) { Bold = true, Ellipsize = true },
                    new SpacerElement(0f),
                }, Gap: 6f))),
            new ConditionalElement(() => _applyState == ApplyState.Failed, SectionPanel(
                () => _loc.T("mo.state.stopped"), () => _stepHint!.Get(_uiGen, _failedStepNumber * 64 + _applyPlan.Count),
                BoldLine(() => _failedSubLine, ErrorText),
                PillRow(NeutralButton(() => _loc.T("mo.dismiss"), ResetApplyState, ConfirmLabelW),
                    PrimaryButton(() => _loc.T("mo.reoptimize"), ReoptimizeFromFailed, AgainLabelW)))),
        }, Gap: 8f);
    }

    private HudElement BuildCalculatingPanel() => SectionPanel(
        () => _loc.T("mo.state.calculating"), () => _progElapsed,
        new RowElement(new HudElement[]
        {
            new CellElement(ProgressBar(() => _progFraction), Weight: 1f),
            new TextElement(() => _progPercent, Color: () => TextColor(), Width: 44f, Align: TextAlign.Right, NoWrap: true,
                FontSize: 13) { Bold = true },
        }, Gap: 8f),
        MutedLine(() => _progLine),
        PillRow(NeutralButton(() => _loc.T("mo.cancel"), CancelSearch, CancelLabelW)));

    private HudElement BuildEmptyPanel() => SectionPanel(
        () => _loc.T("mo.state.noResults"), null,
        new ConditionalElement(EmptyIsFloorProblem, new ColumnElement(new HudElement[]
        {
            BoldLine(() => _loc.T("mo.results.noCombo"), TextColor),
            MutedLine(() => _loc.T("mo.results.noCombo.hint")),
        }, Gap: 4f)),
        new ConditionalElement(() => !EmptyIsFloorProblem(), new ColumnElement(new HudElement[]
        {
            BoldLine(() => _needAtLeastText!.Get(_uiGen), TextColor),
            MutedLine(() => _matchingText!.Get(_uiGen, _lastCandidateCount)),
        }, Gap: 4f)),
        PillRow(NeutralButton(() => _loc.T("mo.results.adjustTargets"), OpenSetupFromResults, AdjustLabelW)));

    private TextCache? _needAtLeastText, _matchingText;

    private bool EmptyIsFloorProblem() => _hadMinSumFloors && _lastCandidateCount >= SlotCount;

    private HudElement BoldLine(Func<string> text, Func<ColorRgba> color) =>
        new TextElement(text, Color: () => color(), FontSize: 14) { Bold = true };

    // The house progress bar: a rounded 14 px capsule, accent fill on a recessed track, both theme-live + faded.
    private HudElement ProgressBar(Func<float> fraction) => new BarElement(fraction, default)
    {
        FillWidth = true, Height = 14f, CornerRadius = 7f,
        FillColorFn = () => Fill(AccentColor()),
        TrackColorFn = () => Fill(DisabledFill(PanelColor())),
    };

    private void ConfirmFromPanel()
    {
        if (_applyComboIndex >= 0 && _applyComboIndex < _combos.Count)
            OnApplyClicked(_applyComboIndex, _combos[_applyComboIndex]);
    }

    // "cancels in 2 s" — whole seconds, rebuilt only when the shown number changes.
    private int _countdownShown;

    private string Countdown(float window, float since)
    {
        _countdownShown = OptimizerText.CountdownSeconds(window, _services.Framework.TimeNow - since);
        return _countdownText!.Get(_countdownShown, _uiGen);
    }

    private int RunningStep()
        => Math.Clamp(_applyStepIndex, 1, Math.Max(1, _applyPlan.Count));

    private string RunningStepLine()
    {
        if (_applyStepIndex < 1 || _applyStepIndex > _applyPlan.Count) return "";
        var step = _applyPlan[_applyStepIndex - 1];
        var sub = step.Kind == StepKind.Install ? step.ModuleName : _loc.T("mo.footer.uninstall");
        return _loc.TFormat("mo.footer.slotStep", step.Slot, sub);
    }

    private float RunningFraction()
    {
        var total = _applyPlan.Count;
        return total == 0 ? 0f : (float)RunningStep() / total;
    }

    // "Equipped 3 slots. Score 4,274 (+757)". _appliedSlotCount (not CountSlots(_applyPlan)): a successful verify+retry
    // pass repoints _applyPlan at the smaller retry batch, so the main-plan slot count is snapshotted at StartApply.
    private string DoneLine()
    {
        var score = ComputeEquippedScore();
        return _loc.TFormat("mo.state.doneLine", _appliedSlotCount, OptimizerText.Count(score),
            OptimizerText.Signed(score - _preApplyEquippedScore));
    }
}
