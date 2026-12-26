using System.Reflection;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Data;
using Cosmoteer.Gui;
using Cosmoteer.Localization;
using Cosmoteer.Mods;
using Halfling;
using Halfling.Application;
using Halfling.Audio.Null;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.Null;
using Halfling.Graphics.Text;
using Halfling.Gui;
using Halfling.Gui.Components.Graphics;
using Halfling.Gui.Components.Input;
using Halfling.Gui.Components.Rects;
using Halfling.Gui.Dialogs;
using Halfling.Input.Null;
using Halfling.ObjectText;
using Halfling.Serialization.ObjectText;
using Halfling.Timing;
using Halfling.Windows;
using Halfling.Windows.Null;
using ModDeck;

internal static partial class Test
{
    // Use the engine's native controls with no OS window, device, Steam or player settings.
    private static void CheckWidgets(Deck model, Mod sample, string data)
    {
        App.Setters.Window = new NullWindow(WindowMode.ResizableWindow, default, new IntVector2(1440, 900),
            new ScreenMode(1440, 900, 60), false, default, default, 0, 0, "ModDeck test");
        App.Setters.Clock = new RealTimeClock();
        App.Setters.Input = new NullInputManager();
        App.Setters.Audio = new NullAudioManager();
        App.Setters.Graphics = new NullGraphicsManager(App.Window);
        Font.Default = App.Graphics.Fonts.CreateGeneric();
        App.Setters.Director = new Director();
        // Only provide the UI resources used here, without booting the game or loading a world.
        var rules = (Rules)RuntimeHelpers.GetUninitializedObject(typeof(Rules));
        var assets = (Assets)RuntimeHelpers.GetUninitializedObject(typeof(Assets));
        assets.Rules = rules;
        GameApp.s_assets = assets;
        rules.Menus = new MenuRules();
        rules.Widgets = new WidgetRules { GlowFont = Font.Default, BadTextColor = Color.Red };
        rules.Menus.SettingsIcon = App.Graphics.Textures.Load(Path.Combine(data, "gui", "icon_settings.png"), useExisting: false, hotReload: false);
        rules.Menus.SteamIcon = App.Graphics.Textures.Load(Path.Combine(data, "gui", "icon_steam.png"), useExisting: false, hotReload: false);
        Strings.s_loadedStrings = [new OTFile(Path.Combine(data, "Strings", "zh-cn.rules"))];
        Strings.s_curLang = "zh-cn";
        GameLanguage.Sync();

        var dialog = new DeckDialog(model);
        _ = App.Director.PushState(dialog);
        Check(App.Director.PeekState() == dialog, "native ModDeck window constructed and pushed");
        var hint = dialog.ShowFirstOpenHint();
        var popup = App.Director.PeekState() as OneButtonDialog;
        Check(popup?.Button.Text == "知道了" && popup.MessageLabel.Text == FirstOpen.Message, "native first-open dialog on top of manager");
        popup!.Button.ClickController.InvokeClicked();
        hint.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(App.Director.PeekState() == dialog && File.Exists(Path.Combine(model.Root, "original-ui-hint.seen")), "native acknowledgment returns to manager and records dismissal");
        dialog.ShowFirstOpenHint().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(App.Director.PeekState() == dialog, "native repeat open skips modal");

        T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        var details = Field<ScrollBox>("details");
        var list = Field<ScrollBox>("list");
        var search = Field<TextSearchField>("search");
        Check(Field<Label>("profileTitle").Text == "样板" && Field<Label>("listTitle").Text == "加载 2 个模组", "native header only lists enabled mod count");
        // The null director never ticks its delayed push queue. Run activation without the game's audio/tween triggers.
        dialog.RootWidget.Triggers.Clear();
        typeof(DialogBase).GetMethod("PushedDelayed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
        dialog.Input();
        var settings = Field<Button>("moreButton");
        var profiles = Field<ScrollBox>("presets");
        var profileSearch = Field<TextSearchField>("profileSearch");
        var sort = Field<Button>("sortButton");
        var manage = Field<Button>("manageButton");
        var filter = Field<Button>("filterButton");
        var toggle = Field<ToggleButton>("detailsToggle");
        var import = Field<Button>("importButton");
        var importSprites = import.Components.OfType<WidgetSingleSprite>().ToArray();
        var inputState = typeof(WidgetInputStateController).GetProperty(nameof(WidgetInputStateController.InputState))!;
        var originalState = import.InputStateController.InputState;
        var importColors = new HashSet<Color>();
        foreach (var state in new[] { InputState.Normal, InputState.Highlighted, InputState.Pressed, InputState.Disabled })
        {
            inputState.SetValue(import.InputStateController, state);
            import.ComponentToggles.RefreshAll();
            var visible = importSprites.Where(sprite => sprite.SelfActive).ToArray();
            Check(visible.Length == 1, "import icon has one native sprite for " + state);
            importColors.Add(visible.Single().VertexColor);
        }
        inputState.SetValue(import.InputStateController, originalState);
        import.ComponentToggles.RefreshAll();
        Check(importColors.Count == 4 && import.ToolTips.Text == "导入本地模组" && import.Text == "",
            "embedded import icon has four distinct states and the requested tooltip");
        void CheckImportButton()
        {
            var sideRect = Field<Button>("sidebarButton").ScreenRect;
            var caption = dialog.RootWidget.GetChainedWidgets(true).OfType<Label>().Single(label => label.Text == "模组列表").ScreenRect;
            var rect = import.ScreenRect;
            Check(Math.Abs(rect.Width - 38) < 1 && Math.Abs(rect.Height - 38) < 1 &&
                sideRect.Right <= rect.Left && rect.Right <= caption.Left &&
                Field<Label>("listTitle").ScreenRect.Left >= caption.Right && Math.Abs(caption.Center.Y - rect.Center.Y) < 1 &&
                importSprites.All(sprite => Math.Abs(sprite.RectProvider.ScreenRect.Width - 22) < 1 && Math.Abs(sprite.RectProvider.ScreenRect.Height - 22) < 1),
                $"38px import button and 22px icon sit cleanly to the left of the mod list title at {dialog.OverrideUIScale ?? 1}x: {rect}");
        }
        CheckImportButton();
        Check(settings.Text == "" && settings.ScreenRect.Width > 0 && Math.Abs(settings.ScreenRect.Width - settings.ScreenRect.Height) < 1,
            $"stock gear in a square button '{settings.Text}' {settings.ScreenRect}, sort {sort.ScreenRect}, window {Field<WindowBox>("window").ScreenRect}");
        void CheckSources()
        {
            var buttons = list.Children.OfType<SimpleBox>().SelectMany(row => row.Children).OfType<Button>().Where(b => b is not ToggleButton).ToArray();
            Check(buttons.Length > 0 && buttons.All(button =>
            {
                var icon = button.Components.OfType<WidgetSingleSprite>().SingleOrDefault(sprite =>
                    sprite.RectProvider is InnerRectProvider bounds && bounds.InnerRectMode == InnerRectMode.Right);
                if (icon == null) return false;
                var rect = icon.RectProvider.ScreenRect;
                return rect.Width > 0 && rect.Left > button.ScreenRect.Center.X && rect.Right <= button.ScreenRect.Right &&
                    button.StateNormalTextRenderer.Padding.Right >= rect.Width + 8;
            }), $"source icons stay at the far right with reserved name space at {dialog.OverrideUIScale ?? 1}x");
        }
        CheckSources();
        void CheckMetadata()
        {
            bool expanded = toggle.IsSelected;
            toggle.IsSelected = true;
            dialog.Input();
            var rows = details.Children.OfType<SimpleBox>().Where(row => row.Children.OfType<TextEditField>().Any()).ToArray();
            Check(rows.Length >= 2 && rows.All(row =>
            {
                var value = row.Children.OfType<TextEditField>().Single();
                var title = row.Children.OfType<Label>().Single();
                float gap = value.ScreenRect.Left - title.ScreenRect.Right;
                return row.Height <= 25 && value.ScreenRect.Width >= 160 && gap >= 4 && gap <= 12 &&
                    value.ScreenRect.Right <= row.ScreenRect.Right && value.ScreenRect.Height >= 24;
            }), $"metadata stays compact with readable nonoverlapping fields at {dialog.OverrideUIScale ?? 1}x: " +
                string.Join("; ", rows.Select(row => $"row {row.Rect}, title {row.Children.OfType<Label>().Single().ScreenRect}, value {row.Children.OfType<TextEditField>().Single().ScreenRect}")));
            toggle.IsSelected = expanded;
        }
        CheckMetadata();
        string[] Cards() => profiles.Children.OfType<Button>().Select(p => p.Text).ToArray();
        Check(Cards().SequenceEqual(new[] { "Beta 联机\n2 个模组", "Alpha\n1 个模组" }), "newest preset first, compact count, no historical card");
        var initialCards = profiles.Children.ToArray();
        profileSearch.Text = "联机 bet";
        Check(Cards().Length == 1 && list.Children.Count == 2 && search.Text == "", "independent case-insensitive preset search");
        profileSearch.Text = "";
        Check(profiles.Children.SequenceEqual(initialCards), "filtered preset cards return without recreation");
        ContextMenu OpenMenu(Button owner, Corner source, Corner target)
        {
            owner.ClickController.InvokeClicked();
            dialog.Input();
            var menu = Field<ContextMenu>("activeMenu");
            var rect = menu.RectController;
            Check(rect.SourceRectProvider == owner && rect.SourceCorner == source && rect.TargetCorner == target,
                "menu attached to its own button " + owner.Text);
            var actual = menu.ScreenRect;
            var expected = owner.ScreenRect;
            float x = source == Corner.BottomRight ? actual.Right - expected.Right : actual.Left - expected.Left;
            float y = source == Corner.TopLeft ? expected.Top - actual.Bottom : actual.Top - expected.Bottom;
            Check(Math.Abs(x) < 1 && Math.Abs(y - 3) < 1, $"popup aligned to owner {owner.Text} (dx {x}, gap {y})");
            return menu;
        }
        var gearMenu = OpenMenu(settings, Corner.BottomRight, Corner.TopRight);
        settings.ClickController.InvokeClicked();
        Check(!gearMenu.FocusController.IsFocused && Field<ContextMenu?>("activeMenu") == null, "second click closes gear");
        var window = Field<WindowBox>("window");
        var originalBounds = window.ScreenRect;
        var sidebarBtn = Field<Button>("sidebarButton");
        var sidebarHint = Field<SimpleBox>("sidebarHintDock");
        var listDock = Field<SimpleBox>("listActionDock");
        var statusDock = Field<SimpleBox>("statusDock");
        var rightBottom = Field<SimpleBox>("rightBottom");
        var resetBtn = Field<Button>("resetButton");
        var trustBtn = Field<Button>("trustButton");

        // 1. Default open sidebar state: presets visible, downward-extended list, 50/50 floating action dock, first-time close callout
        Check(Field<bool>("sidebarOpen") && profiles.SelfActive && Field<Button>("sidebarSplitter").SelfActive &&
            sidebarHint.SelfActive && Field<Button>("sidebarHintBtn").Text.Contains("可以点击这里关掉"),
            "presets sidebar starts open with first-open callout pointing at the sidebar toggle button");
        Check(window.Children.IndexOf(listDock) > window.Children.IndexOf(list) &&
            window.Children.IndexOf(statusDock) > window.Children.IndexOf(listDock) &&
            listDock.Components.OfType<WidgetDelegatedRenderer>().Any() &&
            statusDock.Components.OfType<WidgetDelegatedRenderer>().Any() &&
            Math.Abs(list.ScreenRect.Bottom - rightBottom.ScreenRect.Bottom) < 6,
            "mod list extends to the bottom with floating Gaussian-blurred Revert/Trust and status docks");
        float openListLeft = list.ScreenRect.Left, openListWidth = list.ScreenRect.Width;
        float openDockLeft = listDock.ScreenRect.Left, openDockWidth = listDock.ScreenRect.Width;
        Check(Math.Abs(resetBtn.ScreenRect.Width - trustBtn.ScreenRect.Width) < 1 &&
            trustBtn.ScreenRect.Left - resetBtn.ScreenRect.Right >= 7.5f &&
            resetBtn.StateDisabledNineSlice.Flags == NineSliceFlags.All &&
            resetBtn.StateDisabledNineSlice.CenterSprite.Texture != null &&
            listDock.NineSlice.CenterSprite.Texture != null &&
            Math.Abs(listDock.NineSlice.Borders.Left - 14f) < 0.5f,
            "floating C2-squircle Revert and Trust buttons split strictly 50/50 with clear tactile separation and visible disabled button frame");

        // 2. Collapse presets sidebar: dismisses & persists hint, widens list and floating docks left while keeping 50/50 split
        bool prevAnim = Settings.UIAnimations;
        Settings.UIAnimations = false;
        sidebarBtn.ClickController.InvokeClicked();
        dialog.Input();
        Check(!Field<bool>("sidebarOpen") && !profiles.SelfActive && !sidebarHint.SelfActive &&
            File.Exists(Path.Combine(model.Root, "sidebar-hint-v1.seen")),
            "clicking sidebar toggle closes presets drawer, dismisses callout, and writes one-time marker");
        Check(list.ScreenRect.Left < openListLeft - 100 && list.ScreenRect.Width > openListWidth + 100 &&
            listDock.ScreenRect.Left < openDockLeft - 100 && listDock.ScreenRect.Width > openDockWidth + 100 &&
            Math.Abs(resetBtn.ScreenRect.Width - trustBtn.ScreenRect.Width) < 1,
            "closing sidebar expands mod list and floating dock left while preserving strict 50/50 Revert/Trust halves");
        Check(filter.ScreenRect.Width <= 145f && filter.ScreenRect.Width >= 131f,
            $"filter button stays capped at compact max width when sidebar is closed ({filter.ScreenRect.Width})");
        var firstModRow = (SimpleBox)list.Children.First();
        var firstRowCheck = firstModRow.Children.OfType<ToggleButton>().Single();
        var firstRowBtn = firstModRow.Children.OfType<Button>().Single(b => b is not ToggleButton);
        Check(firstRowBtn.ScreenRect.Left - firstRowCheck.ScreenRect.Right is >= 2f and <= 10f,
            $"mod row checkbox stays flush next to mod button even on wide list pane (gap {firstRowBtn.ScreenRect.Left - firstRowCheck.ScreenRect.Right})");

        // Draggable internal splitter between mod list and details resizes panes and floating docks in lockstep
        float closedListWidth = list.ScreenRect.Width;
        var detailsSplitter = Field<Button>("detailsSplitter");
        Check(detailsSplitter.SelfActive &&
            detailsSplitter.Components.OfType<WidgetInputStateCursors>().Single().HighlightedCursor == App.Window.Cursors.GetOSCursor(OSCursor.SizeWE),
            "internal border splitter exposes native horizontal resize cursor");
        dialog.SetDetailsSplit(0.48f);
        dialog.Input();
        Check(list.ScreenRect.Width < closedListWidth - 80 &&
            details.ScreenRect.Left <= list.ScreenRect.Right + 10 &&
            Math.Abs(resetBtn.ScreenRect.Width - trustBtn.ScreenRect.Width) < 1,
            "dragging internal border left narrows list and widens details while keeping floating buttons 50/50");
        dialog.SetDetailsSplit(0.99f);
        dialog.Input();
        Check(details.ScreenRect.Width >= 250f,
            "dragging internal border clamps safely to preserve minimum details width");
        dialog.SetDetailsSplit(0.61f);
        dialog.Input();

        // Re-open sidebar for the remaining preset checks & verify 50/50 split persists
        sidebarBtn.ClickController.InvokeClicked();
        dialog.Input();
        Settings.UIAnimations = prevAnim;
        Check(Field<bool>("sidebarOpen") && profiles.SelfActive &&
            Math.Abs(resetBtn.ScreenRect.Width - trustBtn.ScreenRect.Width) < 1,
            "re-opening sidebar squeezes mod list and floating dock right while preserving strict 50/50 Revert/Trust halves");

        // Second dialog on the same root never repeats the one-time sidebar hint
        var secondDialog = new DeckDialog(model);
        Check(!((SimpleBox)typeof(DeckDialog).GetField("sidebarHintDock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(secondDialog)!).SelfActive,
            "subsequent opens do not repeat the one-time sidebar callout");

        var save = dialog.RootWidget.GetChainedWidgets(true).OfType<Button>().Single(b => b.Text == "将当前配置保存为样板");
        foreach (float scale in new[] { 1.25f, 1.5f, 1.75f })
        {
            dialog.OverrideUIScale = scale;
            Rect screen = dialog.RootWidget.ScreenRect;
            window.Size = new Vector2(Math.Max(800, screen.Width - 64), Math.Max(480, screen.Height - 56));
            window.Location = screen.Center - window.Size / 2;
            dialog.Input();
            CheckSources();
            CheckImportButton();
            CheckMetadata();
            var title = Field<Label>("profileTitle").ScreenRect;
            Check(save.ScreenRect.Left >= title.Right && save.ScreenRect.Right <= list.ScreenRect.Left + 2 &&
                  Math.Abs(save.ScreenRect.Center.Y - title.Center.Y) < 1 && profileSearch.ScreenRect.Right < sort.ScreenRect.Left,
                  $"header and preset tools do not overlap at {scale}x");
            Check(filter.ScreenRect.Width >= 131 && search.ScreenRect.Width >= 86 && search.ScreenRect.Right < filter.ScreenRect.Left,
                $"room for long filter names at {scale}x, search {search.ScreenRect}, filter {filter.ScreenRect}");
            Check(toggle.ScreenRect.Width > 100 && toggle.ScreenRect.Right <= Field<Button>("aliasButton").ScreenRect.Left &&
                Field<Button>("aliasButton").ScreenRect.Right <= Field<Button>("folderButton").ScreenRect.Left, $"details toggle fits next to actions at {scale}x");
            foreach (var owner in new[] { settings, sort, filter, manage })
            {
                owner.ClickController.InvokeClicked();
                dialog.Input();
                var drop = Field<ContextMenu>("activeMenu");
                var bounds = drop.ScreenRect;
                Check(bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= screen.Left && bounds.Top >= screen.Top &&
                    bounds.Right <= screen.Right && bounds.Bottom <= screen.Bottom &&
                    (bounds.Bottom <= owner.ScreenRect.Top || bounds.Top >= owner.ScreenRect.Bottom),
                    $"popup within {screen} at {scale}x, owner {owner.ScreenRect}, menu {bounds}");
                drop.FocusController.RelinquishFocus();
            }
        }
        dialog.OverrideUIScale = null;
        window.ScreenRect = originalBounds;
        dialog.Input();
        var sortMenu = OpenMenu(sort, Corner.BottomRight, Corner.TopRight);
        Check(sortMenu.Children.Count == 5, "five preset sort modes");
        sortMenu.Children.OfType<MenuItem>().Single(i => i.Text == "模组数量从少到多").ClickController.InvokeClicked();
        Check(Cards().First() == "Alpha\n1 个模组", "sort by displayed mod count");
        var manageMenu = OpenMenu(manage, Corner.TopLeft, Corner.BottomLeft);
        Check(manageMenu.Children.OfType<MenuItem>().First().Text == "恢复上次配置", "history is under manage presets");
        var filterMenu = OpenMenu(filter, Corner.BottomRight, Corner.TopRight);
        Check(!manageMenu.FocusController.IsFocused && filterMenu.Children.Count > 1, "filter replaces previous popup");
        filterMenu.FocusController.RelinquishFocus();
        search.Text = sample.Id + " 工坊 3141592653";
        Check(list.Children.Count == 1 && Field<Label>("listTitle").Text == "加载 2 个模组", "native search leaves load count unchanged");
        var row = (SimpleBox)list.Children.Single();
        var titleButton = row.Children.OfType<Button>().Single(b => b is not ToggleButton);
        titleButton.ClickController.InvokeClicked();
        dialog.Input();
        TextEditField[] Fields() => details.Children.OfType<SimpleBox>().SelectMany(b => b.Children).OfType<TextEditField>().ToArray();
        var basic = new[] { sample.Info.Version, sample.Info.Author, sample.SourceLabel };
        var tabDock = Field<SimpleBox>("detailsTabDock");
        var defDock = Field<SimpleBox>("detailsDefaultsDock");
        Button[] DetailButtons() => tabDock.Children.OfType<Button>().Concat(defDock.Children.OfType<Button>()).ToArray();
        var defBtn = defDock.Children.OfType<Button>().Single();
        Check(defBtn.StateNormalNineSlice.Flags == NineSliceFlags.None && Math.Abs(defDock.NineSlice.Borders.Left - 14f) > 1f,
            "restore defaults stays a clean single-layer frosted rectangular button without outer squircle nesting");
        Check(!toggle.IsSelected && Fields().Select(f => f.Text).SequenceEqual(basic) && DetailButtons().Any(b => b.Text.Contains("模组简介")),
            "version, author and source remain visible with technical details collapsed");
        Check(titleButton.Text == sample.Name && titleButton.ToolTips.Text!.Contains(sample.Name) &&
            titleButton.ToolTips.Text.Contains(sample.SourceLabel) &&
            !Field<Button>("folderButton").ToolTips.Text!.Contains(sample.Folder.ToString()), "row tooltip includes its source without technical metadata or paths");
        toggle.IsSelected = true;
        dialog.Input();
        var author = Fields().Single(f => f.Text == sample.Info.Author);
        author.FocusController.RequestFocus();
        author.InternalTextField.Components.OfType<WidgetClickController>().Single().InvokeDoubleClicked();
        Check(author.TextSelection.GetSelectedText() == sample.Info.Author && !author.TextEditController.IsActive, "double-click selects the whole author field without editing");
        var currentRow = list.Children.Single();
        toggle.IsSelected = true;
        dialog.Input();
        var values = Fields().Select(f => f.Text).ToArray();
        Check(values.Take(3).SequenceEqual(basic) && basic.All(v => values.Count(value => value == v) == 1) &&
            new[] { sample.Id, sample.Info.SteamID, sample.Folder.ToString() }.All(v => values.Contains(v)), "expanded details add both IDs and path without duplicating basic fields");
        Check(Fields().All(f => !f.TextEditController.SelfActive && f.ClipboardController.AllowCopy && !f.ClipboardController.AllowPaste && f.ClipboardController.CopyHotkey != null), "details keep native selection and copy while disabling editing and paste");
        Check(Fields().All(f => f.NineSlice.Flags == NineSliceFlags.None &&
            new[] { f.InternalTextField.StateNormalNineSlice, f.InternalTextField.StateHighlightedNineSlice,
                f.InternalTextField.StatePressedNineSlice, f.InternalTextField.StateDisabledNineSlice }.All(s => s.Flags == NineSliceFlags.None)),
            "read-only values have no input-box background in normal, hover, pressed or disabled states");
        Check(Fields().All(f => new[] { f.StateEnabledTextRenderer, f.StateDisabledTextRenderer }
            .All(r => r.Color == Field<Label>("profileTitle").TextRenderer.Color && r.BackgroundColor == Color.Zero)),
            "read-only values use the standard label color with a transparent text background");
        foreach (var value in Fields()) value.FocusController.RequestFocus();
        Check(Fields().All(f => !f.AutoEnableIME && !f.TextEditController.IsActive && !f.InternalTextField.TextCaretRenderer.SelfActive),
            "focusing read-only values cannot reactivate editing, IME or the edit caret");
        toggle.IsSelected = false;
        Check(Fields().Select(f => f.Text).SequenceEqual(basic) && DetailButtons().Any(b => b.Text.Contains("模组简介")) && !model.Dirty && currentRow == list.Children.Single(), "collapse keeps version, author and source while preserving the intro, draft and list row");
        var rows = Field<Dictionary<string, SimpleBox>>("optionRows");
        Check(rows["enabled"].Children.OfType<Button>().Single() is ToggleButton, "boolean option has one native toggle switch");
        IEnumerable<Widget> DetailsTree() => details.Children.SelectMany(c => c.GetChainedWidgets(true).Prepend(c));
        var levelSegs = DetailsTree().OfType<Button>().Where(b => b.Text is "低" or "中" or "高" or "最高").ToArray();
        Check(levelSegs.Length == 4, "4-choice option renders segmented control buttons");
        ScrollBar[] Sliders() => DetailsTree().OfType<ScrollBar>().Where(s => s.GetType().Name == "OptionSlider").ToArray();
        var sliders = Sliders();
        Check(sliders.Length == 1 && sliders[0].Value == 2, "numeric option renders glowing energy slider starting on the right tick");
        levelSegs.Single(b => b.Text == "最高").ClickController.InvokeClicked();
        sliders[0].Value = 0;
        Check(sample.Values["level"] == "最高" && sample.Values["ratio"] == "-0.75" && model.Edited == 2, "segmented control and energy slider update the draft in-place");
        Check(Sliders().SequenceEqual(sliders) && Field<Button>("status").Text.Contains("配置 2 项"), "slider capture retained while updating status");
        OpenMenu(Field<Button>("status"), Corner.TopLeft, Corner.BottomLeft).FocusController.RelinquishFocus();
        var anchorBtn = rows["title"].Children.OfType<Button>().Single();
        var paged = typeof(DeckDialog).GetMethod("PagedMenu", BindingFlags.NonPublic | BindingFlags.Instance)!;
        paged.Invoke(dialog, [anchorBtn, 48, 0, (Func<int,string>)(i => $"选项 {i}"), (Action<int>)(_ => { }), false]);
        dialog.Input();
        var page = Field<ContextMenu>("activeMenu");
        page.Children.OfType<MenuItem>().Single(i => i.Text.Contains("下一页")).ClickController.InvokeClicked();
        dialog.Input();
        var next = Field<ContextMenu>("activeMenu");
        Check(next != page && next.RectController.SourceRectProvider == anchorBtn && next.RectController.SourceCorner == page.RectController.SourceCorner, "next page anchors to original option");
        next.Children.OfType<MenuItem>().First(i => i.Text.Contains("上一页")).ClickController.InvokeClicked();
        dialog.Input();
        var back = Field<ContextMenu>("activeMenu");
        Check(back.RectController.SourceRectProvider == anchorBtn && back.Children.OfType<MenuItem>().First().Text == "选项 0", "previous page returns to original option");
        back.FocusController.RelinquishFocus();
        var configTab = DetailButtons().Single(b => b.Text.Contains("模组配置"));
        var introTab = DetailButtons().Single(b => b.Text.Contains("模组简介"));
        var defaultsBtn = DetailButtons().Single(b => b.Text == L10n.T("ui.settings.restoreDefaults"));
        Check(window.Children.IndexOf(tabDock) > window.Children.IndexOf(details) &&
            window.Children.IndexOf(defDock) > window.Children.IndexOf(tabDock) &&
            tabDock.Components.OfType<WidgetDelegatedRenderer>().Any() &&
            defDock.Components.OfType<WidgetDelegatedRenderer>().Any(),
            "floating tab bar and defaults pill render above details with Cosmoteer GPU Gaussian blur");
        Check(Math.Abs(configTab.ScreenRect.Y - introTab.ScreenRect.Y) < 1 &&
            Math.Abs(configTab.ScreenRect.Height - introTab.ScreenRect.Height) < 1 &&
            Math.Abs(introTab.ScreenRect.Width - configTab.ScreenRect.Width) < 1 &&
            introTab.ScreenRect.Right <= configTab.ScreenRect.Left &&
            tabDock.ScreenRect.Top >= details.ScreenRect.Bottom - 70 &&
            defDock.SelfActive && defDock.ScreenRect.Bottom <= tabDock.ScreenRect.Top &&
            Math.Abs(defDock.ScreenRect.Right - tabDock.ScreenRect.Right) < 1 &&
            defaultsBtn.SelfInputActive,
            "floating frosted tab dock splits Intro/Config strictly 50/50 with defaults pill cleanly floating above its right side");
        Check(Field<Button>("discardButton").ScreenRect.Right <= Field<Button>("finishButton").ScreenRect.Left + 1 &&
            Math.Abs(Field<Button>("discardButton").ScreenRect.Width - Field<Button>("finishButton").ScreenRect.Width) < 1 &&
            Math.Abs(Field<Button>("discardButton").ScreenRect.Left - details.ScreenRect.Left) < 6,
            "right-bottom Discard and Close buttons split cleanly 50/50 beneath details");
        var tabIndicatorBefore = Field<StaticWidget>("activeTabIndicator");
        introTab.ClickController.InvokeClicked();
        Check(!sample.ConfigExpanded && sample.IntroExpanded && !defDock.SelfActive && Sliders().Length == 0 && model.Edited == 2 &&
            Field<StaticWidget>("activeTabIndicator") == tabIndicatorBefore &&
            Field<bool>("pageAnimActive") &&
            Field<LayoutBox>("activePageHost").RenderSettings.LocationOffset.X < 0 &&
            Field<LayoutBox>("activePageHost").RenderSettings.ScaleFactor == Vector2.One &&
            tabIndicatorBefore.RenderSettings.LocationOffset.X > 0,
            "switching to intro tab updates in-place without rebuilding tab dock, glides indicator & page horizontally with zero scale warp, and preserves edits");
        configTab.ClickController.InvokeClicked();
        Check(sample.ConfigExpanded && !sample.IntroExpanded && defDock.SelfActive && Sliders().SequenceEqual(sliders),
            "switching back to config tab reuses cached option widgets without recreating sliders");
        introTab.ClickController.InvokeClicked();
        Field<Button>("resetButton").ClickController.InvokeClicked();
        Check(!model.Dirty && !sample.ConfigExpanded && sample.IntroExpanded, "reset button clears draft and retains active tab");
        var confirm = typeof(DeckDialog).GetMethod("ConfirmAutoTrust", BindingFlags.NonPublic | BindingFlags.Static)!;
        var decision = (Task<bool>)confirm.Invoke(null, null)!;
        var warning = (TwoButtonDialog)App.Director.PeekState()!;
        var yes = warning.Option1Button;
        Check(new[] { yes.StateNormalTextRenderer, yes.StateHighlightedTextRenderer, yes.StatePressedTextRenderer, yes.StateDisabledTextRenderer }
            .All(t => t.Color == Color.Red) && yes.Hotkey == null && yes.StateNormalNineSlice.Flags == warning.Option2Button.StateNormalNineSlice.Flags,
            "red confirmation text in all states, matching background and no hotkey");
        warning.Option2Button.ClickController.InvokeClicked();
        Check(!decision.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(), "cancel on warning leaves trust off");
        Field<Button>("moreButton").ClickController.InvokeClicked();
        var dropTargets = (IEnumerable<object>)typeof(GuiRoot<SimpleBox>).GetField("_dropTargets", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        var menu = dropTargets.OfType<ContextMenu>().Single();
        var stock = menu.Children.OfType<MenuItem>().First();
        Check(stock.Text == FirstOpen.ReturnItem, "first settings item matches the first-open hint");
        stock.ClickController.InvokeClicked();
        if (App.Director.PeekState() is OneButtonDialog failure) throw new Exception(failure.MessageLabel.Text);
        Check(App.Director.PeekState() is ModsDialog, "stock menu item pushes the original game dialog");
    }

    private static void CheckWorkshopMenus(Mod local, Mod remote, string root)
    {
        var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(Path.Combine(local.Folder.ToString(), "mod.rules")));
        var builtin = new Mod(new ModInfo(local.Folder, ModInstallSource.BuiltIn, null, reader, false), root, false, true);
        int index = 0;
        foreach (var (mod, label) in new (Mod? Mod, string Label)[]
        {
            (local, "上传创意工坊"), (remote, "打开创意工坊"), (builtin, "创意工坊"), (null, "创意工坊")
        })
        {
            var model = new Deck(Path.Combine(root, (++index).ToString()), mod == null ? [] : [new Mod(mod, false)], []);
            var dialog = new DeckDialog(model);
            _ = App.Director.PushState(dialog);
            T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            Field<Button>("moreButton").ClickController.InvokeClicked();
            var item = Field<ContextMenu>("activeMenu").Children.OfType<MenuItem>().Single(i => i.Text.Contains("创意工坊"));
            Check(item.Text == label && item.IconSprite.SelfActive && item.IconSprite.Texture == DeckImages.Steam!.Texture,
                $"{mod?.Source ?? "no selection"} workshop menu uses '{label}' and the Steam icon");
            Check(mod == null || item.ToolTips.Text!.Contains(mod.DisplayName), "workshop action identifies the selected mod");
            App.Director.PopState(dialog);
        }
        Check(DeckDialog.WorkshopId(remote.Info.SteamID) == 3141592653UL && DeckDialog.WorkshopId(ulong.MaxValue.ToString()) == ulong.MaxValue,
            "workshop page IDs support the native unsigned 64-bit range");
        foreach (string? invalid in new[] { null, "", "0", "-1", "3141592653/other", "18446744073709551616" })
            Expect<InvalidDataException>(() => DeckDialog.WorkshopId(invalid), "invalid workshop ID rejected: " + (invalid ?? "null"));

        var (pageWeb, pageSteam) = DeckDialog.WorkshopPageUrls(3141592653UL);
        Check(pageWeb == "https://steamcommunity.com/sharedfiles/filedetails/?id=3141592653" &&
            pageSteam == "steam://url/CommunityFilePage/3141592653",
            "workshop mod page separates HTTPS overlay URL from steam:// client URI");
        var (browseWeb, browseSteam) = DeckDialog.WorkshopBrowseUrls(799600u);
        Check(browseWeb == "https://steamcommunity.com/workshop/browse?appid=799600&requiredtags%5B%5D=Mods" &&
            browseSteam == "steam://url/SteamWorkshopPage/799600",
            "workshop browse page uses HTTPS for overlay and steam:// for desktop client");

        string? openedOverlay = null;
        var openedShell = new List<string>();
        DeckDialog.OpenWorkshopLink(pageWeb, pageSteam, overlayEnabled: true,
            url => openedOverlay = url, url => openedShell.Add(url));
        Check(openedOverlay == pageWeb && openedShell.Count == 0,
            "when Steam overlay is enabled, Workshop mod opens HTTPS URL directly in overlay instead of steam://");

        openedOverlay = null;
        DeckDialog.OpenWorkshopLink(pageWeb, pageSteam, overlayEnabled: false,
            url => openedOverlay = url, url => openedShell.Add(url));
        Check(openedOverlay == null && openedShell.SequenceEqual([pageSteam]),
            "when Steam overlay is disabled, Workshop mod opens steam:// client URI via OS shell");

        openedShell.Clear();
        DeckDialog.OpenWorkshopLink(pageWeb, pageSteam, overlayEnabled: false,
            url => openedOverlay = url, url =>
            {
                openedShell.Add(url);
                if (url.StartsWith("steam://", StringComparison.Ordinal)) throw new InvalidOperationException("no steam protocol handler");
            });
        Check(openedShell.SequenceEqual([pageSteam, pageWeb]),
            "if steam:// protocol fails when overlay is disabled, falls back to HTTPS URL in browser");
    }

    private static void CheckLibraryDetails(Mod scanned, string root, Trust trust)
    {
        var mod = new Mod(scanned, false);
        var model = new Deck(root, [mod], []);
        var dialog = new DeckDialog(model);
        _ = App.Director.PushState(dialog);
        T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        var details = Field<ScrollBox>("details");
        var toggle = Field<ToggleButton>("detailsToggle");
        TextEditField[] Values() => details.Children.OfType<SimpleBox>().SelectMany(row => row.Children).OfType<TextEditField>().ToArray();
        Button[] Buttons() => details.Children.OfType<SimpleBox>().SelectMany(row => row.Children).OfType<Button>()
            .Concat(details.Children.OfType<Button>()).ToArray();
        string file = mod.Libraries.Single().Name;
        Check(!toggle.IsSelected && Values().Count(field => field.Text == file) == 1 &&
            !Buttons().Any(button => button.Text.Contains("展开")),
            "library files are visible immediately with no expand-to-trust button");
        var enableCheck = Field<ToggleButton>("detailsEnableToggle");
        Check(enableCheck != null && !enableCheck.IsSelected && enableCheck.SelfInputActive,
            "details header uses native stock checkbox for mod enable/disable");
        enableCheck!.IsSelected = true;
        Check(mod.On && !toggle.IsSelected && Buttons().Any(button => button.Text == "信任此项") && model.Approved.Count == 0,
            "enabling a mod exposes per-library consent without expanding technical metadata");
        trust.Stage(model, [(mod, mod.Libraries.Single())]);
        toggle.IsSelected = true;
        Check(Values().Count(field => field.Text == file) == 1, "expanded technical metadata does not duplicate library rows");
        toggle.IsSelected = false;
        Check(Values().Count(field => field.Text == file) == 1 && Buttons().Any(button => button.Text == "待应用 · 撤回"),
            "staged consent and its withdrawal stay visible with technical metadata collapsed");
        Buttons().Single(button => button.Text == "待应用 · 撤回").ClickController.InvokeClicked();
        Check(model.Approved.Count == 0 && Buttons().Any(button => button.Text == "信任此项") && !Directory.Exists(root),
            "withdrawing visible consent edits only the draft and writes no player data");
        App.Director.PopState(dialog);
    }

    private static void CheckImportRefresh(Deck source)
    {
        var model = source.Copy(source.Initial);
        var selected = model.All[0];
        model.Toggle(selected, true);
        var dialog = new DeckDialog(model);
        _ = App.Director.PushState(dialog);
        T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        var search = Field<TextSearchField>("search");
        var list = Field<ScrollBox>("list");
        search.Text = selected.Id;
        dialog.FlushSearches(System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency);
        var row = list.Children.Single();
        Field<ToggleButton>("detailsToggle").IsSelected = true;
        int scans = 0;
        Task<Deck> Scan(CancellationToken _) { scans++; return Task.FromResult(model.Copy(model.Initial)); }
        dialog.ImportCatalog(() => Task.FromResult(false), Scan).GetAwaiter().GetResult();
        Check(scans == 0 && Field<Deck>("deck") == model && model.Dirty && list.Children.Single() == row && Field<Button>("importButton").SelfInputActive,
            "canceling file selection or overwrite leaves the draft and widgets untouched without rescanning");
        var waiting = new TaskCompletionSource<bool>();
        var import = dialog.ImportCatalog(() => waiting.Task, Scan);
        Check(!list.SelfInputActive && !Field<Button>("saveButton").SelfInputActive && !Field<Button>("importButton").SelfInputActive,
            "file import disables editing, saving and the import button until the operation finishes");
        waiting.SetException(new IOException("invalid archive"));
        Expect<IOException>(() => import.GetAwaiter().GetResult(), "import failure is reported");
        Check(scans == 0 && Field<Deck>("deck") == model && model.Dirty && list.Children.Single() == row && list.SelfInputActive,
            "a failed import restores input and preserves the original draft and row");
        Expect<IOException>(() => dialog.ImportCatalog(() => Task.FromResult(true), _ => Task.FromException<Deck>(new IOException("scan failed")))
            .GetAwaiter().GetResult(), "post-import scan failure is reported separately from installation");
        Check(Field<Deck>("deck") == model && model.Dirty && list.Children.Single() == row && list.SelfInputActive,
            "a failed post-import scan retains the current draft rather than resetting the window");
        dialog.ImportCatalog(() => Task.FromResult(true), Scan).GetAwaiter().GetResult();
        var refreshed = Field<Deck>("deck");
        Check(scans == 1 && refreshed != model && refreshed.All.Single(m => m.Folder.Equals(selected.Folder)).On && refreshed.Dirty &&
            !refreshed.Initial.Contains(selected.Folder) && Field<Mod>("selected").Folder.Equals(selected.Folder) && search.Text == selected.Id &&
            Field<ToggleButton>("detailsToggle").IsSelected && list.Children.Count == 1 && Field<Button>("importButton").SelfInputActive,
            "successful import refresh preserves the selection, search, details toggle and enable draft against the fresh baseline");
        var closing = new TaskCompletionSource<bool>();
        var afterClose = dialog.ImportCatalog(() => closing.Task, Scan);
        App.Director.PopState(dialog);
        closing.SetResult(true);
        afterClose.GetAwaiter().GetResult();
        Check(scans == 1 && !Directory.Exists(model.Root), "closing during import never rescans a closed window or applies its draft");
    }

    private static void CheckLargeList(Deck model)
    {
        var dialog = new DeckDialog(model);
        _ = App.Director.PushState(dialog);
        T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        var list = Field<ScrollBox>("list");
        var presets = Field<ScrollBox>("presets");
        var search = Field<TextSearchField>("search");
        var presetSearch = Field<TextSearchField>("profileSearch");
        var mark = Field<Button>("markButton");
        void Flush() => dialog.FlushSearches(System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency);
        var before = list.Children.ToArray();
        var cards = presets.Children.ToArray();
        ((SimpleBox)before[5]).Children.OfType<Button>().Single(b => b is not ToggleButton).ClickController.InvokeClicked();
        Check(before.Length == 100 && list.Children.SequenceEqual(before) && Field<Mod>("selected") == model.All[5],
            "selection mutates rows in-place keeping all 100 of 100 original mod rows");
        var after = list.Children.ToArray();
        search.Text = "item0";
        search.Text = "item09";
        presetSearch.Text = "preset08";
        mark.ClickController.InvokeClicked();
        Check(!mark.SelfInputActive && !model.Dirty && list.Children.SequenceEqual(after) && presets.Children.SequenceEqual(cards), "pending searches delay work and guard against stale bulk selection");
        Flush();
        Check(mark.SelfInputActive && list.Children.SequenceEqual(after.Skip(90)) && presets.Children.SequenceEqual(cards.Skip(80).Take(10)), "both debounced searches use the last text and reuse matching rows");
        search.Text = "item091";
        search.Text = "";
        presetSearch.Text = "";
        Check(list.Children.SequenceEqual(after) && presets.Children.SequenceEqual(cards), "clear immediately restores cached rows");
        Flush();
        Check(!Field<bool>("listSearchPending") && !Field<bool>("profileSearchPending") && list.Children.Count == 100, "late frame does not reapply stale queries");
        search.Text = "item091";
        Flush();
        mark.ClickController.InvokeClicked();
        Check(model.All.Single(m => m.On).Id == "row.item091" && list.Children.Count == 1, "bulk selection changes only the displayed result");
        var visibleRow = (SimpleBox)list.Children.Single();
        visibleRow.Children.OfType<Button>().Single(b => b is not ToggleButton).ClickController.InvokeClicked();
        var selected = Field<Mod>("selected");
        var selectedRow = list.Children.Single();
        var title = Field<Label>("listTitle").Text;
        var read = new TaskCompletionSource<Deck>();
        var refresh = dialog.LoadCatalog(_ => read.Task);
        Check(!list.SelfInputActive && !Field<Button>("saveButton").SelfInputActive && list.Children.Single() == selectedRow,
            "refresh retains the visible result and disables editing during the read");
        read.SetException(new IOException("test catalog unavailable"));
        Expect<IOException>(() => refresh.GetAwaiter().GetResult(), "a failed refresh reports the read error");
        Check(list.SelfInputActive && Field<Button>("saveButton").SelfInputActive && Field<Label>("listTitle").Text == title &&
            Field<Deck>("deck") == model && selected.On && model.Dirty && Field<Mod>("selected") == selected && list.Children.Single() == selectedRow,
            "a failed refresh preserves the draft, selection, original row and title");
        var replacement = new Mod(selected.Info, model.Root, false, true);
        var refreshed = new Deck(model.Root, [new Mod(model.All[0].Info, model.Root, false, true), replacement], []);
        dialog.LoadCatalog(_ => Task.FromResult(refreshed)).GetAwaiter().GetResult();
        Check(Field<Deck>("deck") == refreshed && Field<Mod>("selected") == replacement && search.Text == "item091" &&
            list.Children.Single() != selectedRow && !refreshed.Dirty && list.SelfInputActive,
            "successful refresh restores the selected folder and search on the new model");
        App.Director.PopState(dialog);

        dialog = new DeckDialog(new Deck(model.Root), loading: true);
        _ = App.Director.PushState(dialog);
        Check(!Field<bool>("docksStyled") && !Field<SimpleBox>("listActionDock").SelfActive && !Field<SimpleBox>("statusDock").SelfActive &&
            Field<bool>("spinnerActive") && Field<Image>("loadSpinner") != null,
            "initial loading shell defers dock styling/blurs and displays rotating loading spinner");
        var spinBefore = Field<Image>("loadSpinner").RenderSettings.Rotation;
        Thread.Sleep(25);
        dialog.Input();
        var spinAfter = Field<Image>("loadSpinner").RenderSettings.Rotation;
        Check(spinAfter != spinBefore, "loading spinner rotates smoothly across input frames");
        var task = dialog.LoadInitial();
        Check(!Field<ScrollBox>("list").SelfInputActive && !Field<Button>("saveButton").SelfInputActive && !Field<Button>("importButton").SelfInputActive && !Field<Button>("trustButton").SelfInputActive && !task.IsCompleted, "loading state prevents editing, import, saving and consent");
        Field<Button>("finishButton").ClickController.InvokeClicked();
        task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(!App.Director.ContainsState(dialog) && !Field<bool>("spinnerActive") && !Directory.Exists(model.Root), "closing during loading cancels without saving an empty selection");

        dialog = new DeckDialog(new Deck(model.Root), loading: true);
        _ = App.Director.PushState(dialog);
        dialog.LoadCatalog(_ => Task.FromResult(refreshed)).GetAwaiter().GetResult();
        Check(!Field<bool>("loading") && !Field<bool>("spinnerActive") && Field<bool>("docksStyled") &&
            Field<SimpleBox>("listActionDock").SelfActive && Field<SimpleBox>("statusDock").SelfActive &&
            Field<ScrollBox>("list").SelfInputActive && Field<Button>("saveButton").SelfInputActive &&
            Field<Button>("trustButton").SelfInputActive && !Field<ToggleButton>("detailsToggle").IsSelected,
            "initial read stops spinner, styles floating docks, restores input and starts with technical details collapsed");
        App.Director.PopState(dialog);

        // Measure lightweight shell construction vs standby reuse vs full 100-mod synchronous build.
        var shellSw = System.Diagnostics.Stopwatch.StartNew();
        var shellBench = new DeckDialog(new Deck(model.Root), loading: true);
        shellSw.Stop();
        typeof(DeckDialog).GetField("standbyShell", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, ((GraphicsManager, DeckDialog)?)(App.Graphics, shellBench));
        var standbySw = System.Diagnostics.Stopwatch.StartNew();
        var taken = DeckDialog.TakeStandbyOrCreate(out bool reusedStandby);
        standbySw.Stop();
        var fullSw = System.Diagnostics.Stopwatch.StartNew();
        var fullBench = new DeckDialog(model);
        fullSw.Stop();
        Console.WriteLine($"[Perf] Standby open: {standbySw.Elapsed.TotalMilliseconds:F3} ms | Fresh shell ctor: {shellSw.Elapsed.TotalMilliseconds:F2} ms | Full 100-mod sync ctor: {fullSw.Elapsed.TotalMilliseconds:F2} ms");
        Check(reusedStandby && ReferenceEquals(taken, shellBench) && fullBench != null, "standby shell returns pre-built dialog instantly");
    }

    private static void CheckThirdPartyApiAndUiControls(string scratch)
    {
        string asmVer = typeof(Entry).Assembly.GetName().Version!.ToString(3);
        Check(ModDeckApi.Version == asmVer && ModDeckApi.ApiVersion >= 2,
            "ModDeckApi.Version matches compiled ModDeck assembly version");

        string area = Directory.CreateDirectory(Path.Combine(scratch, "ui-v2-controls")).FullName;
        string root = Path.Combine(area, "ModDeck");
        string settingsPath = Path.Combine(area, "settings.rules");
        Directory.CreateDirectory(root);

        Mod BuildMod(string folderName, string id, string name, string manifestJson)
        {
            string dir = Directory.CreateDirectory(Path.Combine(area, folderName)).FullName;
            string rulesPath = Path.Combine(dir, "mod.rules");
            File.WriteAllText(rulesPath, $"ID = {id}\nName = \"{name}\"\nVersion = \"1.0.0\"\nAuthor = \"Tester\"\n");
            File.WriteAllText(Path.Combine(dir, "moddeck.json"), manifestJson);
            var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(rulesPath));
            var info = new ModInfo(new Halfling.IO.AbsolutePath(dir), ModInstallSource.User, null, reader, false);
            return new Mod(info, root, enabled: true, compatible: true);
        }

        var liveMod = BuildMod("live-ui-mod", "test.live.ui", "Live UI Mod", """
            {
              "minModDeckVersion": "1.2.0",
              "restartRequired": false,
              "options": [
                {
                  "key": "mode",
                  "group": "常规",
                  "label": "模式",
                  "kind": "choice",
                  "choices": ["off", "basic", "pro"],
                  "choiceLabels": { "off": "关闭", "basic": "基础", "pro": "专业" },
                  "default": "off"
                },
                {
                  "key": "intensity",
                  "group": "常规",
                  "label": "强度",
                  "kind": "number",
                  "min": 10,
                  "max": 100,
                  "step": 10,
                  "unit": "%",
                  "default": 50,
                  "when": { "mode": ["basic", "pro"] },
                  "whenMode": "disable"
                },
                {
                  "key": "proKey",
                  "group": "高级",
                  "label": "专业参数",
                  "kind": "text",
                  "default": "v1",
                  "when": { "mode": "pro" },
                  "whenMode": "hide"
                },
                {
                  "key": "inlineNote",
                  "group": "启动",
                  "label": "强制内联文本",
                  "kind": "text",
                  "default": "hi",
                  "inputMode": "inline"
                },
                {
                  "key": "dialogNum",
                  "group": "启动",
                  "label": "强制弹窗数字",
                  "kind": "number",
                  "min": 1,
                  "max": 100,
                  "step": 1,
                  "default": 25,
                  "inputMode": "dialog"
                },
                {
                  "key": "bootToggle",
                  "group": "启动",
                  "label": "需重启项",
                  "kind": "bool",
                  "default": false,
                  "restartRequired": true
                }
              ]
            }
            """);

        var futureMod = BuildMod("future-mod", "test.future.mod", "Future Mod", """
            {
              "minModDeckVersion": "9.9.0",
              "options": [
                { "key": "flag", "label": "开关", "kind": "bool", "default": true }
              ]
            }
            """);

        Check(!liveMod.RequiresNewerModDeck && futureMod.RequiresNewerModDeck,
            "minModDeckVersion flags only mods requiring a newer ModDeck");

        var enabledSet = new HashSet<Halfling.IO.AbsolutePath> { liveMod.Folder, futureMod.Folder };
        var model = new Deck(root, [liveMod, futureMod], enabledSet);
        Check(model.Issues.Any(msg => msg.Contains("Future Mod") && msg.Contains("9.9.0")),
            "mod requiring newer ModDeck is surfaced in catalog issues");

        var dialog = new DeckDialog(model);
        _ = App.Director.PushState(dialog);
        try
        {
            dialog.RootWidget.Triggers.Clear();
            typeof(DialogBase).GetMethod("PushedDelayed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
            dialog.Input();

            T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            var details = Field<ScrollBox>("details");
            var list = Field<ScrollBox>("list");
            var rows = Field<Dictionary<string, SimpleBox>>("optionRows");

            // Select futureMod first and verify warning banner + technical metadata
            list.Children.OfType<SimpleBox>().SelectMany(r => r.Children).OfType<Button>()
                .Single(b => b is not ToggleButton && b.Text == "Future Mod").ClickController.InvokeClicked();
            dialog.Input();
            Check(details.Children.OfType<Label>().Any(l => l.Text.Contains("9.9.0") && l.TextRenderer.Color == Color.Red),
                "newer ModDeck requirement renders red warning banner in details");
            Field<ToggleButton>("detailsToggle").IsSelected = true;
            dialog.Input();
            Check(details.Children.OfType<SimpleBox>().SelectMany(r => r.Children).OfType<TextEditField>().Any(f => f.Text == "9.9.0"),
                "expanded technical details display minModDeckVersion");
            Field<ToggleButton>("detailsToggle").IsSelected = false;

            // Select liveMod and verify Style A: zero live badge, silent collapsible cards, post-edit red restart warning, disable/hide when
            list.Children.OfType<SimpleBox>().SelectMany(r => r.Children).OfType<Button>()
                .Single(b => b is not ToggleButton && b.Text == "Live UI Mod").ClickController.InvokeClicked();
            dialog.Input();

            IEnumerable<Widget> DetailsTree() => details.Children.SelectMany(c => c.GetChainedWidgets(true).Prepend(c));
            Label[] AllLabels() => DetailsTree().OfType<Label>().ToArray();
            Button[] AllButtons() => DetailsTree().OfType<Button>().ToArray();
            ScrollBar[] Sliders() => DetailsTree().OfType<ScrollBar>().Where(s => s.GetType().Name == "OptionSlider").ToArray();
            LayoutBox CardOf(string headerText) => DetailsTree().OfType<LayoutBox>()
                .Single(c => c.Children.OfType<Button>().Any(b => b.Text == headerText));

            Check(!AllLabels().Any(l => l.Text == L10n.T("ui.settings.liveBadge")),
                "live options omit any live badge in the UI");

            var restartWarnLabel = AllLabels().Single(l => l.Text == L10n.T("ui.settings.restartBadge"));
            var restartWarnRow = DetailsTree().OfType<SimpleBox>().Single(b => b.Children.Contains(restartWarnLabel));
            Check(!restartWarnRow.SelfActive,
                "restart warning stays hidden while restart-required option is unmodified");

            // Silent collapsible group card header: hover highlight only, zero arrows/tooltips
            var regularCard = CardOf("常规");
            var regularHeader = regularCard.Children.OfType<Button>().Single();
            var regularBody = regularCard.Children.OfType<LayoutBox>().Single();
            Check(string.IsNullOrEmpty(regularHeader.ToolTips.Text) &&
                !regularHeader.Text.Contains('▸') && !regularHeader.Text.Contains('▾') &&
                regularHeader.StateHighlightedNineSlice.CenterSprite.VertexColor != regularHeader.StateNormalNineSlice.CenterSprite.VertexColor,
                "group card header has hover highlight with zero collapse hints or arrows");
            regularHeader.ClickController.InvokeClicked();
            Check(liveMod.CollapsedGroups.Contains("常规") && !regularBody.SelfActive,
                "clicking group card header silently collapses its body");
            regularHeader.ClickController.InvokeClicked();
            Check(!liveMod.CollapsedGroups.Contains("常规") && regularBody.SelfActive,
                "clicking group card header again expands its body");

            var sliders = Sliders();
            Check(sliders.Length == 2, "both numeric options create glowing energy sliders");
            var intensitySlider = sliders[0];
            var intensitySliderRow = DetailsTree().OfType<SimpleBox>().Single(b => b.Children.Contains(intensitySlider));
            var intensityInlineField = intensitySliderRow.Children.OfType<TextEditField>().Single();
            var dialogNumSliderRow = DetailsTree().OfType<SimpleBox>().Single(b => b.Children.Contains(sliders[1]));
            var dialogNumBtn = dialogNumSliderRow.Children.OfType<Button>().Single();
            var inlineNoteField = rows["inlineNote"].Children.OfType<TextEditField>().Single();
            var bootSwitch = (ToggleButton)rows["bootToggle"].Children.OfType<Button>().Single();
            Check(bootSwitch.SelectedNineSlice.CenterSprite.Texture != null,
                "bool option uses native Cosmoteer checkbox texture");
            Check(intensityInlineField.Text == "50%" && inlineNoteField.Text == "hi" && dialogNumBtn.Text == "25",
                "bounded number uses inline TextEditField, inputMode=inline forces inline text, inputMode=dialog forces dialog button");
            var advCard = CardOf("高级");
            var condNotice = AllLabels().Single(l => l.Text.Contains("需满足：") && l.Text.Contains("基础"));

            Check(!intensityInlineField.SelfInputActive && !intensitySliderRow.SelfInputActive && condNotice.SelfActive,
                "unmet disable-mode when locks option controls and shows localized requirement hint");
            Check(!advCard.SelfActive,
                "unmet hide-mode when collapses exclusive group card completely");

            // Click mode segmented button "基础": slider instance preserved, intensity unlocks, adv card stays hidden
            AllButtons().Single(b => b.Text == "基础").ClickController.InvokeClicked();
            Check(Sliders().SequenceEqual(sliders) && liveMod.Values["mode"] == "basic",
                "clicking segmented choice updates dependent options in-place without recreating slider widgets");
            Check(intensityInlineField.SelfInputActive && intensitySliderRow.SelfInputActive && !condNotice.SelfActive,
                "satisfying disable-mode when unlocks controls and hides requirement hint in-place");
            Check(!advCard.SelfActive,
                "hide-mode group card remains collapsed when its own condition is still unmet");

            // Inline numeric edit: focus strips unit, typing off-step/out-of-range clamps & snaps and syncs slider without modal popup
            intensityInlineField.FocusController.RequestFocus();
            Check(intensityInlineField.Text == "50" && Field<Button>("finishButton").Hotkey == null,
                "focusing inline numeric field shows raw number and suspends Escape close hotkey");
            intensityInlineField.Text = "999";
            intensityInlineField.FocusController.RelinquishFocus();
            Check(liveMod.Values["intensity"] == "100" && intensityInlineField.Text == "100%" && intensitySlider.Value == 9,
                "inline numeric input clamps out-of-range value, formats unit, and updates slider without modal dialog");
            intensityInlineField.FocusController.RequestFocus();
            intensityInlineField.Text = "66";
            intensityInlineField.FocusController.RelinquishFocus();
            Check(liveMod.Values["intensity"] == "70" && intensityInlineField.Text == "70%" && intensitySlider.Value == 6,
                "inline numeric input snaps to nearest valid step");
            inlineNoteField.FocusController.RequestFocus();
            inlineNoteField.Text = "custom inline";
            inlineNoteField.FocusController.RelinquishFocus();
            Check(liveMod.Values["inlineNote"] == "custom inline" && inlineNoteField.Text == "custom inline",
                "inputMode=inline text option commits directly without modal dialog");
            dialogNumBtn.ClickController.InvokeClicked();
            Check(App.Director.PeekState() is TwoButtonTextEntryDialog numDlg,
                "inputMode=dialog forces modal text-entry dialog on bounded number option");
            if (App.Director.PeekState() is TwoButtonTextEntryDialog openNumDlg)
                openNumDlg.Option2Button.ClickController.InvokeClicked();

            var livePlan = model.PlanClose(null);
            Check(livePlan.Save && !livePlan.NeedsRestart &&
                Field<Button>("finishButton").ToolTips.Text == L10n.T("ui.action.finish.liveHint"),
                "editing only restartRequired=false options requires no restart and updates Done tooltip");

            // Click mode segmented button "专业": hide-mode option (default text -> modal dialog button) and group card reveal
            AllButtons().Single(b => b.Text == "专业").ClickController.InvokeClicked();
            Check(advCard.SelfActive && rows["proKey"].Children.OfType<Button>().Single().SelfInputActive,
                "satisfying hide-mode when reveals default modal-dialog text option and group card in-place");

            // Apply live changes and verify ModDeckApi.Changed fires with per-listener error isolation
            var currentEnabled = new HashSet<Halfling.IO.AbsolutePath>(enabledSet);
            void SaveSettingsFile()
            {
                string paths = string.Join("\n", currentEnabled.Select(p => $"\t\t\"{p.ToString().Replace("\\", "/")}\""));
                File.WriteAllText(settingsPath, $"GameSettings\n{{\n\tEnabledMods\n\t[\n{paths}\n\t]\n}}\n");
            }
            SaveSettingsFile();
            ModDeckApi.ConfigureForTests(root, locked: false);
            var notified = new List<string>();
            Action<string, IReadOnlyDictionary<string, string>> throwing = (_, _) => throw new InvalidOperationException("listener failure");
            Action<string, IReadOnlyDictionary<string, string>> recording = (id, vals) => notified.Add($"{id}:{vals["mode"]}");
            ModDeckApi.Changed += throwing;
            ModDeckApi.Changed += recording;
            int restartCalls = 0;
            try
            {
                Apply.Run(model, null, settingsPath, () => new(currentEnabled),
                    next => currentEnabled = new(next), SaveSettingsFile, () => restartCalls++);
            }
            finally
            {
                ModDeckApi.Changed -= throwing;
                ModDeckApi.Changed -= recording;
            }
            Check(restartCalls == 0 && notified.SequenceEqual(["test.live.ui:pro"]) &&
                ModDeckApi.GetAll("test.live.ui")["mode"] == "pro" &&
                ModDeckApi.TryGet("test.live.ui", "mode", out var savedMode) && savedMode == "pro",
                "Apply.Run skips restart for live-only edits, writes options, and dispatches ModDeckApi.Changed safely");

            // Toggling bootToggle (restartRequired=true) triggers red mini-warning + NeedsRestart=true; toggling back hides warning
            bootSwitch.IsSelected = true;
            Check(restartWarnRow.SelfActive && restartWarnLabel.TextRenderer.Color.R > 0.9f &&
                restartWarnLabel.TextRenderer.Color.G < 0.6f && model.PlanClose(null).NeedsRestart,
                "editing a restartRequired=true option shows red mini-warning and restores restart requirement");
            bootSwitch.IsSelected = false;
            Check(!restartWarnRow.SelfActive && !model.PlanClose(null).NeedsRestart,
                "reverting a restartRequired=true option hides red mini-warning immediately");
        }
        finally
        {
            App.Director.PopState(dialog);
        }
    }
}
