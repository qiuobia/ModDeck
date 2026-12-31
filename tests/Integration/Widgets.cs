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
    private static void CheckWidgets(Deck model, Mod sample, Mod manager, string data)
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
        T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        var hint = dialog.ShowFirstOpenHint();
        hint.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        var bannerDock = Field<SimpleBox>("bannerDock");
        var bannerLabel = Field<Label>("bannerLabel");
        var bannerAction = Field<Button>("bannerActionButton");
        var bannerClose = Field<Button>("bannerCloseButton");
        Check(App.Director.PeekState() == dialog && bannerDock.SelfActive &&
            bannerLabel.Text == FirstOpen.BannerMessage && bannerAction.SelfActive && bannerAction.Text == FirstOpen.ReturnItem,
            "native first-open hint uses a single top inline banner with quick return-to-stock action instead of blocking modal");
        bannerClose.ClickController.InvokeClicked();
        Check(!bannerDock.SelfActive && File.Exists(Path.Combine(model.Root, "original-ui-hint.seen")),
            "dismissing first-open banner hides it and records original-ui-hint.seen");
        dialog.ShowFirstOpenHint().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(App.Director.PeekState() == dialog && !bannerDock.SelfActive, "native repeat open skips first-open banner");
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
        var listDock = Field<SimpleBox>("listActionDock");
        var rightBottom = Field<SimpleBox>("rightBottom");
        var statusBtn = Field<Button>("status");
        var resetBtn = Field<Button>("resetButton");
        var trustBtn = Field<Button>("trustButton");
        var listDockBlur = Field<WidgetDelegatedRenderer>("listDockBlur");
        var detailsTabBlur = Field<WidgetDelegatedRenderer>("detailsTabDockBlur");

        void CheckSingleRowListBar(string context)
        {
            var sr = statusBtn.ScreenRect;
            var rr = resetBtn.ScreenRect;
            var tr = trustBtn.ScreenRect;
            Check(Math.Abs(sr.Center.Y - rr.Center.Y) < 1f && Math.Abs(rr.Center.Y - tr.Center.Y) < 1f &&
                sr.Right < rr.Left && rr.Right < tr.Left &&
                sr.Left >= listDock.ScreenRect.Left - 1f && tr.Right <= listDock.ScreenRect.Right + 1f &&
                rr.Width < listDock.ScreenRect.Width * 0.40f && tr.Width < listDock.ScreenRect.Width * 0.45f,
                $"single-row list bar ({context}): status={sr}, reset={rr}, trust={tr}, dock={listDock.ScreenRect}");
        }

        // 1. Default open sidebar state: docked single-row bottom bar aligned with rightBottom, zero overlap with mod rows
        Check(Field<bool>("sidebarOpen") && profiles.SelfActive && Field<Button>("sidebarSplitter").SelfActive,
            "presets sidebar starts open with draggable splitter");
        Check(listDock.SelfActive && !listDockBlur.SelfActive &&
            list.ScreenRect.Bottom <= listDock.ScreenRect.Top + 2f &&
            Math.Abs(listDock.ScreenRect.Bottom - rightBottom.ScreenRect.Bottom) < 2f &&
            Math.Abs(listDock.ScreenRect.Top - rightBottom.ScreenRect.Top) < 2f,
            "default docked mode places single-row list bar cleanly below mod list and flush with rightBottom without blur");
        CheckSingleRowListBar("default docked");

        float openListLeft = list.ScreenRect.Left, openListWidth = list.ScreenRect.Width;
        float openDockLeft = listDock.ScreenRect.Left, openDockWidth = listDock.ScreenRect.Width;

        // 2. Collapse presets sidebar: widens list and single-row bar left cleanly
        bool prevAnim = Settings.UIAnimations;
        Settings.UIAnimations = false;
        sidebarBtn.ClickController.InvokeClicked();
        dialog.Input();
        Check(!Field<bool>("sidebarOpen") && !profiles.SelfActive,
            "clicking sidebar toggle closes presets drawer cleanly");
        Check(list.ScreenRect.Left < openListLeft - 100 && list.ScreenRect.Width > openListWidth + 100 &&
            listDock.ScreenRect.Left < openDockLeft - 100 && listDock.ScreenRect.Width > openDockWidth + 100,
            "closing sidebar expands mod list and bottom bar left");
        CheckSingleRowListBar("sidebar closed");
        Check(filter.ScreenRect.Width <= 145f && filter.ScreenRect.Width >= 131f,
            $"filter button stays capped at compact max width when sidebar is closed ({filter.ScreenRect.Width})");
        var firstModRow = (SimpleBox)list.Children.First();
        var firstRowCheck = firstModRow.Children.OfType<ToggleButton>().Single();
        var firstRowBtn = firstModRow.Children.OfType<Button>().Single(b => b is not ToggleButton);
        Check(firstRowBtn.ScreenRect.Left - firstRowCheck.ScreenRect.Right is >= 0f and <= 6f,
            $"mod row checkbox stays flush next to mod button with zero dead gap (gap {firstRowBtn.ScreenRect.Left - firstRowCheck.ScreenRect.Right})");

        // Draggable internal splitter between mod list and details resizes panes and single-row bar in lockstep
        float closedListWidth = list.ScreenRect.Width;
        var detailsSplitter = Field<Button>("detailsSplitter");
        Check(detailsSplitter.SelfActive &&
            detailsSplitter.Components.OfType<WidgetInputStateCursors>().Single().HighlightedCursor == App.Window.Cursors.GetOSCursor(OSCursor.SizeWE),
            "internal border splitter exposes native horizontal resize cursor");
        dialog.SetDetailsSplit(0.48f);
        dialog.Input();
        Check(list.ScreenRect.Width < closedListWidth - 80 &&
            details.ScreenRect.Left <= list.ScreenRect.Right + 10,
            "dragging internal border left narrows list and widens details cleanly");
        CheckSingleRowListBar("narrow list split");
        dialog.SetDetailsSplit(0.99f);
        dialog.Input();
        Check(details.ScreenRect.Width >= 250f,
            "dragging internal border clamps safely to preserve minimum details width");
        dialog.SetDetailsSplit(0.61f);
        dialog.Input();

        // Re-open sidebar for the remaining preset checks & verify single-row bar stays aligned
        sidebarBtn.ClickController.InvokeClicked();
        dialog.Input();
        Settings.UIAnimations = prevAnim;
        Check(Field<bool>("sidebarOpen") && profiles.SelfActive,
            "re-opening sidebar squeezes mod list and bottom bar right");
        CheckSingleRowListBar("sidebar reopened");

        var save = dialog.RootWidget.GetChainedWidgets(true).OfType<Button>().Single(b => b.Text == L10n.T("ui.dialog.savePreset"));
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
                Field<Button>("aliasButton").ScreenRect.Right <= Field<Button>("folderButton").ScreenRect.Left &&
                Field<Button>("folderButton").ScreenRect.Right <= Field<Button>("workshopButton").ScreenRect.Left,
                $"details toggle fits next to alias, folder and workshop actions at {scale}x");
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
        Button[] TabButtons() => tabDock.Children.OfType<Button>().ToArray();
        Check(!detailsTabBlur.SelfActive &&
            details.ScreenRect.Bottom <= tabDock.ScreenRect.Top + 2f &&
            Math.Abs(tabDock.ScreenRect.Width - details.ScreenRect.Width) < 2f,
            "default docked mode places full-width details tab strip cleanly below details pane without overlap or blur");

        Check(!toggle.IsSelected && Fields().Select(f => f.Text).SequenceEqual(basic) && TabButtons().Any(b => b.Text.Contains("模组简介")),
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
        Check(Fields().Select(f => f.Text).SequenceEqual(basic) && TabButtons().Any(b => b.Text.Contains("模组简介")) && !model.Dirty && currentRow == list.Children.Single(), "collapse keeps version, author and source while preserving the intro, draft and list row");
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
        var configTab = TabButtons().Single(b => b.Text.Contains("模组配置"));
        var introTab = TabButtons().Single(b => b.Text.Contains("模组简介"));
        var defaultsBtn = DetailsTree().OfType<Button>().Single(b => b.Text == L10n.T("ui.settings.restoreDefaults"));
        Check(window.Children.IndexOf(tabDock) > window.Children.IndexOf(details) && !detailsTabBlur.SelfActive,
            "docked tab strip sits cleanly in window hierarchy with GPU blur disabled by default");
        Check(Math.Abs(configTab.ScreenRect.Y - introTab.ScreenRect.Y) < 1 &&
            Math.Abs(configTab.ScreenRect.Height - introTab.ScreenRect.Height) < 1 &&
            Math.Abs(introTab.ScreenRect.Width - configTab.ScreenRect.Width) < 1 &&
            introTab.ScreenRect.Right <= configTab.ScreenRect.Left &&
            tabDock.ScreenRect.Top >= details.ScreenRect.Bottom - 2 &&
            defaultsBtn.SelfInputActive,
            "docked tab strip splits Intro/Config strictly 50/50 at full width while Restore Defaults lives inside config page");
        Check(Field<Button>("discardButton").ScreenRect.Right <= Field<Button>("finishButton").ScreenRect.Left + 1 &&
            Math.Abs(Field<Button>("discardButton").ScreenRect.Width - Field<Button>("finishButton").ScreenRect.Width) < 1 &&
            Math.Abs(Field<Button>("discardButton").ScreenRect.Left - details.ScreenRect.Left) < 6,
            "right-bottom Discard and Close buttons split cleanly 50/50 beneath details");
        float tabWidthOnConfig = tabDock.ScreenRect.Width;
        var tabIndicatorBefore = Field<StaticWidget>("activeTabIndicator");
        introTab.ClickController.InvokeClicked();
        dialog.Input();
        Check(!sample.ConfigExpanded && sample.IntroExpanded &&
            Math.Abs(tabDock.ScreenRect.Width - tabWidthOnConfig) < 0.5f &&
            !DetailsTree().OfType<Button>().Any(b => b.Text == L10n.T("ui.settings.restoreDefaults")) &&
            Sliders().Length == 0 && model.Edited == 2 &&
            Field<StaticWidget>("activeTabIndicator") == tabIndicatorBefore &&
            Field<bool>("pageAnimActive") &&
            Field<LayoutBox>("activePageHost").RenderSettings.LocationOffset.X < 0 &&
            Field<LayoutBox>("activePageHost").RenderSettings.ScaleFactor == Vector2.One &&
            tabIndicatorBefore.RenderSettings.LocationOffset.X > 0,
            "switching to intro tab keeps tab dock width constant (zero 120px jump), hides config-page defaults button, glides horizontally, and preserves edits");
        configTab.ClickController.InvokeClicked();
        dialog.Input();
        Check(sample.ConfigExpanded && !sample.IntroExpanded &&
            Math.Abs(tabDock.ScreenRect.Width - tabWidthOnConfig) < 0.5f &&
            DetailsTree().OfType<Button>().Any(b => b.Text == L10n.T("ui.settings.restoreDefaults")) &&
            Sliders().SequenceEqual(sliders),
            "switching back to config tab preserves constant tab dock width and reuses cached option widgets without recreating sliders");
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
        App.Director.PopState(App.Director.PeekState());

        // Live-test customizable barStyle via real segmented control clicks on ModDeck manager options
        var styleDeck = new Deck(Path.Combine(model.Root, "bar-style-live"), [new Mod(manager, true), new Mod(sample, true)], [manager.Folder, sample.Folder]);
        var styleDlg = new DeckDialog(styleDeck);
        _ = App.Director.PushState(styleDlg);
        try
        {
            styleDlg.RootWidget.Triggers.Clear();
            typeof(DialogBase).GetMethod("PushedDelayed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(styleDlg, null);
            styleDlg.Input();
            T SField<T>(string n) => (T)typeof(DeckDialog).GetField(n, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(styleDlg)!;
            void ClickBarChoice(string label)
            {
                var btn = SField<ScrollBox>("details").GetChainedWidgets(true).OfType<Button>().Single(b => b.Text == label);
                btn.ClickController.InvokeClicked();
                styleDlg.Input();
            }
            var sList = SField<ScrollBox>("list");
            var sDetails = SField<ScrollBox>("details");
            var sListDock = SField<SimpleBox>("listActionDock");
            var sRightBottom = SField<SimpleBox>("rightBottom");
            var sTabDock = SField<SimpleBox>("detailsTabDock");
            var sListBlur = SField<WidgetDelegatedRenderer>("listDockBlur");
            var sTabBlur = SField<WidgetDelegatedRenderer>("detailsTabDockBlur");
            var sStatus = SField<Button>("status");
            var sReset = SField<Button>("resetButton");
            var sTrust = SField<Button>("trustButton");

            Check(!sListBlur.SelfActive && !sTabBlur.SelfActive &&
                sList.ScreenRect.Bottom <= sListDock.ScreenRect.Top + 2f &&
                sDetails.ScreenRect.Bottom <= sTabDock.ScreenRect.Top + 2f &&
                Math.Abs(sTabDock.ScreenRect.Width - sDetails.ScreenRect.Width) < 2f,
                "manager defaults to docked single-row bars with full-width tab strip and blurs disabled");

            ClickBarChoice("仅详情悬浮");
            Check(styleDeck.BarStyle == "detailsFloating" && !sListBlur.SelfActive && sTabBlur.SelfActive &&
                sList.ScreenRect.Bottom <= sListDock.ScreenRect.Top + 2f &&
                sTabDock.NineSlice.CenterSprite.Texture != null && Math.Abs(sTabDock.NineSlice.Borders.Left - 14f) < 0.5f,
                "clicking 仅详情悬浮 keeps middle bar docked while switching details tab dock live to frosted floating");

            ClickBarChoice("全部悬浮");
            Check(styleDeck.BarStyle == "floating" && sListBlur.SelfActive && sTabBlur.SelfActive &&
                Math.Abs(sList.ScreenRect.Bottom - sRightBottom.ScreenRect.Bottom) < 6f &&
                sListDock.NineSlice.CenterSprite.Texture != null && Math.Abs(sListDock.NineSlice.Borders.Left - 14f) < 0.5f &&
                Math.Abs(sStatus.ScreenRect.Center.Y - sReset.ScreenRect.Center.Y) < 1f &&
                Math.Abs(sReset.ScreenRect.Center.Y - sTrust.ScreenRect.Center.Y) < 1f &&
                sStatus.ScreenRect.Right < sReset.ScreenRect.Left && sReset.ScreenRect.Right < sTrust.ScreenRect.Left,
                "clicking 全部悬浮 switches single-row middle bar live to C2-squircle frosted floating dock");

            ClickBarChoice("固定底栏");
            Check(styleDeck.BarStyle == "docked" && !sListBlur.SelfActive && !sTabBlur.SelfActive &&
                sList.ScreenRect.Bottom <= sListDock.ScreenRect.Top + 2f &&
                sDetails.ScreenRect.Bottom <= sTabDock.ScreenRect.Top + 2f,
                "clicking 固定底栏 switches all bars live back to docked without restart");
        }
        finally
        {
            App.Director.PopState(styleDlg);
        }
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
        var trustBtn = Field<Button>("trustButton");
        Check(enableCheck != null && !enableCheck.IsSelected && enableCheck.SelfInputActive,
            "details header uses native stock checkbox for mod enable/disable");
        Check(!trustBtn.SelfInputActive && trustBtn.ToolTips.Text == L10n.T("ui.action.trust.noPending"),
            "Trust all button disables dynamically with explanatory tooltip when zero DLLs await approval");
        enableCheck!.IsSelected = true;
        Check(mod.On && !toggle.IsSelected && Buttons().Any(button => button.Text == "信任此项") && model.Approved.Count == 0 &&
            trustBtn.SelfInputActive && trustBtn.ToolTips.Text == L10n.T("ui.action.trust.hint"),
            "enabling a mod exposes per-library consent and activates Trust all button without expanding technical metadata");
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

        // Wave 4: Multi-DLL (>4) ApproveAll opens a single ScrollableDialog (no paginated Chunk(4) modals),
        // disables PrimaryButton hotkey, lists relative paths + 12-char SHA-256, and stages all DLLs in one click.
        var multiMod = new Mod(scanned, true);
        var sixLibs = Enumerable.Range(0, 6)
            .Select(i => new Library(
                Path.Combine(multiMod.Folder.ToString(), "sub", $"Plugin{i}.dll"),
                Guid.NewGuid(),
                $"AABBCCDD{i:D4}11223344556677889900"))
            .ToArray();
        typeof(Mod).GetField("<Libraries>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(multiMod, sixLibs);
        var multiDeck = new Deck(root, [multiMod], [multiMod.Folder]);
        var multiDlg = new DeckDialog(multiDeck);
        _ = App.Director.PushState(multiDlg);
        try
        {
            var approveAll = typeof(DeckDialog).GetMethod("ApproveAll", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var approveTask = (Task)approveAll.Invoke(multiDlg, null)!;
            var scrollDlg = App.Director.PeekState() as ScrollableDialog;
            Check(scrollDlg != null && scrollDlg.PrimaryButton.Hotkey == null && scrollDlg.ItemsBox.Children.Count == 6,
                "multi-DLL ApproveAll opens one ScrollableDialog with 6 items and disabled confirm hotkey");
            string allItemText = string.Join("\n", scrollDlg!.ItemsBox.GetChainedWidgets(true).OfType<Label>().Select(l => l.Text));
            Check(allItemText.Contains(Path.Combine("sub", "Plugin5.dll")) && allItemText.Contains("AABBCCDD0005"),
                "ScrollableDialog trust items display relative DLL path and 12-char SHA-256 digest");
            scrollDlg.PrimaryButton.ClickController.InvokeClicked();
            approveTask.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Check(App.Director.PeekState() == multiDlg && multiDeck.Approved.Count == 6,
                "confirming single ScrollableDialog stages all 6 DLLs at once with zero follow-up modal");
        }
        finally
        {
            App.Director.PopState(multiDlg);
        }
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
        Check(!Field<bool>("docksStyled") && Field<SimpleBox>("listActionDock").SelfActive &&
            !Field<Button>("status").SelfInputActive && !Field<Button>("resetButton").SelfInputActive && !Field<Button>("trustButton").SelfInputActive &&
            Field<bool>("spinnerActive") && Field<Image>("loadSpinner") != null,
            "initial loading shell keeps docked bottom placeholder visible without blurs and displays rotating loading spinner");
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
            Field<SimpleBox>("listActionDock").SelfActive &&
            Field<ScrollBox>("list").SelfInputActive && Field<Button>("saveButton").SelfInputActive &&
            Field<Button>("importButton").SelfInputActive &&
            Field<Button>("trustButton").SelfInputActive == (Field<Trust?>("trust") == null) &&
            !Field<ToggleButton>("detailsToggle").IsSelected,
            "initial read stops spinner, activates single-row bottom bar, restores input and starts with technical details collapsed");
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
              "description": "Live UI overview.",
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

            Check(!AllLabels().Any(l => l.Text.Contains("No restart", StringComparison.OrdinalIgnoreCase) || l.Text.Contains("即时生效", StringComparison.Ordinal)),
                "live options omit any live badge in the UI");

            var restartWarnLabel = AllLabels().Single(l => l.Text == L10n.T("ui.settings.restartBadge"));
            var restartWarnRow = DetailsTree().OfType<SimpleBox>().Single(b => b.Children.Contains(restartWarnLabel));
            Check(!restartWarnRow.SelfActive,
                "restart warning stays hidden while restart-required option is unmodified");

            // Silent collapsible group card header: flat surface (zero 3px left border), hover highlight, zero arrows/tooltips
            var regularCard = CardOf("常规");
            var regularHeader = regularCard.Children.OfType<Button>().Single();
            var regularBody = regularCard.Children.OfType<LayoutBox>().Single();
            Check(string.IsNullOrEmpty(regularHeader.ToolTips.Text) &&
                !regularHeader.Text.Contains('▸') && !regularHeader.Text.Contains('▾') &&
                regularHeader.StateNormalNineSlice.Borders.Left == 0f &&
                regularHeader.StateHighlightedNineSlice.CenterSprite.VertexColor != regularHeader.StateNormalNineSlice.CenterSprite.VertexColor,
                "group card header has flat zero-left-border surface with hover highlight and zero collapse hints or arrows");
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
            Check(bootSwitch.SelectedNineSlice.CenterSprite.Texture != null &&
                bootSwitch.Text == "需重启项" &&
                bootSwitch.ToggleRectController.InnerRectMode == InnerRectMode.Right &&
                bootSwitch.ScreenRect.Width >= rows["bootToggle"].ScreenRect.Width - 2f,
                "bool option renders full-row clickable ToggleButton with right-aligned native checkbox");
            // Clicking inline text option label forwards focus to its TextEditField
            var inlineNoteLabel = rows["inlineNote"].Children.OfType<Label>().Single();
            inlineNoteLabel.Components.OfType<WidgetClickController>().Single().InvokeClicked();
            Check(inlineNoteField.FocusController.IsFocused,
                "clicking inline input option label forwards focus to its TextEditField");
            inlineNoteField.FocusController.RelinquishFocus();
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

            // Toggling bootToggle (restartRequired=true) triggers amber mini-warning + NeedsRestart=true; toggling back hides warning
            bootSwitch.IsSelected = true;
            Check(restartWarnRow.SelfActive && restartWarnLabel.TextRenderer.Color.R > 0.9f &&
                restartWarnLabel.TextRenderer.Color.G is > 0.55f and < 0.85f &&
                restartWarnLabel.TextRenderer.Color.B < 0.45f && model.PlanClose(null).NeedsRestart,
                "editing a restartRequired=true option shows amber mini-warning and restores restart requirement");
            bootSwitch.IsSelected = false;
            Check(!restartWarnRow.SelfActive && !model.PlanClose(null).NeedsRestart,
                "reverting a restartRequired=true option hides amber mini-warning immediately");

            // 1.3.0: Trust YAML 1.4.x (>= 1.4.4) resilient version check
            Check(Trust.IsCompatibleLoaderVersion(new Version(1, 4, 4, 0)) &&
                Trust.IsCompatibleLoaderVersion(new Version(1, 4, 5, 0)) &&
                Trust.IsCompatibleLoaderVersion(new Version(1, 4, 99, 0)) &&
                !Trust.IsCompatibleLoaderVersion(new Version(1, 4, 3, 0)) &&
                !Trust.IsCompatibleLoaderVersion(new Version(1, 3, 9, 0)) &&
                !Trust.IsCompatibleLoaderVersion(new Version(2, 0, 0, 0)),
                "Trust.IsCompatibleLoaderVersion accepts YAML 1.4.4+ and rejects older or major-bumped versions");

            // 1.3.0: Search box placeholder visibility & Esc two-step handling (clears text first, then defocuses without closing dialog)
            var searchBox = Field<TextSearchField>("search");
            var searchPh = Field<Label>("searchPlaceholder");
            var finishBtn = Field<Button>("finishButton");
            Check(searchPh.SelfActive && searchPh.Text == L10n.T("ui.dialog.searchModsPlaceholder"),
                "empty search box displays localized inline placeholder");
            searchBox.FocusController.RequestFocus();
            Check(finishBtn.Hotkey == null, "focusing search box suspends Escape close hotkey");
            searchBox.Text = "Live";
            Check(!searchPh.SelfActive, "typing into search box hides inline placeholder");
            Check(dialog.HandleSearchEscape(searchBox) && searchBox.Text == "" && searchPh.SelfActive && searchBox.FocusController.IsFocused,
                "first Esc in non-empty search box clears text, restores placeholder, and keeps focus");
            Check(!dialog.HandleSearchEscape(searchBox) && !searchBox.FocusController.IsFocused,
                "second Esc in empty search box relinquishes focus without closing dialog");

            // 1.3.0: Incremental Toggle + double-click row toggle + keyboard selection
            var liveRowBefore = list.Children.OfType<SimpleBox>()
                .Single(r => r.Children.OfType<Button>().Any(b => b is not ToggleButton && b.Text == "Live UI Mod"));
            var liveCheck = liveRowBefore.Children.OfType<ToggleButton>().Single();
            var liveBtn = liveRowBefore.Children.OfType<Button>().Single(b => b is not ToggleButton);
            liveCheck.IsSelected = false;
            var liveRowAfter = list.Children.OfType<SimpleBox>()
                .Single(r => r.Children.OfType<Button>().Any(b => b is not ToggleButton && b.Text == "Live UI Mod"));
            Check(ReferenceEquals(liveRowBefore, liveRowAfter) && !liveMod.On && Field<Label>("listTitle").Text.Contains("1"),
                "incremental Toggle under ModFilter.All updates cached row widget in-place and refreshes header count");
            // Double-click toggles mod back on
            liveBtn.ClickController.InvokeDoubleClicked();
            Check(liveMod.On, "double-clicking mod row toggles enable/disable");
            // Keyboard MoveSelectionBy navigates between visible rows (Future Mod is index 0, Live UI Mod is index 1)
            var prevSel = Field<Mod>("selected");
            dialog.MoveSelectionBy(-1);
            Check(Field<Mod>("selected") != prevSel, "MoveSelectionBy(-1) selects previous mod row");
            dialog.MoveSelectionBy(1);
            Check(Field<Mod>("selected") == prevSel, "MoveSelectionBy(+1) returns to next mod row");

            // 1.3.0 / Wave 4: Clipboard preset copy / import round-trip (non-blocking banners + merged overwrite ThreeButtonDialog)
            var bannerDock = Field<SimpleBox>("bannerDock");
            var bannerLabel = Field<Label>("bannerLabel");
            var bannerAction = Field<Button>("bannerActionButton");

            string capturedClipboard = "";
            dialog.CopyPresetToClipboardCore(text => { capturedClipboard = text; return Task.CompletedTask; }).GetAwaiter().GetResult();
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive &&
                bannerLabel.Text == L10n.T("ui.action.profile.copiedClipboard", L10n.T("ui.action.profile.clipboardDefaultName")) &&
                capturedClipboard.Contains("test.live.ui") && capturedClipboard.Contains("pro"),
                "CopyPresetToClipboardCore exports preset YAML and shows non-blocking success banner without modal");

            dialog.ImportPresetFromClipboardCore(() => Task.FromResult("   ")).GetAwaiter().GetResult();
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive &&
                bannerLabel.Text == L10n.T("ui.action.profile.clipboardEmpty"),
                "ImportPresetFromClipboardCore shows non-blocking warning banner on empty clipboard");

            string importedYaml = capturedClipboard.Replace("name: \"分享的配置\"", "name: \"剪贴板测试样板\"");
            dialog.ImportPresetFromClipboardCore(() => Task.FromResult(importedYaml)).GetAwaiter().GetResult();
            Check(App.Director.PeekState() == dialog && model.Profiles.Any(p => p.Name == "剪贴板测试样板") &&
                bannerDock.SelfActive && bannerLabel.Text == L10n.T("ui.action.profile.importedClipboardBanner", "剪贴板测试样板") &&
                bannerAction.SelfActive && bannerAction.Text == L10n.T("ui.action.profile.applyNow"),
                "ImportPresetFromClipboardCore saves new preset and offers Apply now in non-blocking banner with zero modal");

            // Re-importing existing preset name merges Overwrite + Apply into one ThreeButtonDialog (zero nested modals)
            var overwriteImport = dialog.ImportPresetFromClipboardCore(() => Task.FromResult(importedYaml));
            var overwriteDlg = App.Director.PeekState() as ThreeButtonDialog;
            Check(overwriteDlg != null &&
                overwriteDlg.Option1Button.Text == L10n.T("ui.action.profile.overwriteAndApply") &&
                overwriteDlg.Option2Button.Text == L10n.T("ui.action.overwrite") &&
                overwriteDlg.Option3Button.Text == L10n.T("ui.action.cancel"),
                "re-importing existing clipboard preset uses single ThreeButtonDialog (Overwrite & apply / Overwrite / Cancel)");
            overwriteDlg!.Option2Button.ClickController.InvokeClicked();
            overwriteImport.GetAwaiter().GetResult();
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive && bannerAction.SelfActive,
                "choosing Overwrite saves existing preset and shows non-blocking apply banner without second modal");

            // 1.3.0: UiState persistence round-trip (immediate save before restart + full restore on standby shell Pushed)
            var win = Field<WindowBox>("window");
            win.Size = new Vector2(920f, 610f);
            win.Location = new Vector2(64f, 48f);
            typeof(DeckDialog).GetField("windowHasCustomBounds", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, true);
            dialog.SetDetailsSplit(0.55f);
            dialog.SetSidebarSplit(0.24f);
            Field<ToggleButton>("detailsToggle").IsSelected = true;
            liveMod.IntroExpanded = true;
            liveMod.ConfigExpanded = false;
            typeof(DeckDialog).GetMethod("ToggleSidebar", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
            // Simulate FilterMenu selection
            var filtMenuBtn = Field<Button>("filterButton");
            filtMenuBtn.ClickController.InvokeClicked();
            var filtMenu = (ContextMenu)typeof(DeckDialog).GetField("activeMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            filtMenu.Children.OfType<MenuItem>().Single(i => i.Text == L10n.T("ui.lists.filter.configurable")).ClickController.InvokeClicked();
            // Verify ui-state.json persists immediately when flushed before Popped (e.g. when clicking Save & Restart)
            dialog.SaveUiStateNow(flushToDisk: true);
            var immediateUiState = UiState.Load(root);
            Check(immediateUiState.SidebarOpen == false &&
                immediateUiState.SidebarSplit is > 0.23f and < 0.25f &&
                immediateUiState.DetailsSplit is > 0.54f and < 0.56f &&
                immediateUiState.ModFilter == "Configurable" &&
                immediateUiState.WindowWidth is > 919f and < 921f &&
                immediateUiState.WindowHeight is > 609f and < 611f &&
                immediateUiState.SelectedModFolder == liveMod.Folder.ToString() &&
                immediateUiState.SelectedTab == "intro" &&
                immediateUiState.DetailsExpanded == true,
                "UI layout, window bounds, filter, selection, and tab persist immediately before Popped/restart");
        }
        finally
        {
            App.Director.PopState(dialog);
        }

        // Standby shell (loading=true) must restore window bounds, sidebar, splitters, and filter immediately on Pushed() BEFORE LoadCatalog
        var standbyReopen = new DeckDialog(new Deck(root), loading: true);
        _ = App.Director.PushState(standbyReopen);
        try
        {
            standbyReopen.RootWidget.Triggers.Clear();
            typeof(DialogBase).GetMethod("PushedDelayed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(standbyReopen, null);
            var sbWin = (WindowBox)typeof(DeckDialog).GetField("window", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
            bool sbSidebar = (bool)typeof(DeckDialog).GetField("sidebarOpen", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
            float sbProgress = (float)typeof(DeckDialog).GetField("sidebarProgress", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
            float sbDetails = (float)typeof(DeckDialog).GetField("detailsSplit", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
            float? sbSideSplit = (float?)typeof(DeckDialog).GetField("customSidebarSplit", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen);
            string sbFilterText = ((Button)typeof(DeckDialog).GetField("filterButton", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!).Text;
            Check(!sbSidebar && sbProgress == 0f &&
                Math.Abs(sbDetails - 0.55f) < 0.01f && sbSideSplit is > 0.23f and < 0.25f &&
                Math.Abs(sbWin.Width - 920f) < 1f && Math.Abs(sbWin.Height - 610f) < 1f &&
                sbFilterText.StartsWith(L10n.T("ui.lists.filter.configurable"), StringComparison.Ordinal),
                "standby shell restores saved layout, window bounds, and filter immediately on Pushed() with zero open-animation flash");

            var freshDeck = new Deck(root, [new Mod(liveMod, true), new Mod(futureMod, true)], [liveMod.Folder, futureMod.Folder]);
            standbyReopen.LoadCatalog(_ => Task.FromResult(freshDeck)).GetAwaiter().GetResult();
            var restoredSel = (Mod)typeof(DeckDialog).GetField("selected", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
            bool restoredDetailsToggle = ((ToggleButton)typeof(DeckDialog).GetField("detailsToggle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!).IsSelected;
            Check(restoredSel.Folder.Equals(liveMod.Folder) && restoredSel.IntroExpanded && !restoredSel.ConfigExpanded && restoredDetailsToggle,
                "LoadCatalog restores last selected mod, active Intro/Config tab, and technical details state");

            // Expand collapsed sidebar back on reopened standby shell (simulating real multi-frame animation!)
            // and verify all sidebar buttons become input-active (Normal, not Disabled)!
            bool prevAnim = Settings.UIAnimations;
            Settings.UIAnimations = true;
            try
            {
                typeof(DeckDialog).GetMethod("ToggleSidebar", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(standbyReopen, null);
                // Step frame 1 (sidebarProgress near 0, showSidebar=true, input still false)
                standbyReopen.Input();
                // Wait > 260ms so EaseOutCubic reaches 1.0 on next Input()
                Thread.Sleep(270);
                standbyReopen.Input();
                var sbProfileHeader = (SimpleBox)typeof(DeckDialog).GetField("profileHeader", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
                var sbPresets = (ScrollBox)typeof(DeckDialog).GetField("presets", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
                var sbSave = (Button)typeof(DeckDialog).GetField("saveButton", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
                var sbSort = (Button)typeof(DeckDialog).GetField("sortButton", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
                var sbManage = (Button)typeof(DeckDialog).GetField("manageButton", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standbyReopen)!;
                Check(sbProfileHeader.IsInputActive && sbPresets.IsInputActive &&
                    sbSave.IsInputActive && sbSave.InputStateController.InputState == Halfling.Gui.Components.Input.InputState.Normal &&
                    sbSort.IsInputActive && sbSort.InputStateController.InputState == Halfling.Gui.Components.Input.InputState.Normal &&
                    sbManage.IsInputActive && sbManage.InputStateController.InputState == Halfling.Gui.Components.Input.InputState.Normal,
                    $"expanding collapsed sidebar restores Normal input state (hdr={sbProfileHeader.SelfInputActive}/{sbProfileHeader.IsInputActive}, pre={sbPresets.SelfInputActive}/{sbPresets.IsInputActive}, save={sbSave.SelfInputActive}/{sbSave.IsInputActive}/{sbSave.InputStateController.InputState}, sort={sbSort.InputStateController.InputState}, mng={sbManage.InputStateController.InputState})");

                // Verify AfterFrameInput actually runs after LoadCatalog on a loading:true standby shell
                // (not permanently short-circuited by constructor parameter shadowing).
                typeof(DeckDialog).GetField("listSearchTimestamp", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(standbyReopen, System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency);
                typeof(DeckDialog).GetField("listSearchPending", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(standbyReopen, true);
                standbyReopen.Input();
                bool stillPending = (bool)typeof(DeckDialog).GetField("listSearchPending", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(standbyReopen)!;
                Check(!stillPending, "standby shell AfterFrameInput runs normally after LoadCatalog finishes");
            }
            finally { Settings.UIAnimations = prevAnim; }
        }
        finally
        {
            App.Director.PopState(standbyReopen);
        }

        CheckWave3UiRegressions(area);
        CheckWave4UiRegressions(area);
    }

    private static void CheckWave3UiRegressions(string area)
    {
        string root = Path.Combine(area, "wave3-regressions");
        Directory.CreateDirectory(root);

        // 1. DeckImages dual-pool ref-counting protects active small icons & releases large logos on Dispose()
        string iconDir = Directory.CreateDirectory(Path.Combine(area, "w3-icons")).FullName;
        var pngPaths = new List<string>(262);
        using (var bmp = DeckImages.ComputerBitmap())
        {
            for (int i = 0; i < 262; i++)
            {
                string p = Path.Combine(iconDir, $"ic_{i:D3}.png");
                bmp.Save(p, System.Drawing.Imaging.ImageFormat.Png);
                pngPaths.Add(p);
            }
        }
        var imgSession = new DeckImages();
        var firstTex = imgSession.LoadImage(pngPaths[0], mipLevels: 1);
        for (int i = 1; i < pngPaths.Count; i++)
            _ = imgSession.LoadImage(pngPaths[i], mipLevels: 1);
        Check(firstTex != null && ReferenceEquals(imgSession.LoadImage(pngPaths[0], mipLevels: 1), firstTex) &&
            DeckImages.CachedSmallIconCount >= 262,
            "DeckImages ref-count prevents LRU from disposing active on-screen small icons above 256 limit");
        var largeTex = imgSession.LoadImage(pngPaths[0], mipLevels: 2);
        Check(largeTex != null && ReferenceEquals(imgSession.LoadImage(pngPaths[0], mipLevels: 2), largeTex) &&
            DeckImages.CachedLargeLogoCount >= 1,
            "DeckImages caches detail logos separately in large pool");
        imgSession.Dispose();
        Check(DeckImages.CachedLargeLogoCount == 0 && DeckImages.CachedSmallIconCount <= 256,
            "DeckImages.Dispose frees all large logo VRAM and trims unreferenced small icons to 256");

        // 2. Standby shell discarded without Pushed() does not subscribe/leak CatalogCache.WorkshopModInstalled
        int WorkshopSubscriberCount()
        {
            var evt = typeof(CatalogCache).GetField("WorkshopModInstalled", BindingFlags.Static | BindingFlags.NonPublic);
            return ((Delegate?)evt?.GetValue(null))?.GetInvocationList().Length ?? 0;
        }
        int subsBefore = WorkshopSubscriberCount();
        var unpushed = new DeckDialog(new Deck(root), loading: true);
        Check(WorkshopSubscriberCount() == subsBefore,
            "constructing standby DeckDialog does not subscribe CatalogCache.WorkshopModInstalled before Pushed()");
        typeof(DeckDialog).GetMethod("DisposeUnusedStandby", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(unpushed, null);
        Check(WorkshopSubscriberCount() == subsBefore,
            "discarding unused standby DeckDialog leaves zero event subscriptions");

        // 3. ModRow 4 badge semantic fixes (no alarm on unchecked YAML, amber AutoTrust, neutral disable dot, Check > PendingApply, no Pinned/declarativeRules)
        string dummyDllSrc = typeof(Entry).Assembly.Location;
        Mod MakeWave3Mod(string folderName, string id, string name, bool enabled, bool compatible, bool addDll, bool addLogo)
        {
            string dir = Directory.CreateDirectory(Path.Combine(area, folderName)).FullName;
            string logoRule = "";
            if (addLogo)
            {
                string logoFile = Path.Combine(dir, "logo.png");
                using var wide = new System.Drawing.Bitmap(800, 240);
                wide.Save(logoFile, System.Drawing.Imaging.ImageFormat.Png);
                logoRule = "Logo = \"logo.png\"\n";
            }
            string rulesPath = Path.Combine(dir, "mod.rules");
            File.WriteAllText(rulesPath, $"ID = {id}\nName = \"{name}\"\nVersion = \"1.0\"\nAuthor = \"Tester\"\n{logoRule}");
            if (addDll) File.Copy(dummyDllSrc, Path.Combine(dir, "ModLib.dll"), overwrite: true);
            var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(rulesPath));
            var info = new ModInfo(new Halfling.IO.AbsolutePath(dir), ModInstallSource.User, null, reader, false);
            return new Mod(info, root, enabled: enabled, compatible: compatible);
        }

        var pinnedMod = MakeWave3Mod("w3-pinned", Entry.Id, "Pinned Mod", enabled: true, compatible: true, addDll: false, addLogo: false);
        var disabledNormal = MakeWave3Mod("w3-disable", "w3.disable", "Disable Me", enabled: true, compatible: true, addDll: false, addLogo: false);
        var uncheckedCompat = MakeWave3Mod("w3-uncompat", "w3.uncompat", "Old Disabled Mod", enabled: false, compatible: false, addDll: false, addLogo: false);
        var logoMod = MakeWave3Mod("w3-logo", "w3.logo", "Wide Logo Mod", enabled: true, compatible: true, addDll: false, addLogo: true);
        var w3Deck = new Deck(root, [pinnedMod, disabledNormal, uncheckedCompat, logoMod], [pinnedMod.Folder, disabledNormal.Folder, logoMod.Folder]);
        var w3Dlg = new DeckDialog(w3Deck);
        _ = App.Director.PushState(w3Dlg);
        try
        {
            w3Dlg.RootWidget.Triggers.Clear();
            typeof(DialogBase).GetMethod("PushedDelayed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w3Dlg, null);
            w3Dlg.Input();
            T WField<T>(string n) => (T)typeof(DeckDialog).GetField(n, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(w3Dlg)!;
            var wList = WField<ScrollBox>("list");
            var wDetails = WField<ScrollBox>("details");
            var wWin = WField<WindowBox>("window");

            (Button Btn, WidgetTextRenderer Tag, StaticWidget Dot) RowOf(string name)
            {
                var row = wList.Children.OfType<SimpleBox>().Single(r => r.Children.OfType<Button>().Any(b => b is not ToggleButton && b.Text == name));
                var btn = row.Children.OfType<Button>().Single(b => b is not ToggleButton);
                var tag = btn.Components.OfType<WidgetTextRenderer>().Single(t => t != btn.StateNormalTextRenderer && t != btn.StateHighlightedTextRenderer && t != btn.StatePressedTextRenderer && t != btn.StateDisabledTextRenderer);
                var dot = row.Children.OfType<StaticWidget>().Single();
                return (btn, tag, dot);
            }

            // Pinned mod has no noisy "固定" text badge and resists double-click
            var pinnedRow = RowOf(pinnedMod.DisplayName);
            Check(!pinnedRow.Tag.SelfActive && !pinnedRow.Dot.SelfActive,
                "pinned mod displays no noisy text badge or dot");
            pinnedRow.Btn.ClickController.InvokeDoubleClicked();
            Check(pinnedMod.On, "double-clicking pinned mod leaves it enabled");

            // Unchecked incompatible mod shows no red alarm badge while disabled
            var oldRow = RowOf("Old Disabled Mod");
            Check(!oldRow.Tag.SelfActive, "unchecked incompatible mod suppresses alarm badge until enabled");
            oldRow.Btn.ClickController.InvokeDoubleClicked();
            Check(uncheckedCompat.On && oldRow.Tag.SelfActive && oldRow.Tag.Text == L10n.T("ui.lists.badge.issues") &&
                oldRow.Tag.Color.R > 0.9f && oldRow.Tag.Color.G > 0.55f,
                "enabling incompatible mod shows amber Check badge");

            // Disabling a mod shows neutral change dot instead of red error text badge
            var disRow = RowOf("Disable Me");
            disRow.Btn.ClickController.InvokeDoubleClicked();
            Check(!disabledNormal.On && !disRow.Tag.SelfActive && disRow.Dot.SelfActive,
                "disabling a mod shows subtle neutral dot without red error text badge");

            // Wide Logo pre-computes scaled height on frame 0 without 240px jump
            RowOf("Wide Logo Mod").Btn.ClickController.InvokeClicked();
            w3Dlg.Input();
            var logoImg = wDetails.Children.OfType<Image>().Single();
            float expectedLogoH = DeckDialog.ComputeIntroLogoHeight(new Vector2(800f, 240f), 360f);
            Check(Math.Abs(expectedLogoH - 108f) < 0.5f &&
                Math.Abs(DeckDialog.ComputeIntroLogoHeight(new Vector2(200f, 120f), 360f) - 120f) < 0.5f &&
                (logoImg.Sprite.DesiredSize.X <= 0f || logoImg.Height < 200f),
                $"wide 800x240 logo pre-scales height immediately to fit details pane (formula={expectedLogoH:F1}px, actual={logoImg.Height:F1}px)");

            // Narrow window (<720px) auto-collapses sidebar, preserves desired detailsSplit, and keeps listTitle readable
            w3Dlg.SetDetailsSplit(0.64f);
            wWin.Size = new Vector2(680f, 440f);
            w3Dlg.Input();
            Check(WField<bool>("sidebarAutoCollapsed") && !WField<ScrollBox>("presets").SelfActive &&
                Math.Abs(w3Dlg.CaptureUiState().DetailsSplit!.Value - 0.64f) < 0.001f &&
                WField<Label>("listTitle").ScreenRect.Width >= 60f,
                "narrow window auto-collapses sidebar without corrupting persisted detailsSplit or crushing listTitle");

            // Scroll restoration via ScrollBarsRefreshed & manual scroll clears pendingListScroll
            typeof(DeckDialog).GetField("pendingListScroll", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(w3Dlg, 120f);
            wList.VerticalScrollBar.MaxValue = 300f;
            wList.VerticalScrollBar.Value = 45f; // user manually scrolls -> clears pendingListScroll
            Check(typeof(DeckDialog).GetField("pendingListScroll", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(w3Dlg) == null,
                "manual user scroll clears pendingListScroll so progressive hydration never hijacks scroll position");
            typeof(DeckDialog).GetField("pendingListScroll", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(w3Dlg, 120f);
            typeof(DeckDialog).GetMethod("TryApplyPendingListScroll", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w3Dlg, null);
            Check(Math.Abs(wList.VerticalScrollBar.Value - 120f) < 1f &&
                typeof(DeckDialog).GetField("pendingListScroll", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(w3Dlg) == null,
                "TryApplyPendingListScroll restores saved scroll once MaxValue is ready and consumes pending offset");
        }
        finally
        {
            App.Director.PopState(w3Dlg);
        }
    }

    private static void CheckWave4UiRegressions(string area)
    {
        string root = Path.Combine(area, "wave4-regressions");
        Directory.CreateDirectory(root);

        Mod MakeWave4Mod(string folderName, string id, string name, bool enabled, bool compatible)
        {
            string dir = Directory.CreateDirectory(Path.Combine(area, folderName)).FullName;
            string rulesPath = Path.Combine(dir, "mod.rules");
            File.WriteAllText(rulesPath, $"ID = {id}\nName = \"{name}\"\nVersion = \"1.0\"\nAuthor = \"Tester\"\n");
            var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(rulesPath));
            var info = new ModInfo(new Halfling.IO.AbsolutePath(dir), ModInstallSource.User, null, reader, false);
            return new Mod(info, root, enabled: enabled, compatible: compatible);
        }

        // 1. UpdateStatus keeps detailTitle fixed, reports AutoTrust/RestartPending/noChanges in status, and counts DeclarativeRules.Diagnostics
        // 2. ShowIssues uses banner for 0 issues and single ScrollableDialog for >5 issues (including DeclarativeRules.Diagnostics)
        // 3. Finish merges incompatible-version warning into one ThreeButtonDialog and omits zero-count summary parts
        DeclarativeRules.ClearDiagnosticsForTests();
        var restartPendingProp = typeof(Apply).GetProperty("RestartPending", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        bool prevRestartPending = (bool)restartPendingProp.GetValue(null)!;
        restartPendingProp.SetValue(null, false);
        var okMod = MakeWave4Mod("w4-ok", "w4.ok", "Clean Mod", enabled: true, compatible: true);
        var cleanDeck = new Deck(root, [okMod], [okMod.Folder]);
        var cleanDlg = new DeckDialog(cleanDeck);
        _ = App.Director.PushState(cleanDlg);
        try
        {
            T F<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cleanDlg)!;
            var updateStatus = typeof(DeckDialog).GetMethod("UpdateStatus", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var showIssues = typeof(DeckDialog).GetMethod("ShowIssues", BindingFlags.Instance | BindingFlags.NonPublic)!;

            Check(F<Label>("detailTitle").Text == L10n.T("ui.action.details.title") &&
                F<Button>("status").Text == L10n.T("ui.action.status.noChanges"),
                "clean deck shows fixed details heading and concise no-changes status");

            restartPendingProp.SetValue(null, true);
            updateStatus.Invoke(cleanDlg, null);
            Check(F<Label>("detailTitle").Text == L10n.T("ui.action.details.title") &&
                F<Button>("status").Text == L10n.T("ui.action.details.restartPending"),
                "RestartPending state displays in bottom status bar while keeping details heading fixed");
            restartPendingProp.SetValue(null, false);
            updateStatus.Invoke(cleanDlg, null);

            ((Task)showIssues.Invoke(cleanDlg, null)!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Check(App.Director.PeekState() == cleanDlg &&
                F<SimpleBox>("bannerDock").SelfActive &&
                F<Label>("bannerLabel").Text == L10n.T("ui.action.issues.none"),
                "ShowIssues with 0 issues shows non-blocking success banner instead of modal");
        }
        finally
        {
            restartPendingProp.SetValue(null, prevRestartPending);
            App.Director.PopState(cleanDlg);
        }

        // Verify committed AutoTrust shows warning in bottom status bar while keeping detailTitle fixed
        string atRoot = Path.Combine(root, "w4-autotrust-root");
        Options.Write(atRoot, Entry.Id, new() { [Mod.AutoTrustKey] = "true" });
        string atModDir = Directory.CreateDirectory(Path.Combine(area, "w4-autotrust-mgr")).FullName;
        string atRules = Path.Combine(atModDir, "mod.rules");
        File.WriteAllText(atRules, $"ID = {Entry.Id}\nName = \"ModDeck\"\nVersion = \"1.0\"\nAuthor = \"Tester\"\n");
        File.WriteAllText(Path.Combine(atModDir, "moddeck.json"), """{"options":[{"key":"autoTrustAll","kind":"bool","default":false}]}""");
        var atInfo = new ModInfo(new Halfling.IO.AbsolutePath(atModDir), ModInstallSource.User, null,
            new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(atRules)), false);
        var atMod = new Mod(atInfo, atRoot, enabled: true, compatible: true);
        var atDeck = new Deck(atRoot, [atMod], [atMod.Folder]);
        var atDlg = new DeckDialog(atDeck);
        _ = App.Director.PushState(atDlg);
        try
        {
            T F<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(atDlg)!;
            Check(atDeck.AutoTrust && !atDeck.Dirty &&
                F<Label>("detailTitle").Text == L10n.T("ui.action.details.title") &&
                F<Button>("status").Text == L10n.T("ui.action.details.autoTrust"),
                "AutoTrust state displays in bottom status bar while keeping details heading fixed");
        }
        finally
        {
            App.Director.PopState(atDlg);
        }

        var incompatMods = Enumerable.Range(0, 6)
            .Select(i => MakeWave4Mod($"w4-inc-{i}", $"w4.inc.{i}", $"Legacy Mod {i}", enabled: true, compatible: false))
            .ToArray();
        var issueDeck = new Deck(root, incompatMods, incompatMods.Select(m => m.Folder).ToHashSet());
        var recordDiag = typeof(DeclarativeRules).GetMethod("RecordDiagnostic", BindingFlags.Static | BindingFlags.NonPublic)!;
        DeclarativeRules.ClearDiagnosticsForTests();
        recordDiag.Invoke(null, ["w4.diag: invalid declarative target"]);
        var issueDlg = new DeckDialog(issueDeck);
        _ = App.Director.PushState(issueDlg);
        try
        {
            T F<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(issueDlg)!;
            int expectedGearIssues = issueDeck.Issues.Count + issueDeck.Invalid.Count +
                (F<bool>("yamlDisconnected") ? 1 : 0) + Entry.MultiplayerPatchWarnings.Count + 1;
            Check(F<Button>("moreButton").ToolTips.Text == L10n.P("ui.action.settings.issues", expectedGearIssues, expectedGearIssues),
                "settings gear tooltip includes DeclarativeRules.Diagnostics in total issue count");

            var showIssues = typeof(DeckDialog).GetMethod("ShowIssues", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var issuesTask = (Task)showIssues.Invoke(issueDlg, null)!;
            var issuesScroll = App.Director.PeekState() as ScrollableDialog;
            Check(issuesScroll != null && issuesScroll.ItemsBox.Children.Count == expectedGearIssues + 6,
                "ShowIssues with >5 issues opens a single ScrollableDialog without Chunk(5) pagination");
            string joinedIssues = string.Join("\n", issuesScroll!.ItemsBox.GetChainedWidgets(true).OfType<Label>().Select(l => l.Text));
            Check(joinedIssues.Contains("w4.diag: invalid declarative target") && joinedIssues.Contains("Legacy Mod 5"),
                "ScrollableDialog lists DeclarativeRules.Diagnostics alongside all incompatible mods");
            issuesScroll.PrimaryButton.ClickController.InvokeClicked();
            issuesTask.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Check(App.Director.PeekState() == issueDlg, "closing ScrollableDialog returns cleanly to DeckDialog");
        }
        finally
        {
            DeclarativeRules.ClearDiagnosticsForTests();
            App.Director.PopState(issueDlg);
        }

        // Finish merges incompatible warning into single ThreeButtonDialog and omits zero counts
        var newIncompat = MakeWave4Mod("w4-finish-inc", "w4.finish.inc", "Old Mod X", enabled: false, compatible: false);
        var finishDeck = new Deck(root, [newIncompat], []);
        finishDeck.Toggle(newIncompat, true);
        var finishDlg = new DeckDialog(finishDeck);
        _ = App.Director.PushState(finishDlg);
        try
        {
            var finishMethod = typeof(DeckDialog).GetMethod("Finish", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var finishTask = (Task)finishMethod.Invoke(finishDlg, [false])!;
            var confirmDlg = App.Director.PeekState() as ThreeButtonDialog;
            Check(confirmDlg != null &&
                confirmDlg.MessageLabel.Text.Contains(L10n.T("ui.action.finish.incompatibleNote", "Old Mod X")) &&
                confirmDlg.MessageLabel.Text.Contains(L10n.P("ui.action.finish.enabledPart", 1, 1)) &&
                !confirmDlg.MessageLabel.Text.Contains(L10n.P("ui.action.finish.disabledPart", 0, 0)) &&
                !confirmDlg.MessageLabel.Text.Contains(L10n.P("ui.action.finish.editedPart", 0, 0)),
                "Finish merges incompatible warning into single ThreeButtonDialog and omits zero-count summary parts");
            confirmDlg!.Option3Button.ClickController.InvokeClicked();
            finishTask.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Check(App.Director.PeekState() == finishDlg, "canceling Finish keeps DeckDialog open");
        }
        finally
        {
            App.Director.PopState(finishDlg);
        }

        // 4. UiState.SaveDebounced coalescing + FlushPending + corrupt JSON graceful fallback
        string uiStateDir = Directory.CreateDirectory(Path.Combine(root, "uistate-debounce")).FullName;
        var s1 = new UiStateData(SidebarOpen: true, SidebarSplit: 0.22f, DetailsSplit: 0.58f, ProfileOrder: "Name", ModFilter: "All");
        var s2 = new UiStateData(SidebarOpen: false, SidebarSplit: 0.26f, DetailsSplit: 0.64f, ProfileOrder: "Modified", ModFilter: "Enabled");
        UiState.SaveDebounced(uiStateDir, s1, delayMs: 120);
        UiState.SaveDebounced(uiStateDir, s2, delayMs: 120);
        UiState.FlushPending(uiStateDir);
        var loadedState = UiState.Load(uiStateDir);
        Check(loadedState.SidebarOpen == false &&
            Math.Abs((loadedState.DetailsSplit ?? 0f) - 0.64f) < 0.001f &&
            loadedState.ModFilter == "Enabled" &&
            Directory.GetFiles(uiStateDir, "*.tmp").Length == 0,
            "UiState.SaveDebounced coalesces updates and FlushPending writes atomically with no leftover temp files");
        File.WriteAllText(Path.Combine(uiStateDir, "ui-state.json"), "{corrupt json");
        var fallbackState = UiState.Load(uiStateDir);
        Check(fallbackState.SidebarOpen == null && fallbackState.DetailsSplit == null,
            "UiState.Load degrades gracefully on corrupt ui-state.json without throwing");

        // 5. DeckDialog.RunOnStaThreadAsync timeout observes late thread exception without UnobservedTaskException
        int unobservedCount = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, args) =>
        {
            if (args.Exception.InnerExceptions.Any(e => e.Message == "w4-late-sta-boom"))
                Interlocked.Increment(ref unobservedCount);
        };
        TaskScheduler.UnobservedTaskException += onUnobserved;
        try
        {
            Expect<TimeoutException>(() => DeckDialog.RunOnStaThreadAsync(() =>
            {
                Thread.Sleep(100);
                throw new InvalidOperationException("w4-late-sta-boom");
            }, timeoutMs: 25).GetAwaiter().GetResult(), "RunOnStaThreadAsync times out cleanly when STA action blocks");
            Thread.Sleep(160);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check(unobservedCount == 0, "timed-out RunOnStaThreadAsync observes late STA faults with zero UnobservedTaskException");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
    }
}
