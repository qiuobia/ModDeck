using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Xml;
using Cosmoteer;
using Cosmoteer.Gui;
using Cosmoteer.Input;
using Halfling;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.Text;
using Halfling.Gui;
using Halfling.Gui.Components.Focus;
using Halfling.Gui.Components.Graphics;
using Halfling.Gui.Components.Input;
using Halfling.Gui.Components.Rects;
using Halfling.Input;
using Halfling.Logging;
using Halfling.Windows;

namespace ModDeck;

internal sealed partial class DeckDialog
{
    private readonly FocusedWidgetManager sliderFocus = new();
    private readonly Dictionary<string, SimpleBox> optionRows = [];
    private TextEditField? focusedInlineField;

    private static readonly XmlReaderSettings FragmentXmlSettings = new()
    {
        ConformanceLevel = ConformanceLevel.Fragment,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null
    };
    private const int MaxXmlValidCacheEntries = 512;
    private static readonly ConcurrentDictionary<string, bool> XmlValidCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<Color, Sprite> SolidSpriteCache = new();

    // Smooth page-flip & sliding frosted-indicator animation state
    private const double PageAnimDurationMs = 220.0;
    private bool pageAnimActive;
    private long pageAnimStartTick;
    private int pageAnimDir;
    private float pageSlideDist;
    private float indicatorOffsetFrom;
    private LayoutBox? activePageHost;
    private StaticWidget? activeTabIndicator;

    private void SetInlineFocus(TextEditField field, Action cancelAction)
    {
        focusedInlineField = field;
        activeInlineCancel = cancelAction;
        finishButton.Hotkey = null;
    }

    private void ClearInlineFocus(TextEditField field)
    {
        if (focusedInlineField != field) return;
        focusedInlineField = null;
        activeInlineCancel = null;
        AddOneTimePreInputCallback(_ =>
        {
            if (focusedInlineField == null && focusedSearchField == null) finishButton.Hotkey = Inputs.General.Cancel;
        });
    }

    private void ResetInlineFocus()
    {
        var prev = focusedInlineField;
        focusedInlineField = null;
        activeInlineCancel = null;
        prev?.FocusController.RelinquishFocus();
        if (focusedSearchField == null) finishButton.Hotkey = Inputs.General.Cancel;
    }

    private void ClearSliderFocus()
    {
        activeSliderStep = null;
        sliderFocus.RelinquishFocus();
    }

    // Quantized-RT GPU Gaussian blur: eliminates per-frame D3D11 RenderTarget alloc/dispose churn
    // during open/close tweens, sidebar animation, splitter drags, and window resize.
    private static WidgetDelegatedRenderer AddFastBlur(StaticWidget widget, int passes, Func<bool>? isAnimating = null, bool stableFullViewport = false)
    {
        WidgetNineSlice nineSlice = widget.NineSlice;
        WidgetDelegatedRenderer renderer = new(_OnRender, widget);
        widget.Components.Insert(0, renderer);
        return renderer;

        void DrawBlurSlice(GuiSprite sprite, NineSliceFlags flags, Matrix uiToPixel, IntRect pixelRect, IntVector2 rtSize)
        {
            if ((nineSlice.Flags & flags) != flags) return;
            Rect uiRect = sprite.RectProvider.ScreenRect;
            Rect uiPixelRect = uiToPixel.TransformRect(in uiRect);
            Rect uvRect = new(
                (uiPixelRect.X - pixelRect.X) / rtSize.X,
                (uiPixelRect.Y - pixelRect.Y) / rtSize.Y,
                uiPixelRect.Width / rtSize.X,
                uiPixelRect.Height / rtSize.Y);
            App.Graphics.Draw(new BlurQuad(uiRect, uvRect, sprite.UVRect));
        }

        void DrawFallbackSlice(GuiSprite sprite, NineSliceFlags flags, Color scaleColor)
        {
            if ((nineSlice.Flags & flags) == flags)
                App.Graphics.Draw(new Quad(sprite.RectProvider.ScreenRect, scaleColor, sprite.UVRect));
        }

        void _OnRender(GraphicsManager gfx, IntRect pixelRect, Rect uiScreenRect, Color colorScale)
        {
            var rules = WidgetRules.Instance;
            if (!Cosmoteer.Settings.FancyUIEffects || rules.BlurShader == null)
            {
                if (rules.BlurFallbackMaterial == null) return;
                App.Graphics.SetToMaterial(rules.BlurFallbackMaterial);
                App.Graphics.Texture = nineSlice.CenterSprite.Texture;
                DrawFallbackSlice(nineSlice.TopLeftSprite, NineSliceFlags.Left | NineSliceFlags.Top, colorScale);
                DrawFallbackSlice(nineSlice.TopSprite, NineSliceFlags.Top, colorScale);
                DrawFallbackSlice(nineSlice.TopRightSprite, NineSliceFlags.Top | NineSliceFlags.Right, colorScale);
                DrawFallbackSlice(nineSlice.LeftSprite, NineSliceFlags.Left, colorScale);
                DrawFallbackSlice(nineSlice.CenterSprite, NineSliceFlags.Center, colorScale);
                DrawFallbackSlice(nineSlice.RightSprite, NineSliceFlags.Right, colorScale);
                DrawFallbackSlice(nineSlice.BottomLeftSprite, NineSliceFlags.Left | NineSliceFlags.Bottom, colorScale);
                DrawFallbackSlice(nineSlice.BottomSprite, NineSliceFlags.Bottom, colorScale);
                DrawFallbackSlice(nineSlice.BottomRightSprite, NineSliceFlags.Right | NineSliceFlags.Bottom, colorScale);
                return;
            }

            Matrix uiToPixel = Matrix.ProjectionOrthographic(App.Graphics).Invert() * App.Graphics.Transform;
            Rect expanded = uiToPixel.TransformRect(nineSlice.Bleed.ExtendRect(uiScreenRect)).Inflate(1f);
            pixelRect = (IntRect)expanded;
            var windowSize = App.Window.Size;
            pixelRect = pixelRect.FindIntersection(new IntRect(in IntVector2.Zero, windowSize)) ?? IntRect.Zero;
            if (pixelRect.Width <= 0 || pixelRect.Height <= 0) return;

            bool animatingNow = isAnimating?.Invoke() == true;
            int effectivePasses = animatingNow ? 1 : Math.Max(1, passes);
            float uiScale = Math.Max(1f, widget.Root?.UIScale ?? 1f);
            int skirt = Math.Max(8, (int)MathF.Ceiling(effectivePasses * 6f * uiScale));

            IntVector2 bucketSize;
            if (stableFullViewport && animatingNow)
            {
                // Single fixed RT matching the viewport during open/close animations so scale tweens allocate zero RTs per frame.
                bucketSize = windowSize;
            }
            else
            {
                // Round RT dimensions up to 128px buckets (clamped to window) so RenderTargetCache hits during resize/drag.
                int neededW = Math.Min(windowSize.X, pixelRect.Width + skirt);
                int neededH = Math.Min(windowSize.Y, pixelRect.Height + skirt);
                int bw = Math.Min(windowSize.X, (neededW + 127) & ~127);
                int bh = Math.Min(windowSize.Y, (neededH + 127) & ~127);
                if (bw < neededW) bw = neededW;
                if (bh < neededH) bh = neededH;
                bucketSize = new IntVector2(bw, bh);
            }

            // Copy a pass/DPI-scaled skirt so multi-pass blur never samples un-cleared stale RT texels.
            IntRect copyRect = new(
                pixelRect.X,
                pixelRect.Y,
                Math.Min(windowSize.X - pixelRect.X, Math.Min(bucketSize.X, pixelRect.Width + skirt)),
                Math.Min(windowSize.Y - pixelRect.Y, Math.Min(bucketSize.Y, pixelRect.Height + skirt)));

            RenderTarget rt = RenderTargetCache.Alloc(bucketSize, depthStencil: false, 1, TextureSampleMode.Linear);
            try
            {
                var rtSize = rt.ActualSize;
                App.Graphics.SetToMaterial(rt);
                App.Graphics.Shader = rules.BlurShader;
                App.Graphics.SetVector2(ShaderConstantIDs.TextureSize, rtSize);
                App.Graphics.SetTexture(ShaderConstantIDs.Mask, nineSlice.CenterSprite.Texture);
                int totalPasses = effectivePasses * 2;
                for (int i = 0; i < totalPasses; i++)
                {
                    if (App.Graphics.RenderTarget == null)
                        App.Graphics.CopyBackBufferTo(rt, copyRect, IntVector2.Zero);
                    else
                        App.Graphics.RenderTarget.CopyTo(rt, copyRect, IntVector2.Zero);
                    Vector2 direction = (i & 1) == 0 ? new Vector2(1f, 0f) : new Vector2(0f, 1f);
                    direction *= colorScale.A;
                    App.Graphics.SetVector2(ShaderConstantIDs.BlurDirection, direction);
                    DrawBlurSlice(nineSlice.TopLeftSprite, NineSliceFlags.Left | NineSliceFlags.Top, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.TopSprite, NineSliceFlags.Top, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.TopRightSprite, NineSliceFlags.Top | NineSliceFlags.Right, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.LeftSprite, NineSliceFlags.Left, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.CenterSprite, NineSliceFlags.Center, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.RightSprite, NineSliceFlags.Right, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.BottomLeftSprite, NineSliceFlags.Left | NineSliceFlags.Bottom, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.BottomSprite, NineSliceFlags.Bottom, uiToPixel, pixelRect, rtSize);
                    DrawBlurSlice(nineSlice.BottomRightSprite, NineSliceFlags.Right | NineSliceFlags.Bottom, uiToPixel, pixelRect, rtSize);
                }
                App.Graphics.Texture = null;
            }
            finally
            {
                RenderTargetCache.Release(rt);
            }
        }
    }

    private SimpleBox CreateDockPlaceholder(float padding)
    {
        var dock = new SimpleBox { SelfActive = false };
        dock.NineSlice.Flags = NineSliceFlags.None;
        dock.Children.BorderPadding = new Borders(padding);
        return dock;
    }

    private static Button CreateSplitterHandle()
    {
        var handle = new Button { Text = "" };
        var cursor = App.Window.Cursors.GetOSCursor(OSCursor.SizeWE);
        handle.Components.Add(new WidgetInputStateCursors(handle.InputStateController)
        {
            HighlightedCursor = cursor,
            PressedCursor = cursor
        });
        PaintSplitterBar(handle.StateNormalNineSlice, Color.Zero);
        PaintSplitterBar(handle.StateHighlightedNineSlice, Hex(76, 196, 255, 220));
        PaintSplitterBar(handle.StatePressedNineSlice, Hex(148, 234, 255));
        PaintSplitterBar(handle.StateDisabledNineSlice, Color.Zero);
        return handle;
    }

    private static void PaintSplitterBar(WidgetNineSlice ns, Color color)
    {
        ns.LeftSprite.CopyFrom(Solid(Color.Zero));
        ns.RightSprite.CopyFrom(Solid(Color.Zero));
        ns.CenterSprite.CopyFrom(Solid(color));
        ns.LeftSprite.Bleed = Borders.Zero;
        ns.RightSprite.Bleed = Borders.Zero;
        ns.CenterSprite.Bleed = Borders.Zero;
        ns.Borders = new Borders(4f, 0f, 4f, 0f);
        ns.Bleed = Borders.Zero;
        ns.ProvidedRectPadding = Borders.Zero;
        ns.Flags = color.A > 0 ? NineSliceFlags.Left | NineSliceFlags.Center | NineSliceFlags.Right : NineSliceFlags.None;
    }

    private void StyleFrostedStatusButton(Button b)
    {
        toolbar.ApplyTactileButton(b, left: true, fontSize: 14, skipNormalDisabled: true);
        b.StateNormalTextRenderer.Color = Hex(212, 238, 255);
        b.StateDisabledTextRenderer.Color = Hex(146, 178, 206);
    }

    private static void StyleDockedStatusButton(Button b)
    {
        ApplyButtonSurface(b, Style.Flat);
        ForEachTextState(b, r =>
        {
            r.XmlFormatting = false;
            r.FontSize = 14;
            r.HAlignment = HAlignment.Left;
            r.OversizeMode = OversizeMode.Ellipses;
            r.Padding = new Borders(10, 0, 10, 0);
        });
        b.StateNormalTextRenderer.Color = Hex(212, 238, 255);
        b.StateHighlightedTextRenderer.Color = Color.White;
        b.StateDisabledTextRenderer.Color = Hex(146, 178, 206);
    }

    private static void StyleDockedActionButton(Button b)
    {
        ApplyButtonSurface(b, Style.Normal);
        ForEachTextState(b, r =>
        {
            r.XmlFormatting = false;
            r.FontSize = 15;
            r.HAlignment = HAlignment.Center;
            r.OversizeMode = OversizeMode.Shrink;
            r.Padding = new Borders(6, 0, 6, 0);
        });
    }

    private static void StyleDockedTabButton(Button b, bool active)
    {
        PaintBox(b.StateNormalNineSlice, Color.Zero, Color.Zero, 0);
        PaintBox(b.StateDisabledNineSlice, Color.Zero, Color.Zero, 0);
        PaintBox(b.StateHighlightedNineSlice, active ? SegActiveHoverFill : SegInactiveHoverFill,
            active ? SegActiveHoverBorder : SegInactiveHoverBorder);
        PaintBox(b.StatePressedNineSlice, active ? SegActiveFill : SegInactivePressFill, SegActiveBorder);
        ForEachTextState(b, r =>
        {
            r.XmlFormatting = false;
            r.FontSize = 14;
            r.HAlignment = HAlignment.Center;
            r.OversizeMode = OversizeMode.Shrink;
            r.Padding = new Borders(6, 0, 6, 0);
        });
        b.StateNormalTextRenderer.Color = active ? Hex(238, 248, 255) : Hex(156, 192, 224);
        b.StateHighlightedTextRenderer.Color = Color.White;
        b.StatePressedTextRenderer.Color = Hex(238, 249, 255);
        b.StateDisabledTextRenderer.Color = TextDimmed;
    }

    private void ClearFloatingDocks()
    {
        detailsTabDock.Children.Clear();
        detailsTabDock.SelfActive = false;
        details.Rect = new Rect(2, 0, -4, -52);
        details.Children.BorderPadding = new Borders(7);
        activePageHost = null;
        activeTabIndicator = null;
        pageAnimActive = false;
        lastDetailsRightInset = -1f;
    }

    private void TickPageTransition()
    {
        if (!pageAnimActive) return;
        double elapsedMs = Stopwatch.GetElapsedTime(pageAnimStartTick).TotalMilliseconds;
        float t = !Cosmoteer.Settings.UIAnimations ? 1f : Math.Clamp((float)(elapsedMs / PageAnimDurationMs), 0f, 1f);
        float inv = 1f - t;
        float ease = 1f - inv * inv * inv; // EaseOutCubic: crisp, natural glide
        float fadeEase = 1f - inv * inv;

        if (activeTabIndicator != null)
            activeTabIndicator.RenderSettings.LocationOffset = t >= 1f ? Vector2.Zero : new Vector2(indicatorOffsetFrom * (1f - ease), 0f);

        if (activePageHost != null)
        {
            activePageHost.RenderSettings.LocationOffset = t >= 1f ? Vector2.Zero : new Vector2(pageAnimDir * pageSlideDist * (1f - ease), 0f);
            activePageHost.RenderSettings.ColorScale = t >= 1f ? Color.White : new Color(1f, 1f, 1f, 0.08f + 0.92f * fadeEase);
        }

        if (t >= 1f) pageAnimActive = false;
    }

    private void LayoutDetailsDocks(bool force = false)
    {
        if (!detailsTabDock.SelfActive)
        {
            details.Rect = new Rect(2, 0, -4, -52);
            details.Children.BorderPadding = new Borders(7);
            return;
        }

        bool detailsFloating = deck.DetailsBarFloating;
        float sb = detailsFloating && details.VerticalScrollBar.IsActive ? details.VerticalScrollBar.Width + 2f : 0f;
        float rightInset = detailsFloating ? 10f + sb : 2f;
        if (!force && Math.Abs(rightInset - lastDetailsRightInset) < 0.5f && Math.Abs(effectiveDetailsSplit - lastDetailsSplit) < 0.0005f) return;
        lastDetailsRightInset = rightInset;
        lastDetailsSplit = effectiveDetailsSplit;

        float detailsSpan = Math.Max(0.18f, 1f - effectiveDetailsSplit);
        if (detailsFloating)
        {
            details.Rect = new Rect(2, 0, -4, -52);
            details.Children.BorderPadding = new Borders(7, 7, 7, 63f);

            const float leftInset = 10f;
            const float bottomBase = 52f + 10f; // Clear rightBottom (52px) + 10px floating gap
            const float tabHeight = 46f;
            detailsTabDock.AnchorRect = new Rect(effectiveDetailsSplit, 1f, detailsSpan, 0f);
            detailsTabDock.Rect = new Rect(leftInset, -(bottomBase + tabHeight), -(leftInset + rightInset), tabHeight);
        }
        else
        {
            // Docked mode: constant 100%-width 40px tab strip between details ScrollBox and rightBottom — zero shift on tab switch.
            const float stripBottom = 54f;
            const float stripHeight = 40f;
            details.Rect = new Rect(2, 0, -4, -(stripBottom + stripHeight + 2f));
            details.Children.BorderPadding = new Borders(7);
            detailsTabDock.AnchorRect = new Rect(effectiveDetailsSplit, 1f, detailsSpan, 0f);
            detailsTabDock.Rect = new Rect(2f, -(stripBottom + stripHeight), -4f, stripHeight);
        }
    }

    // Style A — Starship Segmented Glass Card palette
    private static Color Hex(byte r, byte g, byte b, byte a = 255) => new(r / 255f, g / 255f, b / 255f, a / 255f);

    private static Sprite Solid(Color color)
    {
        if (!SolidSpriteCache.TryGetValue(color, out var sprite))
            SolidSpriteCache[color] = sprite = new Sprite((Texture?)null, color, Vector2.Zero, Rect.Zero);
        return sprite;
    }

    private static readonly Color CardFill = Hex(10, 23, 38, 226);
    private static readonly Color CardBorder = Hex(30, 70, 110, 235);
    private static readonly Color CardDividerColor = Hex(22, 50, 78, 210);
    private static readonly Color HeaderFill = Hex(15, 35, 58, 236);
    private static readonly Color HeaderHoverFill = Hex(26, 58, 94, 248);
    private static readonly Color HeaderPressFill = Hex(12, 29, 48, 248);
    private static readonly Color HeaderHoverBorder = Hex(62, 142, 210, 235);
    private static readonly Color HeaderTitleColor = Hex(138, 216, 255);
    private static readonly Color HeaderTitleHover = Hex(212, 244, 255);
    private static readonly Color HeaderCountColor = Hex(118, 156, 190);

    private static readonly Color DotEnabledColor = Hex(76, 214, 146);
    private static readonly Color DotDisabledColor = Hex(132, 162, 190);
    private static readonly Color DotModifiedColor = Hex(96, 196, 255);

    private static readonly Color BannerInfoFill = Hex(14, 38, 64, 240);
    private static readonly Color BannerInfoBorder = Hex(48, 128, 196, 235);
    private static readonly Color BannerInfoText = Hex(212, 238, 255);
    private static readonly Color BannerSuccessFill = Hex(14, 46, 36, 240);
    private static readonly Color BannerSuccessBorder = Hex(46, 168, 118, 235);
    private static readonly Color BannerSuccessText = Hex(182, 245, 214);

    private static readonly Color TextPrimary = Hex(224, 238, 252);
    private static readonly Color TextMuted = Hex(128, 158, 188);
    private static readonly Color TextDimmed = Hex(84, 108, 134);
    private static readonly Color TextValue = Hex(126, 214, 255);

    private static readonly Color TroughFill = Hex(6, 15, 26, 242);
    private static readonly Color TroughBorder = Hex(28, 62, 97, 238);
    private static readonly Color InputFill = Hex(7, 18, 31, 242);
    private static readonly Color InputFocusFill = Hex(10, 26, 44, 250);
    private static readonly Color InputHoverFill = Hex(14, 34, 56, 248);
    private static readonly Color InputPressFill = Hex(5, 13, 23, 248);
    private static readonly Color InputDisabledFill = Hex(8, 18, 29, 185);
    private static readonly Color InputBorder = Hex(34, 75, 115, 240);
    private static readonly Color InputHoverBorder = Hex(0, 188, 255, 250);
    private static readonly Color InputDisabledBorder = Hex(26, 50, 74, 185);
    private static readonly Color SelectionHighlight = Hex(28, 92, 148, 210);

    private static readonly Color SegActiveFill = Hex(22, 66, 107);
    private static readonly Color SegActiveHoverFill = Hex(28, 82, 132);
    private static readonly Color SegActiveBorder = Hex(47, 134, 199);
    private static readonly Color SegActiveHoverBorder = Hex(78, 174, 242);
    private static readonly Color SegActiveDisabledFill = Hex(18, 42, 66, 215);
    private static readonly Color SegActiveDisabledBorder = Hex(38, 72, 102, 200);
    private static readonly Color SegInactiveHoverFill = Hex(17, 44, 71, 225);
    private static readonly Color SegInactiveHoverBorder = Hex(36, 80, 122, 200);
    private static readonly Color SegInactivePressFill = Hex(12, 34, 56, 240);

    private static readonly Color WarnBg = Hex(56, 15, 22, 238);
    private static readonly Color WarnBorder = Hex(235, 58, 52, 235);
    private static readonly Color WarnText = Hex(255, 118, 114);

    private static readonly Color AmberBg = Hex(38, 26, 11, 225);
    private static readonly Color AmberBorder = Hex(196, 128, 32, 215);
    private static readonly Color AmberText = Hex(245, 184, 78);

    internal static string FormatOptionDisplayValue(OptionSpec spec, string value) => ValueText(spec, value);

    private static string ValueText(OptionSpec spec, string value, Mod? mod = null) => spec.Kind switch
    {
        "bool" => value == "true" ? L10n.T("ui.settings.valueOn") : L10n.T("ui.settings.valueOff"),
        "choice" => value.Length == 0 ? L10n.T("ui.settings.emptyValue") : OptionChoiceLabel(mod, spec, value),
        "number" => value + spec.Unit,
        _ => value.Length == 0 ? L10n.T("ui.settings.emptyValue") : value
    };

    private static bool TryParseInlineNumber(OptionSpec spec, string raw, out string normalized) =>
        Options.TryParseOptionNumber(spec, raw, snapToBounds: true, out normalized);

    private static void ClearBorderBleed(WidgetNineSlice ns)
    {
        ns.TopLeftSprite.Bleed = Borders.Zero;
        ns.TopSprite.Bleed = Borders.Zero;
        ns.TopRightSprite.Bleed = Borders.Zero;
        ns.LeftSprite.Bleed = Borders.Zero;
        ns.RightSprite.Bleed = Borders.Zero;
        ns.BottomLeftSprite.Bleed = Borders.Zero;
        ns.BottomSprite.Bleed = Borders.Zero;
        ns.BottomRightSprite.Bleed = Borders.Zero;
    }

    private static void PaintBox(WidgetNineSlice ns, Color fill, Color border, float thickness = 1f)
    {
        ns.CenterSprite.CopyFrom(Solid(fill));
        ns.CenterSprite.Bleed = Borders.Zero;
        if (thickness > 0)
        {
            ns.CopyBordersFrom(Solid(border));
            ClearBorderBleed(ns);
            ns.Borders = new Borders(thickness);
            ns.Flags = NineSliceFlags.All;
        }
        else
        {
            ns.Borders = Borders.Zero;
            ns.Flags = fill.A > 0 ? NineSliceFlags.Center : NineSliceFlags.None;
        }
        ns.Bleed = Borders.Zero;
        ns.ProvidedRectPadding = Borders.Zero;
    }

    private static void PaintRecessedButton(Button b, Color textColor, Color disabledText, HAlignment align = HAlignment.Center, int fontSize = 14)
    {
        PaintBox(b.StateNormalNineSlice, InputFill, InputBorder);
        PaintBox(b.StateHighlightedNineSlice, InputHoverFill, InputHoverBorder);
        PaintBox(b.StatePressedNineSlice, InputPressFill, InputHoverBorder);
        PaintBox(b.StateDisabledNineSlice, InputDisabledFill, InputDisabledBorder);
        var oversize = align == HAlignment.Left ? OversizeMode.Ellipses : OversizeMode.Shrink;
        var pad = new Borders(8, 0, 8, 0);
        ForEachTextState(b, r =>
        {
            r.XmlFormatting = false;
            r.FontSize = fontSize;
            r.HAlignment = align;
            r.OversizeMode = oversize;
            r.Padding = pad;
            r.Color = textColor;
        });
        b.StateHighlightedTextRenderer.Color = Color.White;
        b.StateDisabledTextRenderer.Color = disabledText;
    }

    private static void PaintSegment(Button b, bool active)
    {
        if (active)
        {
            PaintBox(b.StateNormalNineSlice, SegActiveFill, SegActiveBorder);
            PaintBox(b.StateHighlightedNineSlice, SegActiveHoverFill, SegActiveHoverBorder);
            PaintBox(b.StatePressedNineSlice, SegActiveFill, SegActiveHoverBorder);
            PaintBox(b.StateDisabledNineSlice, SegActiveDisabledFill, SegActiveDisabledBorder);
            b.StateNormalTextRenderer.Color = Hex(238, 248, 255);
            b.StateHighlightedTextRenderer.Color = Color.White;
            b.StatePressedTextRenderer.Color = Hex(238, 248, 255);
            b.StateDisabledTextRenderer.Color = Hex(126, 154, 180);
        }
        else
        {
            PaintBox(b.StateNormalNineSlice, Color.Zero, Color.Zero, 0);
            PaintBox(b.StateHighlightedNineSlice, SegInactiveHoverFill, SegInactiveHoverBorder);
            PaintBox(b.StatePressedNineSlice, SegInactivePressFill, SegActiveBorder);
            PaintBox(b.StateDisabledNineSlice, Color.Zero, Color.Zero, 0);
            b.StateNormalTextRenderer.Color = Hex(142, 174, 204);
            b.StateHighlightedTextRenderer.Color = Hex(216, 238, 255);
            b.StatePressedTextRenderer.Color = Hex(232, 246, 255);
            b.StateDisabledTextRenderer.Color = TextDimmed;
        }
    }

    private static LayoutBox MakeColumnBox(float verticalGap = 0f)
    {
        var box = new LayoutBox();
        box.NineSlice.Flags = NineSliceFlags.None;
        box.Children.LayoutAlgorithm = LayoutAlgorithms.StretchTopToBottom;
        box.Children.WidgetPadding = new Vector2(0, verticalGap);
        box.Children.ClipChildren = false;
        box.Children.CullChildren = false;
        box.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
        return box;
    }

    private static StaticWidget Hairline(Color color)
    {
        var line = new StaticWidget { Height = 1f };
        PaintBox(line.NineSlice, color, Color.Zero, 0);
        return line;
    }

    private static StaticWidget Spacer(float height)
    {
        var gap = new StaticWidget { Height = height };
        gap.NineSlice.Flags = NineSliceFlags.None;
        return gap;
    }

    private static Label MakeParagraph(string text, int size = 15, int tone = 0)
    {
        var label = TextLine(text, size, tone);
        label.TextRenderer.OversizeMode = OversizeMode.Wrap;
        label.TextRenderer.Padding = new Borders(0, 0, 0, 0);
        label.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
        return label;
    }

    private string FormatWhenText(Mod m, OptionSpec spec, Dictionary<string, OptionSpec> byKey)
    {
        var sets = Options.EffectiveUiWhenSets(spec);
        if (sets.Length == 0) return "";
        string orSep = L10n.T("ui.settings.whenOr");
        string andSep = L10n.T("ui.settings.whenAnd");
        var clauses = new List<string>(sets.Length);
        foreach (var set in sets)
        {
            var parts = new List<string>(set.Count);
            foreach (var (condKey, allowed) in set)
            {
                if (!byKey.TryGetValue(condKey, out var target)) continue;
                string expected = string.Join(orSep, allowed.Select(v => ValueText(target, v, m)));
                parts.Add(L10n.T("ui.settings.whenCondition", OptionLabel(m, target), expected));
            }
            if (parts.Count > 0) clauses.Add(string.Join(andSep, parts));
        }
        return clauses.Count == 0 ? "" : L10n.T("ui.settings.whenRequires", string.Join(orSep, clauses));
    }

    private static SimpleBox Divider()
    {
        var wrap = Row(6);
        var line = new MenuSeparator();
        line.AnchorRect = new Rect(0, 0.5f, 1, 0);
        line.Rect = new Rect(0, 0, 0, 1);
        wrap.AddChild(line);
        return wrap;
    }

    private static Dictionary<string, List<int>> BuildWhenDependents(OptionSpec[] specs)
    {
        var direct = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        void AddDep(string key, int idx)
        {
            if (!direct.TryGetValue(key, out var list)) direct[key] = list = [];
            if (!list.Contains(idx)) list.Add(idx);
        }
        for (int i = 0; i < specs.Length; i++)
        {
            var sets = Options.EffectiveUiWhenSets(specs[i]);
            for (int s = 0; s < sets.Length; s++)
                foreach (var condKey in sets[s].Keys) AddDep(condKey, i);
        }
        if (direct.Count == 0) return direct;

        // Expand transitive dependencies once so changing any option updates itself and all downstream dependents.
        var expanded = new Dictionary<string, List<int>>(specs.Length, StringComparer.Ordinal);
        var indexByKey = new Dictionary<string, int>(specs.Length, StringComparer.Ordinal);
        for (int i = 0; i < specs.Length; i++) indexByKey[specs[i].Key] = i;

        for (int i = 0; i < specs.Length; i++)
        {
            string rootKey = specs[i].Key;
            var visited = new HashSet<int> { i };
            var queue = new Queue<int>();
            queue.Enqueue(i);
            var list = new List<int> { i };
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                if (!direct.TryGetValue(specs[cur].Key, out var nexts)) continue;
                for (int j = 0; j < nexts.Count; j++)
                {
                    int dep = nexts[j];
                    if (visited.Add(dep)) { list.Add(dep); queue.Enqueue(dep); }
                }
            }
            expanded[rootKey] = list;
        }
        return expanded;
    }

    private void DrawSections(Mod m)
    {
        string description = m.Description;
        bool hasIntro = m.Info.Logo != null || !string.IsNullOrWhiteSpace(description);
        bool hasConfig = m.Specs.Length > 0;
        if (!hasIntro && !hasConfig) return;

        details.AddChild(Divider());

        // Single-section mods need no tab strip: render a clean heading + content directly.
        if (!hasConfig)
        {
            var titleRow = Row(26);
            Place(titleRow, TextLine(L10n.T("ui.settings.introTitle"), 16, 1), 0, 100);
            details.AddChild(titleRow);
            DrawIntro(m, description, details.AddChild);
            return;
        }

        bool showConfig = !hasIntro || m.ConfigExpanded;
        Button? introTab = null;
        Button? configTab = null;
        Label? configHeading = null;
        Button? defaults = null;

        var pageHost = MakeColumnBox(verticalGap: 3f);
        activePageHost = pageHost;

        LayoutBox? cachedIntroHost = null;
        LayoutBox? cachedConfigHost = null;
        Action<string?>? syncConfigStates = null;

        void UpdateHeader()
        {
            int changed = m.ChangedOptions;
            string count = changed == 0 ? L10n.P("ui.settings.optionCount", m.Specs.Length, m.Specs.Length) :
                L10n.P("ui.settings.changedOptionCount", changed, changed);
            string titleText = L10n.T("ui.settings.configTitle", count);
            if (configTab != null) configTab.Text = titleText;
            if (configHeading != null) configHeading.Text = titleText;
            if (defaults != null)
            {
                bool anyNonDefault = false;
                if (m.On)
                {
                    for (int i = 0; i < m.Specs.Length; i++)
                    {
                        var s = m.Specs[i];
                        if (s.Default != m.Values[s.Key]) { anyNonDefault = true; break; }
                    }
                }
                defaults.SelfInputActive = anyNonDefault;
            }
        }

        LayoutBox BuildIntroHost()
        {
            var host = MakeColumnBox(verticalGap: 3f);
            DrawIntro(m, description, host.AddChild);
            return host;
        }

        LayoutBox BuildConfigHost()
        {
            var host = MakeColumnBox(verticalGap: 3f);

            var configTopRow = Row(28);
            string defaultsLabel = L10n.T("ui.settings.restoreDefaults");
            float defW = Math.Clamp(MathF.Ceiling(EstimateTextWidth(defaultsLabel, 14) * 1.08f) + 22f, 82f, 156f);
            if (!hasIntro)
            {
                configHeading = TextLine("", 16, 1);
                configHeading.AnchorRect = new Rect(0f, 0f, 1f, 1f);
                configHeading.Rect = new Rect(0f, 0f, -(defW + 8f), 0f);
                configTopRow.AddChild(configHeading);
            }
            defaults = MakeButton(defaultsLabel, Style.Flat);
            defaults.Height = 26f;
            ForEachTextState(defaults, r =>
            {
                r.FontSize = 14;
                r.HAlignment = HAlignment.Center;
                r.OversizeMode = OversizeMode.Shrink;
                r.Padding = new Borders(6, 0, 6, 0);
            });
            defaults.AnchorRect = new Rect(1f, 0.5f, 0f, 0f);
            defaults.Rect = new Rect(-defW, -13f, defW, 26f);
            defaults.Clicked += (_, _) => Guard(() =>
            {
                if (!m.On) return;
                bool wasEdited = m.Edited;
                bool changedAny = false;
                for (int i = 0; i < m.Specs.Length; i++)
                {
                    var spec = m.Specs[i];
                    if (m.Values[spec.Key] != spec.Default)
                    {
                        m.Set(spec, spec.Default);
                        changedAny = true;
                    }
                }
                if (!changedAny) return;
                bool detailsStyleChanged = m.Id == Entry.Id && appliedDetailsFloating != deck.DetailsBarFloating;
                if (m.Id == Entry.Id) ApplyBarStyle(redrawDetails: detailsStyleChanged);
                if (!detailsStyleChanged) syncConfigStates?.Invoke(null);
                if (wasEdited != m.Edited || m.Id == Entry.Id) DrawList();
                UpdateStatus();
            });
            configTopRow.AddChild(defaults);
            host.AddChild(configTopRow);

            var enableHint = MakeParagraph(L10n.T("ui.settings.enableToEdit"), 14);
            enableHint.SelfActive = !m.On;
            detailsEnableHintLabel = enableHint;
            host.AddChild(enableHint);
            if (m.RequiresNewerModDeck)
                host.AddChild(MakeParagraph(L10n.T("ui.lists.details.newerModDeckRequired", m.MinModDeckVersion!, ModDeckApi.Version), 14, -1));

            var byKey = new Dictionary<string, OptionSpec>(m.Specs.Length, StringComparer.Ordinal);
            for (int i = 0; i < m.Specs.Length; i++) byKey[m.Specs[i].Key] = m.Specs[i];
            var dependents = BuildWhenDependents(m.Specs);

            // Partition consecutive options by group into glass cards.
            var groups = new List<(string Name, List<OptionSpec> Specs)>();
            foreach (var spec in m.Specs)
            {
                string optionGroup = OptionGroup(m, spec);
                if (groups.Count == 0 || groups[^1].Name != optionGroup)
                    groups.Add((optionGroup, [spec]));
                else
                    groups[^1].Specs.Add(spec);
            }

            var optionUpdaters = new List<Func<bool>>(m.Specs.Length);
            var cardSyncs = new List<(StaticWidget? Gap, LayoutBox Card, Func<bool> Sync)>(groups.Count);

            void SyncCards()
            {
                bool anyPrevCard = false;
                for (int i = 0; i < cardSyncs.Count; i++)
                {
                    var (gap, card, sync) = cardSyncs[i];
                    bool visible = sync();
                    if (card.SelfActive != visible) card.SelfActive = visible;
                    if (gap != null)
                    {
                        bool showGap = visible && anyPrevCard;
                        if (gap.SelfActive != showGap) gap.SelfActive = showGap;
                    }
                    if (visible) anyPrevCard = true;
                }
            }

            void SyncOptionStates(string? changedKey)
            {
                bool visibilityChanged = false;
                if (changedKey != null && dependents.TryGetValue(changedKey, out var affected))
                {
                    for (int i = 0; i < affected.Count; i++)
                        visibilityChanged |= optionUpdaters[affected[i]]();
                }
                else
                {
                    for (int i = 0; i < optionUpdaters.Count; i++)
                        visibilityChanged |= optionUpdaters[i]();
                }
                if (changedKey == null || visibilityChanged) SyncCards();
                UpdateHeader();
            }

            syncConfigStates = SyncOptionStates;
            activeSyncOptionStates = SyncOptionStates;

            for (int g = 0; g < groups.Count; g++)
            {
                var (groupName, specs) = groups[g];
                StaticWidget? cardGap = g > 0 ? Spacer(5f) : null;
                if (cardGap != null) host.AddChild(cardGap);

                var card = MakeColumnBox();
                PaintBox(card.NineSlice, CardFill, CardBorder);

                var body = MakeColumnBox();
                StaticWidget? headerDivider = null;
                WidgetTextRenderer? countRenderer = null;
                int lastVisibleCount = -1;
                if (groupName.Length > 0)
                {
                    // Silently collapsible header: clean flat surface with hover highlight, zero colored left stripe or arrows.
                    var headerBtn = new Button();
                    headerBtn.Height = 32f;
                    PaintBox(headerBtn.StateNormalNineSlice, HeaderFill, Color.Zero, 0);
                    PaintBox(headerBtn.StateHighlightedNineSlice, HeaderHoverFill, HeaderHoverBorder, 1f);
                    PaintBox(headerBtn.StatePressedNineSlice, HeaderPressFill, CardBorder, 1f);
                    PaintBox(headerBtn.StateDisabledNineSlice, HeaderFill, Color.Zero, 0);
                    ForEachTextState(headerBtn, r =>
                    {
                        r.XmlFormatting = false;
                        r.FontSize = 15;
                        r.HAlignment = HAlignment.Left;
                        r.OversizeMode = OversizeMode.Ellipses;
                        r.Padding = new Borders(11, 0, 62, 0);
                        r.Color = HeaderTitleColor;
                    });
                    headerBtn.StateHighlightedTextRenderer.Color = HeaderTitleHover;
                    headerBtn.Text = groupName;

                    countRenderer = new WidgetTextRenderer(headerBtn);
                    countRenderer.CopySettingsFrom(headerBtn.StateNormalTextRenderer);
                    countRenderer.SelfActive = true;
                    countRenderer.HAlignment = HAlignment.Right;
                    countRenderer.VAlignment = VAlignment.Center;
                    countRenderer.FontSize = 13;
                    countRenderer.Padding = new Borders(6, 0, 12, 0);
                    countRenderer.Color = HeaderCountColor;
                    headerBtn.Components.Add(countRenderer);

                    headerDivider = Hairline(CardDividerColor);
                    string groupKey = groupName;
                    var capturedBody = body;
                    var capturedDivider = headerDivider;
                    headerBtn.Clicked += (_, _) => Guard(() =>
                    {
                        bool collapsed = m.CollapsedGroups.Add(groupKey);
                        if (!collapsed) m.CollapsedGroups.Remove(groupKey);
                        capturedBody.SelfActive = !collapsed;
                        capturedDivider.SelfActive = !collapsed;
                    });

                    card.AddChild(headerBtn);
                    card.AddChild(headerDivider);
                }

                var itemEntries = new List<(OptionSpec Spec, StaticWidget? Divider, LayoutBox Item)>(specs.Count);
                for (int i = 0; i < specs.Count; i++)
                {
                    StaticWidget? itemDiv = i > 0 ? Hairline(CardDividerColor) : null;
                    if (itemDiv != null) body.AddChild(itemDiv);
                    var (itemBox, updater) = DrawOption(m, specs[i], byKey, SyncOptionStates);
                    body.AddChild(itemBox);
                    itemEntries.Add((specs[i], itemDiv, itemBox));
                    optionUpdaters.Add(updater);
                }
                card.AddChild(body);
                host.AddChild(card);

                string capturedGroup = groupName;
                cardSyncs.Add((cardGap, card, () =>
                {
                    int visibleCount = 0;
                    for (int i = 0; i < itemEntries.Count; i++)
                    {
                        var (_, itemDiv, itemBox) = itemEntries[i];
                        bool shown = itemBox.SelfActive;
                        if (itemDiv != null)
                        {
                            bool showDiv = shown && visibleCount > 0;
                            if (itemDiv.SelfActive != showDiv) itemDiv.SelfActive = showDiv;
                        }
                        if (shown) visibleCount++;
                    }
                    if (visibleCount == 0) return false;
                    if (countRenderer != null && lastVisibleCount != visibleCount)
                    {
                        lastVisibleCount = visibleCount;
                        countRenderer.Text = L10n.P("ui.settings.optionCount", visibleCount, visibleCount);
                    }
                    bool collapsed = capturedGroup.Length > 0 && m.CollapsedGroups.Contains(capturedGroup);
                    if (body.SelfActive == collapsed) body.SelfActive = !collapsed;
                    if (headerDivider != null && headerDivider.SelfActive == collapsed) headerDivider.SelfActive = !collapsed;
                    return true;
                }));
            }

            SyncOptionStates(null);
            return host;
        }

        void RenderPage(bool configPage)
        {
            ResetInlineFocus();
            ClearSliderFocus();
            pageHost.Children.Clear();
            LayoutDetailsDocks(force: true);

            if (!configPage)
            {
                cachedIntroHost ??= BuildIntroHost();
                pageHost.AddChild(cachedIntroHost);
                UpdateHeader();
                return;
            }

            if (cachedConfigHost == null)
            {
                cachedConfigHost = BuildConfigHost();
            }
            else
            {
                syncConfigStates?.Invoke(null);
            }
            pageHost.AddChild(cachedConfigHost);
        }

        bool detailsFloating = deck.DetailsBarFloating;

        void SwitchTab(bool toConfig)
        {
            if (m.ConfigExpanded == toConfig && m.IntroExpanded == !toConfig) return;
            m.ConfigExpanded = toConfig;
            m.IntroExpanded = !toConfig;
            if (detailsFloating)
            {
                if (introTab != null) toolbar.SetSquircleTabActive(introTab, !toConfig);
                if (configTab != null) toolbar.SetSquircleTabActive(configTab, toConfig);
            }
            else
            {
                if (introTab != null) StyleDockedTabButton(introTab, !toConfig);
                if (configTab != null) StyleDockedTabButton(configTab, toConfig);
            }
            if (activeTabIndicator != null)
            {
                float halfW = Math.Max(40f, activeTabIndicator.ScreenRect.Width + 4f);
                float prevOffset = activeTabIndicator.RenderSettings.LocationOffset.X;
                indicatorOffsetFrom = (toConfig ? -halfW : halfW) + prevOffset;
                activeTabIndicator.AnchorRect = new Rect(toConfig ? 0.5f : 0f, 0f, 0.5f, 1f);
            }
            details.VerticalScrollBar.Value = 0f;
            RenderPage(toConfig);
            pageAnimDir = toConfig ? 1 : -1;
            pageSlideDist = Math.Clamp(details.ScreenRect.Width * 0.28f, 68f, 128f);
            pageAnimStartTick = Stopwatch.GetTimestamp();
            pageAnimActive = true;
            TickPageTransition();
            SaveUiStateNow();
        }

        if (hasIntro)
        {
            var indicator = new StaticWidget { SelfInputActive = false };
            if (detailsFloating) toolbar.ApplySquircleTabIndicator(indicator.NineSlice);
            else PaintBox(indicator.NineSlice, SegActiveFill, SegActiveBorder);
            indicator.AnchorRect = new Rect(showConfig ? 0.5f : 0f, 0f, 0.5f, 1f);
            indicator.Rect = detailsFloating ? new Rect(2f, 2f, -4f, -4f) : new Rect(1f, 1f, -2f, -2f);
            detailsTabDock.AddChild(indicator);
            activeTabIndicator = indicator;

            introTab = new Button { Text = L10n.T("ui.settings.introTitle") };
            if (detailsFloating) toolbar.ApplySquircleTabButton(introTab, !showConfig);
            else StyleDockedTabButton(introTab, !showConfig);
            introTab.AnchorRect = new Rect(0, 0, 0.5f, 1);
            introTab.Rect = detailsFloating ? new Rect(2, 2, -4, -4) : new Rect(1, 1, -2, -2);
            introTab.Clicked += (_, _) => Guard(() => SwitchTab(false));
            detailsTabDock.AddChild(introTab);

            configTab = new Button();
            if (detailsFloating) toolbar.ApplySquircleTabButton(configTab, showConfig);
            else StyleDockedTabButton(configTab, showConfig);
            configTab.AnchorRect = new Rect(0.5f, 0, 0.5f, 1);
            configTab.Rect = detailsFloating ? new Rect(2, 2, -4, -4) : new Rect(1, 1, -2, -2);
            configTab.Clicked += (_, _) => Guard(() => SwitchTab(true));
            detailsTabDock.AddChild(configTab);
            detailsTabDock.SelfActive = true;
        }

        RenderPage(showConfig);
        details.AddChild(pageHost);
    }

    private static bool IsValidXmlFragment(string text)
    {
        if (text.IndexOf('<') < 0 && text.IndexOf('&') < 0) return false;
        if (XmlValidCache.TryGetValue(text, out bool valid)) return valid;
        bool result;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), FragmentXmlSettings);
            while (reader.Read()) { }
            result = true;
        }
        catch (XmlException)
        {
            result = false;
        }
        if (XmlValidCache.Count >= MaxXmlValidCacheEntries) XmlValidCache.Clear();
        return XmlValidCache[text] = result;
    }

    internal static float ComputeIntroLogoHeight(Vector2 desiredSize, float availableWidth) =>
        desiredSize.X > 0f && availableWidth > 0f
            ? Math.Min(240f, desiredSize.Y * Math.Min(1f, availableWidth / desiredSize.X))
            : Math.Min(240f, desiredSize.Y);

    private void DrawIntro(Mod m, string text, Action<Widget> addChild)
    {
        if (m.Info.Logo is { } path && pictures.LoadImage(path.ToString(), mipLevels: 2) is { } texture)
        {
            var image = new Image(texture);
            image.Sprite.ScaleMode = SpriteScaleMode.ShrinkFitMaintainAspect;
            var size = image.Sprite.DesiredSize;
            float initialW = details.ScreenRect.Width > 80f ? details.ScreenRect.Width - 28f : 360f;
            image.Height = ComputeIntroLogoHeight(size, initialW);
            image.ScreenRectSizeChanged += (_, _) =>
            {
                if (size.X <= 0 || image.ScreenRect.Width <= 0) return;
                float height = ComputeIntroLogoHeight(size, image.ScreenRect.Width);
                if (Math.Abs(image.Height - height) > .5f) image.Height = height;
            };
            addChild(image);
        }
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            if (IsValidXmlFragment(text))
            {
                var label = TextLine("", 15);
                label.TextRenderer.OversizeMode = OversizeMode.Wrap;
                label.TextRenderer.Padding = new Borders(2, 0, 2, 0);
                label.TextRenderer.XmlFormatting = true;
                label.Text = text;
                label.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
                addChild(label);
                return;
            }
            addChild(MakeParagraph(text));
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + L10n.T("ui.settings.introPlainTextFallback", m.Id, e.Message));
            addChild(MakeParagraph(text));
        }
    }

    private void ApplyInPlaceChange(Mod m, OptionSpec spec, string nextValue, Action<string?> syncStates)
    {
        bool dirty = m.Edited;
        m.Set(spec, nextValue);
        if (m.Id == Entry.Id && spec.Key == Deck.BarStyleKey)
        {
            bool detailsStyleChanged = appliedDetailsFloating != deck.DetailsBarFloating;
            ApplyBarStyle(redrawDetails: detailsStyleChanged);
            if (!detailsStyleChanged) syncStates(spec.Key);
            if (dirty != m.Edited) DrawList();
            UpdateStatus();
            return;
        }
        syncStates(spec.Key);
        if (dirty != m.Edited || (m.Id == Entry.Id && spec.Key == "compact")) DrawList();
        UpdateStatus();
    }

    private (TextEditField Field, Action<bool, string, string> Update) BuildInlineInput(
        Mod m, OptionSpec spec, Dictionary<string, OptionSpec> byKey, Action<string?> syncStates, HAlignment align)
    {
        bool isNumber = spec.Kind == "number";
        var field = new TextEditField(TextEditField.Style.SingleLine)
        {
            BlockOtherInputWhileFocused = true,
            AutoEnableIME = !isNumber
        };
        var inner = field.InternalTextField;
        inner.StateNormalNineSlice.Flags = NineSliceFlags.None;
        inner.StateHighlightedNineSlice.Flags = NineSliceFlags.None;
        inner.StatePressedNineSlice.Flags = NineSliceFlags.None;
        inner.StateDisabledNineSlice.Flags = NineSliceFlags.None;
        void SetupText(WidgetTextRenderer r)
        {
            r.XmlFormatting = false;
            r.FontSize = 14;
            r.HAlignment = align;
            r.VAlignment = VAlignment.Center;
            r.Padding = new Borders(7, 0, 7, 0);
            r.BackgroundColor = Color.Zero;
        }
        SetupText(field.StateEnabledTextRenderer);
        SetupText(field.StateDisabledTextRenderer);
        field.StateEnabledTextRenderer.Color = isNumber ? TextValue : TextPrimary;
        field.StateDisabledTextRenderer.Color = TextDimmed;
        field.TextCaretRenderer.CaretColor = TextValue;
        field.TextSelectionRenderer.HighlightColor = SelectionHighlight;
        field.ClipboardController.AllowCopy = true;
        field.ClipboardController.AllowPaste = true;

        if (isNumber)
        {
            bool allowNeg = spec.Min < 0;
            bool allowDec = spec.Min != Math.Truncate(spec.Min) || spec.Max != Math.Truncate(spec.Max) || spec.Step != Math.Truncate(spec.Step);
            field.TextEditController.CharFilter = (allowNeg, allowDec) switch
            {
                (true, true) => CharFilters.SignedDecimal,
                (false, true) => CharFilters.UnsignedDecimal,
                (true, false) => CharFilters.SignedInteger,
                (false, false) => CharFilters.UnsignedInteger
            };
        }
        else
        {
            field.TextEditController.CharFilter = CharFilters.NonNewline;
        }

        bool editing = false;
        bool cancelled = false;
        bool editableNow = true;
        bool? paintedEditable = null;
        string? displayedValue = null;

        void ShowDisplay(bool forcePaint = false)
        {
            string current = m.Values[spec.Key];
            if (!string.Equals(displayedValue, current, StringComparison.Ordinal))
            {
                displayedValue = current;
                field.Text = ValueText(spec, current);
                if (!isNumber)
                    field.StateEnabledTextRenderer.Color = current.Length == 0 ? TextMuted : TextPrimary;
            }
            if (forcePaint || paintedEditable != editableNow)
            {
                paintedEditable = editableNow;
                PaintBox(field.NineSlice, editableNow ? InputFill : InputDisabledFill, editableNow ? InputBorder : InputDisabledBorder);
            }
        }

        void CancelEdit()
        {
            if (!editing) return;
            cancelled = true;
            field.FocusController.RelinquishFocus();
        }

        void Commit()
        {
            if (!m.On || selected != m || !Options.IsOptionEffectivelyActive(spec, byKey, m.Values)) return;
            string raw = field.Text;
            if (isNumber)
            {
                if (TryParseInlineNumber(spec, raw, out string normalized) && normalized != m.Values[spec.Key])
                    ApplyInPlaceChange(m, spec, normalized, syncStates);
            }
            else if (raw != m.Values[spec.Key])
            {
                ApplyInPlaceChange(m, spec, raw, syncStates);
            }
        }

        field.FocusController.Focused += (_, _) =>
        {
            if (!editableNow)
            {
                field.FocusController.RelinquishFocus();
                return;
            }
            editing = true;
            cancelled = false;
            SetInlineFocus(field, CancelEdit);
            paintedEditable = null;
            PaintBox(field.NineSlice, InputFocusFill, InputHoverBorder);
            if (!isNumber) field.StateEnabledTextRenderer.Color = TextPrimary;
            field.Text = m.Values[spec.Key];
            field.TextSelection.SelectAll();
        };

        field.TextEditController.CharacterTyped += (_, ch) =>
        {
            if (!editing || ch is not ('\n' or '\r')) return;
            Commit();
            field.FocusController.RelinquishFocus();
        };

        field.FocusController.Defocused += (_, _) =>
        {
            bool wasEditing = editing;
            bool wasCancelled = cancelled;
            editing = false;
            cancelled = false;
            ClearInlineFocus(field);
            if (wasEditing && !wasCancelled) Commit();
            displayedValue = null;
            ShowDisplay(forcePaint: true);
        };

        void UpdateInline(bool editable, string current, string tip)
        {
            editableNow = editable;
            field.SelfInputActive = editable;
            if (!editable && field.FocusController.IsFocused)
            {
                cancelled = true;
                field.FocusController.RelinquishFocus();
            }
            if (!editing) ShowDisplay();
            Hint(field, tip);
        }

        return (field, UpdateInline);
    }

    private static void AttachLabelClickForward(Label label, Action onClick, Func<bool>? canHighlight = null)
    {
        var state = new WidgetInputStateController();
        var click = new WidgetClickController(state);
        label.Components.Add(state);
        label.Components.Add(click);
        Color? savedNormal = null;
        state.InputStateChanged += (_, e) =>
        {
            if (e.NewValue == InputState.Highlighted && (canHighlight == null || canHighlight()))
            {
                savedNormal ??= label.TextRenderer.Color;
                label.TextRenderer.Color = Color.White;
            }
            else if (savedNormal is { } restore)
            {
                savedNormal = null;
                label.TextRenderer.Color = restore;
            }
        };
        click.Clicked += (_, _) => onClick();
    }

    private static string BuildOptionTooltip(Mod m, OptionSpec spec, string current, bool active, string rangeTip, string conditionText)
    {
        var parts = new List<string>(4);
        if (!string.Equals(current, spec.Default, StringComparison.Ordinal))
            parts.Add(L10n.T("ui.settings.defaultValue", ValueText(spec, spec.Default, m)));
        string original = m.Original[spec.Key];
        if (!string.Equals(current, original, StringComparison.Ordinal) &&
            !string.Equals(original, spec.Default, StringComparison.Ordinal))
            parts.Add(L10n.T("ui.settings.originalValue", ValueText(spec, original, m)));
        if (rangeTip.Length > 0) parts.Add(rangeTip);
        if (!active && conditionText.Length > 0) parts.Add(conditionText);
        return string.Join("\n", parts);
    }

    private (LayoutBox Item, Func<bool> Update) DrawOption(Mod m, OptionSpec spec, Dictionary<string, OptionSpec> byKey, Action<string?> syncStates)
    {
        var item = MakeColumnBox(verticalGap: 5f);
        item.Children.BorderPadding = new Borders(12, 9, 12, 10);

        string optionLabel = OptionLabel(m, spec);
        bool requiresRestart = m.RequiresRestart(spec);
        string rangeTip = spec.Kind == "number"
            ? L10n.T("ui.settings.numberRange", Options.Format(spec.Min), spec.Unit, Options.Format(spec.Max), Options.Format(spec.Step))
            : "";
        string conditionText = FormatWhenText(m, spec, byKey);

        bool isBool = spec.Kind == "bool";
        bool isChoice = spec.Kind == "choice";
        bool isSegmented = isChoice && spec.Choices.Length is >= 2 and <= 4;
        bool isDropdown = isChoice && spec.Choices.Length > 4;
        bool isSingleChoice = isChoice && spec.Choices.Length <= 1;
        var scale = spec.Kind == "number" ? OptionScale.Create(spec) : null;
        bool hasSlider = scale is { Last: > 0 };
        bool useInlineInput = !isBool && !isChoice && !spec.UsesDialogInput;

        float paneW = details.ScreenRect.Width > 80 ? details.ScreenRect.Width - 44 : 376f;
        float titleW = EstimateTextWidth(optionLabel, 15) + 14;
        float segWidthEstimate = 0;
        bool inlineSegmented = false;
        if (isSegmented)
        {
            float each = 0;
            for (int i = 0; i < spec.Choices.Length; i++)
            {
                float w = MathF.Ceiling(EstimateTextWidth(OptionChoiceLabel(m, spec, spec.Choices[i]), 14)) + 18;
                if (w > each) each = w;
            }
            segWidthEstimate = each * spec.Choices.Length + 8;
            // Only 2-choice short segmented controls stay inline; 3-4 choices always wrap full-width to prevent narrow-pane overlap.
            inlineSegmented = spec.Choices.Length == 2 &&
                segWidthEstimate <= Math.Min(184f, paneW - titleW) &&
                segWidthEstimate <= paneW * 0.48f;
        }

        var titleRow = Row(isBool ? 32 : hasSlider || (isSegmented && !inlineSegmented) ? 24 : 30);
        optionRows.Add(spec.Key, titleRow);

        Label? label = null;
        ToggleButton? toggleSwitch = null;
        Button? editBtn = null;
        Action<bool, string, string>? updateInlineInput = null;
        SimpleBox? segTrough = null;
        List<Button>? segButtons = null;

        if (isBool)
        {
            toggleSwitch = new ToggleButton(ToggleButton.Style.Check)
            {
                Text = optionLabel,
                IsSelected = m.Values[spec.Key] == "true"
            };
            toggleSwitch.AnchorRect = new Rect(0, 0, 1, 1);
            toggleSwitch.Rect = Rect.Zero;
            toggleSwitch.ToggleRectController.InnerRectMode = InnerRectMode.Right;
            toggleSwitch.ToggleRectController.InnerRectSize = new Vector2(24, 24);
            toggleSwitch.ToggleRectController.BorderPadding = new Borders(0, 4, 2, 4);
            PaintBox(toggleSwitch.StateNormalNineSlice, Color.Zero, Color.Zero, 0);
            PaintBox(toggleSwitch.StateHighlightedNineSlice, SegInactiveHoverFill, Color.Zero, 0);
            PaintBox(toggleSwitch.StatePressedNineSlice, SegInactivePressFill, Color.Zero, 0);
            PaintBox(toggleSwitch.StateDisabledNineSlice, Color.Zero, Color.Zero, 0);
            ForEachTextState(toggleSwitch, r =>
            {
                r.XmlFormatting = false;
                r.FontSize = 15;
                r.HAlignment = HAlignment.Left;
                r.VAlignment = VAlignment.Center;
                r.OversizeMode = OversizeMode.Ellipses;
                r.Padding = new Borders(0, 0, 8, 0);
                r.Color = TextPrimary;
            });
            toggleSwitch.StateHighlightedTextRenderer.Color = Color.White;
            toggleSwitch.StateDisabledTextRenderer.Color = TextDimmed;
            toggleSwitch.SelectionChanged += (_, _) =>
            {
                bool expected = m.Values[spec.Key] == "true";
                if (toggleSwitch.IsSelected == expected) return;
                if (m.LocalOnly(spec.Key))
                {
                    toggleSwitch.IsSelected = expected;
                    Run(() => EditOption(m, spec, toggleSwitch));
                    return;
                }
                if (!m.On || selected != m || !Options.IsOptionEffectivelyActive(spec, byKey, m.Values))
                {
                    toggleSwitch.IsSelected = expected;
                    return;
                }
                ApplyInPlaceChange(m, spec, expected ? "false" : "true", syncStates);
            };
            titleRow.AddChild(toggleSwitch);
        }
        else
        {
            label = TextLine(optionLabel, 15);
            label.TextRenderer.Color = TextPrimary;
            label.TextRenderer.OversizeMode = OversizeMode.Ellipses;
            titleRow.AddChild(label);

            if (isSegmented && inlineSegmented)
            {
                float desiredBoxW = Math.Clamp(segWidthEstimate, spec.Choices.Length * 46f, 184f);
                (segTrough, segButtons) = BuildSegmentedControl(m, spec, byKey, syncStates);
                void LayoutInlineSeg()
                {
                    float rowW = titleRow.ScreenRect.Width > 80f ? titleRow.ScreenRect.Width : paneW;
                    float boxW = Math.Min(desiredBoxW, Math.Max(92f, rowW * 0.48f));
                    label.AnchorRect = new Rect(0, 0, 1, 1);
                    label.Rect = new Rect(0, 0, -(boxW + 10f), 0);
                    segTrough.AnchorRect = new Rect(1, 0.5f, 0, 0);
                    segTrough.Rect = new Rect(-boxW, -15, boxW, 30);
                }
                LayoutInlineSeg();
                titleRow.ScreenRectSizeChanged += (_, _) => LayoutInlineSeg();
                titleRow.AddChild(segTrough);
            }
            else if (hasSlider || (isSegmented && !inlineSegmented))
            {
                label.AnchorRect = new Rect(0, 0, 1, 1);
                label.Rect = Rect.Zero;
            }
            else if (useInlineInput)
            {
                label.AnchorRect = new Rect(0, 0, 0.56f, 1);
                label.Rect = new Rect(0, 0, -8, 0);

                var (field, updater) = BuildInlineInput(m, spec, byKey, syncStates, spec.Kind == "number" ? HAlignment.Right : HAlignment.Left);
                field.AnchorRect = new Rect(0.56f, 0.5f, 0.44f, 0);
                field.Rect = new Rect(0, -14, 0, 28);
                titleRow.AddChild(field);
                updateInlineInput = updater;
                AttachLabelClickForward(label, () =>
                {
                    if (field.IsInputActive) field.FocusController.RequestFocus();
                }, () => field.IsInputActive);
            }
            else
            {
                label.AnchorRect = new Rect(0, 0, 0.56f, 1);
                label.Rect = new Rect(0, 0, -8, 0);

                editBtn = new Button();
                editBtn.AnchorRect = new Rect(0.56f, 0.5f, 0.44f, 0);
                editBtn.Rect = new Rect(0, -14, 0, 28);
                var textAlign = spec.Kind == "number" ? HAlignment.Right : HAlignment.Left;
                var textColor = spec.Kind == "number" ? TextValue : isSingleChoice ? TextDimmed : TextPrimary;
                PaintRecessedButton(editBtn, textColor, TextDimmed, textAlign, 14);
                editBtn.Clicked += (_, _) => Run(() => EditOption(m, spec, editBtn));
                titleRow.AddChild(editBtn);
                if (!isSingleChoice)
                {
                    var capturedBtn = editBtn;
                    AttachLabelClickForward(label, () =>
                    {
                        if (capturedBtn.IsInputActive) capturedBtn.ClickController.InvokeClicked();
                    }, () => capturedBtn.IsInputActive);
                }
            }
        }

        item.AddChild(titleRow);

        Label? descLabel = null;
        string descText = OptionDescription(m, spec);
        if (!string.IsNullOrWhiteSpace(descText))
        {
            descLabel = MakeParagraph(descText, 13);
            descLabel.TextRenderer.Color = m.LocalOnly(spec.Key) ? WidgetRules.Instance.BadTextColor : TextMuted;
            if (isBool && toggleSwitch != null)
            {
                var capturedToggle = toggleSwitch;
                AttachLabelClickForward(descLabel, () =>
                {
                    if (capturedToggle.IsInputActive) capturedToggle.ClickController.InvokeClicked();
                }, () => capturedToggle.IsInputActive);
            }
            item.AddChild(descLabel);
        }

        if (isSegmented && !inlineSegmented)
        {
            (segTrough, segButtons) = BuildSegmentedControl(m, spec, byKey, syncStates);
            segTrough.Height = 30;
            item.AddChild(segTrough);
        }

        Action<bool, string, string>? updateSlider = null;
        if (hasSlider && scale != null)
        {
            var (sliderRow, valuePill, inlineUpdater, updater) = BuildEnergySlider(m, spec, byKey, scale, syncStates);
            editBtn = valuePill;
            updateInlineInput = inlineUpdater;
            updateSlider = updater;
            item.AddChild(sliderRow);
        }

        SimpleBox? restartWarnRow = null;
        if (requiresRestart)
        {
            restartWarnRow = Row(22);
            string warnStr = L10n.T("ui.settings.restartBadge");
            float desiredBadgeW = Math.Max(86f, MathF.Ceiling(EstimateTextWidth(warnStr, 12)) + 18f);
            var warnPill = new Label();
            PaintBox(warnPill.NineSlice, AmberBg, AmberBorder);
            warnPill.TextRenderer.XmlFormatting = false;
            warnPill.TextRenderer.FontSize = 12;
            warnPill.TextRenderer.HAlignment = HAlignment.Center;
            warnPill.TextRenderer.VAlignment = VAlignment.Center;
            warnPill.TextRenderer.OversizeMode = OversizeMode.Shrink;
            warnPill.TextRenderer.Color = AmberText;
            warnPill.Text = warnStr;
            warnPill.AnchorRect = new Rect(0, 0.5f, 0, 0);
            warnPill.Rect = new Rect(0, -10, Math.Min(desiredBadgeW, paneW), 20);
            restartWarnRow.ScreenRectSizeChanged += (_, _) =>
            {
                if (restartWarnRow.ScreenRect.Width > 40f)
                    warnPill.Width = Math.Min(desiredBadgeW, restartWarnRow.ScreenRect.Width);
            };
            restartWarnRow.AddChild(warnPill);
            restartWarnRow.SelfActive = false;
            item.AddChild(restartWarnRow);
        }

        Label? conditionLabel = null;
        if (conditionText.Length > 0)
        {
            conditionLabel = MakeParagraph(conditionText, 13);
            PaintBox(conditionLabel.NineSlice, AmberBg, AmberBorder);
            conditionLabel.TextRenderer.Padding = new Borders(8, 5, 8, 5);
            conditionLabel.TextRenderer.Color = AmberText;
            conditionLabel.SelfActive = false;
            item.AddChild(conditionLabel);
        }

        Color descNormal = descLabel?.TextRenderer.Color ?? TextMuted;

        bool initialized = false;
        bool lastActive = false, lastEditable = false, lastModified = false;
        string? lastValue = null;
        int lastSelectedSeg = -1;

        bool UpdateState()
        {
            bool active = Options.IsOptionEffectivelyActive(spec, byKey, m.Values);
            bool hidden = !active && spec.WhenMode == "hide";
            bool prevVisible = item.SelfActive;
            bool nextVisible = !hidden;
            if (prevVisible != nextVisible) item.SelfActive = nextVisible;

            string current = m.Values[spec.Key];
            bool modified = current != m.Original[spec.Key];
            bool editable = m.On && active;

            if (initialized && active == lastActive && editable == lastEditable &&
                modified == lastModified && string.Equals(current, lastValue, StringComparison.Ordinal))
                return prevVisible != nextVisible;

            bool activeChanged = !initialized || active != lastActive;
            bool valueChanged = !initialized || !string.Equals(current, lastValue, StringComparison.Ordinal);
            bool editableChanged = !initialized || editable != lastEditable;
            bool modifiedChanged = !initialized || modified != lastModified;

            initialized = true;
            lastActive = active;
            lastEditable = editable;
            lastModified = modified;
            lastValue = current;

            if (conditionLabel != null && activeChanged)
                conditionLabel.SelfActive = !active && !hidden;

            if (restartWarnRow != null && (activeChanged || modifiedChanged))
                restartWarnRow.SelfActive = !hidden && active && modified;

            string tip = BuildOptionTooltip(m, spec, current, active, rangeTip, conditionText);
            Color titleColor = !active ? TextDimmed :
                m.LocalOnly(spec.Key) ? WidgetRules.Instance.BadTextColor :
                modified ? WidgetRules.Instance.GoodTextColor : TextPrimary;

            if (label != null)
            {
                if (activeChanged || valueChanged || modifiedChanged) Hint(label, tip);
                if (activeChanged || modifiedChanged) label.TextRenderer.Color = titleColor;
            }
            if (descLabel != null && activeChanged)
                descLabel.TextRenderer.Color = active ? descNormal : TextDimmed;

            if (toggleSwitch != null)
            {
                if (editableChanged) toggleSwitch.SelfInputActive = editable;
                if (valueChanged)
                {
                    bool isOn = current == "true";
                    if (toggleSwitch.IsSelected != isOn) toggleSwitch.IsSelected = isOn;
                }
                if (activeChanged || modifiedChanged)
                {
                    toggleSwitch.StateNormalTextRenderer.Color = titleColor;
                    toggleSwitch.StatePressedTextRenderer.Color = titleColor;
                }
                if (valueChanged || activeChanged || modifiedChanged)
                    Hint(toggleSwitch, tip);
            }

            if (segTrough != null && segButtons != null)
            {
                if (editableChanged) segTrough.SelfInputActive = editable;
                int selectedIdx = Array.IndexOf(spec.Choices, current);
                for (int i = 0; i < segButtons.Count; i++)
                {
                    var btn = segButtons[i];
                    if (editableChanged) btn.SelfInputActive = editable;
                    if (selectedIdx != lastSelectedSeg && (i == selectedIdx || i == lastSelectedSeg || lastSelectedSeg < 0))
                        PaintSegment(btn, i == selectedIdx);
                    if (activeChanged || valueChanged || modifiedChanged)
                        Hint(btn, tip);
                }
                lastSelectedSeg = selectedIdx;
            }

            if (editBtn != null)
            {
                if (editableChanged) editBtn.SelfInputActive = editable && !isSingleChoice;
                if (valueChanged || activeChanged || modifiedChanged)
                {
                    string shown = ValueText(spec, current, m);
                    if (valueChanged)
                    {
                        editBtn.Text = isDropdown ? ShortText(shown, 18) + "  ▾" : ShortText(shown, 22);
                        if (spec.Kind == "text")
                            editBtn.StateNormalTextRenderer.Color = current.Length == 0 ? TextMuted : TextPrimary;
                    }
                    Hint(editBtn, tip);
                }
            }

            if (updateInlineInput != null && (editableChanged || valueChanged || activeChanged || modifiedChanged))
                updateInlineInput(editable, current, tip);
            if (updateSlider != null && (editableChanged || valueChanged || activeChanged || modifiedChanged))
                updateSlider(editable, current, tip);

            return prevVisible != nextVisible;
        }

        return (item, UpdateState);
    }

    private (SimpleBox Trough, List<Button> Buttons) BuildSegmentedControl(
        Mod m, OptionSpec spec, Dictionary<string, OptionSpec> byKey, Action<string?> syncStates)
    {
        var trough = new SimpleBox();
        PaintBox(trough.NineSlice, TroughFill, TroughBorder);
        var buttons = new List<Button>(spec.Choices.Length);
        float pct = 1f / spec.Choices.Length;
        var pad = new Borders(4, 0, 4, 0);
        for (int i = 0; i < spec.Choices.Length; i++)
        {
            string choiceValue = spec.Choices[i];
            var btn = new Button();
            btn.AnchorRect = new Rect(pct * i, 0, pct, 1);
            float left = i == 0 ? 3f : 1f;
            float right = i == spec.Choices.Length - 1 ? 3f : 1f;
            btn.Rect = new Rect(left, 3f, -(left + right), -6f);
            ForEachTextState(btn, r =>
            {
                r.XmlFormatting = false;
                r.FontSize = 14;
                r.HAlignment = HAlignment.Center;
                r.OversizeMode = OversizeMode.Shrink;
                r.Padding = pad;
            });
            btn.Text = OptionChoiceLabel(m, spec, choiceValue);
            btn.Clicked += (_, _) => Guard(() =>
            {
                if (!m.On || selected != m || !Options.IsOptionEffectivelyActive(spec, byKey, m.Values)) return;
                if (m.Values[spec.Key] == choiceValue) return;
                ApplyInPlaceChange(m, spec, choiceValue, syncStates);
            });
            trough.AddChild(btn);
            buttons.Add(btn);
        }
        return (trough, buttons);
    }

    private (SimpleBox Row, Button? DialogPill, Action<bool, string, string>? InlineUpdate, Action<bool, string, string> SliderUpdate)
        BuildEnergySlider(Mod m, OptionSpec spec, Dictionary<string, OptionSpec> byKey, OptionScale scale, Action<string?> syncStates)
    {
        var row = Row(28);
        int initialIndex = scale.Index(m.Values[spec.Key]);
        var slider = new OptionSlider(scale.Last, initialIndex);
        slider.AnchorRect = new Rect(0, 0.5f, 0.74f, 0);
        slider.Rect = new Rect(0, -9, -8, 18);
        var focus = new WidgetMouseFocusController(sliderFocus)
        {
            EnableClickInsideToFocus = true,
            EnableClickOutsideToDefocus = true
        };
        slider.Components.Add(focus);
        row.AddChild(slider);

        Button? dialogPill = null;
        Action<bool, string, string>? inlineUpdate = null;
        if (spec.UsesDialogInput)
        {
            dialogPill = new Button();
            dialogPill.AnchorRect = new Rect(0.74f, 0.5f, 0.26f, 0);
            dialogPill.Rect = new Rect(0, -13, 0, 26);
            PaintRecessedButton(dialogPill, TextValue, TextDimmed, HAlignment.Center, 14);
            dialogPill.Clicked += (_, _) => Run(() => EditOption(m, spec, dialogPill));
            row.AddChild(dialogPill);
        }
        else
        {
            var (field, updater) = BuildInlineInput(m, spec, byKey, syncStates, HAlignment.Center);
            field.AnchorRect = new Rect(0.74f, 0.5f, 0.26f, 0);
            field.Rect = new Rect(0, -13, 0, 26);
            row.AddChild(field);
            inlineUpdate = updater;
        }

        bool syncing = false;
        bool currentlyEditable = m.On && Options.IsOptionEffectivelyActive(spec, byKey, m.Values);
        string? syncedVal = m.Values[spec.Key];
        string? syncedTip = null;
        void Step(int by)
        {
            if (currentlyEditable) slider.Value = Math.Clamp(slider.Value + by, 0, scale.Last);
        }

        focus.Focused += (_, _) => activeSliderStep = Step;
        focus.Defocused += (_, _) => { if (activeSliderStep == Step) activeSliderStep = null; };

        void UpdateSlider(bool editable, string current, string tip)
        {
            currentlyEditable = editable;
            row.SelfInputActive = editable;
            if (!string.Equals(syncedVal, current, StringComparison.Ordinal))
            {
                syncedVal = current;
                int expected = scale.Index(current);
                if (Math.Abs(slider.Value - expected) > 0.5f)
                {
                    syncing = true;
                    try { slider.Value = expected; }
                    finally { syncing = false; }
                }
            }
            if (!string.Equals(syncedTip, tip, StringComparison.Ordinal))
            {
                syncedTip = tip;
                string sliderHint = L10n.T("ui.settings.sliderHint");
                Hint(slider, tip.Length > 0 ? sliderHint + "\n" + tip : sliderHint);
            }
        }

        slider.ValueChanged += (_, _) =>
        {
            if (syncing || !m.On || selected != m || !Options.IsOptionEffectivelyActive(spec, byKey, m.Values)) return;
            string next = scale.ValueAt((int)MathF.Round(slider.Value));
            if (string.Equals(next, m.Values[spec.Key], StringComparison.Ordinal)) return;
            syncedVal = next;
            ApplyInPlaceChange(m, spec, next, syncStates);
        };
        return (row, dialogPill, inlineUpdate, UpdateSlider);
    }

    private sealed class OptionSlider : ScrollBar
    {
        internal OptionSlider(int last, int index) : base(WidgetRules.Instance.HorizontalSlider)
        {
            MinValue = 0;
            MaxValue = last;
            Interval = IncrementAmount = 1;
            PageSize = 0;
            Height = 18f;
            NineSlice.Flags = NineSliceFlags.None;
            NineSlice.Borders = Borders.Zero;
            NineSlice.ProvidedRectPadding = Borders.Zero;
            IncrementButton.SelfActive = false;
            DecrementButton.SelfActive = false;
            IncreasePager.ClickController.Holdable = DecreasePager.ClickController.Holdable = false;

            PaintTrack(DecreasePager, Hex(0, 188, 255), Hex(48, 214, 255), Hex(0, 162, 224), Hex(34, 62, 88));
            PaintTrack(IncreasePager, Hex(21, 43, 66), Hex(29, 57, 86), Hex(18, 36, 56), Hex(16, 30, 46));

            Paddle.RectController.PaddleSizeMode = PaddleSizeMode.FixedPixel;
            Paddle.RectController.PaddlePixelSize = 11f;
            Paddle.RectController.MinPaddlePixelSize = 11f;
            PaintBox(Paddle.StateNormalNineSlice, Hex(232, 247, 255), Hex(0, 188, 255));
            PaintBox(Paddle.StateHighlightedNineSlice, Color.White, Hex(78, 228, 255));
            Paddle.StateHighlightedNineSlice.Bleed = new Borders(1f);
            PaintBox(Paddle.StatePressedNineSlice, Hex(196, 236, 255), Hex(0, 168, 235));
            PaintBox(Paddle.StateDisabledNineSlice, Hex(68, 96, 122), Hex(42, 64, 86));

            Value = index;
        }

        private static void PaintTrack(Button pager, Color normal, Color hover, Color press, Color disabled)
        {
            PaintBar(pager.StateNormalNineSlice, normal);
            PaintBar(pager.StateHighlightedNineSlice, hover);
            PaintBar(pager.StatePressedNineSlice, press);
            PaintBar(pager.StateDisabledNineSlice, disabled);
        }

        private static void PaintBar(WidgetNineSlice ns, Color bar)
        {
            ns.TopSprite.CopyFrom(Solid(Color.Zero));
            ns.BottomSprite.CopyFrom(Solid(Color.Zero));
            ns.CenterSprite.CopyFrom(Solid(bar));
            ns.TopSprite.Bleed = Borders.Zero;
            ns.BottomSprite.Bleed = Borders.Zero;
            ns.CenterSprite.Bleed = Borders.Zero;
            ns.Borders = new Borders(0f, 6f, 0f, 6f);
            ns.Bleed = Borders.Zero;
            ns.ProvidedRectPadding = Borders.Zero;
            ns.Flags = NineSliceFlags.Top | NineSliceFlags.Center | NineSliceFlags.Bottom;
        }

        protected override void OnIncreasePageClicked() => Jump();
        protected override void OnDecreasePageClicked() => Jump();

        private void Jump()
        {
            var area = DockedChildren.RemainderScreenRect;
            float thumb = Paddle.RectController.PaddlePixelSize;
            if (area.Width > thumb && Root != null)
                Value = OptionScale.Position(Root.UIMouseLocation.X - area.Left, area.Width, thumb, (int)MaxValue);
        }
    }
}
