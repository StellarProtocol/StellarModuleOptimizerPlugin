using System.Globalization;
using Stellar.Abstractions.Diagnostics;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Diagnostic-mode logging for <see cref="Plugin"/>. All entry points
/// short-circuit on <see cref="StellarDiagnostics.IsEnabled"/> so production
/// partials call them unconditionally — keeps the production code clean of
/// inline gates (coding-standards § Diagnostics; same pattern as
/// <c>StatInspector.Plugin.Diagnostics.cs</c>).
/// </summary>
public sealed partial class Plugin
{
    // One line per finished search (worker result, logged on the main thread): the mode asked for vs the mode that
    // produced the list (Normal after a fallback), how it ended, combinations checked, and the whole call's time.
    // ExactNoFloorsFellBack is reported HERE only — the player sees normal results with no extra text.
    private void LogOptimize(OptimizeResult result, bool exactRequested, int moduleCount)
    {
        if (!StellarDiagnostics.IsEnabled) return;
        _services.Log.Info(
            $"[ModuleOptimizer] optimize: requested={(exactRequested ? "Exact" : "Normal")} used={result.ModeUsed} "
            + $"outcome={result.Outcome} checked={result.Checked.ToString(CultureInfo.InvariantCulture)} "
            + $"modules={moduleCount} combos={result.Combos.Count} "
            + $"elapsed={(result.ElapsedSeconds * 1000d).ToString("F1", CultureInfo.InvariantCulture)}ms");
    }

    private void LogApplyStart(int comboIndex, int stepCount)
    {
        if (!StellarDiagnostics.IsEnabled) return;
        _services.Log.Info(
            $"[ModuleOptimizer] apply start: combo #{comboIndex + 1}, {stepCount} steps");
    }

    private void LogApplyStep(int stepNumber, string kind, int slot, long uuid)
    {
        if (!StellarDiagnostics.IsEnabled) return;
        _services.Log.Info(
            $"[ModuleOptimizer] apply step {stepNumber}: {kind} slot={slot} uuid={uuid} dispatched");
    }

    private void LogApplyResult(int stepNumber, EquipResult result)
    {
        if (!StellarDiagnostics.IsEnabled) return;
        _services.Log.Info($"[ModuleOptimizer] apply step {stepNumber}: result={result}");
    }

    private void LogApplyTransition(string state)
    {
        if (!StellarDiagnostics.IsEnabled) return;
        _services.Log.Info($"[ModuleOptimizer] apply state → {state}");
    }

    private void LogOrphanAttr(int attrId)
    {
        if (!StellarDiagnostics.IsEnabled) return;
        if (!_loggedOrphans.Add(attrId)) return;
        _services.Log.Info($"[ModuleOptimizer] orphan attr in attr_ids: #{attrId}");
    }

    private void LogReconciliation(int targetCount)
    {
        if (!StellarDiagnostics.IsEnabled) return;
        _services.Log.Info($"[ModuleOptimizer] reconciliation: {targetCount} targets");
    }
}
