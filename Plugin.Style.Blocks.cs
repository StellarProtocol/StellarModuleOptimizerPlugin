using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.ModuleOptimizer;

// More house-kit building blocks (Stellar Design Language §4; reference StellarAutoGatherPlugin /
// StellarAccountSwitcherPlugin Plugin.Style.Blocks.cs): pre-drawn glyph picking, the accent icon tile + ToolHeader,
// raised list tiles (26 px + 2 px gap) with per-slot hover, the round icon-only ✕ and -/+ buttons, the clickable
// category chip, the attribute tag and the check-mark dot.
public sealed partial class Plugin
{
    // ── pre-drawn glyphs (Resources/glyphs/<family>-<px>.png, tools/make-glyphs.py) ───────────────────────────────
    // Icon art rule (SDL §3): one hinted bitmap per pixel size, never one master scaled down. A glyph drawn at `units`
    // canvas units needs units × (screen px / canvas unit) pixels; pick that size exactly, else the next larger (same
    // rule as the framework's IconSizePicker). Re-picked only when the UI scale changes; the cached array keeps the
    // ImageElement {Live} reference compare quiet.
    private static readonly Dictionary<string, byte[]?> _pngCache = new();

    private static byte[]? CachedPng(string resource)
    {
        if (_pngCache.TryGetValue(resource, out var png)) return png;
        try
        {
            using var s = typeof(Plugin).Assembly.GetManifestResourceStream("Stellar.ModuleOptimizer." + resource);
            if (s != null) { using var ms = new System.IO.MemoryStream(); s.CopyTo(ms); png = ms.ToArray(); }
        }
        catch { png = null; }
        _pngCache[resource] = png;
        return png;
    }

    private sealed class GlyphPicker
    {
        private readonly string _family;
        private readonly int[] _sizes;
        private readonly float _units;
        private float _scale = -1f;
        private byte[]? _picked;

        public GlyphPicker(string family, int[] sizes, float units) { _family = family; _sizes = sizes; _units = units; }

        public byte[]? Get(IFramework fw)
        {
            float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
            if (scale == _scale && _picked != null) return _picked;
            _scale = scale;
            float want = _units * scale;
            int px = _sizes[_sizes.Length - 1];
            for (int i = 0; i < _sizes.Length; i++)
                if (_sizes[i] >= want - 0.05f) { px = _sizes[i]; break; }
            return _picked = CachedPng("glyphs." + _family + "-" + px + ".png") ?? _picked;
        }
    }

    private const float ToolIconSize  = 40f;   // ToolHeader tile
    private const int   HeaderGlyph   = 24;    // glyph units inside it (≈ 62 %)
    private const float CheckDotSize  = 14f;   // the green "Equipped" / DONE dot
    // Keep in sync with tools\make-glyphs.py.
    private readonly GlyphPicker _headerGlyph = new("modopt", new[] { 16, 18, 24, 32, 36, 48, 64 }, HeaderGlyph);
    private readonly GlyphPicker _checkGlyph  = new("check", new[] { 11, 14, 16, 21, 28 }, CheckDotSize);

    // ── icon tile + tool header ───────────────────────────────────────────────────────────────────────────────────
    // A rounded tile in the LIVE theme accent with the white glyph centred (art can't follow the theme, the tile does).
    // The fixed-width Cell pins the column (Cell force-expands a child's width — the icon-squish gotcha); the inner Row
    // keeps the image square. Radius ≈ 22 % of the size (9 at 40 px).
    private HudElement IconBox()
    {
        float pad = (ToolIconSize - HeaderGlyph) / 2f;
        return new CellElement(new BubbleElement(new RowElement(new HudElement[]
            {
                // Live: re-pull per refresh so a resolution / UI-scale change swaps in the matching pre-drawn size.
                new ImageElement(() => _headerGlyph.Get(_services.Framework), HeaderGlyph, HeaderGlyph) { Live = true },
            }, Gap: 0.01f, Justify: RowJustify.Center))
        {
            FillColorFn = () => Fill(AccentColor()), CornerRadius = MathF.Round(ToolIconSize * 0.22f),
            PaddingX = pad, PaddingY = pad,
        }, Width: ToolIconSize);
    }

    // Window title block: [40 px icon] [bold title over a live status line]. The text column sits in a weighted Cell so a
    // long status ellipsizes instead of widening the window.
    private HudElement ToolHeader(Func<string> title, Func<string> status, Func<ColorRgba> statusColor) =>
        new RowElement(new HudElement[]
        {
            IconBox(),
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(title, Color: () => TextColor(), Emphasis: true, NoWrap: true) { Ellipsize = true },
                new TextElement(status, Color: () => statusColor(), NoWrap: true) { Ellipsize = true },
            }, Gap: 2f), Weight: 1f),
        }, Gap: 10f);

    // ── list tiles ────────────────────────────────────────────────────────────────────────────────────────────────
    // Filled list rows = [tile, 2 px spacer] (R15). The target rows are 28 px, not 26: they hold an InputElement, whose
    // box is a fixed 28 px (UGuiTextInput boxHeight) — a 26 px tile can't contain it (WindowBuilder-Patterns 2026-11-10).
    private const float ListTileHeight   = 26f;
    private const float TargetTileHeight = 28f;
    private const float ListRowGap       = 2f;
    private const float TileRadius       = 6f;

    private static HudElement ListSlot(HudElement tile) => new ColumnElement(new HudElement[]
    {
        tile,
        new SpacerElement(0f, ListRowGap),
    }, Gap: 0.01f);

    // Viewport height that shows exactly `rows` 26 px rows: the last row's 2 px gap falls outside, so the list ends flush.
    private static float ListHeight(int rows) => rows * (ListTileHeight + ListRowGap) - ListRowGap;

    private HudElement Tile(HudElement row, Func<ColorRgba>? fill = null) => new BubbleElement(row)
    {
        FillColorFn = () => Fill(fill != null ? fill() : TileColor()), CornerRadius = TileRadius, PaddingX = 0f, PaddingY = 0f,
    };

    private ColorRgba HoverTileColor() => Over(Menu.MenuText with { A = 0.05f }, TileColor());

    // Per pool-SLOT hover, keyed by the row's identity (attr id) and reset when the slot rebinds to a different item —
    // a click that removes a row must not leave the hover on the row that slides under the pointer (SDL §5).
    private sealed class HoverSlots
    {
        private readonly bool[] _over;
        private readonly int[]  _id;
        public HoverSlots(int n) { _over = new bool[n]; _id = new int[n]; }

        public bool Get(int slot, int id)
        {
            if (id != _id[slot]) { _id[slot] = id; _over[slot] = false; }
            return _over[slot];
        }

        public void Set(int slot, int id, bool over) { _over[slot] = over; _id[slot] = id; }
    }

    // ── round icon-only ✕ (house "Remove hover") ──────────────────────────────────────────────────────────────────
    // At rest a muted glyph on nothing; on hover a red glyph on a soft red round wash. 28 × 28 (radius 13, R1).
    private static readonly ColorRgba RemoveWash = Rgb(0xff4d4f, 0.22f);
    private const float RoundButtonSize = 28f;

    private HudElement RemoveIcon(HoverSlots hover, int slot, Func<int> id, Action onClick)
        => new CellElement(new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, RoundButtonSize),
                new TextElement(() => "✕", NoWrap: true, Width: RoundButtonSize, Align: TextAlign.Center,
                    Color: () => hover.Get(slot, id())
                        ? EnsureContrast(ProblemText, Over(RemoveWash, TileColor()), 3f)
                        : MutedColor()) { CenterGlyphs = true },
            }, Gap: 0.01f, Justify: RowJustify.Center),
            OnClick: onClick) { Bare = true, OnHover = over => hover.Set(slot, id(), over) })
        {
            FillColorFn = () => hover.Get(slot, id()) ? Fill(RemoveWash) : Transparent,
            CornerRadius = RoundRadius(RoundButtonSize), PaddingX = 0f, PaddingY = 0f, MaxWidth = RoundButtonSize,
        }, Width: RoundButtonSize);

    // ── round -/+ stepper button (28 × 28 Neutral) ────────────────────────────────────────────────────────────────
    // "-" is ASCII on purpose: the game font draws "−" (U+2212) blank. CenterGlyphs centres the glyph's own ink.
    private HudElement RoundIconButton(string glyph, Action onClick)
    {
        var hover = new HoverFlag();
        return new CellElement(new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, RoundButtonSize),
                new TextElement(() => glyph, Color: () => NeutralText(), Width: RoundButtonSize, Align: TextAlign.Center,
                    NoWrap: true, FontSize: 15) { Bold = true, CenterGlyphs = true },
            }, Gap: 0.01f, Justify: RowJustify.Center),
            OnClick: onClick) { Bare = true, OnHover = over => hover.On = over })
        {
            FillColorFn = () => Fill(hover.On ? HoverFill(NeutralFill()) : NeutralFill()),
            CornerRadius = RoundRadius(RoundButtonSize), PaddingX = 0f, PaddingY = 0f, MaxWidth = RoundButtonSize,
        }, Width: RoundButtonSize);
    }

    // ── clickable on/off chip (CATEGORIES: Attack / Assist / Defend) ──────────────────────────────────────────────
    // 72 × 24 in BOTH states. On = bold accent label on a 25% accent wash; off = regular muted label on the muted wash.
    // Two complete chips swapped by a Conditional wrapping the WHOLE chip, inside one fixed-width cell (bold can't toggle
    // live); both share one HoverFlag. MaxWidth pins the width: a MaxWidth-0 bubble under a Conditional caps itself at
    // the 100 px default (KB WindowBuilder-Patterns). 72 px fits the longest category label in every shipped locale.
    private const float ChipWidth  = 72f;
    private const float ChipHeight = 24f;

    private HudElement ToggleChip(Func<string> label, Func<bool> on, Action toggle)
    {
        var hover = new HoverFlag();
        float Wash(float a) => a + (hover.On ? ChipHoverAlpha : 0f);
        ColorRgba OnFill() => Over(AccentColor() with { A = Wash(ChipOnWash) }, PanelColor());
        return new CellElement(new ConditionalElement(on,
            ChipShell(new TextElement(label, Color: () => EnsureContrast(AccentColor(), OnFill(), TintedMinContrast),
                    Width: ChipWidth, Align: TextAlign.Center, NoWrap: true, FontSize: 13)
                    { Bold = true, CenterCaps = true, Ellipsize = true },
                OnFill, hover, toggle),
            ChipShell(new TextElement(label, Color: () => MutedColor(), Width: ChipWidth, Align: TextAlign.Center,
                    NoWrap: true) { CenterCaps = true, Ellipsize = true },
                () => Over(MutedColor() with { A = Wash(ChipOffAlpha) }, PanelColor()), hover, toggle)),
            Width: ChipWidth);
    }

    private HudElement ChipShell(HudElement label, Func<ColorRgba> fill, HoverFlag hover, Action onClick)
        => new BubbleElement(new SelectableElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, ChipHeight),   // width 0 + height > 0 = a non-flexible height strut
                label,
            }, Gap: 0.01f, Justify: RowJustify.Center),
            OnClick: onClick) { Bare = true, OnHover = over => hover.On = over })
        {
            FillColorFn = () => Fill(fill()), CornerRadius = RoundRadius(ChipHeight), PaddingX = 0f, PaddingY = 0f,
            MaxWidth = ChipWidth,
        };

    // ── attribute tag ("Life Wave 20") ─────────────────────────────────────────────────────────────────────────────
    // A small round label on a 16 % accent wash; `met` adds a 1 px Success ring (that attribute's minimum is reached).
    // Hugs its text inside a Row. Plain text = the fixed 14 px body size (FontSize is ignored on Menu windows).
    // `dim` (optional) draws the text Muted: a no-minimum target the set doesn't carry (it isn't required, not "broken").
    private const float TagHeight = 22f;

    private HudElement Tag(Func<string> text, Func<bool> met, Func<bool>? dim = null) => new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, TagHeight),
            new TextElement(text, Color: () => dim != null && dim() ? MutedColor() : TextColor(), NoWrap: true),
        }, Gap: 0.01f))
    {
        FillColorFn = () => Fill(Over(AccentColor() with { A = 0.16f }, CardColor())),
        OutlineColorFn = () => met() ? SuccessColor() with { A = 0.55f } : (ColorRgba?)null,
        CornerRadius = RoundRadius(TagHeight), PaddingX = 7f, PaddingY = 0f,
    };

    // ── "Also" chip ("Crit Focus 20") ─────────────────────────────────────────────────────────────────────────────
    // Same size as a tag, but in a recessed well: the panel colour on the card (darker than it; prototype #261d2b on
    // the purple theme), normal text, never a ring — these attributes aren't targets.
    private HudElement AlsoChip(Func<string> text) => new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(0f, TagHeight),
            new TextElement(text, Color: () => TextColor(), NoWrap: true),
        }, Gap: 0.01f))
    {
        FillColorFn = () => Fill(PanelColor()),
        CornerRadius = RoundRadius(TagHeight), PaddingX = 7f, PaddingY = 0f,
    };

    // ── check-mark dot ────────────────────────────────────────────────────────────────────────────────────────────
    // "✓" draws BLANK in the game font (SDL R11), so the check is a pre-drawn white PNG tinted dark on a round green
    // (theme Success) bubble — 14 × 14, radius 6 (R1).
    private HudElement CheckDot() => new CellElement(new BubbleElement(new RowElement(new HudElement[]
        {
            new ImageElement(() => _checkGlyph.Get(_services.Framework), (int)CheckDotSize, (int)CheckDotSize)
                { Live = true, Tint = () => SolidLabel(SuccessColor()) },
        }, Gap: 0.01f, Justify: RowJustify.Center))
    {
        FillColorFn = () => Fill(SuccessColor()), CornerRadius = RoundRadius(CheckDotSize),
        PaddingX = 0f, PaddingY = 0f, MaxWidth = CheckDotSize,
    }, Width: CheckDotSize);
}
