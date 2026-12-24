using System;
using System.Globalization;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Cached UI text. Element Funcs are polled on every window refresh, so any string BUILT from catalog text and numbers
/// (a status line, a caption with a count, a countdown) is built once and kept until one of its inputs changes
/// (Plugin-Performance-Rules §7: no string building on the poll path). <see cref="_uiGen"/> is bumped on every event
/// that can change such text — language switch, inventory / target edits, a search starting or ending, an apply-state
/// step (<see cref="WatchApplyState"/>) — and each <see cref="TextCache"/> rebuilds lazily on the next poll that sees
/// a new key. Plain catalog lookups (<c>_loc.T</c>) don't allocate and are read directly.
/// </summary>
public sealed partial class Plugin
{
    private int _uiGen;

    private void BumpUi() => _uiGen++;

    private sealed class TextCache
    {
        private readonly Func<string> _build;
        private int _k1 = int.MinValue, _k2 = int.MinValue;
        private string _value = string.Empty;

        public TextCache(Func<string> build) { _build = build; }

        public string Get(int k1, int k2 = 0)
        {
            if (k1 == _k1 && k2 == _k2) return _value;
            _k1 = k1; _k2 = k2;
            _value = _build();
            return _value;
        }
    }

    // Small non-negative integers as strings, cached (the min-sum boxes and the combos-to-show number are polled).
    private static readonly string?[] _numText = new string?[1000];

    private static string NumText(int n)
    {
        if (n < 0 || n >= _numText.Length) return n.ToString(CultureInfo.InvariantCulture);
        return _numText[n] ??= n.ToString(CultureInfo.InvariantCulture);
    }

    private void OnLanguageChanged()
    {
        BumpUi();
        SnapshotComboStrings();   // slot labels and module fallbacks are catalog text
        RebuildDetails();
        RefreshProgressText(_services.Framework.TimeNow);
    }

    // The Apply state machine (Plugin.Apply.cs) changes its fields from many places, including async continuations.
    // Rather than touch that logic, watch the few fields its panels print and bump the text generation when one moves.
    private ApplyState _seenApplyState;
    private int _seenApplyStep, _seenApplyCombo, _seenPlanCount;
    private bool _seenForeign;

    private void WatchApplyState()
    {
        if (_seenApplyState == _applyState && _seenApplyStep == _applyStepIndex && _seenApplyCombo == _applyComboIndex
            && _seenForeign == _foreignPrompt && _seenPlanCount == _applyPlan.Count) return;
        _seenApplyState = _applyState;
        _seenApplyStep = _applyStepIndex;
        _seenApplyCombo = _applyComboIndex;
        _seenForeign = _foreignPrompt;
        _seenPlanCount = _applyPlan.Count;
        BumpUi();
    }
}
