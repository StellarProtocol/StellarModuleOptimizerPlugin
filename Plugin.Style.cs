using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.ModuleOptimizer;

// House style (Stellar Design Language, Knowledge Base\Stellar-Design-Language.md) — the palette, colour maths and the
// pill / panel shells both windows build from. Ported from StellarAutoGatherPlugin Plugin.Style.cs (itself MultiTool +
// Maestro + the fw 2.30.0 kit rules: the SOLID-fill label rule and the RECESSED disabled look). Status colours come from
// the theme (IThemeStatusColors, fw 2.30.0) instead of hard-coded #5fd38d / #ffcc73 / #ff4d4f.
//
// Toolkit limits behind some choices (WindowBuilder-Patterns.md):
//   • Plain TextElement ignores FontSize on Menu windows (fixed 14px) — only the styled path (Bold/Emphasis) honours it.
//   • Row/Column Gap 0 means the DEFAULT gap (8/12), never zero — every container here passes an explicit Gap.
//   • Bold can't be toggled live → a bold/regular variant is two complete elements swapped by a ConditionalElement
//     wrapping the WHOLE control, in the same fixed-width cell, so the swap never moves its neighbours.
//   • Pill / chip labels use TextElement.CenterCaps (fw 2.33.0): the cap height sits on the control's middle at any
//     size, so no hand-tuned 1 px "drop" spacers.
//
// Performance (Plugin-Performance-Rules.md §7): every colour here is pure struct maths on the live theme — no
// allocation inside the per-refresh Funcs.
public sealed partial class Plugin
{
    // ── palette: LIVE from the current framework theme ────────────────────────────────────────────────────────────
    private static readonly ColorRgba PanelShade = new(0f, 0f, 0f, 0.20f);   // panel = background darkened
    private const float TileTextMix       = 0.08f;   // raised tile = panel + 8% MenuText …
    private const float TileAccentMix     = 0.06f;   // … + a 6% accent tint (teal on teal, pink on pink)
    private const float CardTextMix       = 0.06f;   // result card = WINDOW background + 6% MenuText …
    private const float CardAccentMix     = 0.08f;   // … + an 8% accent tint (R6: cards sit on the window, not a panel)
    private const float NeutralMix        = 0.22f;   // neutral pill = panel + 22% MenuMuted …
    private const float NeutralAccentMix  = 0.08f;   // … + an 8% accent tint, like the tiles
    private const float TintedMinContrast = 4.5f;    // labels on TINTED fills (Neutral, Caution, chips)
    private const float SolidMinContrast  = 3.0f;    // white labels on SOLID fills (Primary) — R7
    private const float ChipWashAlpha     = 0.22f;   // tinted wash (Caution pill, tags) = colour @22% over the panel
    private const float ChipOnWash        = 0.25f;   // category chip ON = bold accent label on a 25% accent wash
    private const float ChipOffAlpha      = 0.15f;   // chip OFF = MenuMuted @15%
    private const float ChipHoverAlpha    = 0.12f;   // hover adds this to a chip's wash (keeps the chip's shape)
    private const float HoverMix          = 0.10f;   // hover = MenuText@0.10 over the fill
    private const float OpenWashMix       = 0.35f;   // an OPEN toggle pill ("- Add attribute", "Details") = accent @35%

    private static readonly ColorRgba ProblemText = Rgb(0xff8a8b);   // house error red for TEXT (readable on dark)
    private static readonly ColorRgba White       = new(1f, 1f, 1f);
    private static readonly ColorRgba DarkLabel   = new(0.12f, 0.12f, 0.12f, 1f);   // #1F1F1F — solid-fill fallback label
    private static readonly ColorRgba Transparent = new(0f, 0f, 0f, 0f);

    private IThemeMenuColors Menu => _services.Theme.Colors;

    private ColorRgba TextColor()   => Menu.MenuText;
    private ColorRgba MutedColor()  => Menu.MenuMuted;
    private ColorRgba AccentColor() => Menu.MenuAccent;
    private ColorRgba PanelColor()  => Over(PanelShade, Menu.MenuBackground);
    private ColorRgba TileColor()   => Over(Menu.MenuAccent with { A = TileAccentMix },
                                            Over(Menu.MenuText with { A = TileTextMix }, PanelColor()));
    private ColorRgba CardColor()   => Over(Menu.MenuAccent with { A = CardAccentMix },
                                            Over(Menu.MenuText with { A = CardTextMix }, Menu.MenuBackground));
    private ColorRgba NeutralFill() => Over(Menu.MenuAccent with { A = NeutralAccentMix },
                                            Over(Menu.MenuMuted with { A = NeutralMix }, PanelColor()));
    private ColorRgba NeutralText() => EnsureContrast(TextColor(), NeutralFill(), TintedMinContrast);
    private ColorRgba PrimaryFill() => Menu.MenuAccent;
    private ColorRgba PrimaryText() => SolidLabel(PrimaryFill());
    private ColorRgba OpenFill()    => Over(Menu.MenuAccent with { A = OpenWashMix }, PanelColor());
    private ColorRgba OpenText()    => EnsureContrast(TextColor(), OpenFill(), TintedMinContrast);
    // Caution (R8): a TINTED amber pill one step below a solid red Danger — "Continue" on the changed-elsewhere prompt.
    private ColorRgba CautionFill() => Over(CautionColor() with { A = ChipWashAlpha }, PanelColor());
    private ColorRgba CautionText() => EnsureContrast(CautionColor(), CautionFill(), TintedMinContrast);

    // Theme status colours (fw 2.30.0; dark presets = the old #5FD38D / #FF4D4F / #FFCC73, Light darker).
    private ColorRgba SuccessColor() => _services.Theme.Colors.Success;
    private ColorRgba CautionColor() => _services.Theme.Colors.Caution;
    // Status text kept readable on the surface it sits on (darkens on the Light theme).
    private ColorRgba Readable(ColorRgba c, ColorRgba surface) => EnsureContrast(c, surface, TintedMinContrast);
    private ColorRgba SuccessText() => Readable(SuccessColor(), PanelColor());
    private ColorRgba CautionTextOnPanel() => Readable(CautionColor(), PanelColor());
    private ColorRgba ErrorText() => Readable(ProblemText, PanelColor());

    // ── window opacity: every self-drawn fill fades with the frame (SDL §5) ───────────────────────────────────────
    // Themes → Window Opacity fades ONLY the GlassMenu frame Image; our fills are opaque pre-blended colours, so every
    // FillColorFn goes through Fill (compose OPAQUE first, then scale the alpha). Text and pictures stay solid.
    private float WindowOpacity()
    {
        try { return Math.Clamp((_services.NamedTheme as IChromeStyle)?.WindowOpacity ?? 1f, 0.3f, 1f); }
        catch { return 1f; }
    }

    private ColorRgba Fill(ColorRgba c) => c with { A = c.A * WindowOpacity() };

    // ── rule 22: pressable ≠ disabled ─────────────────────────────────────────────────────────────────────────────
    // Disabled = RECESSED: black @28 % over the surface it sits on, same size and radius, faint label (Text @32 %,
    // raised until 2:1). No outline ring (user rejected it, 2026-11-09).
    private static readonly ColorRgba DisabledShade = new(0f, 0f, 0f, 0.28f);

    private static ColorRgba DisabledFill(ColorRgba surface) => Over(DisabledShade, surface);

    private ColorRgba DisabledLabel(ColorRgba surface)
    {
        var bg = DisabledFill(surface);
        float lb = Luminance(bg), a = 0.32f;
        while (a < 1f && ContrastRatio(Luminance(Over(TextColor() with { A = a }, bg)), lb) < 2f) a = MathF.Min(1f, a + 0.04f);
        return TextColor() with { A = a };
    }

    // The label on a SOLID fill (R7, fw 8df7f29): white while white reaches 3:1 against the fill AS DRAWN (window opacity
    // included), else near-black at 4.5:1 — never a mid grey that reads as disabled.
    private ColorRgba SolidLabel(ColorRgba fill)
    {
        var seen = Over(fill with { A = WindowOpacity() }, PanelColor());
        if (ContrastRatio(1f, Luminance(seen)) >= SolidMinContrast) return White;
        return EnsureContrast(DarkLabel, seen, TintedMinContrast);
    }

    // ── colour maths (ChatTools Plugin.Tabs.cs → MultiTool / Maestro / AutoGather Plugin.Style.cs; pure struct math) ─
    private static ColorRgba EnsureContrast(ColorRgba fg, ColorRgba bg, float minRatio)
    {
        float lb = Luminance(bg);
        var target = lb < 0.179f ? new ColorRgba(1f, 1f, 1f) : new ColorRgba(0f, 0f, 0f);
        for (int i = 0; i < 12 && ContrastRatio(Luminance(fg), lb) < minRatio; i++) fg = Mix(fg, target, 0.15f);
        return fg with { A = 1f };
    }

    private static float ContrastRatio(float la, float lb) => (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);
    private static float Luminance(ColorRgba c) => 0.2126f * Lin(c.R) + 0.7152f * Lin(c.G) + 0.0722f * Lin(c.B);
    private static float Lin(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    // a → b by t (0 = a, 1 = b), opaque.
    private static ColorRgba Mix(ColorRgba a, ColorRgba b, float t)
        => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, 1f);
    // Alpha-composite fg (its A = coverage) over an opaque bg.
    private static ColorRgba Over(ColorRgba fg, ColorRgba bg) => Mix(bg, fg with { A = 1f }, fg.A);
    private static ColorRgba Rgb(uint rgb, float a = 1f) =>
        new(((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f, a);

    // ── hover that follows the shape ──────────────────────────────────────────────────────────────────────────────
    // A normal SelectableElement paints a SQUARE hover wash. Every clickable here is a Bare selectable whose OnHover
    // flips a flag, and the surrounding Bubble's FillColorFn shows the hover — so it keeps the round shape (R2).
    private sealed class HoverFlag { public bool On; }

    private ColorRgba HoverFill(ColorRgba fill) => Over(Menu.MenuText with { A = HoverMix }, fill);

    // The corner radius for a ROUND bubble of height `side`: side / 2 − 1, NOT side / 2 (R1) — the 9-slice background's
    // min size is 2r+2, so side / 2 made every round control 2 px taller than its content.
    private static float RoundRadius(float side) => side / 2f - 1f;

    // ── pill buttons ──────────────────────────────────────────────────────────────────────────────────────────────
    // ONE build for every labelled button: Bubble (fill + hover) → Bare Selectable → Row[strut, bold-13 label, strut].
    // 28 px tall = the struts; the label has a FIXED width (`labelW`, the longest label in any locale — see the Pill*W
    // constants) so a label change or a language switch never resizes it (R10); it ellipsizes if a future translation
    // outgrows it. `labelW` 0 = the pill FILLS its column (full-width Optimize), label centred.
    // `enabled` (polled): disabled = RECESSED fill + faint label (rule 22), same geometry, click swallowed.
    private const float PillHeight = 28f;
    private const float PillPadX   = 12f;

    private HudElement PillButton(Func<string> label, Func<ColorRgba> fill, Func<ColorRgba> text, Action onClick,
        float labelW, Func<bool>? enabled = null)
    {
        var hover = new HoverFlag();
        bool En() => enabled == null || enabled();
        var t = new TextElement(label, Color: () => En() ? text() : DisabledLabel(PanelColor()),
            Width: labelW, Align: TextAlign.Center, NoWrap: true, FontSize: 13)
            { Bold = true, CenterCaps = true, Ellipsize = labelW > 0f };
        return new BubbleElement(new SelectableElement(
            new RowElement(new HudElement[]
            {
                new SpacerElement(PillPadX, PillHeight),
                labelW > 0f ? t : new CellElement(t, Weight: 1f),
                new SpacerElement(PillPadX, PillHeight),
            }, Gap: 0.01f, Justify: RowJustify.Center),
            OnClick: () => { if (En()) onClick(); })
            { Bare = true, OnHover = over => hover.On = over })
        {
            FillColorFn = () => Fill(!En() ? DisabledFill(PanelColor()) : hover.On ? HoverFill(fill()) : fill()),
            CornerRadius = RoundRadius(PillHeight), PaddingX = 0f, PaddingY = 0f,
        };
    }

    private HudElement PrimaryButton(Func<string> label, Action onClick, float labelW, Func<bool>? enabled = null) =>
        PillButton(label, PrimaryFill, PrimaryText, onClick, labelW, enabled);
    private HudElement NeutralButton(Func<string> label, Action onClick, float labelW, Func<bool>? enabled = null) =>
        PillButton(label, NeutralFill, NeutralText, onClick, labelW, enabled);
    private HudElement CautionButton(Func<string> label, Action onClick, float labelW) =>
        PillButton(label, CautionFill, CautionText, onClick, labelW);
    // A Neutral pill that toggles something open ("+ Add attribute", "Details"): tinted with the accent while open.
    private HudElement OpenToggleButton(Func<string> label, Func<bool> open, Action onClick, float labelW) =>
        PillButton(label, () => open() ? OpenFill() : NeutralFill(), () => open() ? OpenText() : NeutralText(),
            onClick, labelW);

    // Pills that sit side by side in a Row hug their label box; a flexible Spacer(0) after them keeps them left-aligned.
    private static HudElement PillRow(params HudElement[] pills)
    {
        var items = new List<HudElement>(pills.Length + 1);
        items.AddRange(pills);
        items.Add(new SpacerElement(0f));
        return new RowElement(items, Gap: 8f);
    }

    // ── section panel ─────────────────────────────────────────────────────────────────────────────────────────────
    // A rounded panel (background darkened, live): bold 12 UPPERCASE caption + right-aligned muted hint, then the
    // children. Directly in a Column it FILLS the width (a Bubble only hugs inside a Row). The caption is a Func so it
    // re-localizes live; ToUpper runs only when the source string changes (cached), never per refresh. ⚠️ A trailing-
    // control variant must get its OWN NAME — a second params overload silently swallows the first child (KB SDL §4).
    private const float CaptionHeight = 20f;   // pins the caption row: bold 12 caption vs plain 14 hint differ in height

    private HudElement SectionPanel(Func<string> caption, Func<string>? hint, params HudElement[] children)
    {
        string? capSrc = null, capUpper = "";
        string Cap()
        {
            string s = caption();
            if (!ReferenceEquals(s, capSrc)) { capSrc = s; capUpper = s.ToUpperInvariant(); }
            return capUpper;
        }
        var items = new List<HudElement>(children.Length + 1)
        {
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f, CaptionHeight),
                new TextElement(Cap, Color: () => TextColor(), NoWrap: true, FontSize: 12) { Bold = true },
                new SpacerElement(0f),   // flexible: pushes the hint to the right edge
                new TextElement(hint ?? (() => ""), Color: () => MutedColor(), NoWrap: true),
            }, Gap: 6f),
        };
        items.AddRange(children);
        return new BubbleElement(new ColumnElement(items, Gap: 6f))
        {
            FillColorFn = () => Fill(PanelColor()), CornerRadius = 6f, PaddingX = 10f, PaddingY = 8f,
        };
    }

    // A muted body line (panel hints, reason lines).
    private HudElement MutedLine(Func<string> text, TextAlign align = TextAlign.Left) =>
        new TextElement(text, Color: () => MutedColor(), Align: align);

    // A one-line text that takes ALL the width its Row has left and ellipsizes in it (MultiTool FillEllipsized): a 1 px
    // PREFERRED width, so it never competes with its siblings; the weighted Cell takes the leftover.
    private static HudElement FillEllipsized(TextElement t) =>
        new CellElement(t with { Width = 1f, NoWrap = true, Ellipsize = true }, Weight: 1f);
}
