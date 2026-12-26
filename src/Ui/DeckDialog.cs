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
    private const double SearchDebounceMs = 160.0;
    private const double SidebarHintPulseSeconds = 2.8;
    private readonly WindowBox window = new();
    private readonly ScrollBox presets, list, details;
    private readonly SimpleBox profileHeader, listHeader, rightBottom;
    private readonly SimpleBox listActionDock, statusDock, detailsTabDock, detailsDefaultsDock, sidebarHintDock;
    private readonly Button sidebarButton, sidebarHintBtn, detailsSplitter, sidebarSplitter;
    private bool sidebarOpen = true;
    private float sidebarProgress = 1f;
    private bool sidebarAnimActive;
    private long sidebarAnimStartTick;
    private float sidebarAnimFrom, sidebarAnimTo;
    private const double SidebarAnimDurationMs = 240.0;
    private float detailsSplit = 0.61f;
    private float? customSidebarSplit;
    private int draggingSplitter;
    private float dragStartMouseX, dragStartSplit, lastDragMouseX = float.NaN;
    private long lastDetailsSplitClickTick, lastSidebarSplitClickTick;
    private float lastDetailsRightInset = -1f, lastDetailsSplit = -1f;
    private float lastListRightInset = -1f, lastListSplit = -1f, lastListEnd = -1f, lastListWinW = -1f;
    private string? lastStatusTextMeasured;
    private float cachedStatusDesiredW = 180f;
    private string? lastDefaultsTextMeasured;
    private float cachedDefaultsW = 120f;
    private bool sidebarHintStyled;
    private bool sidebarHintPulsing;
    private long sidebarHintStartTick;
    private bool docksStyled;
    private Image? loadSpinner;
    private bool spinnerActive;
    private long spinnerStartTick;
    private int hydrateVersion;
    private static readonly HashSet<string> SidebarHintSeen = new(StringComparer.OrdinalIgnoreCase);
    private static (GraphicsManager Graphics, DeckDialog Shell)? standbyShell;
    private static int standbyWarmupVersion;
    private readonly TextSearchField search = new();
    private readonly TextSearchField profileSearch = new();
    private readonly Label profileTitle, listCaption, listTitle, detailTitle;
    private readonly Button saveButton, sortButton, manageButton, importButton, filterButton, moreButton, markButton, unmarkButton;
    private readonly Button status, resetButton, trustButton, discardButton, finishButton, aliasButton, folderButton;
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
        window.ScrollBarController.ShowHorizontal = window.ScrollBarController.ShowVertical = ScrollBarShowMode.Never;
        AddChild(window);

        var top = Bar(46, DockMode.Top);
        window.DockedChildren.Add(top);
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

        // Presets sidebar (open by default, collapsible) and mod list extend full height to window bottom.
        presets = Pane(0, 19);
        list = Pane(19, 42);
        list.Children.BorderPadding = new Borders(7, 7, 7, 104);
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

        // Floating C2-squircle Gaussian-blurred action dock over bottom of mod list (styled lazily after open animation).
        listActionDock = CreateDockPlaceholder(5f);
        resetButton = Btn(L10n.T("ui.dialog.revert"), () => { deck.Reset(); Refresh(); });
        resetButton.AnchorRect = new Rect(0f, 0f, .5f, 1f);
        resetButton.Rect = new Rect(2, 2, -6, -4);
        listActionDock.AddChild(resetButton);
        trustButton = AsyncBtn(L10n.T("ui.dialog.trust"), ApproveAll);
        trustButton.AnchorRect = new Rect(.5f, 0f, .5f, 1f);
        trustButton.Rect = new Rect(4, 2, -6, -4);
        listActionDock.AddChild(trustButton);
        window.AddChild(listActionDock);

        // Compact floating C2-squircle Gaussian-blurred status pill directly above the left edge of listActionDock.
        statusDock = CreateDockPlaceholder(5f);
        status = Btn("", ReviewChanges, Style.Flat, true);
        status.AnchorRect = new Rect(0, 0, 1, 1);
        status.Rect = new Rect(2, 2, -4, -4);
        statusDock.AddChild(status);
        window.AddChild(statusDock);

        detailsTabDock = CreateDockPlaceholder(5f);
        detailsDefaultsDock = CreateDockPlaceholder(4f);
        window.AddChild(detailsTabDock);
        window.AddChild(detailsDefaultsDock);

        // Draggable internal vertical border splitters (list <-> details, and sidebar <-> list when open).
        detailsSplitter = CreateSplitterHandle();
        detailsSplitter.Rect = new Rect(-5f, 0f, 10f, 0f);
        sidebarSplitter = CreateSplitterHandle();
        sidebarSplitter.Rect = new Rect(-5f, 0f, 10f, 0f);
        sidebarSplitter.SelfActive = false;
        window.AddChild(detailsSplitter);
        window.AddChild(sidebarSplitter);

        // First-time upgrade callout anchored directly below the sidebar toggle button (styled lazily only if shown).
        sidebarHintDock = new SimpleBox { SelfActive = false };
        sidebarHintDock.Children.BorderPadding = new Borders(0);
        sidebarHintBtn = Btn("", () =>
        {
            AcknowledgeSidebarHint();
            if (sidebarOpen) ToggleSidebar();
        });
        sidebarHintBtn.AnchorRect = new Rect(0, 0, 1, 1);
        sidebarHintBtn.Rect = Rect.Zero;
        sidebarHintDock.AddChild(sidebarHintBtn);
        window.AddChild(sidebarHintDock);

        // Apply sidebar + draggable internal splitters cleanly to all panes, headers, and floating docks in lockstep.
        void ResizeColumns()
        {
            float availW = Math.Max(400f, window.ScreenRect.Width - 24f);
            float minDetails = Math.Min(0.42f, 260f / availW);
            float minList = Math.Min(0.38f, 220f / availW);
            float minSidebar = Math.Clamp(Math.Max(222f, saveButton.Left + 108f) / availW, .19f, .30f);

            float maxSidebar = Math.Max(minSidebar, 1f - minDetails - minList);
            float targetSidebar = Math.Clamp(customSidebarSplit ?? minSidebar, minSidebar, maxSidebar);
            float curSplit = targetSidebar * sidebarProgress;

            float minDetailsSplit = Math.Min(1f - minDetails, curSplit + minList);
            float prevDetails = detailsSplit;
            detailsSplit = Math.Clamp(detailsSplit, minDetailsSplit, 1f - minDetails);
            bool detailsMoved = Math.Abs(detailsSplit - prevDetails) > 0.0001f || Math.Abs(detailsSplit - lastDetailsSplit) > 0.0005f;

            bool showSidebar = sidebarProgress > 0.004f;
            profileHeader.SelfActive = presets.SelfActive = showSidebar;
            profileHeader.SelfInputActive = presets.SelfInputActive = !loading && sidebarOpen && sidebarProgress > 0.5f;
            if (showSidebar)
            {
                float w = Math.Max(0.001f, curSplit);
                profileHeader.AnchorRect = presets.AnchorRect = new Rect(0, 0, w, 1);
                var alpha = new Color(1f, 1f, 1f, Math.Clamp(sidebarProgress * 1.15f, 0f, 1f));
                profileHeader.RenderSettings.ColorScale = alpha;
                presets.RenderSettings.ColorScale = alpha;
            }

            float listSpan = Math.Max(0.12f, detailsSplit - curSplit);
            float detailsSpan = Math.Max(0.18f, 1f - detailsSplit);
            listHeader.AnchorRect = list.AnchorRect = new Rect(curSplit, 0, listSpan, 1);
            if (detailsMoved || lastDetailsRightInset < 0f)
            {
                detailTitle.AnchorRect = new Rect(detailsSplit, 0, detailsSpan, 1);
                details.AnchorRect = new Rect(detailsSplit, 0, detailsSpan, 1);
                rightBottom.AnchorRect = new Rect(detailsSplit, 1f, detailsSpan, 0f);
                detailsSplitter.AnchorRect = new Rect(detailsSplit, 0f, 0f, 1f);
            }

            sidebarSplitter.SelfActive = sidebarOpen && sidebarProgress > 0.9f;
            sidebarSplitter.AnchorRect = new Rect(curSplit, 0f, 0f, 1f);

            LayoutListDocks(curSplit, detailsSplit, force: true);
            if (detailsMoved || lastDetailsRightInset < 0f) LayoutDetailsDocks(force: true);
            LayoutSidebarHint();
        }
        resizeColumns = ResizeColumns;
        window.ScreenRectSizeChanged += (_, _) =>
        {
            lastDetailsRightInset = -1f;
            ResizeColumns();
        };
        list.ScrollBarController.ScrollBarsRefreshed += (_, _) => LayoutListDocks();
        details.ScrollBarController.ScrollBarsRefreshed += (_, _) => LayoutDetailsDocks();
        ResizeColumns();

        var profileTools = Bar(46, DockMode.Top);
        Place(profileTools, profileSearch, 0, 100).Right -= 42;
        Hint(profileSearch, L10n.T("ui.dialog.searchPresets"));
        profileSearch.TextChanged += (_, _) => QueueProfileSearch();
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
        detailsToggle = Place(actions, new ToggleButton(ToggleButton.Style.Expander) { Text = L10n.T("ui.dialog.showDetails"), IsSelected = false }, 0, 52);
        detailsToggle.ToggleRectController.InnerRectSize = new Vector2(16);
        ForEachTextState(detailsToggle, r =>
        {
            r.HAlignment = HAlignment.Left;
            r.Padding = new Borders(21, 0, 2, 0);
            r.FontSize = 15;
            r.OversizeMode = OversizeMode.Shrink;
        });
        detailsToggle.SelectionChanged += (_, _) => Guard(OnDetailsToggleChanged);
        aliasButton = Place(actions, AsyncBtn(L10n.T("ui.dialog.alias"), () => selected is { } m ? Rename(m) : Task.CompletedTask, Style.Flat), 52, 23);
        folderButton = Place(actions, Btn(L10n.T("ui.dialog.openFolder"), () => { if (selected != null) Util.ShellExecute(selected.Folder.ToString()); }, Style.Flat), 75, 25);
        Hint(folderButton, L10n.T("ui.dialog.openFolderHint"));
        details.DockedChildren.Insert(0, actions);
        search.TextChanged += (_, _) => QueueListSearch();
        RootWidget.BeforeFrameInput += (_, _) =>
        {
            if (spinnerActive && loadSpinner != null)
            {
                double sec = Stopwatch.GetElapsedTime(spinnerStartTick).TotalSeconds;
                loadSpinner.RenderSettings.Rotation = (float)(sec * Math.PI * 2.0);
            }
            TickSplitters();
            if (sidebarAnimActive) TickSidebar();
            if (pageAnimActive) TickPageTransition();
            if (sidebarHintPulsing) TickSidebarHint();
        };
        RootWidget.AfterFrameInput += (_, _) =>
        {
            if (busy || App.Director.PeekState() != this) return;
            RefreshLanguage();
            if (loading) return;
            if (listSearchPending || profileSearchPending) FlushSearches(Stopwatch.GetTimestamp());
            if (focusedInlineField != null)
            {
                if (App.Keyboard.ViEscape.WasPressed) activeInlineCancel?.Invoke();
            }
            else if (activeSliderStep != null && !search.FocusController.IsFocused && !profileSearch.FocusController.IsFocused)
            {
                if (App.Keyboard.ViLeftArrow.WasPressed) activeSliderStep(-1);
                if (App.Keyboard.ViRightArrow.WasPressed) activeSliderStep(1);
            }
            if (App.Keyboard.ViControl.IsDown && App.Keyboard.ViF.WasPressed) search.FocusController.RequestFocus();
            if (App.Keyboard.ViF1.WasPressed) Run(Help);
        };
        if (loading)
        {
            SetPanesEnabled(false);
            status.SelfInputActive = resetButton.SelfInputActive = trustButton.SelfInputActive = discardButton.SelfInputActive = false;
            detailsToggle.SelfInputActive = aliasButton.SelfInputActive = folderButton.SelfInputActive = false;
            finishButton.Text = L10n.T("ui.dialog.close");
            ShowLoadStatus(L10n.T("ui.dialog.loading"), spinning: true);
        }
        else
        {
            EnsureDocksStyled();
            selected = InitialSelection();
            Refresh(true);
            MaybeShowSidebarHint();
        }
        WidgetRules.AddDialogTweens(this, window);
        AddFastBlur(window, Math.Max(2, WidgetRules.Instance.BlurPasses),
            isAnimating: () => RootWidget.Animator.HasActiveInfluencers, stableFullViewport: true);
        RootWidget.RenderingDeactivated += (_, _) => { pictures.Dispose(); toolbar.Dispose(); };
    }

    private void QueueListSearch()
    {
        listSearchTimestamp = Stopwatch.GetTimestamp();
        listSearchPending = true;
        markButton.SelfInputActive = unmarkButton.SelfInputActive = false;
        if (deck.All.Count < 50 || string.IsNullOrEmpty(search.Text)) Guard(() => DrawList(true));
    }

    private void QueueProfileSearch()
    {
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
        presets.SelfInputActive = profileHeader.SelfInputActive = enabled && sidebarOpen && sidebarProgress > 0.5f;
        list.SelfInputActive = details.SelfInputActive = listActionDock.SelfInputActive = statusDock.SelfInputActive =
            detailsTabDock.SelfInputActive = detailsDefaultsDock.SelfInputActive =
            detailsSplitter.SelfInputActive = sidebarSplitter.SelfInputActive =
            sidebarButton.SelfInputActive = saveButton.SelfInputActive = importButton.SelfInputActive = enabled;
    }

    private Mod? InitialSelection() => deck.All.FirstOrDefault(m => m.Id == Entry.Id && m.On) ?? deck.All.FirstOrDefault();

    private void EnsureDocksStyled()
    {
        if (docksStyled) return;
        docksStyled = true;
        StyleFrostedDock(listActionDock);
        toolbar.ApplyTactileButton(resetButton);
        toolbar.ApplyTactileButton(trustButton);
        StyleFrostedDock(statusDock);
        StyleFrostedStatusButton(status);
        StyleFrostedDock(detailsTabDock);
        StylePlainFrostedDock(detailsDefaultsDock);
        listActionDock.SelfActive = true;
        statusDock.SelfActive = true;
        LayoutListDocks(force: true);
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

    internal static DeckDialog TakeStandbyOrCreate(out bool fromStandby)
    {
        if (standbyShell is { } cached && ReferenceEquals(cached.Graphics, App.Graphics) && !App.Director.ContainsState(cached.Shell))
        {
            standbyShell = null;
            fromStandby = true;
            GameLanguage.Sync();
            cached.Shell.RefreshLanguage();
            cached.Shell.spinnerStartTick = Stopwatch.GetTimestamp();
            return cached.Shell;
        }
        standbyShell = null;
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
            if (standbyShell is { } existing && ReferenceEquals(existing.Graphics, App.Graphics)) return;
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
                if (standbyShell is { } existing && ReferenceEquals(existing.Graphics, App.Graphics)) return;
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
            selected = deck.All.Find(m => m.Folder.Equals(previous)) ?? InitialSelection();
            beforeRefresh?.Invoke(deck);
            EnsureDocksStyled();
            if (!progressive)
            {
                Refresh(true);
                loading = false;
                return;
            }

            // Hydrate presets + first screenful of mod rows right away, then yield 1 frame
            // before building details and any remaining offscreen rows so UI stays fluid.
            const int InitialBatch = 28;
            DrawProfiles();
            DrawList(resetScroll: true, maxNewRows: InitialBatch);
            UpdateStatus();
            await App.Director.UntilNewFrame(1).WaitAsync(token);
            if (token.IsCancellationRequested || !App.Director.ContainsState(this) || hydrateVersion != myHydrate) return;

            DrawDetails(true);
            loading = false;
            SetPanesEnabled(true);
            if (deck.All.Count > modRows.Count)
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
                if (modRows.Count >= expectedDeck.All.Count) return;
                await App.Director.UntilNewFrame(1).WaitAsync(token);
                if (token.IsCancellationRequested || !App.Director.ContainsState(this) ||
                    hydrateVersion != version || !ReferenceEquals(deck, expectedDeck)) return;
                if (busy || listSearchPending) continue;
                int before = modRows.Count;
                DrawList(resetScroll: false, maxNewRows: Batch);
                if (modRows.Count == before) return;
            }
        }
        catch (OperationCanceledException) { }
    }

    internal async Task LoadInitial(Stopwatch? clickTimer = null, bool fromStandby = false)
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
        if (!loading && App.Director.PeekState() == this)
        {
            await ShowFirstOpenHint();
            if (App.Director.ContainsState(this)) MaybeShowSidebarHint();
        }
    }

    protected override void Pushed()
    {
        base.Pushed();
        var screen = RootWidget.ScreenRect;
        var target = new Vector2(Math.Clamp(screen.Width - 28, 680, 1360), Math.Clamp(screen.Height - 32, 400, 850));
        if (Math.Abs(window.Width - target.X) > 0.5f || Math.Abs(window.Height - target.Y) > 0.5f)
            window.Size = target;
        window.ResizeController.MinSize = new Vector2(Math.Min(800, window.Width), Math.Min(480, window.Height));
        window.Location = screen.Center - window.Size / 2f;
    }

    protected override void Popped()
    {
        spinnerActive = false;
        loadSpinner = null;
        activeMenu?.FocusController.RelinquishFocus();
        ResetInlineFocus();
        ClearSliderFocus();
        lifetime.Cancel();
        lifetime.Dispose();
        base.Popped();
        ScheduleStandbyWarmupAfterClose();
    }

    internal async Task ShowFirstOpenHint()
    {
        try { await Welcome.ShowOnce(deck.Root, message => OneButtonDialog.Show(StringTools.EscapeForXml(message), StringTools.EscapeForXml(L10n.T("ui.dialog.gotIt")))); }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.dialog.firstOpenFailed", e.Message)); }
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

    private void LayoutHeader()
    {
        float profileWidth = Math.Clamp(MathF.Ceiling(EstimateTextWidth(profileTitle.Text, 18)) + 8, 42, 112);
        profileTitle.X = 6;
        profileTitle.Width = profileWidth;
        saveButton.Left = profileTitle.X + profileWidth + 6;

        float captionWidth = Math.Clamp(MathF.Ceiling(EstimateTextWidth(listCaption.Text, 18)) + 8, 48, 108);
        importButton.Rect = new Rect(44, -19, 38, 38);
        listCaption.X = 90;
        listCaption.Width = captionWidth;
        listTitle.Left = listCaption.X + captionWidth + 8;
    }

    private string SidebarHintFile => Path.Combine(Path.GetFullPath(deck.Root), "sidebar-hint-v1.seen");

    private void EnsureSidebarHintStyled()
    {
        if (sidebarHintStyled) return;
        sidebarHintStyled = true;
        toolbar.ApplySquircleCalloutSurface(sidebarHintDock.NineSlice);
        toolbar.ApplySquircleCalloutButton(sidebarHintBtn);
        AddFastBlur(sidebarHintDock, passes: 2);
    }

    private void MaybeShowSidebarHint()
    {
        if (loading || !sidebarOpen) return;
        string file = SidebarHintFile;
        if (SidebarHintSeen.Contains(file))
        {
            sidebarHintDock.SelfActive = false;
            sidebarHintPulsing = false;
            return;
        }
        if (File.Exists(file))
        {
            SidebarHintSeen.Add(file);
            sidebarHintDock.SelfActive = false;
            sidebarHintPulsing = false;
            return;
        }
        EnsureSidebarHintStyled();
        sidebarHintBtn.Text = "▲  " + L10n.T("ui.dialog.sidebarHint");
        sidebarHintDock.SelfActive = true;
        sidebarHintStartTick = Stopwatch.GetTimestamp();
        sidebarHintPulsing = Cosmoteer.Settings.UIAnimations;
        LayoutSidebarHint();
    }

    private void AcknowledgeSidebarHint()
    {
        if (!sidebarHintDock.SelfActive) return;
        sidebarHintDock.SelfActive = false;
        sidebarHintPulsing = false;
        sidebarHintDock.RenderSettings.LocationOffset = Vector2.Zero;
        string file = SidebarHintFile;
        if (SidebarHintSeen.Contains(file)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var _ = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            SidebarHintSeen.Add(file);
        }
        catch (Exception e) { Logger.Log("[ModDeck] " + e.Message); }
    }

    private void LayoutSidebarHint()
    {
        if (!sidebarHintDock.SelfActive) return;
        float curSplit = lastListSplit >= 0f ? lastListSplit : 0f;
        float w = Math.Clamp(MathF.Ceiling(EstimateTextWidth(sidebarHintBtn.Text, 14) * 1.08f) + 38f, 168f, 340f);
        sidebarHintDock.AnchorRect = new Rect(curSplit, 0, 0, 0);
        sidebarHintDock.Rect = new Rect(4, 6, w, 38);
    }

    private void TickSidebarHint()
    {
        if (!sidebarHintDock.SelfActive || !Cosmoteer.Settings.UIAnimations)
        {
            sidebarHintPulsing = false;
            sidebarHintDock.RenderSettings.LocationOffset = Vector2.Zero;
            return;
        }
        double sec = Stopwatch.GetElapsedTime(sidebarHintStartTick).TotalSeconds;
        if (sec >= SidebarHintPulseSeconds)
        {
            sidebarHintPulsing = false;
            sidebarHintDock.RenderSettings.LocationOffset = Vector2.Zero;
            return;
        }
        float damp = (float)(1.0 - sec / SidebarHintPulseSeconds);
        sidebarHintDock.RenderSettings.LocationOffset = new Vector2(0f, MathF.Sin((float)sec * 5.2f) * 2.5f * damp);
    }

    private void ToggleSidebar()
    {
        AcknowledgeSidebarHint();
        sidebarOpen = !sidebarOpen;
        Hint(sidebarButton, L10n.T(sidebarOpen ? "ui.dialog.sidebarCloseHint" : "ui.dialog.sidebarOpenHint"));
        sidebarAnimFrom = sidebarProgress;
        sidebarAnimTo = sidebarOpen ? 1f : 0f;
        sidebarAnimStartTick = Stopwatch.GetTimestamp();
        sidebarAnimActive = true;
        TickSidebar();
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
        float endSplit = endSplitOverride ?? detailsSplit;
        float sb = list.VerticalScrollBar.IsActive ? list.VerticalScrollBar.Width + 2f : 0f;
        float rightInset = 10f + sb;
        float winW = Math.Max(400f, window.ScreenRect.Width - 24f);
        if (!force && Math.Abs(rightInset - lastListRightInset) < 0.5f &&
            Math.Abs(curSplit - lastListSplit) < 0.0005f &&
            Math.Abs(endSplit - lastListEnd) < 0.0005f &&
            Math.Abs(winW - lastListWinW) < 0.5f) return;
        lastListRightInset = rightInset;
        lastListSplit = curSplit;
        lastListEnd = endSplit;
        lastListWinW = winW;

        const float leftInset = 10f;
        const float bottomGap = 10f;
        const float actionHeight = 46f;
        const float statusHeight = 34f;
        const float stackGap = 6f;

        float listSpan = Math.Max(0.12f, endSplit - curSplit);
        listActionDock.AnchorRect = new Rect(curSplit, 1f, listSpan, 0f);
        listActionDock.Rect = new Rect(leftInset, -(bottomGap + actionHeight), -(leftInset + rightInset), actionHeight);

        string statusText = status.Text;
        if (!ReferenceEquals(lastStatusTextMeasured, statusText))
        {
            lastStatusTextMeasured = statusText;
            cachedStatusDesiredW = MathF.Ceiling(EstimateTextWidth(statusText, 14) * 1.08f) + 52f;
        }
        float maxStatusW = Math.Max(140f, winW * listSpan - leftInset - rightInset);
        float statusW = Math.Clamp(cachedStatusDesiredW, Math.Min(170f, maxStatusW), maxStatusW);
        statusDock.AnchorRect = new Rect(curSplit, 1f, 0f, 0f);
        statusDock.Rect = new Rect(leftInset, -(bottomGap + actionHeight + stackGap + statusHeight), statusW, statusHeight);
    }

    internal void SetDetailsSplit(float split)
    {
        if (Math.Abs(split - detailsSplit) < 0.0002f) return;
        detailsSplit = split;
        resizeColumns();
    }

    internal void SetSidebarSplit(float split)
    {
        if (customSidebarSplit is { } prev && Math.Abs(split - prev) < 0.0002f) return;
        customSidebarSplit = split;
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
                    return;
                }
                lastDetailsSplitClickTick = now;
                draggingSplitter = 1;
                dragStartMouseX = lastDragMouseX = UIMouseLocation.X;
                dragStartSplit = detailsSplit;
            }
            else if (sidebarSplitter.IsActive && sidebarSplitter.IsInputActive && sidebarSplitter.IsMouseOver)
            {
                if (Stopwatch.GetElapsedTime(lastSidebarSplitClickTick, now).TotalMilliseconds < 350.0)
                {
                    lastSidebarSplitClickTick = 0;
                    customSidebarSplit = null;
                    resizeColumns();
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
    private static WidgetTextRenderer AttachTag(Button button, string text, int tone, float left, float right)
    {
        var tag = new WidgetTextRenderer(button);
        tag.CopySettingsFrom(button.StateNormalTextRenderer);
        tag.HAlignment = HAlignment.Right;
        tag.VAlignment = VAlignment.Center;
        tag.FontSize = 14;
        button.Components.Add(tag);
        UpdateTag(button, tag, text, tone, left, right);
        return tag;
    }

    private static void UpdateTag(Button button, WidgetTextRenderer tag, string text, int tone, float left, float right)
    {
        float rightPad = right + (text.Length == 0 ? 0f : MathF.Ceiling(EstimateTextWidth(text, 14)) + 12f);
        var pad = new Borders(left, 0, rightPad, 0);
        button.StateNormalTextRenderer.Padding = pad;
        button.StateHighlightedTextRenderer.Padding = pad;
        button.StatePressedTextRenderer.Padding = pad;
        button.StateDisabledTextRenderer.Padding = pad;
        tag.SelfActive = text.Length != 0;
        if (text.Length == 0) return;
        tag.Padding = new Borders(6, 0, right, 0);
        tag.Text = text;
        tag.Color = tone != 0 ? (tone > 0 ? WidgetRules.Instance.GoodTextColor : WidgetRules.Instance.BadTextColor)
            : button.StateNormalTextRenderer.Color;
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
            await ShowGuardErrorAsync(e.Message);
        }
        finally
        {
            busy = false;
            if (!loading && App.Director.ContainsState(this)) importButton.SelfInputActive = true;
        }
    }
}
