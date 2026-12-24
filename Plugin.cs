using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Domain.Inventory;
using Stellar.Abstractions.Plugins;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Two-window module equipment optimizer in the house style (Stellar Design Language, approved prototype
/// <c>_scratch/prototypes/module-optimizer-redesign-A-APPROVED.html</c>). The Setup window picks the module
/// categories, the target attributes (each with an optional minimum total) and how many combos to show; Optimize
/// then searches the inventory on a worker thread (<see cref="ModuleOptimizerEngine.Run"/>, Plugin.Search.cs),
/// scores combos with the <see cref="CombatPower"/> model, and shows the top-N as result cards in the Results
/// window. Apply drives a confirm → run → done/failed state machine that equips the chosen combo through the
/// game's own RPC dispatcher (<see cref="IModuleEquip"/>).
///
/// Hotkey: <b>F5</b> (toggles the Setup window).
///
/// Persistence keys (single config file
/// <c>&lt;plugin-dir&gt;/stellar.moduleoptimizer.config.json</c>):
///   targets.attr_ids          int[]         selected target attribute IDs (ordered)
///   targets.category_mask     int           Attack=1 | Assist=2 | Defend=4 (default 7)
///   targets.min_sums          {string:int}  per-attrId min TOTAL the final combo must reach
///   targets.top_n             int           number of result combos to show (default 10, clamped 1..50)
///   search.exact              bool          opt-in exact search over every module, pruned on the minimums
///                                           (default false; needs at least one minimum, else Normal runs)
///   search.exact_time_limit_s int           seconds the exact search may run before Normal runs instead
///                                           (default 30, clamped 1..600)
///   window.targets_visible    bool
///   window.results_visible    bool
/// The <c>search</c> keys have no UI; edit the file (they reload live).
/// </summary>
public sealed partial class Plugin : IStellarPlugin
{
    public string Name => "ModuleOptimizer";

    // ---- Window constants ---------------------------------------------------
    private const float SetupWidth   = 360f;
    private const float ResultsWidth = 560f;

    // Element-tree slot caps (built once; the visible count drives SetActive). The
    // module-attribute namespace has ~21 entries, so 32 covers every target row /
    // picker entry with headroom. Combo slots cover the top-N max.
    private const int MaxAttrSlots = 32;
    private const int MaxComboSlots = TopNMax;

    // Apply state timings.
    private const float ConfirmTimeoutS       = 3.0f;
    private const float SuccessFlashS         = 2.0f;
    private const float ForeignChangeTimeoutS = 5.0f;

    // Inter-step pacing (owner report, live 3.7): back-to-back equip RPCs with
    // zero gap are intermittently dropped by the server — the client-side poll
    // still resolves (the game's local ModSlots map updates optimistically),
    // so the drop is silent, leaving a partial apply. 300ms roughly matches
    // the cadence of the game's own equip UI. The post-plan settle delay
    // (before verifying the result) is double this, giving the last step's
    // server ack time to land before we re-read the equipped set.
    private const int InterStepDelayMs = 300;

    private const int CategoryMaskDefault = 7;   // Attack | Assist | Defend

    // Equip slots — alias of the optimizer engine's constant so the UI reads a
    // single source of truth.
    private const int SlotCount = ModuleOptimizerEngine.SlotCount;

    // Result-count bounds. AutoMod returns a configurable top-N; the Results
    // window is scrollable, so we clamp to a sane range. Default 10.
    private const int TopNDefault = 10;
    private const int TopNMin = 1;
    private const int TopNMax = 50;

    // ---- Services + config --------------------------------------------------
    private readonly IPluginServices _services;
    private readonly ILocalization _loc;
    private readonly IConfigSection _targetsSection;
    private readonly IConfigSection _searchSection;
    private readonly IConfigSection _windowSection;

    // ---- Framework-managed windows + hotkey ---------------------------------
    private IWindowControl _mainWindow = null!;
    private IWindowControl _resultsWindow = null!;
    private WindowPlacer _resultsPlacer = null!;
    private WindowPlacer _setupPlacer = null!;
    private IHotkeyAction _toggleAction = null!;
    private IDisposable _launcherEntry = null!;

    // ---- Target state (mirrors targets section) -----------------------------
    private readonly List<int> _targetIds = new();
    private int _categoryMask = CategoryMaskDefault;

    // Optional hard min-attr-sum floors (AutoMod's -mas), keyed by AttrId.
    private readonly Dictionary<int, int> _minSums = new();

    // Result-count the user wants (clamped to [TopNMin, TopNMax]).
    private int _topN = TopNDefault;

    // ---- Optimizer results --------------------------------------------------
    private List<ModuleCombo> _combos = new();
    private int _lastCandidateCount;
    private int _preApplyEquippedScore;
    private bool _haveOptimized;

    // ---- Inventory-derived display snapshot (no per-poll inventory scan) -----
    private bool _invAvailable;
    private int _invModuleCount;
    private int _invEquippedSlotCount;
    private int _maskCount;

    // ---- One-shot orphan-attr log set ---------------------------------------
    private readonly HashSet<int> _loggedOrphans = new();

    public Plugin(IPluginServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _loc = services.Localization;

        _targetsSection = _services.Config.GetSection("targets");
        _searchSection = _services.Config.GetSection("search");
        _windowSection = _services.Config.GetSection("window");

        _services.Log.Info("[ModuleOptimizer] plugin constructed");

        LoadConfig();
        RefreshInventorySnapshot();
        RebuildPickerSource();

        BuildWindows();

        _services.Inventory.InventoryChanged += OnInventoryChanged;
        _services.Framework.Update += OnUpdate;
        _services.Config.SectionChanged += OnConfigChanged;
        _loc.LanguageChanged += OnLanguageChanged;
    }

    private void BuildWindows()
    {
        var targetsVisibleAtBoot = _windowSection.Get<bool>("targets_visible", true);
        var resultsVisibleAtBoot = _windowSection.Get<bool>("results_visible", false);

        _mainWindow = _services.Windows.Register(new WindowRegistration(
            new WindowSpec(
                Id:          "moduleoptimizer.main",
                Title:       _loc.T("mo.window.title"),
                DefaultRect: new WindowRect(1218f, 514f, SetupWidth, 0f),
                Category:    WindowCategory.Tools,
                Style:       WindowPanelStyle.GlassMenu)
            { StartVisible = targetsVisibleAtBoot, Closable = true, Draggable = true,
              TitleProvider = () => _loc.T("mo.window.title"),
              // Gameplay tool: operates on live equipment/inventory, so draw only while in-world.
              ShouldRender = () => _services.ClientState.Phase == GamePhase.World
                                   && (_services.ClientState.UiState & GameUIState.Loading) == 0 },
            BuildSetupRoot(),
            OnClose: () => HideAndPersist(_mainWindow!, "targets_visible")));

        _resultsWindow = _services.Windows.Register(new WindowRegistration(
            new WindowSpec(
                Id:          "moduleoptimizer.results",
                Title:       _loc.T("mo.results.title"),
                DefaultRect: new WindowRect(655f, 618f, ResultsWidth, 0f),
                Category:    WindowCategory.Tools,
                Style:       WindowPanelStyle.GlassMenu)
            { StartVisible = resultsVisibleAtBoot, Closable = true, Draggable = true,
              TitleProvider = () => _loc.T("mo.results.title"),
              // Results panel for the same in-world optimization flow.
              ShouldRender = () => _services.ClientState.Phase == GamePhase.World
                                   && (_services.ClientState.UiState & GameUIState.Loading) == 0 },
            BuildResultsRoot(),
            OnClose: () =>
            {
                // Closing Results does NOT cancel a running search (only Cancel / Dispose do).
                HideAndPersist(_resultsWindow!, "results_visible");
                CancelApplyOnWindowClose();
            }));

        // Child windows open in front, BESIDE the window they were opened from — not centred on it, which covered it
        // completely (user request 2026-12-23): Results to the right of Setup, Setup to the left of Results.
        _resultsPlacer = new WindowPlacer(_services.Framework, _resultsWindow, WindowPlacer.BesideOf(_mainWindow, preferRight: true));
        _setupPlacer = new WindowPlacer(_services.Framework, _mainWindow, WindowPlacer.BesideOf(_resultsWindow, preferRight: false));

        _toggleAction = _services.Hotkeys.DeclareAction(
            new HotkeyAction(
                Id:              "moduleoptimizer.toggle",
                Description:     _loc.T("mo.hotkey.toggle"),
                SuggestedDefault: new KeyBinding(StellarKeyCode.F5)),
            callback: ToggleAndPersistTargets);

        // Title stays the fixed literal "Module Optimizer" — the stable pin-identity key
        // (ILauncher.cs:49-50) — so a pinned tile survives a language change; TitleProvider carries the
        // live-localized display text.
        _launcherEntry = _services.Launcher.Register(new LauncherEntry(
            "Module Optimizer", LoadIconPng(), IconKey: null, OnOpen: ToggleAndPersistTargets)
        {
            // Re-localize the tile DISPLAY on a language change; Title above never changes (pin identity).
            TitleProvider = () => _loc.T("mo.launcher.title"),
            ShouldShow = () => _services.ClientState.Phase == GamePhase.World
        });
    }

    private static byte[]? LoadIconPng() => CachedPng("modopt-icon.png");

    public void Dispose()
    {
        DisposeSearch();
        _loc.LanguageChanged -= OnLanguageChanged;
        _services.Config.SectionChanged -= OnConfigChanged;
        _services.Framework.Update -= OnUpdate;
        _services.Inventory.InventoryChanged -= OnInventoryChanged;

        _resultsPlacer.Stop();
        _setupPlacer.Stop();
        _launcherEntry.Dispose();
        _toggleAction.Dispose();
        _resultsWindow.Remove();
        _mainWindow.Remove();
    }

    private void ToggleAndPersistTargets()
    {
        _mainWindow.SetVisible(!_mainWindow.IsShown);
        _windowSection.Set("targets_visible", _mainWindow.IsShown);
        _windowSection.Save();
        _services.Log.Info($"[ModuleOptimizer] Targets window {(_mainWindow.IsShown ? "shown" : "hidden")}");
    }

    private void HideAndPersist(IWindowControl window, string key)
    {
        window.SetVisible(false);
        _windowSection.Set(key, false);
        _windowSection.Save();
    }

    // Optimize → Results: open it to the right of Setup (left if no room) and in front; if it is already open, leave it
    // where the player put it and only bring it in front (CLAUDE.md Rule 5 exception: re-opening an already-visible
    // child from its parent).
    private void OpenResultsFromSetup() => OpenChild(_resultsWindow, _resultsPlacer, "results_visible");

    // "Adjust targets" → Setup, the same way, to the left of Results (right if no room).
    private void OpenSetupFromResults() => OpenChild(_mainWindow, _setupPlacer, "targets_visible");

    private void OpenChild(IWindowControl window, WindowPlacer placer, string key)
    {
        if (window.IsShown) window.BringToFront();
        else placer.Open();
        _windowSection.Set(key, true);
        _windowSection.Save();
    }

    private void OnUpdate(float deltaTime)
    {
        var now = _services.Framework.TimeNow;
        AdvanceApplyState(now);
        WatchApplyState();
        TickSearchProgress(now);

        // Lazy availability flip: IInventory has no "became available" event, so
        // cheaply watch the bool and re-snapshot when it changes (no per-frame scan).
        if (_invAvailable != _services.Inventory.IsAvailable)
        {
            RefreshInventorySnapshot();
            RebuildPickerSource();
        }
    }

    private void OnInventoryChanged()
    {
        _equippedCacheDirty = true;
        RefreshInventorySnapshot();
        RebuildPickerSource();
        if (_detailsRow >= 0) RebuildDetails();
    }

    // Cache the inventory-derived display counts so the Setup Funcs read
    // cached ints instead of scanning the snapshot each poll.
    private void RefreshInventorySnapshot()
    {
        _invAvailable = _services.Inventory.IsAvailable;
        var snap = _services.Inventory.GetModules();
        _invModuleCount = snap?.Modules.Count ?? 0;
        _invEquippedSlotCount = _services.Inventory.GetEquipped()?.ModuleUuidsBySlot.Count ?? 0;
        _maskCount = (_invAvailable && snap is not null) ? CountInMask(snap) : 0;
        BumpUi();
    }

    private static int ClampTopN(int value) => Mathf.Clamp(value, TopNMin, TopNMax);

    private void SetTopN(int value)
    {
        var next = ClampTopN(value);
        if (next == _topN) return;
        _topN = next;
        PersistTargets();
    }

    // Commit a min-sum floor for an attr. 0 (or negative) removes the floor.
    private void SetMinSum(int attrId, int value)
    {
        if (value <= 0) _minSums.Remove(attrId);
        else _minSums[attrId] = value;
        _minSumGen++;   // the Setup "no minimum" hint re-derives (Plugin.Setup.cs)
        PersistTargets();
    }

    private void AddTarget(int attrId)
    {
        if (_targetIds.Contains(attrId)) return;
        _targetIds.Add(attrId);
        PersistTargets();
        RefreshInventorySnapshot();
        RebuildPickerSource();
    }

    private void RemoveTarget(int attrId)
    {
        if (!_targetIds.Remove(attrId)) return;
        _minSums.Remove(attrId);
        PersistTargets();
        RefreshInventorySnapshot();
        RebuildPickerSource();
    }

    private void SetCategoryMaskBit(ModuleCategory category, bool on)
    {
        var bit = 1 << ((int)category - 1);
        var next = on ? (_categoryMask | bit) : (_categoryMask & ~bit);
        if (next == _categoryMask) return;
        _categoryMask = next;
        PersistTargets();
        RefreshInventorySnapshot();
    }

    private int CountInMask(ModuleSnapshot snap)
    {
        var n = 0;
        foreach (var m in snap.Modules)
        {
            if ((_categoryMask & (1 << ((int)m.Category - 1))) != 0) n++;
        }
        return n;
    }
}
