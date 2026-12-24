using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// The optimizer search off the main thread. Optimize snapshots every input ON the main thread (a copied module
/// list, the target ids, the min-sum floors, the worn uuids as seeds, the mode and its time limit), runs
/// <see cref="ModuleOptimizerEngine.Run"/> on a worker via <see cref="Task.Run(Action)"/>, and hands the result back
/// to the main thread with <c>IFramework.Post</c> — the worker never touches UI, config or game state. A run
/// generation (<see cref="_searchGen"/>) drops a result that arrives after a newer run started or the plugin was
/// disposed. While a run is in flight the Optimize pill is recessed (a second click does nothing) and the Results
/// window shows the CALCULATING panel, reading <see cref="OptimizeProgress"/> at most every 200 ms into cached
/// strings. Closing the Results window does NOT cancel; the Cancel pill and <see cref="Dispose"/> do.
///
/// Config (section <c>search</c>, no UI): <c>exact</c> (bool, default false) switches to the floor-pruned exact
/// search; <c>exact_time_limit_s</c> (int, default 30, clamped 1..600) is how long it may run before Normal runs
/// instead. <c>dump_snapshot</c> (bool, default false, developer-only) makes every Optimize first write what the
/// engine receives to <see cref="SnapshotFile.FileName"/> next to the plugin config (on the worker), for the offline
/// benchmark. All reload live (<see cref="OnConfigChanged"/>).
/// </summary>
public sealed partial class Plugin
{
    private const int ExactTimeLimitDefault = 30;
    private const int ExactTimeLimitMin = 1;
    private const int ExactTimeLimitMax = 600;
    private const float ProgressRefreshS = 0.2f;   // ≤ 5 Hz progress text

    private bool _exactSearch;
    private int _exactTimeLimitS = ExactTimeLimitDefault;
    private bool _dumpSnapshot;

    // ---- In-flight run ------------------------------------------------------
    private int _searchGen;
    private bool _searching;
    private bool _searchCancelled;            // the last run ended by Cancel → CANCELLED panel, no old results
    private bool _disposed;
    private CancellationTokenSource? _searchCts;
    private OptimizeProgress? _searchProgress;
    private float _searchStartedAt;
    private float _progressFormattedAt;

    // ---- What the shown results were computed from (snapshotted at Optimize) -
    private int[] _runTargetIds = Array.Empty<int>();
    private Dictionary<int, int> _runMinSums = new();
    private int _runCandidateCount;
    private int _runModuleCount;
    private int _runExactLimitS;
    private bool _runExact;                  // the mode asked for (config can change mid-run)
    private OptimizeOutcome _lastOutcome;

    // ---- Cached progress text (re-formatted ≤ 5 Hz, read by the CALCULATING panel) ----
    private string _progElapsed = string.Empty;
    private string _progPercent = string.Empty;
    private string _progLine = string.Empty;
    private float _progFraction;

    private void LoadSearchConfig()
    {
        _exactSearch = _searchSection.Get<bool>("exact", false);
        _exactTimeLimitS = Math.Clamp(_searchSection.Get<int>("exact_time_limit_s", ExactTimeLimitDefault),
            ExactTimeLimitMin, ExactTimeLimitMax);
        _dumpSnapshot = _searchSection.Get<bool>("dump_snapshot", false);
    }

    private OptimizeBlock CurrentBlock() => OptimizerText.PickBlock(
        _searching, _invAvailable, _targetIds.Count, _categoryMask, _maskCount, SlotCount);

    private void StartSearch()
    {
        if (CurrentBlock() != OptimizeBlock.None) return;
        var snap = _services.Inventory.GetModules();
        if (snap is null) return;

        // Main-thread snapshot: the worker only ever sees these copies. The worn set seeds the candidate pool so a
        // set that already clears the floors can never come back as "no combination" (fresh read, not the cache).
        var equippedBySlot = _services.Inventory.GetEquipped()?.ModuleUuidsBySlot;
        IReadOnlyCollection<long> seeds = equippedBySlot is null ? Array.Empty<long>() : new List<long>(equippedBySlot.Values);
        var targets = _targetIds.ToArray();
        var minSums = new Dictionary<int, int>(_minSums);
        var request = new OptimizeRequest(new List<ModuleInfo>(snap.Modules), targets, _categoryMask, _topN, minSums,
            seeds, _exactSearch ? OptimizeMode.Exact : OptimizeMode.Normal, _exactTimeLimitS);

        var gen = ++_searchGen;
        var cts = new CancellationTokenSource();
        var progress = new OptimizeProgress();
        _searchCts = cts;
        _searchProgress = progress;
        _searching = true;
        _searchCancelled = false;
        _haveOptimized = false;              // old results are not shown while (or after cancelling) a new search
        _combos = new List<ModuleCombo>();
        _detailsRow = -1;
        _runTargetIds = targets;
        _runMinSums = minSums;
        _runCandidateCount = CountInMask(snap);
        _runModuleCount = snap.Modules.Count;
        _runExactLimitS = _exactTimeLimitS;
        _runExact = _exactSearch;
        _searchStartedAt = _services.Framework.TimeNow;
        RefreshProgressText(_searchStartedAt);
        ResetApplyState();
        BumpUi();
        OpenResultsFromSetup();

        var token = cts.Token;
        var dump = _dumpSnapshot;
        // No token on Task.Run itself: a cancel before the worker starts must still post a result, or the UI would
        // stay in CALCULATING. Run() returns a Cancelled outcome on its own within a few ms of a cancel.
        Task.Run(() =>
        {
            if (dump) DumpSnapshot(request);
            OptimizeResult? result = null;
            Exception? error = null;
            try { result = ModuleOptimizerEngine.Run(request, progress, token); }
            catch (Exception ex) { error = ex; }
            _services.Framework.Post(() => OnSearchFinished(gen, result, error));
        });
    }

    // Worker thread, before the search: write the request for the offline benchmark (search.dump_snapshot). Only the
    // log line goes back to the main thread. A failed write is logged and the search runs anyway.
    private void DumpSnapshot(OptimizeRequest request)
    {
        string line;
        try
        {
            var path = SnapshotFile.DefaultPath(typeof(Plugin).Assembly.Location);
            SnapshotFile.Write(path, request);
            line = $"[ModuleOptimizer] snapshot: {request.Modules.Count} modules written to {path}";
        }
        catch (Exception ex)
        {
            line = $"[ModuleOptimizer] snapshot write failed: {ex.Message}";
        }
        _services.Framework.Post(() => _services.Log.Info(line));
    }

    // Main thread (IFramework.Post).
    private void OnSearchFinished(int gen, OptimizeResult? result, Exception? error)
    {
        if (_disposed || gen != _searchGen) return;   // a newer run started, or the plugin is gone
        _searching = false;
        _searchCts?.Dispose();
        _searchCts = null;
        _searchProgress = null;
        BumpUi();

        if (error != null || result is null)
        {
            // Unexpected: the engine is unit-tested and only reads its snapshot. Show the empty state, log for us.
            _services.Log.Error($"[ModuleOptimizer] optimize failed: {error}");
            _lastOutcome = OptimizeOutcome.Completed;
            ApplyResults(new List<ModuleCombo>());
            return;
        }

        LogOptimize(result, _runExact, _runModuleCount);
        if (result.Outcome == OptimizeOutcome.Cancelled)
        {
            _searchCancelled = true;
            return;
        }
        _lastOutcome = result.Outcome;
        ApplyResults(result.Combos);
    }

    private void ApplyResults(List<ModuleCombo> combos)
    {
        _combos = combos;
        _lastCandidateCount = _runCandidateCount;
        _hadMinSumFloors = false;
        foreach (var kv in _runMinSums)
        {
            if (kv.Value > 0) { _hadMinSumFloors = true; break; }
        }
        _runHasFreeTarget = false;
        foreach (var id in _runTargetIds)
        {
            if (OptimizerText.HasNoMinimum(_runMinSums, id)) { _runHasFreeTarget = true; break; }
        }
        _haveOptimized = true;
        _detailsRow = -1;
        SnapshotComboStrings();
    }

    private void CancelSearch()
    {
        try { _searchCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    // Plugin.Dispose: stop the worker and drop whatever it still posts. The CTS is not disposed here — the worker
    // may still be reading its token; it is garbage once the worker ends.
    private void DisposeSearch()
    {
        _disposed = true;
        _searchGen++;
        CancelSearch();
    }

    // Called from OnUpdate: refresh the CALCULATING strings at most every 200 ms, and only while someone can see them.
    private void TickSearchProgress(float now)
    {
        if (!_searching || !_resultsWindow.IsShown) return;
        if (now - _progressFormattedAt < ProgressRefreshS) return;
        RefreshProgressText(now);
    }

    private void RefreshProgressText(float now)
    {
        _progressFormattedAt = now;
        var p = _searchProgress;
        if (p is null) return;
        var exact = p.IsExact;
        var fraction = p.Fraction01;
        _progFraction = float.IsNaN(fraction) ? 0f : Math.Clamp(fraction, 0f, 1f);
        _progPercent = OptimizerText.Percent(_progFraction, exact);
        _progElapsed = _loc.TFormat("mo.calc.elapsed", OptimizerText.Seconds(now - _searchStartedAt));
        _progLine = exact
            ? _loc.TFormat("mo.calc.exactLine", OptimizerText.Count(p.Checked), OptimizerText.Count(p.Matches))
            : _loc.TFormat("mo.calc.normalLine", OptimizerText.Count(p.Checked), OptimizerText.Count(Math.Max(0L, p.Total)));
    }
}
