using Cosmoteer.Gui;
using Cosmoteer.Input;
using Halfling;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.Text;
using Halfling.Gui;
using Halfling.Gui.Components.Graphics;
using Halfling.Gui.Dialogs;

namespace ModDeck;

internal sealed class ScrollableDialog : DialogBase
{
    private static readonly Color ItemFill = new(10 / 255f, 23 / 255f, 38 / 255f, 226 / 255f);
    private static readonly Color ItemBorder = new(30 / 255f, 70 / 255f, 110 / 255f, 235 / 255f);
    private static readonly Color ItemTextColor = new(224 / 255f, 238 / 255f, 252 / 255f);
    private static readonly Color FooterTextColor = new(176 / 255f, 210 / 255f, 240 / 255f);

    private readonly WindowBox window;
    private readonly IReadOnlyList<string> itemTexts;
    private readonly string? headerText;
    private readonly string? footerText;
    private readonly float preferredWidth;
    private readonly float maxHeightRatio;
    private bool dismissed;

    public bool Confirmed { get; private set; }
    public Label HeaderLabel { get; }
    public ScrollBox ItemsBox { get; }
    public Button PrimaryButton { get; }
    public Button? SecondaryButton { get; }

    internal ScrollableDialog(
        string title,
        string? header,
        IReadOnlyList<string> items,
        string primaryText,
        string? secondaryText = null,
        string? footer = null,
        bool primaryIsDanger = false,
        bool primaryHotkey = true,
        float preferredWidth = 600f,
        float maxHeightRatio = 0.68f)
    {
        itemTexts = items ?? Array.Empty<string>();
        headerText = header;
        footerText = footer;
        this.preferredWidth = preferredWidth;
        this.maxHeightRatio = maxHeightRatio;

        var tips = new ToolTipBox();
        AddDropTarget(tips);
        ToolTipDisplay = tips;

        window = new WindowBox
        {
            TitleText = title ?? "",
            BoundsProvider = RootWidget,
            AutoClose = false
        };
        window.ScrollBarController.ShowHorizontal = window.ScrollBarController.ShowVertical = ScrollBarShowMode.Never;
        window.Children.BorderPadding = new Borders(10f);
        window.CloseButton.Clicked += (_, _) => Dismiss(confirmed: false);
        AddChild(window);

        HeaderLabel = new Label { DockMode = DockMode.Top };
        HeaderLabel.TextRenderer.XmlFormatting = false;
        HeaderLabel.TextRenderer.FontSize = 15;
        HeaderLabel.TextRenderer.HAlignment = HAlignment.Left;
        HeaderLabel.TextRenderer.OversizeMode = OversizeMode.Wrap;
        HeaderLabel.TextRenderer.Padding = new Borders(10f, 8f, 10f, 6f);
        HeaderLabel.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
        bool hasHeader = !string.IsNullOrWhiteSpace(header);
        HeaderLabel.Text = hasHeader ? header! : "";
        HeaderLabel.SelfActive = hasHeader;
        window.DockedChildren.Add(HeaderLabel);

        var buttonsBox = new SimpleBox
        {
            DockMode = DockMode.Bottom,
            Height = 52f
        };
        buttonsBox.NineSlice.Flags = NineSliceFlags.None;
        buttonsBox.Children.BorderPadding = new Borders(10f, 6f, 10f, 8f);
        window.DockedChildren.Add(buttonsBox);

        if (!string.IsNullOrWhiteSpace(footer))
        {
            var footerLabel = new Label { DockMode = DockMode.Bottom };
            footerLabel.TextRenderer.XmlFormatting = false;
            footerLabel.TextRenderer.FontSize = 14;
            footerLabel.TextRenderer.HAlignment = HAlignment.Left;
            footerLabel.TextRenderer.OversizeMode = OversizeMode.Wrap;
            footerLabel.TextRenderer.Color = FooterTextColor;
            footerLabel.TextRenderer.Padding = new Borders(10f, 4f, 10f, 2f);
            footerLabel.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
            footerLabel.Text = footer;
            window.DockedChildren.Add(footerLabel);
        }

        if (secondaryText != null)
        {
            PrimaryButton = CreateButton(primaryText, useOkay: !primaryIsDanger, isDanger: primaryIsDanger);
            PrimaryButton.Hotkey = primaryHotkey ? Inputs.General.Confirm : null;
            PrimaryButton.AnchorRect = new Rect(0f, 0f, 0.5f, 1f);
            PrimaryButton.Rect = new Rect(0f, 0f, -4f, 0f);
            PrimaryButton.Clicked += (_, _) => Dismiss(confirmed: true);
            buttonsBox.AddChild(PrimaryButton);

            SecondaryButton = CreateButton(secondaryText, useOkay: false, isDanger: false);
            SecondaryButton.Hotkey = Inputs.General.Cancel;
            SecondaryButton.AnchorRect = new Rect(0.5f, 0f, 0.5f, 1f);
            SecondaryButton.Rect = new Rect(4f, 0f, -4f, 0f);
            SecondaryButton.Clicked += (_, _) => Dismiss(confirmed: false);
            buttonsBox.AddChild(SecondaryButton);
        }
        else
        {
            SecondaryButton = null;
            PrimaryButton = CreateButton(primaryText, useOkay: !primaryIsDanger, isDanger: primaryIsDanger);
            PrimaryButton.Hotkey = primaryHotkey ? Inputs.General.Cancel : null;
            PrimaryButton.AnchorRect = new Rect(0.25f, 0f, 0.5f, 1f);
            PrimaryButton.Rect = Rect.Zero;
            PrimaryButton.Clicked += (_, _) => Dismiss(confirmed: true);
            buttonsBox.AddChild(PrimaryButton);
        }

        ItemsBox = new ScrollBox { AnchorRect = AnchorPresets.Fill };
        ItemsBox.Children.BorderPadding = new Borders(8f);
        ItemsBox.Children.WidgetPadding = new Vector2(0f, 4f);
        ItemsBox.Children.LayoutAlgorithm = LayoutAlgorithms.StretchTopToBottom;
        ItemsBox.ScrollBarController.ShowHorizontal = ScrollBarShowMode.Never;
        ItemsBox.ScrollBarController.ShowVertical = ScrollBarShowMode.WhenNeeded;
        for (int i = 0; i < itemTexts.Count; i++)
            ItemsBox.AddChild(BuildItemCard(itemTexts[i] ?? ""));
        window.AddChild(ItemsBox);

        LayoutWindow();
        RootWidget.ScreenRectSizeChanged += (_, _) => LayoutWindow();

        WidgetRules.AddDialogTweens(this, window);
        if (WidgetRules.Instance.BlurShader != null || WidgetRules.Instance.BlurFallbackMaterial != null)
            WidgetRules.AddBlur(window);
    }

    internal static async Task ShowInfo(
        string title,
        string? header,
        IReadOnlyList<string> items,
        string closeText,
        string? footer = null)
    {
        var dialog = new ScrollableDialog(title, header, items, primaryText: closeText, secondaryText: null, footer: footer);
        await App.Director.PushState(dialog);
    }

    internal static async Task<bool> Confirm(
        string title,
        string? header,
        IReadOnlyList<string> items,
        string confirmText,
        string cancelText,
        string? footer = null,
        bool confirmIsDanger = false,
        bool confirmHotkey = false)
    {
        var dialog = new ScrollableDialog(
            title,
            header,
            items,
            primaryText: confirmText,
            secondaryText: cancelText,
            footer: footer,
            primaryIsDanger: confirmIsDanger,
            primaryHotkey: confirmHotkey);
        await App.Director.PushState(dialog);
        return dialog.Confirmed;
    }

    protected override void Pushed()
    {
        base.Pushed();
        LayoutWindow();
    }

    private void Dismiss(bool confirmed)
    {
        if (dismissed) return;
        dismissed = true;
        Confirmed = confirmed;
        App.Director.TryPopState(this);
    }

    private void LayoutWindow()
    {
        var screen = RootWidget.ScreenRect;
        float screenW = screen.Width > 0f ? screen.Width : 1280f;
        float screenH = screen.Height > 0f ? screen.Height : 720f;
        float maxW = Math.Max(420f, screenW - 48f);
        float w = Math.Clamp(preferredWidth, 420f, maxW);
        float ratio = Math.Clamp(maxHeightRatio, 0.35f, 0.90f);
        float maxH = Math.Max(260f, screenH * ratio);
        float h = Math.Clamp(EstimateDialogHeight(w), 220f, maxH);

        window.ResizeController.MinSize = new Vector2(Math.Min(420f, maxW), Math.Min(220f, maxH));
        window.Size = new Vector2(w, h);
        window.Location = screen.Width > 0f && screen.Height > 0f
            ? screen.Center - window.Size / 2f
            : new Vector2((screenW - w) * 0.5f, (screenH - h) * 0.5f);
    }

    private float EstimateDialogHeight(float dialogWidth)
    {
        float innerWidth = Math.Max(220f, dialogWidth - 76f);
        float height = 112f; // Window title bar + outer padding + button bar
        if (!string.IsNullOrWhiteSpace(headerText))
            height += EstimateWrappedHeight(headerText!, innerWidth, 15, 22f) + 14f;
        if (!string.IsNullOrWhiteSpace(footerText))
            height += EstimateWrappedHeight(footerText!, innerWidth, 14, 20f) + 10f;

        if (itemTexts.Count == 0)
        {
            height += 48f;
        }
        else
        {
            float itemInnerW = Math.Max(180f, innerWidth - 24f);
            height += 16f;
            for (int i = 0; i < itemTexts.Count; i++)
            {
                height += EstimateWrappedHeight(itemTexts[i] ?? "", itemInnerW, 14, 20f) + 18f;
                if (height > 1200f) break;
            }
        }
        return height;
    }

    private static float EstimateWrappedHeight(string text, float maxWidth, int fontSize, float lineHeight)
    {
        int totalLines = 0;
        var span = text.AsSpan();
        int start = 0;
        while (start <= span.Length)
        {
            int nl = span[start..].IndexOf('\n');
            var line = nl < 0 ? span[start..] : span.Slice(start, nl);
            float lineW = DeckDialog.EstimateTextWidth(line.ToString(), fontSize);
            totalLines += Math.Max(1, (int)MathF.Ceiling(lineW / Math.Max(40f, maxWidth)));
            if (nl < 0) break;
            start += nl + 1;
        }
        return Math.Max(1, totalLines) * lineHeight;
    }

    private static Button CreateButton(string text, bool useOkay, bool isDanger)
    {
        var rules = WidgetRules.Instance;
        var button = useOkay ? new Button(rules.OkayButton) : new Button();
        ApplyTextStyle(button.StateNormalTextRenderer, isDanger ? rules.BadTextColor : null);
        ApplyTextStyle(button.StateHighlightedTextRenderer, isDanger ? rules.BadTextColor : null);
        ApplyTextStyle(button.StatePressedTextRenderer, isDanger ? rules.BadTextColor : null);
        ApplyTextStyle(button.StateDisabledTextRenderer, isDanger ? rules.BadTextColor : null);
        button.Text = text ?? "";
        return button;
    }

    private static void ApplyTextStyle(WidgetTextRenderer renderer, Color? colorOverride)
    {
        renderer.XmlFormatting = false;
        renderer.FontSize = 16;
        renderer.OversizeMode = OversizeMode.Shrink;
        renderer.Padding = new Borders(8f, 0f, 8f, 0f);
        if (colorOverride is { } color) renderer.Color = color;
    }

    private static LayoutBox BuildItemCard(string text)
    {
        var card = new LayoutBox();
        PaintSolidBox(card.NineSlice, ItemFill, ItemBorder);
        card.Children.LayoutAlgorithm = LayoutAlgorithms.StretchTopToBottom;
        card.Children.BorderPadding = new Borders(10f, 7f, 10f, 7f);
        card.Children.ClipChildren = false;
        card.Children.CullChildren = false;
        card.AutoSize.AutoHeightMode = AutoSizeMode.Enable;

        var label = new Label();
        label.TextRenderer.XmlFormatting = false;
        label.TextRenderer.FontSize = 14;
        label.TextRenderer.HAlignment = HAlignment.Left;
        label.TextRenderer.OversizeMode = OversizeMode.Wrap;
        label.TextRenderer.Color = ItemTextColor;
        label.TextRenderer.Padding = Borders.Zero;
        label.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
        label.Text = text;
        card.AddChild(label);
        return card;
    }

    private static void PaintSolidBox(WidgetNineSlice ns, Color fill, Color border)
    {
        var fillSprite = new Sprite((Texture?)null, fill, Vector2.Zero, Rect.Zero);
        var borderSprite = new Sprite((Texture?)null, border, Vector2.Zero, Rect.Zero);
        ns.CenterSprite.CopyFrom(fillSprite);
        ns.CenterSprite.Bleed = Borders.Zero;
        ns.CopyBordersFrom(borderSprite);
        ns.TopLeftSprite.Bleed = Borders.Zero;
        ns.TopSprite.Bleed = Borders.Zero;
        ns.TopRightSprite.Bleed = Borders.Zero;
        ns.LeftSprite.Bleed = Borders.Zero;
        ns.RightSprite.Bleed = Borders.Zero;
        ns.BottomLeftSprite.Bleed = Borders.Zero;
        ns.BottomSprite.Bleed = Borders.Zero;
        ns.BottomRightSprite.Bleed = Borders.Zero;
        ns.Borders = new Borders(1f);
        ns.Bleed = Borders.Zero;
        ns.ProvidedRectPadding = Borders.Zero;
        ns.Flags = NineSliceFlags.All;
    }
}
