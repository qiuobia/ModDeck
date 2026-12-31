using System.Diagnostics;
using Cosmoteer;
using Cosmoteer.Gui;
using Cosmoteer.Input;
using Halfling;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.Text;
using Halfling.Gui;
using Halfling.Gui.Components.Graphics;
using Halfling.Gui.Components.Input;
using Halfling.Gui.Dialogs;
using Halfling.Platforms;
using Halfling.Logging;
using Halfling.Windows;

namespace ModDeck;

internal sealed partial class DeckDialog : DialogBase
{
    internal enum BannerTone { Info, Success, Warning, Error }

    private const double SearchDebounceMs = 160.0;
    private readonly WindowBox window = new();
    private readonly ScrollBox presets, list, details;
    private readonly SimpleBox profileHeader, listHeader, rightBottom;
    private readonly SimpleBox listActionDock, detailsTabDock, bannerDock;
    private readonly Label bannerLabel;
    private readonly Button bannerActionButton, bannerCloseButton;
    private string? bannerKey;
    private Func<Task>? bannerAsyncAction;
    private Action? bannerSyncAction;
    private Action? bannerOnDismiss;
    private double bannerAutoDismissSec;
    private double bannerElapsedSec;
    private long bannerLastTick;
    private WidgetDelegatedRenderer? listDockBlur, detailsTabDockBlur;
    private bool? appliedListFloating, appliedDetailsFloating;
    private readonly Button sidebarButton, detailsSplitter, sidebarSplitter;
    private bool sidebarOpen = true;
    private bool sidebarAutoCollapsed;
    private bool sidebarUserOverrodeNarrow;
    private float sidebarProgress = 1f;
    private bool sidebarAnimActive;
    private long sidebarAnimStartTick;
    private float sidebarAnimFrom, sidebarAnimTo;
    private const double SidebarAnimDurationMs = 240.0;
    private float detailsSplit = 0.61f;
    private float effectiveDetailsSplit = 0.61f;
    private float? customSidebarSplit;
    private int draggingSplitter;
    private float dragStartMouseX, dragStartSplit, lastDragMouseX = float.NaN;
    private long lastDetailsSplitClickTick, lastSidebarSplitClickTick;
    private float lastDetailsRightInset = -1f, lastDetailsSplit = -1f;
    private float lastListRightInset = -1f, lastListSplit = -1f, lastListEnd = -1f, lastListWinW = -1f;
    private bool docksStyled;
    private Image? loadSpinner;
    private bool spinnerActive;
    private long spinnerStartTick;
    private int hydrateVersion;
    private bool subscribedWorkshopEvent;
    private bool applyingScrollOffset;
    private bool listHydrationComplete = true;
    private static (GraphicsManager Graphics, DeckDialog Shell)? standbyShell;
    private static int standbyWarmupVersion;
    private readonly TextSearchField search = new();
    private readonly TextSearchField profileSearch = new();
    private readonly Label searchPlaceholder, profileSearchPlaceholder;
    private readonly Label profileTitle, listCaption, listTitle, detailTitle;
    private readonly Button saveButton, sortButton, manageButton, importButton, filterButton, moreButton, markButton, unmarkButton;
    private readonly Button status, resetButton, trustButton, discardButton, finishButton, aliasButton, folderButton, workshopButton;
    private readonly ToggleButton detailsToggle;
    private readonly Action resizeColumns;
    private Deck deck;
    private Trust? trust;
    private bool yamlDisconnected;
    private Mod? selected;
    private bool busy, loading;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DeckImages pictures = new();
    private readonly DeckImages toolbar = new();
    private static readonly FirstOpen Welcome = new();
    private enum ModFilter { All, Enabled, Disabled, Changed, Configurable, Yaml, Pending, Workshop, Local, BuiltIn, Issues }
    private static readonly ModFilter[] Filters = Enum.GetValues<ModFilter>();
    private ModFilter filter = ModFilter.All;
    private long listSearchTimestamp, profileSearchTimestamp;
    private bool listSearchPending, profileSearchPending;
    private string language, rawLanguage;
    private Action? activeInlineCancel;
    private Action<int>? activeSliderStep;
    private TextSearchField? focusedSearchField;
    private bool uiStateApplied;
    private string? uiStateRoot;
    private bool windowHasCustomBounds;
    private Vector2? desiredWindowSize;
    private Vector2? desiredWindowLocation;
    private bool applyingSavedUiState;
    private string? savedSelectedModFolder;
    private string? savedSelectedTab;
    private float? pendingListScroll;
    private float? pendingPresetsScroll;
    private UiStateData lastSavedUiState = new(true, null, 0.61f, nameof(ProfileSort.Modified), nameof(ModFilter.All));

    public DeckDialog() : this(new Deck(Entry.Root), loading: true) { }

    internal DeckDialog(Deck model, bool loading = false)
    {
        GameLanguage.Sync();
        language = L10n.Language;
        rawLanguage = L10n.RawLanguage;
        deck = model;
        this.loading = loading;
        if (!loading) Connect();
        var tips = new ToolTipBox();
        AddDropTarget(tips);
        ToolTipDisplay = tips;
        window.TitleText = L10n.T("ui.dialog.title");
        var initialScreen = RootWidget.ScreenRect;
        window.Size = initialScreen.Width > 0 && initialScreen.Height > 0
            ? new Vector2(Math.Clamp(initialScreen.Width - 28, 680, 1360), Math.Clamp(initialScreen.Height - 32, 400, 850))
            : new Vector2(1100, 650);
        window.BoundsProvider = RootWidget;
        window.AutoClose = false;
        window.CloseButton.Clicked += (_, _) => Run(() => Finish());
        window.DragController.DragEnded += (_, _) =>
        {
            windowHasCustomBounds = true;
            desiredWindowSize = window.Size;
            desiredWindowLocation = window.Location;
            SaveUiStateNow();
        };
        window.ResizeController.EdgeDragEnded += (_, _) =>
        {
            windowHasCustomBounds = true;
            desiredWindowSize = window.Size;
            desiredWindowLocation = window.Location;
            SaveUiStateNow();
        };
        window.ScrollBarController.ShowHorizontal = window.ScrollBarController.ShowVertical = ScrollBarShowMode.Never;
        AddChild(window);

        var top = Bar(46, DockMode.Top);
        window.DockedChildren.Add(top);

        bannerDock = new SimpleBox { DockMode = DockMode.Top, Height = 36f, SelfActive = false };
        bannerDock.Children.BorderPadding = new Borders(4f, 3f, 4f, 3f);
        bannerLabel = TextLine("", 14);
        bannerLabel.TextRenderer.HAlignment = HAlignment.Left;
        bannerLabel.TextRenderer.VAlignment = VAlignment.Center;
        bannerLabel.TextRenderer.OversizeMode = OversizeMode.Ellipses;
        bannerDock.AddChild(bannerLabel);
        bannerActionButton = MakeButton("", Style.Normal);
        bannerActionButton.Height = 26f;
        ForEachTextState(bannerActionButton, r =>
        {
            r.FontSize = 14;
            r.OversizeMode = OversizeMode.Shrink;
            r.Padding = new Borders(8, 0, 8, 0);
        });
        bannerActionButton.SelfActive = false;
        bannerActionButton.Clicked += (_, _) =>
        {
            var asyncAct = bannerAsyncAction;
            var syncAct = bannerSyncAction;
            var key = bannerKey;
            DismissBanner(key, invokeCallback: false);
            if (asyncAct != null) Run(asyncAct);
            else if (syncAct != null) Guard(syncAct);
        };
        bannerDock.AddChild(bannerActionButton);
        bannerCloseButton = MakeButton("×", Style.Flat);
        bannerCloseButton.Height = 26f;
        ForEachTextState(bannerCloseButton, r =>
        {
            r.FontSize = 15;
            r.Padding = Borders.Zero;
        });
        bannerCloseButton.Clicked += (_, _) => DismissBanner(bannerKey, invokeCallback: true);
        bannerDock.AddChild(bannerCloseButton);
        bannerDock.ScreenRectSizeChanged += (_, _) => LayoutBanner();
        window.DockedChildren.Add(bannerDock);
        profileHeader = Place(top, Row(40), 0, 19);
        profileTitle = Place(profileHeader, TextLine(L10n.T("ui.dialog.presets"), 18), 0, 0);
        profileTitle.TextRenderer.OversizeMode = OversizeMode.Shrink;
        saveButton = Place(profileHeader, AsyncBtn(L10n.T("ui.dialog.savePreset"), SaveNew, Style.Good), 0, 100);
        Hint(saveButton, L10n.T("ui.dialog.savePresetHint"));
        listHeader = Place(top, Row(40), 19, 42);
        sidebarButton = Btn("", ToggleSidebar);
        sidebarButton.AnchorRect = new Rect(0, .5f, 0, 0);
        sidebarButton.Rect = new Rect(2, -19, 38, 38);
        listHeader.AddChild(sidebarButton);
        toolbar.Sidebar(sidebarButton);
        Hint(sidebarButton, L10n.T("ui.dialog.sidebarCloseHint"));
        importButton = AsyncBtn("", ImportLocal);
        importButton.AnchorRect = new Rect(0, .5f, 0, 0);
        importButton.Rect = new Rect(44, -19, 38, 38);
        listHeader.AddChild(importButton);
        toolbar.Import(importButton);
        Hint(importButton, L10n.T("ui.dialog.import"));
        listCaption = Place(listHeader, TextLine(L10n.T("ui.dialog.mods"), 18), 0, 0);
        listCaption.TextRenderer.OversizeMode = OversizeMode.Shrink;
        listTitle = Place(listHeader, TextLine("", 16), 0, 100);
        listTitle.TextRenderer.HAlignment = HAlignment.Right;
        listTitle.TextRenderer.OversizeMode = OversizeMode.Shrink;
        listTitle.Right -= 9;
        LayoutHeader();
        detailTitle = Place(top, TextLine(L10n.T("ui.dialog.details"), 18), 61, 39);
        detailTitle.Left += 8;
        detailTitle.Right -= 46;
        moreButton = SquareAtRight(top, Btn("", MoreMenu));
        toolbar.Settings(moreButton);

        // Presets sidebar (open by default, collapsible), mod list and details pane.
        presets = Pane(0, 19);
        list = Pane(19, 42);
        list.Rect = new Rect(2, 0, -4, -52);
        list.Children.BorderPadding = new Borders(7);
        details = Pane(61, 39);
        details.Rect = new Rect(2, 0, -4, -52);
        details.Children.WidgetPadding = new Vector2(3);

        rightBottom = Row(50);
        rightBottom.Children.BorderPadding = new Borders(0, 4, 0, 2);
        rightBottom.AnchorRect = new Rect(.61f, 1f, .39f, 0f);
        rightBottom.Rect = new Rect(2, -52, -4, 50);
        discardButton = AsyncBtn(L10n.T("ui.dialog.discard"), DiscardAndClose);
        discardButton.AnchorRect = new Rect(0, 0, .5f, 1);
        discardButton.Rect = new Rect(0, 0, -2, 0);
        rightBottom.AddChild(discardButton);
        finishButton = AsyncBtn(L10n.T("ui.dialog.done"), () => Finish(), Style.Okay);
        finishButton.AnchorRect = new Rect(.5f, 0, .5f, 1);
        finishButton.Rect = new Rect(2, 0, -2, 0);
        finishButton.Hotkey = Inputs.General.Cancel;
        Hint(finishButton, L10n.T("ui.dialog.finishHint"));
        rightBottom.AddChild(finishButton);
        window.AddChild(rightBottom);

        // Single-row bottom bar for mod list: [status] [Revert] [Trust all] (docked by default, optional frosted float).
        listActionDock = CreateDockPlaceholder(0f);
        status = Btn("", ReviewChanges, Style.Flat, true);
        resetButton = Btn(L10n.T("ui.dialog.revert"), () => { deck.Reset(); Refresh(); });
        trustButton = AsyncBtn(L10n.T("ui.dialog.trust"), ApproveAll);
        listActionDock.AddChild(status);
        listActionDock.AddChild(resetButton);
        listActionDock.AddChild(trustButton);
        window.AddChild(listActionDock);

        detailsTabDock = CreateDockPlaceholder(5f);
        window.AddChild(detailsTabDock);

        // Draggable internal vertical border splitters (list <-> details, and sidebar <-> list when open).
        detailsSplitter = CreateSplitterHandle();
        detailsSplitter.Rect = new Rect(-5f, 0f, 10f, 0f);
        sidebarSplitter = CreateSplitterHandle();
        sidebarSplitter.Rect = new Rect(-5f, 0f, 10f, 0f);
        sidebarSplitter.SelfActive = false;
        window.AddChild(detailsSplitter);
        window.AddChild(sidebarSplitter);

        // Apply sidebar + draggable internal splitters cleanly to all panes, headers, and floating docks in lockstep.
        void ResizeColumns()
        {
            float availW = Math.Max(400f, window.ScreenRect.Width - 24f);
            bool narrowWindow = availW < 720f;
            if (!narrowWindow)
            {
                sidebarAutoCollapsed = false;
                sidebarUserOverrodeNarrow = false;
            }
            else if (sidebarOpen && !sidebarUserOverrodeNarrow)
            {
                sidebarAutoCollapsed = true;
            }

            float effectiveSidebarProg = sidebarAutoCollapsed ? 0f : sidebarProgress;
            float minDetails = availW >= 820f ? Math.Min(0.42f, 260f / availW) : Math.Min(0.38f, 256f / availW);
            float minList = availW >= 820f ? Math.Min(0.38f, 220f / availW) : Math.Min(0.36f, 210f / availW);
            float minSidebar = availW >= 820f
                ? Math.Clamp(Math.Max(222f, saveButton.Left + 108f) / availW, .19f, .30f)
                : Math.Clamp(Math.Max(176f, saveButton.Left + 88f) / availW, .19f, .27f);

            float maxSidebar = Math.Max(minSidebar, 1f - minDetails - minList);
            float targetSidebar = Math.Clamp(customSidebarSplit ?? minSidebar, minSidebar, maxSidebar);
            float curSplit = targetSidebar * effectiveSidebarProg;

            float minDetailsSplit = Math.Min(1f - minDetails, curSplit + minList);
            float prevEffective = effectiveDetailsSplit;
            effectiveDetailsSplit = Math.Clamp(detailsSplit, minDetailsSplit, 1f - minDetails);
            bool detailsMoved = Math.Abs(effectiveDetailsSplit - prevEffective) > 0.0001f || Math.Abs(effectiveDetailsSplit - lastDetailsSplit) > 0.0005f;

            bool showSidebar = effectiveSidebarProg > 0.004f;
            profileHeader.SelfActive = presets.SelfActive = showSidebar;
            profileHeader.SelfInputActive = presets.SelfInputActive = !this.loading && sidebarOpen && !sidebarAutoCollapsed && effectiveSidebarProg > 0.5f;
            if (showSidebar)
            {
                float w = Math.Max(0.001f, curSplit);
                profileHeader.AnchorRect = presets.AnchorRect = new Rect(0, 0, w, 1);
                var alpha = new Color(1f, 1f, 1f, Math.Clamp(effectiveSidebarProg * 1.15f, 0f, 1f));
                profileHeader.RenderSettings.ColorScale = alpha;
                presets.RenderSettings.ColorScale = alpha;
            }

            float listSpan = Math.Max(0.12f, effectiveDetailsSplit - curSplit);
            float detailsSpan = Math.Max(0.18f, 1f - effectiveDetailsSplit);
            listHeader.AnchorRect = list.AnchorRect = new Rect(curSplit, 0, listSpan, 1);
            if (detailsMoved || lastDetailsRightInset < 0f)
            {
                detailTitle.AnchorRect = new Rect(effectiveDetailsSplit, 0, detailsSpan, 1);
                details.AnchorRect = new Rect(effectiveDetailsSplit, 0, detailsSpan, 1);
                rightBottom.AnchorRect = new Rect(effectiveDetailsSplit, 1f, detailsSpan, 0f);
                detailsSplitter.AnchorRect = new Rect(effectiveDetailsSplit, 0f, 0f, 1f);
            }

            sidebarSplitter.SelfActive = sidebarOpen && !sidebarAutoCollapsed && effectiveSidebarProg > 0.9f;
            sidebarSplitter.AnchorRect = new Rect(curSplit, 0f, 0f, 1f);

            LayoutHeader(Math.Max(140f, availW * listSpan));
            LayoutListDocks(curSplit, effectiveDetailsSplit, force: true);
            if (detailsMoved || lastDetailsRightInset < 0f) LayoutDetailsDocks(force: true);
        }
        resizeColumns = ResizeColumns;
        RootWidget.ScreenRectSizeChanged += (_, _) => ClampWindowToScreen();
        window.ScreenRectSizeChanged += (_, _) =>
        {
            lastDetailsRightInset = -1f;
            ResizeColumns();
        };
        presets.VerticalScrollBar.ValueChanged += (_, _) => { if (!applyingScrollOffset) pendingPresetsScroll = null; };
        list.VerticalScrollBar.ValueChanged += (_, _) => { if (!applyingScrollOffset) pendingListScroll = null; };
        presets.ScrollBarController.ScrollBarsRefreshed += (_, _) => TryApplyPendingPresetsScroll();
        list.ScrollBarController.ScrollBarsRefreshed += (_, _) => { LayoutListDocks(); TryApplyPendingListScroll(); };
        details.ScrollBarController.ScrollBarsRefreshed += (_, _) => LayoutDetailsDocks();
        ResizeColumns();

        var profileTools = Bar(46, DockMode.Top);
        Place(profileTools, profileSearch, 0, 100).Right -= 42;
        profileSearchPlaceholder = AttachPlaceholder(profileSearch, L10n.T("ui.dialog.searchPresetsPlaceholder"));
        Hint(profileSearch, L10n.T("ui.dialog.searchPresets"));
        profileSearch.TextChanged += (_, _) => QueueProfileSearch();
        WireSearchFocus(profileSearch);
        sortButton = SquareAtRight(profileTools, Btn("", SortMenu));
        toolbar.Sort(sortButton);
        presets.DockedChildren.Insert(0, profileTools);
        var manage = Bar(41, DockMode.Bottom);
        manageButton = Place(manage, Btn(L10n.T("ui.dialog.managePresets"), PresetMenu), 0, 100);
        presets.DockedChildren.Insert(0, manage);

        var selection = Bar(38, DockMode.Top);
        markButton = Place(selection, Btn(L10n.T("ui.dialog.selectVisible"), () => MarkVisible(true), Style.Flat), 0, 50);
        unmarkButton = Place(selection, Btn(L10n.T("ui.dialog.deselectVisible"), () => MarkVisible(false), Style.Flat), 50, 50);
        list.DockedChildren.Insert(0, selection);
        var tools = Bar(46, DockMode.Top);
        Place(tools, search, 0, 100);
        searchPlaceholder = AttachPlaceholder(search, L10n.T("ui.dialog.searchModsPlaceholder"));
        Hint(search, L10n.T("ui.dialog.searchMods"));
        filterButton = Place(tools, Btn(FilterLabel(filter) + "  ▾", FilterMenu), 100, 0);
        void ResizeFilter()
        {
            // Cap filter button width on wide panes while shrinking gracefully when the list pane gets narrow.
            float available = tools.ScreenRect.Width - 8;
            if (available <= 0) return;
            float desired = Math.Clamp(available * .29f, 132f, 142f);
            float width = Math.Min(desired, Math.Max(76f, available - 96f));
            filterButton.Rect = new Rect(-width - 2, 0, width, 0);
            search.Right = -width - 6;
        }
        tools.ScreenRectSizeChanged += (_, _) => ResizeFilter();
        ResizeFilter();
        toolbar.Filter(filterButton);
        Hint(filterButton, L10n.T("ui.dialog.filterHint"));
        list.DockedChildren.Insert(0, tools);
        var actions = Bar(42, DockMode.Top);
        var actionsLeft = new SimpleBox();
        actionsLeft.NineSlice.Flags = NineSliceFlags.None;
        actionsLeft.Children.BorderPadding = Borders.Zero;
        actionsLeft.AnchorRect = new Rect(0, 0, 1, 1);
        actionsLeft.Rect = new Rect(0, 0, -38, 0);
        actions.AddChild(actionsLeft);
        detailsToggle = Place(actionsLeft, new ToggleButton(ToggleButton.Style.Expander) { Text = L10n.T("ui.dialog.showDetails"), IsSelected = false }, 0, 48);
        detailsToggle.ToggleRectController.InnerRectSize = new Vector2(16);
        ForEachTextState(detailsToggle, r =>
        {
            r.HAlignment = HAlignment.Left;
            r.Padding = new Borders(21, 0, 2, 0);
            r.FontSize = 15;
            r.OversizeMode = OversizeMode.Shrink;
        });
        detailsToggle.SelectionChanged += (_, _) => Guard(OnDetailsToggleChanged);
        aliasButton = Place(actionsLeft, AsyncBtn(L10n.T("ui.dialog.alias"), () => selected is { } m ? Rename(m) : Task.CompletedTask, Style.Flat), 48, 25);
        folderButton = Place(actionsLeft, Btn(L10n.T("ui.dialog.openFolder"), () => { if (selected != null) Util.ShellExecute(selected.Folder.ToString()); }, Style.Flat), 73, 27);
        Hint(folderButton, L10n.T("ui.dialog.openFolderHint"));
        workshopButton = SquareAtRight(actions, Btn("", () => { if (selected != null) OpenWorkshop(selected); }, Style.Flat));
        toolbar.Workshop(workshopButton);
        Hint(workshopButton, L10n.T("ui.lists.menu.workshopHint"));
        details.DockedChildren.Insert(0, actions);
        search.TextChanged += (_, _) => QueueListSearch();
        WireSearchFocus(search);
        RootWidget.BeforeFrameInput += (_, _) =>
        {
            if (spinnerActive && loadSpinner != null)
            {
                double sec = Stopwatch.GetElapsedTime(spinnerStartTick).TotalSeconds;
                loadSpinner.RenderSettings.Rotation = (float)(sec * Math.PI * 2.0);
            }
            TickBanner();
            TickSyncProgress();
            TickSplitters();
            if (sidebarAnimActive) TickSidebar();
            if (pageAnimActive) TickPageTransition();
        };
        RootWidget.AfterFrameInput += (_, _) =>
        {
            if (busy || App.Director.PeekState() != this) return;
            RefreshLanguage();
            if (this.loading) return;
            if (listSearchPending || profileSearchPending) FlushSearches(Stopwatch.GetTimestamp());
            if (focusedInlineField != null)
            {
                if (App.Keyboard.ViEscape.WasPressed) activeInlineCancel?.Invoke();
            }
            else if (focusedSearchField != null)
            {
                if (App.Keyboard.ViEscape.WasPressed) HandleSearchEscape(focusedSearchField);
            }
            else if (activeMenu == null && !search.FocusController.IsFocused && !profileSearch.FocusController.IsFocused)
            {
                if (activeSliderStep != null)
                {
                    if (App.Keyboard.ViLeftArrow.WasPressed) activeSliderStep(-1);
                    if (App.Keyboard.ViRightArrow.WasPressed) activeSliderStep(1);
                }
                else if (App.Keyboard.ViSpace.WasPressed && selected is { Pinned: false } currentMod)
                {
                    Guard(() => Toggle(currentMod, !currentMod.On));
                }
                if (App.Keyboard.ViUpArrow.WasPressed) Guard(() => MoveSelectionBy(-1));
                if (App.Keyboard.ViDownArrow.WasPressed) Guard(() => MoveSelectionBy(1));
            }
            if (App.Keyboard.ViControl.IsDown && App.Keyboard.ViF.WasPressed) search.FocusController.RequestFocus();
            if (App.Keyboard.ViF1.WasPressed) Run(Help);
        };
        if (loading)
        {
            SetPanesEnabled(false);
            status.SelfInputActive = resetButton.SelfInputActive = trustButton.SelfInputActive = discardButton.SelfInputActive = false;
            detailsToggle.SelfInputActive = aliasButton.SelfInputActive = folderButton.SelfInputActive = workshopButton.SelfInputActive = false;
            finishButton.Text = L10n.T("ui.dialog.close");
            listActionDock.NineSlice.Flags = NineSliceFlags.None;
            listActionDock.Children.BorderPadding = new Borders(0, 4, 0, 2);
            StyleDockedStatusButton(status);
            StyleDockedActionButton(resetButton);
            StyleDockedActionButton(trustButton);
            status.Text = L10n.T("ui.dialog.loading");
            listActionDock.SelfActive = true;
            LayoutListDocks(force: true);
            ShowLoadStatus(L10n.T("ui.dialog.loading"), spinning: true);
        }
        else
        {
            EnsureDocksStyled();
            ApplySavedUiState(deck.Root, applyWindowBounds: false);
            selected = RestoreSavedSelection() ?? InitialSelection();
            Refresh(true);
            ApplyPendingScrollOffsets();
        }
        WidgetRules.AddDialogTweens(this, window);
        AddFastBlur(window, Math.Max(2, WidgetRules.Instance.BlurPasses),
            isAnimating: IsUiAnimating, stableFullViewport: true);
        RootWidget.RenderingDeactivated += (_, _) => { pictures.Dispose(); toolbar.Dispose(); };
    }

    private bool IsUiAnimating() =>
        RootWidget.Animator.HasActiveInfluencers || sidebarAnimActive || draggingSplitter != 0 || pageAnimActive;

    private static Label AttachPlaceholder(TextSearchField field, string text)
    {
        var placeholder = TextLine(text, 14);
        placeholder.SelfInputActive = false;
        placeholder.InputBlockMode = InputBlockMode.Never;
        placeholder.TextRenderer.Color = Hex(102, 114, 128);
        placeholder.TextRenderer.Padding = new Borders(30, 0, 28, 0);
        placeholder.AnchorRect = AnchorPresets.Fill;
        placeholder.Rect = Rect.Zero;
        placeholder.SelfActive = string.IsNullOrEmpty(field.Text);
        field.AddChild(placeholder);
        field.TextChanged += (_, _) => placeholder.SelfActive = string.IsNullOrEmpty(field.Text);
        return placeholder;
    }

    internal void ShowBanner(
        string message,
        BannerTone tone = BannerTone.Info,
        string? actionText = null,
        Func<Task>? onAction = null,
        double? autoDismissSeconds = 6.0,
        Action? onDismiss = null,
        string? key = null)
        => ShowBannerCore(message, tone, actionText, onAction, null, autoDismissSeconds, onDismiss, key);

    internal void ShowBanner(
        string message,
        BannerTone tone,
        string? actionText,
        Action? onAction,
        double? autoDismissSeconds = 6.0,
        Action? onDismiss = null,
        string? key = null)
        => ShowBannerCore(message, tone, actionText, null, onAction, autoDismissSeconds, onDismiss, key);

    private void ShowBannerCore(
        string message,
        BannerTone tone,
        string? actionText,
        Func<Task>? asyncAction,
        Action? syncAction,
        double? autoDismissSeconds,
        Action? onDismiss,
        string? key)
    {
        bannerKey = key;
        bannerAsyncAction = asyncAction;
        bannerSyncAction = syncAction;
        bannerOnDismiss = onDismiss;
        bannerAutoDismissSec = autoDismissSeconds is > 0 ? autoDismissSeconds.Value : 0.0;
        bannerElapsedSec = 0.0;
        bannerLastTick = Stopwatch.GetTimestamp();

        var (fill, border, textColor) = tone switch
        {
            BannerTone.Success => (BannerSuccessFill, BannerSuccessBorder, BannerSuccessText),
            BannerTone.Warning => (AmberBg, AmberBorder, AmberText),
            BannerTone.Error => (WarnBg, WarnBorder, WarnText),
            _ => (BannerInfoFill, BannerInfoBorder, BannerInfoText)
        };
        PaintBox(bannerDock.NineSlice, fill, border);
        bannerLabel.Text = message ?? "";
        bannerLabel.TextRenderer.Color = textColor;
        Hint(bannerLabel, message ?? "");

        bool hasAction = !string.IsNullOrWhiteSpace(actionText) && (asyncAction != null || syncAction != null);
        bannerActionButton.Text = hasAction ? actionText! : "";
        bannerActionButton.SelfActive = hasAction;
        bannerDock.SelfActive = true;
        LayoutBanner();
    }

    internal void DismissBanner(string? key = null, bool invokeCallback = true)
    {
        if (!bannerDock.SelfActive) return;
        if (key != null && !string.Equals(bannerKey, key, StringComparison.Ordinal)) return;
        var cb = invokeCallback ? bannerOnDismiss : null;
        bannerKey = null;
        bannerAsyncAction = null;
        bannerSyncAction = null;
        bannerOnDismiss = null;
        bannerAutoDismissSec = 0.0;
        bannerElapsedSec = 0.0;
        bannerDock.SelfActive = false;
        cb?.Invoke();
    }

    private void LayoutBanner()
    {
        if (!bannerDock.SelfActive) return;
        bannerCloseButton.AnchorRect = new Rect(1f, 0.5f, 0f, 0f);
        bannerCloseButton.Rect = new Rect(-30f, -13f, 26f, 26f);
        if (bannerActionButton.SelfActive)
        {
            float actW = Math.Clamp(MathF.Ceiling(EstimateTextWidth(bannerActionButton.Text, 14) * 1.08f) + 22f, 72f, 168f);
            bannerActionButton.AnchorRect = new Rect(1f, 0.5f, 0f, 0f);
            bannerActionButton.Rect = new Rect(-(36f + actW), -13f, actW, 26f);
            bannerLabel.AnchorRect = new Rect(0f, 0f, 1f, 1f);
            bannerLabel.Rect = new Rect(10f, 0f, -(46f + actW), 0f);
        }
        else
        {
            bannerLabel.AnchorRect = new Rect(0f, 0f, 1f, 1f);
            bannerLabel.Rect = new Rect(10f, 0f, -40f, 0f);
        }
    }

    private void TickBanner()
    {
        if (!bannerDock.SelfActive || bannerAutoDismissSec <= 0.0) return;
        long now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(bannerLastTick, now).TotalSeconds;
        bannerLastTick = now;
        if (App.Director.PeekState() != this || bannerDock.IsMouseOver) return;
        bannerElapsedSec += Math.Min(dt, 0.25);
        if (bannerElapsedSec >= bannerAutoDismissSec)
            DismissBanner(key: null, invokeCallback: false);
    }

    private void WireSearchFocus(TextSearchField field)
    {
        field.FocusController.Focused += (_, _) =>
        {
            focusedSearchField = field;
            finishButton.Hotkey = null;
        };
        field.FocusController.Defocused += (_, _) =>
        {
            if (focusedSearchField != field) return;
            focusedSearchField = null;
            AddOneTimePreInputCallback(_ =>
            {
                if (focusedInlineField == null && focusedSearchField == null)
                    finishButton.Hotkey = Inputs.General.Cancel;
            });
        };
    }

    internal bool HandleSearchEscape(TextSearchField field)
    {
        if (!string.IsNullOrEmpty(field.Text))
        {
            field.Text = "";
            return true;
        }
        field.FocusController.RelinquishFocus();
        return false;
    }

    private void ResetUiStateForReopen()
    {
        uiStateApplied = false;
        uiStateRoot = null;
        windowHasCustomBounds = false;
        desiredWindowSize = null;
        desiredWindowLocation = null;
        sidebarAutoCollapsed = false;
        sidebarUserOverrodeNarrow = false;
        savedSelectedModFolder = null;
        savedSelectedTab = null;
        pendingListScroll = null;
        pendingPresetsScroll = null;
        DismissBanner(key: null, invokeCallback: false);
    }

    private void ApplySavedUiState(string root, bool applyWindowBounds)
    {
        if (!applyWindowBounds && uiStateApplied && string.Equals(uiStateRoot, root, StringComparison.OrdinalIgnoreCase)) return;
        var saved = UiState.Load(root);
        applyingSavedUiState = true;
        try
        {
            if (applyWindowBounds) ApplyWindowBounds(saved);
            if (uiStateApplied && string.Equals(uiStateRoot, root, StringComparison.OrdinalIgnoreCase)) return;
            uiStateApplied = true;
            uiStateRoot = root;
            if (saved.SidebarOpen is { } open)
            {
                sidebarOpen = open;
                sidebarProgress = open ? 1f : 0f;
                sidebarAnimActive = false;
                Hint(sidebarButton, L10n.T(sidebarOpen ? "ui.dialog.sidebarCloseHint" : "ui.dialog.sidebarOpenHint"));
            }
            if (saved.SidebarSplit is { } sSplit) customSidebarSplit = sSplit;
            if (saved.DetailsSplit is { } dSplit) detailsSplit = effectiveDetailsSplit = dSplit;
            if (!string.IsNullOrEmpty(saved.ProfileOrder) && Enum.TryParse<ProfileSort>(saved.ProfileOrder, ignoreCase: true, out var order))
                profileOrder = order;
            if (!string.IsNullOrEmpty(saved.ModFilter) && Enum.TryParse<ModFilter>(saved.ModFilter, ignoreCase: true, out var savedFilter))
            {
                filter = savedFilter;
                filterButton.Text = FilterLabel(filter) + "  ▾";
            }
            if (saved.DetailsExpanded is { } exp && detailsToggle.IsSelected != exp)
                detailsToggle.IsSelected = exp;
            savedSelectedModFolder = saved.SelectedModFolder;
            savedSelectedTab = saved.SelectedTab;
            pendingListScroll = saved.ListScroll;
            pendingPresetsScroll = saved.PresetsScroll;
            if (saved.WindowWidth is { } sw && saved.WindowHeight is { } sh)
            {
                windowHasCustomBounds = true;
                desiredWindowSize = new Vector2(sw, sh);
            }
            if (saved.WindowX is { } sx && saved.WindowY is { } sy)
            {
                windowHasCustomBounds = true;
                desiredWindowLocation = new Vector2(sx, sy);
            }
            lastSavedUiState = new(
                SidebarOpen: sidebarOpen,
                SidebarSplit: customSidebarSplit,
                DetailsSplit: detailsSplit,
                ProfileOrder: profileOrder.ToString(),
                ModFilter: filter.ToString(),
                WindowWidth: windowHasCustomBounds ? (desiredWindowSize?.X ?? saved.WindowWidth) : null,
                WindowHeight: windowHasCustomBounds ? (desiredWindowSize?.Y ?? saved.WindowHeight) : null,
                WindowX: windowHasCustomBounds ? (desiredWindowLocation?.X ?? saved.WindowX) : null,
                WindowY: windowHasCustomBounds ? (desiredWindowLocation?.Y ?? saved.WindowY) : null,
                SelectedModFolder: savedSelectedModFolder,
                SelectedTab: savedSelectedTab,
                DetailsExpanded: detailsToggle.IsSelected,
                ListScroll: saved.ListScroll,
                PresetsScroll: saved.PresetsScroll);
            if (loading)
            {
                bool savedListFloat = Options.Read(root, Entry.Id).GetValueOrDefault(Deck.BarStyleKey) == "floating";
                list.Rect = new Rect(2, 0, -4, savedListFloat ? 0 : -52);
            }
            resizeColumns();
        }
        finally
        {
            applyingSavedUiState = false;
        }
    }

    private void ApplyWindowBounds(UiStateData saved)
    {
        var screen = RootWidget.ScreenRect;
        var defaultSize = new Vector2(Math.Clamp(screen.Width - 28, 680, 1360), Math.Clamp(screen.Height - 32, 400, 850));
        var minSize = new Vector2(Math.Min(800, defaultSize.X), Math.Min(480, defaultSize.Y));
        window.ResizeController.MinSize = minSize;

        Vector2 targetSize = defaultSize;
        if (saved.WindowWidth is { } sw && saved.WindowHeight is { } sh && screen.Width > 0 && screen.Height > 0)
        {
            float maxW = Math.Max(minSize.X, screen.Width);
            float maxH = Math.Max(minSize.Y, screen.Height);
            targetSize = new Vector2(Math.Clamp(sw, minSize.X, maxW), Math.Clamp(sh, minSize.Y, maxH));
            desiredWindowSize = new Vector2(sw, sh);
            windowHasCustomBounds = true;
        }
        if (Math.Abs(window.Width - targetSize.X) > 0.5f || Math.Abs(window.Height - targetSize.Y) > 0.5f)
            window.Size = targetSize;

        Vector2 targetLoc = screen.Center - window.Size / 2f;
        if (saved.WindowX is { } sx && saved.WindowY is { } sy && screen.Width > 0 && screen.Height > 0)
        {
            float maxX = Math.Max(screen.Left, screen.Right - window.Width);
            float maxY = Math.Max(screen.Top, screen.Bottom - window.Height);
            targetLoc = new Vector2(Math.Clamp(sx, screen.Left, maxX), Math.Clamp(sy, screen.Top, maxY));
            desiredWindowLocation = new Vector2(sx, sy);
            windowHasCustomBounds = true;
        }
        window.Location = targetLoc;
    }

    private void ClampWindowToScreen()
    {
        var screen = RootWidget.ScreenRect;
        if (screen.Width <= 0f || screen.Height <= 0f) return;
        var defaultSize = new Vector2(Math.Clamp(screen.Width - 28, 680, 1360), Math.Clamp(screen.Height - 32, 400, 850));
        var minSize = new Vector2(Math.Min(800, defaultSize.X), Math.Min(480, defaultSize.Y));
        window.ResizeController.MinSize = minSize;

        float maxW = Math.Max(minSize.X, screen.Width);
        float maxH = Math.Max(minSize.Y, screen.Height);
        Vector2 sourceSize = windowHasCustomBounds && desiredWindowSize is { } ds ? ds : window.Size;
        var clampedSize = new Vector2(Math.Clamp(sourceSize.X, minSize.X, maxW), Math.Clamp(sourceSize.Y, minSize.Y, maxH));
        if (Math.Abs(window.Width - clampedSize.X) > 0.5f || Math.Abs(window.Height - clampedSize.Y) > 0.5f)
            window.Size = clampedSize;

        Vector2 sourceLoc = windowHasCustomBounds && desiredWindowLocation is { } dl ? dl : window.Location;
        float maxX = Math.Max(screen.Left, screen.Right - window.Width);
        float maxY = Math.Max(screen.Top, screen.Bottom - window.Height);
        var clampedLoc = new Vector2(Math.Clamp(sourceLoc.X, screen.Left, maxX), Math.Clamp(sourceLoc.Y, screen.Top, maxY));
        if (Math.Abs(window.Location.X - clampedLoc.X) > 0.5f || Math.Abs(window.Location.Y - clampedLoc.Y) > 0.5f)
            window.Location = clampedLoc;
    }

    private static bool HasIntro(Mod m) => m.Info.Logo != null || !string.IsNullOrWhiteSpace(m.Description);

    private Mod? RestoreSavedSelection()
    {
        if (string.IsNullOrEmpty(savedSelectedModFolder)) return null;
        var match = deck.All.Find(m => string.Equals(m.Folder.ToString(), savedSelectedModFolder, StringComparison.OrdinalIgnoreCase));
        if (match == null) return null;
        if (match.Specs.Length > 0 && HasIntro(match))
        {
            if (savedSelectedTab == "intro") { match.IntroExpanded = true; match.ConfigExpanded = false; }
            else if (savedSelectedTab == "config") { match.IntroExpanded = false; match.ConfigExpanded = true; }
        }
        return match;
    }

    private void TryApplyPendingPresetsScroll()
    {
        if (loading || pendingPresetsScroll is not { } pScroll) return;
        var bar = presets.VerticalScrollBar;
        if (pScroll <= 0.5f) { pendingPresetsScroll = null; return; }
        if (bar.MaxValue <= 0f) { pendingPresetsScroll = null; return; }
        applyingScrollOffset = true;
        try { bar.Value = Math.Clamp(pScroll, bar.MinValue, bar.MaxValue); }
        finally { applyingScrollOffset = false; }
        pendingPresetsScroll = null;
    }

    private void TryApplyPendingListScroll()
    {
        if (loading || !listHydrationComplete || pendingListScroll is not { } lScroll) return;
        var bar = list.VerticalScrollBar;
        if (lScroll <= 0.5f) { pendingListScroll = null; return; }
        if (bar.MaxValue <= 0f) { pendingListScroll = null; return; }
        applyingScrollOffset = true;
        try { bar.Value = Math.Clamp(lScroll, bar.MinValue, bar.MaxValue); }
        finally { applyingScrollOffset = false; }
        pendingListScroll = null;
    }

    private void ApplyPendingScrollOffsets(bool consume = true)
    {
        if (pendingPresetsScroll is { } pScroll && presets.VerticalScrollBar.MaxValue > 0f)
        {
            applyingScrollOffset = true;
            try { presets.VerticalScrollBar.Value = Math.Clamp(pScroll, presets.VerticalScrollBar.MinValue, presets.VerticalScrollBar.MaxValue); }
            finally { applyingScrollOffset = false; }
            if (consume) pendingPresetsScroll = null;
        }
        if (pendingListScroll is { } lScroll && listHydrationComplete && list.VerticalScrollBar.MaxValue > 0f)
        {
            applyingScrollOffset = true;
            try { list.VerticalScrollBar.Value = Math.Clamp(lScroll, list.VerticalScrollBar.MinValue, list.VerticalScrollBar.MaxValue); }
            finally { applyingScrollOffset = false; }
            if (consume) pendingListScroll = null;
        }
    }

    internal UiStateData CaptureUiState()
    {
        string? tab = selected is { } m && m.Specs.Length > 0 && HasIntro(m)
            ? (m.ConfigExpanded ? "config" : "intro")
            : null;
        float? winW = windowHasCustomBounds ? (desiredWindowSize?.X ?? window.Width) : null;
        float? winH = windowHasCustomBounds ? (desiredWindowSize?.Y ?? window.Height) : null;
        float? winX = windowHasCustomBounds ? (desiredWindowLocation?.X ?? window.Location.X) : null;
        float? winY = windowHasCustomBounds ? (desiredWindowLocation?.Y ?? window.Location.Y) : null;
        return new(
            SidebarOpen: sidebarOpen,
            SidebarSplit: customSidebarSplit,
            DetailsSplit: detailsSplit,
            ProfileOrder: profileOrder.ToString(),
            ModFilter: filter.ToString(),
            WindowWidth: winW,
            WindowHeight: winH,
            WindowX: winX,
            WindowY: winY,
            SelectedModFolder: selected?.Folder.ToString(),
            SelectedTab: tab,
            DetailsExpanded: detailsToggle.IsSelected,
            ListScroll: list.VerticalScrollBar.Value,
            PresetsScroll: presets.VerticalScrollBar.Value);
    }

    internal void SaveUiStateNow(bool flushToDisk = false)
    {
        if (loading || !uiStateApplied || applyingSavedUiState) return;
        var current = CaptureUiState();
        bool layoutChanged = !UiStateData.LayoutEquivalent(current, lastSavedUiState);
        bool anyChanged = layoutChanged || !UiStateData.Equivalent(current, lastSavedUiState);
        if (!anyChanged)
        {
            if (flushToDisk && Directory.Exists(deck.Root)) UiState.FlushPending(deck.Root);
            return;
        }
        // Avoid creating a non-existent ModDeck directory when only transient selection/scroll changed (e.g. isolated tests).
        if (!layoutChanged && !Directory.Exists(deck.Root)) return;
        lastSavedUiState = current;
        if (flushToDisk) UiState.FlushPending(deck.Root, current);
        else UiState.SaveDebounced(deck.Root, current);
    }

    private void QueueListSearch()
    {
        pendingListScroll = null;
        listSearchTimestamp = Stopwatch.GetTimestamp();
        listSearchPending = true;
        markButton.SelfInputActive = unmarkButton.SelfInputActive = false;
        if (deck.All.Count < 50 || string.IsNullOrEmpty(search.Text)) Guard(() => DrawList(true));
    }

    private void QueueProfileSearch()
    {
        pendingPresetsScroll = null;
        profileSearchTimestamp = Stopwatch.GetTimestamp();
        profileSearchPending = true;
        if (deck.Profiles.Count < 50 || string.IsNullOrEmpty(profileSearch.Text)) Guard(() => DrawProfiles(true));
    }

    internal void FlushSearches(long now)
    {
        if (listSearchPending && Stopwatch.GetElapsedTime(listSearchTimestamp, now).TotalMilliseconds >= SearchDebounceMs)
            Guard(() => DrawList(true));
        if (profileSearchPending && Stopwatch.GetElapsedTime(profileSearchTimestamp, now).TotalMilliseconds >= SearchDebounceMs)
            Guard(() => DrawProfiles(true));
    }

    private void SetPanesEnabled(bool enabled)
    {
        presets.SelfInputActive = profileHeader.SelfInputActive = enabled && sidebarOpen && !sidebarAutoCollapsed && sidebarProgress > 0.5f;
        list.SelfInputActive = details.SelfInputActive = listActionDock.SelfInputActive =
            detailsTabDock.SelfInputActive =
            detailsSplitter.SelfInputActive = sidebarSplitter.SelfInputActive =
            sidebarButton.SelfInputActive = saveButton.SelfInputActive = importButton.SelfInputActive = enabled;
    }

    private Mod? InitialSelection() => deck.All.FirstOrDefault(m => m.Id == Entry.Id && m.On) ?? deck.All.FirstOrDefault();

    private void EnsureDocksStyled()
    {
        if (docksStyled) return;
        docksStyled = true;
        listDockBlur = AddFastBlur(listActionDock, passes: 1, isAnimating: IsUiAnimating);
        detailsTabDockBlur = AddFastBlur(detailsTabDock, passes: 1, isAnimating: IsUiAnimating);
        listActionDock.SelfActive = true;
        ApplyBarStyle();
    }

    private void ApplyBarStyle(bool redrawDetails = false)
    {
        if (!docksStyled) return;
        bool listFloating = deck.ListBarFloating;
        bool detailsFloating = deck.DetailsBarFloating;

        if (appliedListFloating != listFloating)
        {
            appliedListFloating = listFloating;
            if (listFloating)
            {
                toolbar.ApplyFrostedDockSurface(listActionDock.NineSlice);
                if (listDockBlur != null) listDockBlur.SelfActive = true;
                listActionDock.Children.BorderPadding = new Borders(5f);
                StyleFrostedStatusButton(status);
                toolbar.ApplyTactileButton(resetButton, fontSize: 15);
                toolbar.ApplyTactileButton(trustButton, fontSize: 15);
                list.Rect = new Rect(2, 0, -4, 0);
                list.Children.BorderPadding = new Borders(7, 7, 7, 64);
            }
            else
            {
                listActionDock.NineSlice.Flags = NineSliceFlags.None;
                if (listDockBlur != null) listDockBlur.SelfActive = false;
                listActionDock.Children.BorderPadding = new Borders(0, 4, 0, 2);
                StyleDockedStatusButton(status);
                StyleDockedActionButton(resetButton);
                StyleDockedActionButton(trustButton);
                list.Rect = new Rect(2, 0, -4, -52);
                list.Children.BorderPadding = new Borders(7);
            }
            LayoutListDocks(force: true);
        }

        if (appliedDetailsFloating != detailsFloating)
        {
            appliedDetailsFloating = detailsFloating;
            lastDetailsRightInset = -1f;
            if (detailsFloating)
            {
                toolbar.ApplyFrostedDockSurface(detailsTabDock.NineSlice);
                if (detailsTabDockBlur != null) detailsTabDockBlur.SelfActive = true;
                detailsTabDock.Children.BorderPadding = new Borders(5f);
            }
            else
            {
                PaintBox(detailsTabDock.NineSlice, TroughFill, TroughBorder);
                if (detailsTabDockBlur != null) detailsTabDockBlur.SelfActive = false;
                detailsTabDock.Children.BorderPadding = new Borders(3f);
            }
            if (redrawDetails && selected != null) DrawDetails(false);
            else LayoutDetailsDocks(force: true);
        }
    }

    private void ShowLoadStatus(string message, bool spinning = false)
    {
        spinnerActive = false;
        loadSpinner = null;
        list.Children.Clear();
        listTitle.Text = "";
        if (!spinning)
        {
            Paragraph(list, message, 16);
            return;
        }
        var host = Row(156);
        var spinTex = toolbar.Spinner();
        if (spinTex != null)
        {
            var spinner = new Image(spinTex);
            spinner.Sprite.ScaleMode = SpriteScaleMode.FitMaintainAspect;
            spinner.AnchorRect = new Rect(0.5f, 0f, 0f, 0f);
            spinner.Rect = new Rect(-21f, 34f, 42f, 42f);
            spinner.RenderSettings.TransformAnchor = new Vector2(0.5f, 0.5f);
            host.AddChild(spinner);
            loadSpinner = spinner;
            spinnerStartTick = Stopwatch.GetTimestamp();
            spinnerActive = true;
        }
        var lbl = TextLine(message, 16);
        lbl.TextRenderer.HAlignment = HAlignment.Center;
        lbl.TextRenderer.Color = Hex(176, 224, 255);
        lbl.AnchorRect = new Rect(0f, 0f, 1f, 0f);
        lbl.Rect = new Rect(8f, spinTex != null ? 92f : 56f, -16f, 28f);
        host.AddChild(lbl);
        list.AddChild(host);
    }

    internal async Task WaitForOpenAnimationAsync(CancellationToken token)
    {
        // Director resolves UntilNewFrame before UpdateStates()->PushedDelayed() runs.
        // Wait 2 frames so PushedDelayed() starts AddDialogTweens and Frame 1 renders cleanly.
        await App.Director.UntilNewFrame(2).WaitAsync(token);
        if (!Cosmoteer.Settings.UIAnimations) return;
        long start = Stopwatch.GetTimestamp();
        while (!token.IsCancellationRequested && App.Director.ContainsState(this))
        {
            if (!RootWidget.Animator.HasActiveInfluencers) break;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 320.0) break;
            await App.Director.UntilNewFrame(1).WaitAsync(token);
        }
    }

    private void DisposeUnusedStandby()
    {
        if (subscribedWorkshopEvent)
        {
            CatalogCache.WorkshopModInstalled -= OnBackgroundWorkshopModInstalled;
            subscribedWorkshopEvent = false;
        }
        pictures.Dispose();
        toolbar.Dispose();
        lifetime.Dispose();
    }

    internal static DeckDialog TakeStandbyOrCreate(out bool fromStandby)
    {
        if (standbyShell is { } cached)
        {
            standbyShell = null;
            if (ReferenceEquals(cached.Graphics, App.Graphics) && !App.Director.ContainsState(cached.Shell))
            {
                fromStandby = true;
                GameLanguage.Sync();
                cached.Shell.ResetUiStateForReopen();
                cached.Shell.RefreshLanguage();
                cached.Shell.spinnerStartTick = Stopwatch.GetTimestamp();
                return cached.Shell;
            }
            if (!App.Director.ContainsState(cached.Shell))
                cached.Shell.DisposeUnusedStandby();
        }
        fromStandby = false;
        return new DeckDialog();
    }

    internal static async Task PrewarmStandbyAsync()
    {
        if (App.Graphics == null || App.Director == null) return;
        int version = Interlocked.Increment(ref standbyWarmupVersion);
        try
        {
            await App.Director.UntilNewFrame(2);
            if (version != standbyWarmupVersion || App.Graphics == null || App.Director == null) return;
            if (App.Director.PeekState() is DeckDialog) return;
            if (standbyShell is { } existing)
            {
                if (ReferenceEquals(existing.Graphics, App.Graphics)) return;
                standbyShell = null;
                if (!App.Director.ContainsState(existing.Shell)) existing.Shell.DisposeUnusedStandby();
            }
            standbyShell = (App.Graphics, new DeckDialog());
        }
        catch (Exception e) { Logger.Log("[ModDeck] standby prewarm skipped: " + e.Message); }
    }

    private void ScheduleStandbyWarmupAfterClose()
    {
        if (App.Graphics == null || App.Director == null) return;
        int version = Interlocked.Increment(ref standbyWarmupVersion);
        _ = WarmupAfterCloseAsync(version);

        async Task WarmupAfterCloseAsync(int expectedVersion)
        {
            try
            {
                // Wait until the 200ms close tween finishes leaving limbo before building the next standby shell.
                int frames = 0;
                while (RootWidget.IsRenderingActive && frames++ < 30)
                    await App.Director.UntilNewFrame(1);
                await App.Director.UntilNewFrame(2);
                if (expectedVersion != standbyWarmupVersion || App.Graphics == null || App.Director == null) return;
                if (App.Director.PeekState() is DeckDialog) return;
                if (standbyShell is { } existing)
                {
                    if (ReferenceEquals(existing.Graphics, App.Graphics)) return;
                    standbyShell = null;
                    if (!App.Director.ContainsState(existing.Shell)) existing.Shell.DisposeUnusedStandby();
                }
                standbyShell = (App.Graphics, new DeckDialog());
            }
            catch { /* Best-effort idle warmup. */ }
        }
    }

    internal async Task LoadCatalog(Func<CancellationToken, Task<Deck>> scan, bool preserveDraft = false, Action<Deck>? beforeRefresh = null, bool progressive = false)
    {
        var token = lifetime.Token;
        int myHydrate = ++hydrateVersion;
        var previous = selected?.Folder;
        string title = listTitle.Text;
        if (!loading) listTitle.Text = L10n.T("ui.dialog.refreshing");
        SetPanesEnabled(false);
        try
        {
            var model = await scan(token);
            if (token.IsCancellationRequested || !App.Director.ContainsState(this)) return;

            // Keep the previous draft, selection and widgets until the read succeeds.
            if (preserveDraft) model.PreserveDraft(deck);
            spinnerActive = false;
            loadSpinner = null;
            list.Children.Clear();
            ClearFloatingDocks();
            details.Children.Clear();
            modRows.Clear();
            deck = model;
            Connect();
            ApplySavedUiState(deck.Root, applyWindowBounds: false);
            selected = previous != null
                ? deck.All.Find(m => m.Folder.Equals(previous)) ?? InitialSelection()
                : RestoreSavedSelection() ?? InitialSelection();
            beforeRefresh?.Invoke(deck);
            EnsureDocksStyled();
            ApplyBarStyle();
            if (!progressive)
            {
                listHydrationComplete = true;
                Refresh(true);
                loading = false;
                ApplyPendingScrollOffsets();
                return;
            }

            // Hydrate presets + first screenful of mod rows right away, then yield 1 frame
            // before building details and any remaining offscreen rows so UI stays fluid.
            const int InitialBatch = 28;
            listHydrationComplete = false;
            DrawProfiles();
            DrawList(resetScroll: true, maxNewRows: InitialBatch);
            listHydrationComplete = deck.All.Count <= modRows.Count;
            UpdateStatus();
            await App.Director.UntilNewFrame(1).WaitAsync(token);
            if (token.IsCancellationRequested || !App.Director.ContainsState(this) || hydrateVersion != myHydrate) return;

            DrawDetails(true);
            loading = false;
            SetPanesEnabled(true);
            ApplyPendingScrollOffsets(consume: listHydrationComplete);
            if (!listHydrationComplete)
                _ = HydrateRemainingRowsAsync(model, myHydrate, token);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch
        {
            if (!loading) listTitle.Text = title;
            throw;
        }
        finally
        {
            if (!loading && !token.IsCancellationRequested && App.Director.ContainsState(this)) SetPanesEnabled(true);
        }
    }

    private async Task HydrateRemainingRowsAsync(Deck expectedDeck, int version, CancellationToken token)
    {
        const int Batch = 28;
        try
        {
            while (!token.IsCancellationRequested && App.Director.ContainsState(this) &&
                   hydrateVersion == version && ReferenceEquals(deck, expectedDeck))
            {
                if (modRows.Count >= expectedDeck.All.Count)
                {
                    listHydrationComplete = true;
                    TryApplyPendingListScroll();
                    return;
                }
                await App.Director.UntilNewFrame(1).WaitAsync(token);
                if (token.IsCancellationRequested || !App.Director.ContainsState(this) ||
                    hydrateVersion != version || !ReferenceEquals(deck, expectedDeck)) return;
                if (busy || listSearchPending) continue;
                int before = modRows.Count;
                DrawList(resetScroll: false, maxNewRows: Batch);
                if (modRows.Count >= expectedDeck.All.Count || modRows.Count == before)
                {
                    listHydrationComplete = true;
                    TryApplyPendingListScroll();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    internal async Task LoadInitial(Stopwatch? clickTimer = null, bool fromStandby = false, bool suppressOnboarding = false)
    {
        double clickMs = clickTimer?.Elapsed.TotalMilliseconds ?? 0;
        long animStart = Stopwatch.GetTimestamp();
        bool warmHit = false;
        double catalogMs = 0;
        long hydrateStart = 0;
        try
        {
            await WaitForOpenAnimationAsync(lifetime.Token);
            if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
            double animMs = Stopwatch.GetElapsedTime(animStart).TotalMilliseconds;
            await LoadCatalog(async token =>
            {
                long scanStart = Stopwatch.GetTimestamp();
                if (CatalogCache.TryGetWarmGame(out var warm) && warm != null)
                {
                    warmHit = true;
                    catalogMs = Stopwatch.GetElapsedTime(scanStart).TotalMilliseconds;
                    hydrateStart = Stopwatch.GetTimestamp();
                    return warm;
                }
                var fresh = await CatalogCache.LoadGame(token);
                catalogMs = Stopwatch.GetElapsedTime(scanStart).TotalMilliseconds;
                hydrateStart = Stopwatch.GetTimestamp();
                return fresh;
            }, progressive: true);
            if (!loading && App.Director.ContainsState(this) && clickTimer != null)
            {
                double hydrateMs = hydrateStart != 0 ? Stopwatch.GetElapsedTime(hydrateStart).TotalMilliseconds : 0;
                Logger.Log($"[ModDeck] open: standby={fromStandby}, click={clickMs:F1}ms, anim={animMs:F0}ms, catalog={catalogMs:F1}ms ({(warmHit ? "warm" : "cold")}), hydrate={hydrateMs:F1}ms, mods={deck.All.Count}");
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || !App.Director.ContainsState(this))
        {
            return;
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + L10n.T("log.dialog.loadFailed", e));
            if (App.Director.ContainsState(this)) ShowLoadStatus(L10n.T("ui.dialog.loadFailed"), spinning: false);
            return;
        }
        if (!loading && !suppressOnboarding && App.Director.PeekState() == this)
        {
            await ShowFirstOpenHint();
        }
    }

    protected override void Pushed()
    {
        base.Pushed();
        if (!subscribedWorkshopEvent)
        {
            CatalogCache.WorkshopModInstalled += OnBackgroundWorkshopModInstalled;
            subscribedWorkshopEvent = true;
        }
        ApplySavedUiState(deck.Root, applyWindowBounds: true);
    }

    protected override void Popped()
    {
        if (subscribedWorkshopEvent)
        {
            CatalogCache.WorkshopModInstalled -= OnBackgroundWorkshopModInstalled;
            subscribedWorkshopEvent = false;
        }
        SaveUiStateNow(flushToDisk: true);
        spinnerActive = false;
        loadSpinner = null;
        activeMenu?.FocusController.RelinquishFocus();
        focusedSearchField?.FocusController.RelinquishFocus();
        focusedSearchField = null;
        ResetInlineFocus();
        ClearSliderFocus();
        lifetime.Cancel();
        lifetime.Dispose();
        if (!RootWidget.IsRenderingActive)
        {
            pictures.Dispose();
            toolbar.Dispose();
        }
        base.Popped();
        ScheduleStandbyWarmupAfterClose();
    }

    internal Task ShowFirstOpenHint()
    {
        if (!Welcome.ShouldShow(deck.Root)) return Task.CompletedTask;
        ShowBanner(
            FirstOpen.BannerMessage,
            BannerTone.Info,
            actionText: FirstOpen.ReturnItem,
            onAction: () => { Welcome.MarkSeen(deck.Root); return Finish(true); },
            autoDismissSeconds: null,
            onDismiss: () => Welcome.MarkSeen(deck.Root),
            key: "first-open");
        return Task.CompletedTask;
    }

    private void Connect()
    {
        try { trust = Trust.Connect(); }
        catch (Exception e) { trust = null; Logger.Log("[ModDeck] " + e); }
        yamlDisconnected = trust == null;
    }

    private ScrollBox Pane(float x, float width)
    {
        var box = new ScrollBox { PercentileRect = new Rect(x, 0, width, 100) };
        box.Left += 2;
        box.Right -= 2;
        box.Children.BorderPadding = new Borders(7);
        box.Children.WidgetPadding = new Vector2(5);
        box.Children.LayoutAlgorithm = LayoutAlgorithms.StretchTopToBottom;
        box.ScrollBarController.ShowHorizontal = ScrollBarShowMode.Never;
        box.ScrollBarController.ShowVertical = ScrollBarShowMode.WhenNeeded;
        window.AddChild(box);
        return box;
    }

    private static SimpleBox Bar(float height, DockMode dock)
    {
        var row = Row(height);
        row.DockMode = dock;
        row.Children.BorderPadding = new Borders(4);
        return row;
    }

    private static SimpleBox Row(float height)
    {
        var row = new SimpleBox { Height = height };
        row.NineSlice.Flags = NineSliceFlags.None;
        row.Children.BorderPadding = new Borders(0);
        return row;
    }

    private static T Place<T>(SimpleBox row, T widget, float x, float width) where T : Widget
    {
        widget.PercentileRect = new Rect(x, 0, width, 100);
        widget.Left += 2;
        widget.Right -= 2;
        row.AddChild(widget);
        return widget;
    }

    private static Button SquareAtRight(SimpleBox row, Button button)
    {
        float size = row.Height - 8;
        button.AnchorRect = new Rect(1, 0, 0, 1);
        button.Rect = new Rect(-size - 2, 0, size, 0);
        row.AddChild(button);
        return button;
    }

    private static Label TextLine(string text, int size, int tone = 0)
    {
        var label = new Label();
        var r = label.TextRenderer;
        r.XmlFormatting = false;
        r.FontSize = size;
        r.HAlignment = HAlignment.Left;
        r.OversizeMode = OversizeMode.Ellipses;
        if (tone != 0) r.Color = tone > 0 ? WidgetRules.Instance.GoodTextColor : WidgetRules.Instance.BadTextColor;
        label.Text = text;
        return label;
    }

    private static void Paragraph(ScrollBox box, string text, int size = 15, int tone = 0)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var label = TextLine(text, size, tone);
        label.TextRenderer.OversizeMode = OversizeMode.Wrap;
        label.TextRenderer.Padding = new Borders(2, 0, 2, 0);
        label.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
        box.AddChild(label);
    }

    private static void Hint(Widget widget, string text) => widget.ToolTips.Text = StringTools.EscapeForXml(text);

    private static void ForEachTextState(Button b, Action<WidgetTextRenderer> apply)
    {
        apply(b.StateNormalTextRenderer);
        apply(b.StateHighlightedTextRenderer);
        apply(b.StatePressedTextRenderer);
        apply(b.StateDisabledTextRenderer);
    }

    internal static bool IsWideChar(char c) =>
        c is (>= '\u2E80' and <= '\u9FFF') or (>= '\uAC00' and <= '\uD7AF')
          or (>= '\uF900' and <= '\uFAFF') or (>= '\uFE30' and <= '\uFE6F')
          or (>= '\uFF00' and <= '\uFF60') or (>= '\uFFE0' and <= '\uFFE6');

    internal static float EstimateTextWidth(string text, int fontSize)
    {
        float width = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsWideChar(c)) width += fontSize * 0.96f;
            else if (c is ' ' or 'i' or 'l' or 'I' or '.' or ',' or ':' or ';' or '!' or '|' or '\'' or '·') width += fontSize * 0.34f;
            else if (c is 'W' or 'M' or 'm' or 'w' or 'Ж' or 'Ш' or 'Щ' or 'Ю' or 'Ф' or 'ж' or 'ш' or 'щ' or 'ю' or 'ф') width += fontSize * 0.72f;
            else width += fontSize * 0.56f;
        }
        return width;
    }

    private void LayoutHeader(float? listWidth = null)
    {
        float profileWidth = Math.Clamp(MathF.Ceiling(EstimateTextWidth(profileTitle.Text, 18)) + 8, 42, 112);
        profileTitle.X = 6;
        profileTitle.Width = profileWidth;
        saveButton.Left = profileTitle.X + profileWidth + 6;

        float captionWidth = Math.Clamp(MathF.Ceiling(EstimateTextWidth(listCaption.Text, 18)) + 8, 48, 108);
        importButton.Rect = new Rect(44, -19, 38, 38);
        listCaption.X = 90;
        listCaption.Width = captionWidth;
        float lw = listWidth ?? listHeader.ScreenRect.Width;
        bool hideCaption = lw > 1f && lw < 250f;
        listCaption.SelfActive = !hideCaption;
        listTitle.Left = hideCaption ? 90f : listCaption.X + captionWidth + 8;
    }

    private void ToggleSidebar()
    {
        if (sidebarAutoCollapsed)
        {
            sidebarAutoCollapsed = false;
            sidebarUserOverrodeNarrow = true;
            sidebarOpen = true;
        }
        else
        {
            sidebarOpen = !sidebarOpen;
            if (!sidebarOpen) sidebarUserOverrodeNarrow = false;
        }
        Hint(sidebarButton, L10n.T(sidebarOpen ? "ui.dialog.sidebarCloseHint" : "ui.dialog.sidebarOpenHint"));
        sidebarAnimFrom = sidebarProgress;
        sidebarAnimTo = sidebarOpen ? 1f : 0f;
        sidebarAnimStartTick = Stopwatch.GetTimestamp();
        sidebarAnimActive = true;
        TickSidebar();
        SaveUiStateNow();
    }

    private void TickSidebar()
    {
        if (!sidebarAnimActive) return;
        double elapsed = Stopwatch.GetElapsedTime(sidebarAnimStartTick).TotalMilliseconds;
        float t = !Cosmoteer.Settings.UIAnimations ? 1f : Math.Clamp((float)(elapsed / SidebarAnimDurationMs), 0f, 1f);
        float inv = 1f - t;
        float ease = 1f - inv * inv * inv; // EaseOutCubic
        sidebarProgress = sidebarAnimFrom + (sidebarAnimTo - sidebarAnimFrom) * ease;
        if (t >= 1f)
        {
            sidebarProgress = sidebarAnimTo;
            sidebarAnimActive = false;
        }
        resizeColumns();
    }

    private void LayoutListDocks(float? curSplitOverride = null, float? endSplitOverride = null, bool force = false)
    {
        float curSplit = curSplitOverride ?? (lastListSplit >= 0f ? lastListSplit : 0f);
        float endSplit = endSplitOverride ?? effectiveDetailsSplit;
        bool listFloating = deck.ListBarFloating;
        float sb = listFloating && list.VerticalScrollBar.IsActive ? list.VerticalScrollBar.Width + 2f : 0f;
        float leftInset = listFloating ? 10f : 2f;
        float rightInset = listFloating ? 10f + sb : 2f;
        float winW = Math.Max(400f, window.ScreenRect.Width - 24f);
        if (!force && Math.Abs(rightInset - lastListRightInset) < 0.5f &&
            Math.Abs(curSplit - lastListSplit) < 0.0005f &&
            Math.Abs(endSplit - lastListEnd) < 0.0005f &&
            Math.Abs(winW - lastListWinW) < 0.5f) return;
        lastListRightInset = rightInset;
        lastListSplit = curSplit;
        lastListEnd = endSplit;
        lastListWinW = winW;

        float listSpan = Math.Max(0.12f, endSplit - curSplit);
        listActionDock.AnchorRect = new Rect(curSplit, 1f, listSpan, 0f);
        if (listFloating)
        {
            const float bottomGap = 10f;
            const float actionHeight = 46f;
            listActionDock.Rect = new Rect(leftInset, -(bottomGap + actionHeight), -(leftInset + rightInset), actionHeight);
        }
        else
        {
            listActionDock.Rect = new Rect(leftInset, -52f, -(leftInset + rightInset), 50f);
        }

        // Single-row layout: [status (flex left)]  [Revert (compact)] [Trust all (compact)]
        float innerPad = listFloating ? 10f : 0f;
        float avail = Math.Max(180f, winW * listSpan - leftInset - rightInset - innerPad);
        const float gap1 = 6f;
        const float gap2 = 4f;
        float resetDesired = Math.Clamp(MathF.Ceiling(EstimateTextWidth(resetButton.Text, 15) * 1.08f) + 28f, 72f, 124f);
        float trustDesired = Math.Clamp(MathF.Ceiling(EstimateTextWidth(trustButton.Text, 15) * 1.08f) + 28f, 96f, 148f);
        float maxButtonsW = Math.Max(104f, avail * 0.54f - gap1 - gap2);
        float resetW = resetDesired, trustW = trustDesired;
        if (resetW + trustW > maxButtonsW)
        {
            float ratio = maxButtonsW / (resetW + trustW);
            resetW = MathF.Floor(resetW * ratio);
            trustW = MathF.Floor(trustW * ratio);
        }

        float edge = listFloating ? 2f : 0f;
        float padV = listFloating ? 2f : 0f;
        trustButton.AnchorRect = new Rect(1f, 0f, 0f, 1f);
        trustButton.Rect = new Rect(-(edge + trustW), padV, trustW, -padV * 2f);
        resetButton.AnchorRect = new Rect(1f, 0f, 0f, 1f);
        resetButton.Rect = new Rect(-(edge + trustW + gap2 + resetW), padV, resetW, -padV * 2f);
        status.AnchorRect = new Rect(0f, 0f, 1f, 1f);
        status.Rect = new Rect(edge, padV, -(edge * 2f + trustW + gap2 + resetW + gap1), -padV * 2f);
    }

    internal void SetDetailsSplit(float split)
    {
        float clamped = Math.Clamp(split, 0.35f, 0.85f);
        if (Math.Abs(clamped - detailsSplit) < 0.0002f) return;
        detailsSplit = clamped;
        resizeColumns();
    }

    internal void SetSidebarSplit(float split)
    {
        float clamped = Math.Clamp(split, 0.12f, 0.45f);
        if (customSidebarSplit is { } prev && Math.Abs(clamped - prev) < 0.0002f) return;
        customSidebarSplit = clamped;
        resizeColumns();
    }

    private void TickSplitters()
    {
        if (busy || loading || App.Director.PeekState() != this)
        {
            draggingSplitter = 0;
            return;
        }
        if (draggingSplitter == 0)
        {
            if (!App.Mouse.LeftButton.WasPressed) return;
            long now = Stopwatch.GetTimestamp();
            if (detailsSplitter.IsActive && detailsSplitter.IsInputActive && detailsSplitter.IsMouseOver)
            {
                if (Stopwatch.GetElapsedTime(lastDetailsSplitClickTick, now).TotalMilliseconds < 350.0)
                {
                    lastDetailsSplitClickTick = 0;
                    SetDetailsSplit(0.61f);
                    SaveUiStateNow();
                    return;
                }
                lastDetailsSplitClickTick = now;
                draggingSplitter = 1;
                dragStartMouseX = lastDragMouseX = UIMouseLocation.X;
                dragStartSplit = effectiveDetailsSplit;
            }
            else if (sidebarSplitter.IsActive && sidebarSplitter.IsInputActive && sidebarSplitter.IsMouseOver)
            {
                if (Stopwatch.GetElapsedTime(lastSidebarSplitClickTick, now).TotalMilliseconds < 350.0)
                {
                    lastSidebarSplitClickTick = 0;
                    customSidebarSplit = null;
                    resizeColumns();
                    SaveUiStateNow();
                    return;
                }
                lastSidebarSplitClickTick = now;
                draggingSplitter = 2;
                dragStartMouseX = lastDragMouseX = UIMouseLocation.X;
                dragStartSplit = lastListSplit;
            }
            return;
        }

        if (!App.Mouse.LeftButton.IsDown)
        {
            draggingSplitter = 0;
            lastDragMouseX = float.NaN;
            SaveUiStateNow();
            return;
        }
        float mouseX = UIMouseLocation.X;
        if (Math.Abs(mouseX - lastDragMouseX) < 0.5f) return;
        lastDragMouseX = mouseX;
        float availW = Math.Max(400f, window.ScreenRect.Width - 24f);
        float delta = (mouseX - dragStartMouseX) / availW;
        if (draggingSplitter == 1) SetDetailsSplit(dragStartSplit + delta);
        else SetSidebarSplit(dragStartSplit + delta);
    }

    // The tag shares the same clickable surface and hover state as the title.
    private static WidgetTextRenderer AttachTag(Button button, string text, int tone, float left, float right, bool hasDot = false)
    {
        var tag = new WidgetTextRenderer(button);
        tag.CopySettingsFrom(button.StateNormalTextRenderer);
        tag.HAlignment = HAlignment.Right;
        tag.VAlignment = VAlignment.Center;
        tag.FontSize = 14;
        button.Components.Add(tag);
        UpdateTag(button, tag, text, tone, left, right, hasDot);
        return tag;
    }

    private static void UpdateTag(Button button, WidgetTextRenderer tag, string text, int tone, float left, float right, bool hasDot = false)
    {
        float extraRight = text.Length != 0
            ? MathF.Ceiling(EstimateTextWidth(text, 14)) + 12f
            : hasDot ? 12f : 0f;
        float rightPad = right + extraRight;
        var pad = new Borders(left, 0, rightPad, 0);
        button.StateNormalTextRenderer.Padding = pad;
        button.StateHighlightedTextRenderer.Padding = pad;
        button.StatePressedTextRenderer.Padding = pad;
        button.StateDisabledTextRenderer.Padding = pad;
        tag.SelfActive = text.Length != 0;
        if (text.Length == 0) return;
        tag.Padding = new Borders(6, 0, right, 0);
        tag.Text = text;
        tag.Color = tone switch
        {
            < 0 => WidgetRules.Instance.BadTextColor,
            1 => WidgetRules.Instance.GoodTextColor,
            2 => AmberText,
            _ => button.StateNormalTextRenderer.Color
        };
    }

    private enum Style { Normal, Flat, Good, Okay, Bad }

    private static void ApplyButtonSurface(Button b, Style style)
    {
        var rules = WidgetRules.Instance;
        var tpl = style switch
        {
            Style.Okay => rules.OkayButton,
            Style.Good => rules.GoodButton,
            Style.Bad => rules.BadButton,
            Style.Flat => rules.FlatButton,
            _ => Button.Default
        };
        b.StateNormalNineSlice.CopySettingsFrom(tpl.StateNormalNineSlice);
        b.StateHighlightedNineSlice.CopySettingsFrom(tpl.StateHighlightedNineSlice);
        b.StatePressedNineSlice.CopySettingsFrom(tpl.StatePressedNineSlice);
        b.StateDisabledNineSlice.CopySettingsFrom(tpl.StateDisabledNineSlice);
        b.StateNormalTextRenderer.Color = tpl.StateNormalTextRenderer.Color;
        b.StateHighlightedTextRenderer.Color = tpl.StateHighlightedTextRenderer.Color;
        b.StatePressedTextRenderer.Color = tpl.StatePressedTextRenderer.Color;
        b.StateDisabledTextRenderer.Color = tpl.StateDisabledTextRenderer.Color;
    }

    private static Button MakeButton(string text, Style style, bool left = false)
    {
        var rules = WidgetRules.Instance;
        var b = style switch
        {
            Style.Okay => new Button(rules.OkayButton), Style.Good => new Button(rules.GoodButton),
            Style.Bad => new Button(rules.BadButton), Style.Flat => new Button(rules.FlatButton), _ => new Button()
        };
        var oversize = left ? OversizeMode.Ellipses : OversizeMode.Shrink;
        ForEachTextState(b, r =>
        {
            r.XmlFormatting = false;
            r.FontSize = 16;
            r.OversizeMode = oversize;
            if (left) r.HAlignment = HAlignment.Left;
        });
        b.Height = 35;
        b.Text = text;
        return b;
    }

    private Button Btn(string text, Action action, Style style = Style.Normal, bool left = false)
    {
        var b = MakeButton(text, style, left);
        b.Clicked += (_, _) => Guard(action);
        return b;
    }

    private Button AsyncBtn(string text, Func<Task> action, Style style = Style.Normal, bool left = false)
    {
        var b = MakeButton(text, style, left);
        b.Clicked += (_, _) => Run(action);
        return b;
    }

    private void Guard(Action action)
    {
        if (busy) return;
        busy = true;
        try { action(); }
        catch (OperationCanceledException) when (!App.Director.ContainsState(this)) { }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + e);
            _ = ShowGuardErrorAsync(e.Message);
        }
        finally { busy = false; }
    }

    private static async Task ShowGuardErrorAsync(string message)
    {
        try { await OneButtonDialog.Show(StringTools.EscapeForXml(message), StringTools.EscapeForXml(L10n.T("ui.dialog.gotIt"))); }
        catch (Exception error) { Logger.Log("[ModDeck] " + error); }
    }

    private async void Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        importButton.SelfInputActive = false;
        try { await action(); }
        catch (OperationCanceledException) when (!App.Director.ContainsState(this)) { }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + e);
            if (!lifetime.IsCancellationRequested && App.Director.ContainsState(this))
                await ShowGuardErrorAsync(e.Message);
        }
        finally
        {
            busy = false;
            if (!loading && App.Director.ContainsState(this)) importButton.SelfInputActive = true;
        }
    }
}
