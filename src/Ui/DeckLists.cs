using System.Globalization;
using Cosmoteer.Gui;
using Cosmoteer.Mods;
using Cosmoteer.Steamworks;
using Halfling;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Gui;
using Halfling.Gui.Components.Graphics;
using Halfling.Gui.Components.Input;
using Halfling.Gui.Components.Rects;
using Halfling.Gui.Dialogs;
using Halfling.Platforms;

namespace ModDeck;

internal sealed partial class DeckDialog
{
    private void Refresh(bool resetScroll = false)
    {
        ApplyBarStyle();
        DrawProfiles();
        DrawList(resetScroll);
        DrawDetails(resetScroll);
        UpdateStatus();
    }

    private enum ProfileSort { Modified, NameAscending, NameDescending, CountDescending, CountAscending }
    private static readonly ProfileSort[] ProfileSorts = Enum.GetValues<ProfileSort>();
    private ProfileSort profileOrder = ProfileSort.Modified;
    private List<Profile>? cachedProfiles;
    private readonly Dictionary<Profile, (bool Active, Button Card, SimpleBox? Actions)> profileRows = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Widget> syncKeep = new(ReferenceEqualityComparer.Instance);
    private Label? profilesEmptyLabel, profilesInvalidLabel, listEmptyLabel;
    private Button? listClearButton;
    private ToggleButton? detailsEnableToggle;
    private Label? detailsEnableHintLabel;
    private Action<string?>? activeSyncOptionStates;
    private string? cachedProfilesSearch;
    private ProfileSort cachedProfilesOrder;
    private string? cachedProfilesLang;
    private List<Profile>? cachedProfilesSource;
    private List<Profile> cachedVisibleProfiles = [];

    private static string SortLabel(ProfileSort value) => L10n.T(value switch
    {
        ProfileSort.NameAscending => "ui.lists.sort.nameAscending",
        ProfileSort.NameDescending => "ui.lists.sort.nameDescending",
        ProfileSort.CountDescending => "ui.lists.sort.countDescending",
        ProfileSort.CountAscending => "ui.lists.sort.countAscending",
        _ => "ui.lists.sort.modified"
    });

    private static string FilterLabel(ModFilter value) => L10n.T(value switch
    {
        ModFilter.Enabled => "ui.lists.filter.enabled",
        ModFilter.Disabled => "ui.lists.filter.disabled",
        ModFilter.Changed => "ui.lists.filter.changed",
        ModFilter.Configurable => "ui.lists.filter.configurable",
        ModFilter.Yaml => "ui.lists.filter.yaml",
        ModFilter.Pending => "ui.lists.filter.pending",
        ModFilter.Workshop => "ui.lists.filter.workshop",
        ModFilter.Local => "ui.lists.filter.local",
        ModFilter.BuiltIn => "ui.lists.filter.builtIn",
        ModFilter.Issues => "ui.lists.filter.issues",
        _ => "ui.lists.filter.all"
    });

    // Leave retained widgets attached. In particular this keeps focus, mouse state
    // and scroll position intact when only the selected row changes.
    private void SyncRows(ScrollBox pane, List<Widget> rows)
    {
        var children = pane.Children;
        int first = 0;
        while (first < children.Count && first < rows.Count && children[first] == rows[first]) first++;
        if (first < children.Count)
        {
            syncKeep.Clear();
            for (int i = first; i < rows.Count; i++) syncKeep.Add(rows[i]);
            for (int i = children.Count - 1; i >= first; --i)
                if (!syncKeep.Contains(children[i])) children.RemoveAt(i);
            syncKeep.Clear();
        }
        for (int i = first; i < rows.Count; i++)
        {
            if (i < children.Count && children[i] == rows[i]) continue;
            if (rows[i].Parent == null) children.Insert(i, rows[i]);
            else children.MoveChild(rows[i], i);
        }
    }

    private List<Profile> VisibleProfiles()
    {
        string query = profileSearch.Text;
        string lang = L10n.Language;
        if (ReferenceEquals(cachedProfilesSource, deck.Profiles) &&
            cachedProfilesOrder == profileOrder &&
            ReferenceEquals(cachedProfilesLang, lang) &&
            string.Equals(cachedProfilesSearch, query, StringComparison.Ordinal))
            return cachedVisibleProfiles;

        var words = L10n.SplitSearchWords(query);
        IEnumerable<Profile> matches = words.Length == 0
            ? deck.Profiles
            : deck.Profiles.Where(p => words.All(w => L10n.Contains(p.Name, w)));
        var names = L10n.StringComparer;
        cachedVisibleProfiles = (profileOrder switch
        {
            ProfileSort.NameAscending => matches.OrderBy(p => p.Name, names),
            ProfileSort.NameDescending => matches.OrderByDescending(p => p.Name, names),
            ProfileSort.CountDescending => matches.OrderByDescending(deck.ProfileCount).ThenBy(p => p.Name, names),
            ProfileSort.CountAscending => matches.OrderBy(deck.ProfileCount).ThenBy(p => p.Name, names),
            _ => matches.OrderByDescending(p => p.ModifiedUtc).ThenBy(p => p.Name, names)
        }).ToList();
        cachedProfilesSource = deck.Profiles;
        cachedProfilesOrder = profileOrder;
        cachedProfilesLang = lang;
        cachedProfilesSearch = query;
        return cachedVisibleProfiles;
    }

    private void DrawProfiles(bool resetScroll = false)
    {
        resetScroll |= profileSearchPending;
        profileSearchPending = false;
        float offset = presets.VerticalScrollBar.Value;
        if (cachedProfiles != deck.Profiles)
        {
            cachedProfiles = deck.Profiles;
            profileRows.Clear();
            cachedProfilesSource = null;
        }
        Hint(sortButton, L10n.T("ui.lists.profiles.sortHint", SortLabel(profileOrder)));
        var visible = VisibleProfiles();
        var rows = new List<Widget>(visible.Count + 3);
        for (int i = 0; i < visible.Count; i++)
        {
            var p = visible[i];
            bool active = deck.Active == p.Name;
            if (!profileRows.TryGetValue(p, out var cache))
            {
                int count = deck.ProfileCount(p);
                var b = AsyncBtn(L10n.P("ui.lists.profiles.card", count, p.Name, count), () => SelectProfile(p), active ? Style.Okay : Style.Flat, true);
                ForEachTextState(b, r => r.Padding = new Borders(10, 2, 10, 2));
                Hint(b, L10n.P("ui.lists.profiles.selectHint", count, p.Name, count));
                b.Height = 56;
                SimpleBox? actions = null;
                if (active)
                {
                    actions = Row(32);
                    Place(actions, AsyncBtn(L10n.T("ui.lists.actions.overwrite"), () => Replace(p)), 0, 55);
                    Place(actions, AsyncBtn(L10n.T("ui.lists.actions.delete"), () => Delete(p), Style.Bad), 55, 45);
                }
                profileRows[p] = cache = (active, b, actions);
            }
            else if (cache.Active != active)
            {
                ApplyButtonSurface(cache.Card, active ? Style.Okay : Style.Flat);
                SimpleBox? actions = cache.Actions;
                if (active && actions == null)
                {
                    actions = Row(32);
                    Place(actions, AsyncBtn(L10n.T("ui.lists.actions.overwrite"), () => Replace(p)), 0, 55);
                    Place(actions, AsyncBtn(L10n.T("ui.lists.actions.delete"), () => Delete(p), Style.Bad), 55, 45);
                }
                else if (!active) actions = null;
                profileRows[p] = cache = (active, cache.Card, actions);
            }
            rows.Add(cache.Card);
            if (cache.Actions != null) rows.Add(cache.Actions);
        }
        if (deck.Profiles.Count == 0 || rows.Count == 0)
        {
            string msg = L10n.T(deck.Profiles.Count == 0 ? "ui.lists.profiles.empty" : "ui.lists.profiles.noMatches");
            profilesEmptyLabel ??= MakeWrappedLabel(msg, 15, 0);
            profilesEmptyLabel.Text = msg;
            rows.Add(profilesEmptyLabel);
        }
        if (deck.Invalid.Count > 0)
        {
            string msg = L10n.P("ui.lists.profiles.invalid", deck.Invalid.Count, deck.Invalid.Count);
            profilesInvalidLabel ??= MakeWrappedLabel(msg, 14, -1);
            profilesInvalidLabel.Text = msg;
            rows.Add(profilesInvalidLabel);
        }
        SyncRows(presets, rows);
        presets.VerticalScrollBar.Value = resetScroll ? 0 : offset;
    }

    private static Label MakeWrappedLabel(string text, int size, int tone)
    {
        var label = TextLine(text, size, tone);
        label.TextRenderer.OversizeMode = Halfling.Graphics.Text.OversizeMode.Wrap;
        label.TextRenderer.Padding = new Borders(2, 0, 2, 0);
        label.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
        return label;
    }

    private static bool Problem(Mod m) => !m.Compatible || m.Problem != null || m.ScanError != null || m.RequiresNewerModDeck;

    private int PendingCount(Mod m)
    {
        if (trust == null || !m.IsYamlMod) return 0;
        int count = 0;
        var libs = m.Libraries;
        for (int i = 0; i < libs.Length; i++)
        {
            var f = libs[i];
            if (!trust.Trusted(m, f) && !deck.Approved.Contains(f)) count++;
        }
        return count;
    }

    private IEnumerable<Mod> VisibleMods()
    {
        var words = L10n.SplitSearchWords(search.Text);
        bool automatic = filter == ModFilter.Changed && deck.AutoTrust;
        var all = deck.All;
        for (int i = 0; i < all.Count; i++)
        {
            var m = all[i];
            if (!m.Matches(words)) continue;
            bool include = filter switch
            {
                ModFilter.All => true,
                ModFilter.Enabled => m.On,
                ModFilter.Disabled => !m.On,
                ModFilter.Changed => m.On != m.WasOn || (m.On && (m.Edited || automatic && PendingCount(m) > 0)) || HasApproval(m),
                ModFilter.Configurable => m.Specs.Length != 0,
                ModFilter.Yaml => m.IsYamlMod,
                ModFilter.Pending => PendingCount(m) > 0,
                ModFilter.Workshop => m.Info.InstallSource == ModInstallSource.Workshop,
                ModFilter.Local => m.Info.InstallSource == ModInstallSource.User,
                ModFilter.BuiltIn => m.Info.InstallSource == ModInstallSource.BuiltIn,
                ModFilter.Issues => Problem(m),
                _ => false
            };
            if (include) yield return m;
        }
    }

    private bool HasApproval(Mod m)
    {
        if (deck.Approved.Count == 0 || m.Libraries.Length == 0) return false;
        for (int i = 0; i < m.Libraries.Length; i++)
            if (deck.Approved.Contains(m.Libraries[i])) return true;
        return false;
    }

    private void MoreMenu()
    {
        var menu = new ContextMenu();
        menu.AddItem(FirstOpen.ReturnItem, null, (_, _) => Run(() => Finish(true)));
        if (loading) { ShowMenu(menu, moreButton, right: true); return; }
        menu.AddItem(L10n.T("ui.lists.menu.managerOptions"), null, (_, _) => Guard(() =>
        {
            var prev = selected;
            selected = deck.All.FirstOrDefault(m => m.Id == Entry.Id && m.Pinned);
            if (selected != null) { selected.ConfigExpanded = true; selected.IntroExpanded = false; }
            UpdateSelectionRows(prev, selected);
            DrawDetails(true);
        }));
        menu.AddItem(L10n.T("ui.lists.menu.reloadMods"), null, (_, _) => Run(Reload));
        menu.AddItem(L10n.T("ui.lists.menu.checkConfigLibraries"), null, (_, _) => Run(ShowIssues));
        if (Apply.RestartPending) menu.AddItem(L10n.T("ui.lists.menu.restartGame"), null, (_, _) => Run(RestartSaved));
        var mod = selected;
        string workshop = mod?.Info.InstallSource switch
        {
            ModInstallSource.User => L10n.T("ui.lists.menu.uploadWorkshop"),
            ModInstallSource.Workshop => L10n.T("ui.lists.menu.openWorkshop"),
            _ => L10n.T("ui.lists.menu.workshop")
        };
        var item = menu.AddItem(workshop, DeckImages.Steam, (_, _) => Guard(() => OpenWorkshop(mod)));
        Hint(item, mod == null ? L10n.T("ui.lists.menu.workshopHint") : $"{workshop} · {mod.DisplayName}");
        menu.AddItem(L10n.T("ui.lists.menu.help"), null, (_, _) => Run(Help));
        ShowMenu(menu, moreButton, right: true);
    }

    internal static (string WebUrl, string SteamUrl) WorkshopPageUrls(ulong id) =>
        ($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}", $"steam://url/CommunityFilePage/{id}");

    internal static (string WebUrl, string SteamUrl) WorkshopBrowseUrls(uint appId) =>
        ($"https://steamcommunity.com/workshop/browse?appid={appId}&requiredtags%5B%5D=Mods", $"steam://url/SteamWorkshopPage/{appId}");

    internal static void OpenWorkshopLink(string webUrl, string steamUrl, bool overlayEnabled,
        Action<string> openOverlay, Action<string> shellExecute)
    {
        if (overlayEnabled)
        {
            openOverlay(webUrl);
            return;
        }
        try { shellExecute(steamUrl); }
        catch { shellExecute(webUrl); }
    }

    private static void OpenWorkshop(Mod? mod)
    {
        if (!Steam.IsInitialized) throw new InvalidOperationException(L10n.T("ui.lists.errors.steamUnavailable"));
        if (mod?.Info.InstallSource == ModInstallSource.User)
        {
            string link = Path.Combine(mod.Folder.ToString(), ".workshop");
            if (File.Exists(link)) WorkshopId(File.ReadAllText(link).Trim());
            _ = App.Director.PushState(new WorkshopUploaderDialog(mod.Info));
        }
        else if (mod?.Info.InstallSource == ModInstallSource.Workshop)
        {
            ulong id = WorkshopId(string.IsNullOrWhiteSpace(mod.Info.SteamID) ? mod.Folder.Filename : mod.Info.SteamID);
            var (webUrl, steamUrl) = WorkshopPageUrls(id);
            OpenWorkshopLink(webUrl, steamUrl, Steamworks.SteamUtils.IsOverlayEnabled(),
                url => Steamworks.SteamFriends.ActivateGameOverlayToWebPage(url), Util.ShellExecute);
        }
        else
        {
            var (webUrl, steamUrl) = WorkshopBrowseUrls(Steam.AppID.m_AppId);
            OpenWorkshopLink(webUrl, steamUrl, Steamworks.SteamUtils.IsOverlayEnabled(),
                url => Steamworks.SteamFriends.ActivateGameOverlayToWebPage(url), Util.ShellExecute);
        }
    }

    internal static ulong WorkshopId(string? value)
    {
        if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id != 0) return id;
        throw new InvalidDataException(L10n.T("ui.lists.errors.invalidWorkshopId"));
    }

    private void SortMenu()
    {
        var menu = new ContextMenu();
        foreach (ProfileSort mode in ProfileSorts)
            menu.AddItem((profileOrder == mode ? "✓  " : "") + SortLabel(mode), null, (_, _) => Guard(() =>
            {
                profileOrder = mode;
                pendingPresetsScroll = null;
                DrawProfiles(true);
                SaveUiStateNow();
            }));
        ShowMenu(menu, sortButton, right: true);
    }

    private void PresetMenu()
    {
        var menu = new ContextMenu();
        if (deck.Previous is { } previous)
        {
            var undo = menu.AddItem(L10n.T("ui.lists.profiles.restorePrevious"), null, (_, _) => Run(() => SelectProfile(previous, keepActive: false)));
            Hint(undo, L10n.T("ui.lists.profiles.restorePreviousHint"));
        }
        menu.AddItem(L10n.T("ui.lists.profiles.copyClipboard"), null, (_, _) => Run(CopyPresetToClipboard));
        menu.AddItem(L10n.T("ui.lists.profiles.importClipboard"), null, (_, _) => Run(ImportPresetFromClipboard));
        menu.AddItem(L10n.T("ui.lists.profiles.openFolder"), null, (_, _) => Guard(() =>
        {
            Directory.CreateDirectory(deck.Store.Folder);
            Util.ShellExecute(deck.Store.Folder);
        }));
        menu.AddItem(L10n.T("ui.lists.profiles.reload"), null, (_, _) => Guard(() =>
        {
            deck.ReloadProfiles();
            CatalogCache.Game.MarkUserDataDirty();
            DrawProfiles();
            UpdateStatus();
        }));
        ShowMenu(menu, manageButton, above: true);
    }

    private void FilterMenu()
    {
        var menu = new ContextMenu();
        foreach (ModFilter item in Filters)
            menu.AddItem(FilterLabel(item), null, (_, _) => Guard(() =>
            {
                filter = item;
                filterButton.Text = FilterLabel(item) + "  ▾";
                pendingListScroll = null;
                DrawList(true);
                SaveUiStateNow();
            }));
        ShowMenu(menu, filterButton, right: true);
    }

    private void MarkVisible(bool on)
    {
        // A debounced query may not have replaced the visible rows yet.
        if (loading || listSearchPending) return;
        bool selectedWasOn = selected?.On ?? false;
        int skipped = deck.Mark(VisibleMods(), on);
        DrawList();
        if (selected != null && selected.On != selectedWasOn) SyncSelectedToggleState(selected);
        UpdateStatus();
        if (skipped > 0)
            ShowBanner(L10n.P("ui.lists.mods.duplicateCopiesSkipped", skipped, skipped),
                BannerTone.Warning, autoDismissSeconds: 5.0, key: "duplicate-copies");
    }

    private void SyncSelectedToggleState(Mod m)
    {
        if (m.IsYamlMod)
        {
            DrawDetails(false);
            return;
        }
        if (detailsEnableToggle != null)
        {
            if (detailsEnableToggle.IsSelected != m.On) detailsEnableToggle.IsSelected = m.On;
            Hint(detailsEnableToggle, m.Pinned ? L10n.T("ui.lists.details.pinnedEnabled") : L10n.T(m.On ? "ui.lists.details.disableHint" : "ui.lists.details.enable"));
        }
        if (detailsEnableHintLabel != null) detailsEnableHintLabel.SelfActive = !m.On;
        activeSyncOptionStates?.Invoke(null);
    }

    private bool CanUpdateRowInPlace() =>
        !listSearchPending &&
        filter is ModFilter.All or ModFilter.Configurable or ModFilter.Yaml or ModFilter.Workshop or ModFilter.Local or ModFilter.BuiltIn or ModFilter.Issues;

    private void Toggle(Mod m, bool on)
    {
        var previous = selected;
        List<Mod>? displaced = null;
        if (on && deck.MultipleSources.Contains(m.Id))
        {
            for (int i = 0; i < deck.All.Count; i++)
            {
                var other = deck.All[i];
                if (other != m && other.On && other.Id == m.Id)
                {
                    displaced ??= [];
                    displaced.Add(other);
                }
            }
        }
        deck.Toggle(m, on);
        bool changed = previous != m;
        selected = m;
        if (CanUpdateRowInPlace())
        {
            float height = deck.Compact ? 32 : 40;
            bool automatic = deck.AutoTrust;
            if (previous != null && previous != m && modRows.ContainsKey(previous)) ModRow(previous, height, automatic);
            if (modRows.ContainsKey(m)) ModRow(m, height, automatic);
            if (displaced != null)
                for (int i = 0; i < displaced.Count; i++)
                    if (modRows.ContainsKey(displaced[i])) ModRow(displaced[i], height, automatic);
            int selectedCount = deck.SelectedCount;
            listTitle.Text = L10n.P("ui.lists.mods.selectedCount", selectedCount, selectedCount);
        }
        else
        {
            DrawList();
        }
        if (changed) DrawDetails(true);
        else SyncSelectedToggleState(m);
        UpdateStatus();
    }

    private enum ChangeDot { None, Enabled, Disabled, Modified }

    private readonly record struct RowState(
        string Name,
        bool Selected,
        bool On,
        float Height,
        string Badge,
        int BadgeTone,
        ChangeDot Dot,
        string HintChange,
        string HintState);

    private sealed class ModRowView
    {
        public readonly SimpleBox Row;
        public readonly ToggleButton Check;
        public readonly Button Button;
        public readonly WidgetTextRenderer Tag;
        public readonly StaticWidget Dot;
        public readonly InnerRectProvider? IconBounds;
        public readonly InnerRectProvider? SourceBounds;
        public float LeftPad;
        public float RightPad;
        public RowState State;

        public ModRowView(SimpleBox row, ToggleButton check, Button button, WidgetTextRenderer tag, StaticWidget dot,
            InnerRectProvider? iconBounds, InnerRectProvider? sourceBounds, float leftPad, float rightPad, RowState state) =>
            (Row, Check, Button, Tag, Dot, IconBounds, SourceBounds, LeftPad, RightPad, State) =
            (row, check, button, tag, dot, iconBounds, sourceBounds, leftPad, rightPad, state);
    }

    private readonly Dictionary<Mod, ModRowView> modRows = [];

    private static string BuildRowHint(string name, string source, string change, string state)
    {
        string result = name;
        if (source.Length != 0) result += " · " + source;
        if (change.Length != 0) result += " · " + change;
        if (state.Length != 0) result += " · " + state;
        return result;
    }

    private static void LayoutModRowParts(ToggleButton check, Button button, float height)
    {
        // Keep checkbox at a fixed square width flush with the mod row button (zero dead gap).
        float checkW = Math.Clamp(height, 30f, 36f);
        check.AnchorRect = new Rect(0, 0, 0, 1);
        check.Rect = new Rect(2, 0, checkW, 0);
        button.AnchorRect = new Rect(0, 0, 1, 1);
        button.Rect = new Rect(checkW + 2, 0, -(checkW + 4), 0);
    }

    private static void UpdateRowDot(StaticWidget dotWidget, ChangeDot dot, bool hasBadge, float rightPad)
    {
        bool show = !hasBadge && dot != ChangeDot.None;
        dotWidget.SelfActive = show;
        if (!show) return;
        Color color = dot switch
        {
            ChangeDot.Enabled => DotEnabledColor,
            ChangeDot.Disabled => DotDisabledColor,
            _ => DotModifiedColor
        };
        PaintBox(dotWidget.NineSlice, color, Color.Zero, 0);
        dotWidget.AnchorRect = new Rect(1f, 0.5f, 0f, 0f);
        dotWidget.Rect = new Rect(-(rightPad + 8f), -3f, 6f, 6f);
    }

    private SimpleBox ModRow(Mod m, float height, bool automatic)
    {
        int pending = PendingCount(m);
        bool blockProblem = m.Problem != null || m.ScanError != null || m.RequiresNewerModDeck;
        bool showIssue = blockProblem || (!m.Compatible && m.On);
        bool awaitingTrust = m.On && pending > 0 && !automatic;
        bool autoTrustRisk = m.On && pending > 0 && automatic;

        string badge = showIssue ? L10n.T("ui.lists.badge.issues") :
            awaitingTrust ? L10n.T("ui.lists.badge.pendingTrust") :
            autoTrustRisk ? L10n.T("ui.lists.badge.autoTrust") : "";
        int badgeTone = (showIssue && blockProblem) || awaitingTrust ? -1 :
            (showIssue || autoTrustRisk) ? 2 : 0;

        ChangeDot dot = m.On != m.WasOn
            ? (m.On ? ChangeDot.Enabled : ChangeDot.Disabled)
            : m.On && m.Edited ? ChangeDot.Modified : ChangeDot.None;
        string hintChange = dot switch
        {
            ChangeDot.Enabled => L10n.T("ui.lists.badge.enabled"),
            ChangeDot.Disabled => L10n.T("ui.lists.badge.disabled"),
            ChangeDot.Modified => L10n.T("ui.lists.badge.modified"),
            _ => ""
        };
        bool showDot = badge.Length == 0 && dot != ChangeDot.None;
        var key = new RowState(m.DisplayName, selected == m, m.On, height, badge, badgeTone, dot, hintChange, badge);

        if (modRows.TryGetValue(m, out var view))
        {
            if (view.State == key) return view.Row;
            var prev = view.State;
            if (prev.Selected != key.Selected)
                ApplyButtonSurface(view.Button, key.Selected ? Style.Okay : Style.Flat);
            if (!string.Equals(prev.Name, key.Name, StringComparison.Ordinal))
                view.Button.Text = key.Name;
            if (prev.On != key.On && view.Check.IsSelected != key.On)
                view.Check.IsSelected = key.On;
            if (Math.Abs(prev.Height - key.Height) > 0.5f)
            {
                view.Row.Height = height;
                LayoutModRowParts(view.Check, view.Button, height);
                if (view.IconBounds != null)
                {
                    float iconSize = Math.Min(height - 6, 30);
                    view.IconBounds.InnerRectSize = new Vector2(iconSize);
                    view.LeftPad = iconSize + 13;
                }
                if (view.SourceBounds != null)
                {
                    float srcSize = Math.Min(height - 8, 24);
                    view.SourceBounds.InnerRectSize = new Vector2(srcSize);
                    view.RightPad = srcSize + 16;
                }
            }
            UpdateTag(view.Button, view.Tag, badge, badgeTone, view.LeftPad, view.RightPad, showDot);
            UpdateRowDot(view.Dot, dot, badge.Length != 0, view.RightPad);
            if (!string.Equals(prev.Name, key.Name, StringComparison.Ordinal) ||
                !string.Equals(prev.HintChange, key.HintChange, StringComparison.Ordinal) ||
                !string.Equals(prev.HintState, key.HintState, StringComparison.Ordinal))
                Hint(view.Button, BuildRowHint(key.Name, m.SourceLabel, hintChange, badge));
            view.State = key;
            return view.Row;
        }

        var row = Row(height);
        var check = new ToggleButton(ToggleButton.Style.Check) { IsSelected = m.On, SelfInputActive = !m.Pinned };
        Hint(check, m.Pinned ? L10n.T("ui.lists.mods.pinnedHint", FirstOpen.ReturnItem) : L10n.T("ui.lists.mods.toggleHint"));
        check.SelectionChanged += (_, _) =>
        {
            if (check.IsSelected == m.On) return;
            Guard(() => Toggle(m, check.IsSelected));
            if (check.IsSelected != m.On) check.IsSelected = m.On;
        };
        row.AddChild(check);
        var button = Btn(key.Name, () => SelectRow(m), key.Selected ? Style.Okay : Style.Flat, true);
        button.DoubleClicked += (_, _) => { if (!m.Pinned) Guard(() => Toggle(m, !m.On)); };
        var (leftPad, iconBounds) = pictures.Decorate(button, m, height);
        var (rightPad, sourceBounds) = pictures.SourceBadge(button, m, height);
        var tag = AttachTag(button, badge, badgeTone, leftPad, rightPad, showDot);
        Hint(button, BuildRowHint(key.Name, m.SourceLabel, hintChange, badge));
        LayoutModRowParts(check, button, height);
        row.AddChild(button);
        var dotWidget = new StaticWidget { SelfInputActive = false, InputBlockMode = InputBlockMode.Never };
        UpdateRowDot(dotWidget, dot, badge.Length != 0, rightPad);
        row.AddChild(dotWidget);
        modRows[m] = new ModRowView(row, check, button, tag, dotWidget, iconBounds, sourceBounds, leftPad, rightPad, key);
        return row;
    }

    private void UpdateSelectionRows(Mod? previous, Mod? current)
    {
        float height = deck.Compact ? 32 : 40;
        bool automatic = deck.AutoTrust;
        if (previous != null && modRows.ContainsKey(previous)) ModRow(previous, height, automatic);
        if (current != null && modRows.ContainsKey(current)) ModRow(current, height, automatic);
    }

    private void SelectRow(Mod m)
    {
        pendingListScroll = null;
        if (selected == m) return;
        var previous = selected;
        selected = m;
        UpdateSelectionRows(previous, m);
        DrawDetails(true);
    }

    internal void MoveSelectionBy(int delta)
    {
        if (delta == 0 || loading) return;
        var visible = VisibleMods().ToList();
        if (visible.Count == 0) return;
        int cur = selected == null ? -1 : visible.IndexOf(selected);
        int nextIdx = cur < 0
            ? (delta > 0 ? 0 : visible.Count - 1)
            : Math.Clamp(cur + delta, 0, visible.Count - 1);
        var target = visible[nextIdx];
        if (target == selected) return;
        SelectRow(target);
        if (modRows.TryGetValue(target, out var view))
            list.ScrollBarController.ScrollTo(view.Row.ScreenRect);
    }

    private void DrawList(bool resetScroll = false, int maxNewRows = int.MaxValue)
    {
        resetScroll |= listSearchPending;
        listSearchPending = false;
        float offset = list.VerticalScrollBar.Value;
        float height = deck.Compact ? 32 : 40;
        bool automatic = deck.AutoTrust;
        var rows = new List<Widget>(deck.All.Count + 2);
        int visibleCount = 0, created = 0;
        foreach (var m in VisibleMods())
        {
            bool exists = modRows.ContainsKey(m);
            if (!exists && created >= maxNewRows) break;
            if (!exists) created++;
            rows.Add(ModRow(m, height, automatic));
            visibleCount++;
        }
        if (visibleCount == 0)
        {
            string msg = L10n.T("ui.lists.mods.noMatches");
            listEmptyLabel ??= MakeWrappedLabel(msg, 15, 0);
            listEmptyLabel.Text = msg;
            listClearButton ??= Btn(L10n.T("ui.lists.mods.clearSearchFilter"), () =>
            {
                filter = ModFilter.All;
                filterButton.Text = FilterLabel(filter) + "  ▾";
                search.Text = "";
                pendingListScroll = null;
                DrawList(true);
                SaveUiStateNow();
            });
            listClearButton.Text = L10n.T("ui.lists.mods.clearSearchFilter");
            rows.Add(listEmptyLabel);
            rows.Add(listClearButton);
        }
        SyncRows(list, rows);
        markButton.SelfInputActive = unmarkButton.SelfInputActive = visibleCount > 0;
        int selectedCount = deck.SelectedCount;
        listTitle.Text = L10n.P("ui.lists.mods.selectedCount", selectedCount, selectedCount);
        Hint(listTitle, L10n.T("ui.lists.mods.countHint", visibleCount, deck.All.Count));
        list.VerticalScrollBar.Value = resetScroll ? 0 : offset;
    }

    private void OnDetailsToggleChanged()
    {
        if (applyingSavedUiState) return;
        DrawDetails(false);
        SaveUiStateNow();
    }

    private void DrawDetails(bool resetScroll = false)
    {
        float offset = details.VerticalScrollBar.Value;
        ResetInlineFocus();
        ClearSliderFocus();
        ClearFloatingDocks();
        pictures.ReleaseLargeLogo();
        detailsEnableToggle = null;
        detailsEnableHintLabel = null;
        activeSyncOptionStates = null;
        optionRows.Clear();
        details.Children.Clear();
        detailsToggle.SelfInputActive = aliasButton.SelfInputActive = folderButton.SelfInputActive = selected != null;
        workshopButton.SelfInputActive = selected != null && Steam.IsInitialized;
        if (selected is not { } m)
        {
            Hint(workshopButton, L10n.T("ui.lists.menu.workshopHint"));
            Paragraph(details, L10n.T("ui.lists.details.selectMod"), 17);
            return;
        }
        string wsAction = m.Info.InstallSource switch
        {
            ModInstallSource.User => L10n.T("ui.lists.menu.uploadWorkshop"),
            ModInstallSource.Workshop => L10n.T("ui.lists.menu.openWorkshop"),
            _ => L10n.T("ui.lists.menu.workshop")
        };
        Hint(workshopButton, $"{wsAction} · {m.DisplayName}");
        aliasButton.Text = L10n.T(m.Alias == "" ? "ui.lists.details.addAlias" : "ui.lists.details.editAlias");
        var identity = Row(32);
        var titleLabel = TextLine(m.DisplayName, 20, 1);
        titleLabel.AnchorRect = new Rect(0, 0, 1, 1);
        titleLabel.Rect = new Rect(2, 0, -40, 0);
        Hint(titleLabel, m.DisplayName);
        identity.AddChild(titleLabel);

        // Use Cosmoteer's native checkbox switch for mod enable/disable on the details header.
        var enableCheck = new ToggleButton(ToggleButton.Style.Check) { IsSelected = m.On, SelfInputActive = !m.Pinned };
        enableCheck.AnchorRect = new Rect(1, 0.5f, 0, 0);
        enableCheck.Rect = new Rect(-34, -16, 32, 32);
        Hint(enableCheck, m.Pinned ? L10n.T("ui.lists.details.pinnedEnabled") : L10n.T(m.On ? "ui.lists.details.disableHint" : "ui.lists.details.enable"));
        enableCheck.SelectionChanged += (_, _) =>
        {
            if (enableCheck.IsSelected == m.On) return;
            Guard(() => Toggle(m, enableCheck.IsSelected));
            if (enableCheck.IsSelected != m.On) enableCheck.IsSelected = m.On;
        };
        identity.AddChild(enableCheck);
        detailsEnableToggle = enableCheck;
        details.AddChild(identity);

        DrawMetadata(m);
        if (deck.MultipleSources.Contains(m.Id)) Paragraph(details, L10n.T("ui.lists.details.multipleCopies"), 14);
        if (!m.Compatible) Paragraph(details, L10n.T("ui.lists.details.compatibilityUnknown"), 15, -1);
        if (m.RequiresNewerModDeck) Paragraph(details, L10n.T("ui.lists.details.newerModDeckRequired", m.MinModDeckVersion!, ModDeckApi.Version), 15, -1);
        if (m.Problem != null) Paragraph(details, L10n.T("ui.lists.details.configUnavailable"), 15, -1);
        if (m.ScanError != null) Paragraph(details, L10n.T("ui.lists.details.libraryScanFailed"), 15, -1);
        DrawLibraries(m);
        DrawSections(m);
        details.VerticalScrollBar.Value = resetScroll ? 0 : offset;
    }

    private void DrawMetadata(Mod m)
    {
        var fields = new List<(string Label, string Value, bool Source)>(12);
        void Collect(string label, string? value, bool source = false)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields.Add((label, value, source));
        }

        Collect(L10n.T("ui.lists.metadata.version"), m.Info.Version);
        Collect(L10n.T("ui.lists.metadata.author"), m.Info.Author);
        Collect(L10n.T("ui.lists.metadata.source"), m.SourceLabel, source: true);
        if (detailsToggle.IsSelected)
        {
            if (m.Alias != "") Collect(L10n.T("ui.lists.metadata.originalName"), m.Name);
            Collect(L10n.T("ui.lists.metadata.modId"), m.Id);
            Collect(L10n.T("ui.lists.metadata.workshopId"), m.Info.SteamID);
            if (deck.MultipleSources.Contains(m.Id)) Collect(L10n.T("ui.lists.metadata.copyKey"), m.SourceKey);
            Collect(L10n.T("ui.lists.metadata.folder"), m.Folder.ToString());
            if (m.Id != Entry.Yaml) Collect(L10n.T("ui.lists.metadata.type"), m.Kind);
            if (!string.IsNullOrWhiteSpace(m.MinModDeckVersion)) Collect(L10n.T("ui.lists.metadata.minModDeck"), m.MinModDeckVersion);
        }

        var sourceIcon = pictures.Source(m.Info.InstallSource);
        float maxLabelW = 0f;
        for (int i = 0; i < fields.Count; i++)
        {
            float w = EstimateTextWidth(fields[i].Label, 14) + (fields[i].Source && sourceIcon != null ? 24 : 0);
            if (w > maxLabelW) maxLabelW = w;
        }
        int titleWidth = fields.Count == 0 ? 72 : (int)Math.Clamp(MathF.Ceiling(maxLabelW) + 8, 68, 92);

        for (int i = 0; i < fields.Count; i++)
        {
            var (label, value, source) = fields[i];
            var row = Row(25);
            var title = Place(row, TextLine(label, 14), 0, 0);
            title.TextRenderer.OversizeMode = Halfling.Graphics.Text.OversizeMode.Shrink;
            title.Width = titleWidth;
            if (source && sourceIcon is { } icon)
            {
                var image = Place(row, new Image(icon), 0, 0);
                image.Width = 18;
                image.Sprite.ScaleMode = SpriteScaleMode.FitMaintainAspect;
                title.Left += 22;
            }
            Place(row, ReadOnlyValue(value), 0, 100).Left = titleWidth + 8;
            details.AddChild(row);
        }

        if (!detailsToggle.IsSelected) return;
        if (m.Problem != null) Paragraph(details, m.Problem, 14, -1);
        if (m.ScanError != null) Paragraph(details, m.ScanError, 14, -1);
    }

    private TextEditField ReadOnlyValue(string text)
    {
        var field = new TextEditField(TextEditField.Style.SingleLine) { AutoEnableIME = false };
        var inner = field.InternalTextField;
        var textColor = profileTitle.TextRenderer.Color;
        void SetupText(WidgetTextRenderer renderer)
        {
            renderer.XmlFormatting = false;
            renderer.FontSize = 15;
            renderer.Color = textColor;
            renderer.BackgroundColor = Color.Zero;
        }
        SetupText(field.StateEnabledTextRenderer);
        SetupText(field.StateDisabledTextRenderer);
        field.NineSlice.Flags = NineSliceFlags.None;
        inner.StateNormalNineSlice.Flags = NineSliceFlags.None;
        inner.StateHighlightedNineSlice.Flags = NineSliceFlags.None;
        inner.StatePressedNineSlice.Flags = NineSliceFlags.None;
        inner.StateDisabledNineSlice.Flags = NineSliceFlags.None;
        inner.ComponentToggles.Remove(inner.TextEditController);
        inner.TextEditController.SelfActive = false;
        inner.ComponentToggles.Remove(inner.TextCaretRenderer);
        inner.TextCaretRenderer.SelfActive = false;
        field.ClipboardController.AllowCopy = true;
        field.ClipboardController.AllowPaste = false;
        field.Text = text;
        var click = new WidgetClickController(inner.InputStateController);
        click.DoubleClicked += (_, _) => field.TextSelection.SelectAll();
        inner.Components.Add(click);
        Hint(field, text);
        return field;
    }

    private async Task Rename(Mod m)
    {
        var name = await TwoButtonTextEntryDialog.Show(StringTools.EscapeForXml(L10n.T("ui.lists.alias.prompt", m.Name)),
            m.Alias, L10n.T("ui.lists.actions.save"), L10n.T("ui.lists.actions.cancel"), Deck.ValidAlias);
        if (name == null) return;
        deck.Rename(m, name);
        DrawList();
        DrawDetails(true);
    }

    private void DrawLibraries(Mod m)
    {
        string folder = m.Folder.ToString();
        if (m.Id == Entry.Yaml)
        {
            bool client = string.Equals(Entry.ClientLoaderFolder, folder, StringComparison.OrdinalIgnoreCase);
            Paragraph(details, L10n.T(client ? "ui.lists.libraries.clientLoader" : "ui.lists.libraries.loader"), 15, 1);
            return;
        }
        if (!m.IsYamlMod) return;
        Paragraph(details, L10n.T("ui.lists.libraries.title"), 16);
        int pending = PendingCount(m);
        if (trust == null) Paragraph(details, L10n.T("ui.lists.libraries.reviewInSettings", FirstOpen.ReturnItem), 14, -1);
        else if (pending != 0)
            Paragraph(details, L10n.T(!m.On ? "ui.lists.libraries.enableToReview" : deck.AutoTrust ?
                "ui.lists.libraries.autoTrustWarning" : "ui.lists.libraries.reviewWarning"), 14, -1);
        foreach (var lib in m.Libraries)
        {
            bool accepted = trust?.Trusted(m, lib) == true;
            bool staged = deck.Approved.Contains(lib);
            string path = Path.GetRelativePath(folder, lib.Path);
            var row = Row(32);
            Hint(Place(row, ReadOnlyValue(path), 0, 64), L10n.T("ui.lists.libraries.fileHint", path, lib.Digest));
            if (trust == null || accepted || !m.On || deck.AutoTrust && !staged)
            {
                var statusLabel = Place(row, TextLine(L10n.T(trust == null ? "ui.lists.libraries.unreviewed" : accepted ? "ui.lists.libraries.trusted" :
                    m.On ? "ui.lists.libraries.autoTrust" : "ui.lists.libraries.pendingTrust"), 14, accepted ? 1 : 0), 64, 36);
                statusLabel.TextRenderer.OversizeMode = Halfling.Graphics.Text.OversizeMode.Shrink;
            }
            else if (staged) Place(row, Btn(L10n.T("ui.lists.libraries.withdrawApproval"), () => { deck.Approved.Remove(lib); DrawList(); DrawDetails(); UpdateStatus(); }), 64, 36);
            else Place(row, AsyncBtn(L10n.T("ui.lists.libraries.trustFile"), () => Approve([(m, lib)])), 64, 36);
            details.AddChild(row);
        }
    }

    private async Task EditOption(Mod m, OptionSpec spec, Widget anchor)
    {
        if (!m.On || selected != m || !Options.IsOptionEffectivelyActive(spec, m.Specs, m.Values)) return;
        if (m.LocalOnly(spec.Key))
        {
            await m.ToggleAutoTrust(ConfirmAutoTrust);
            DrawList();
            DrawDetails();
            UpdateStatus();
            return;
        }
        string current = m.Values[spec.Key];
        if (spec.Kind == "choice")
        {
            PagedMenu(anchor, spec.Choices.Length, 0, i => (spec.Choices[i] == current ? "✓  " : "") + OptionChoiceLabel(m, spec, spec.Choices[i]),
                i =>
                {
                    if (activeSyncOptionStates != null && selected == m)
                        ApplyInPlaceChange(m, spec, spec.Choices[i], activeSyncOptionStates);
                    else
                    {
                        m.Set(spec, spec.Choices[i]);
                        DrawList();
                        DrawDetails();
                        UpdateStatus();
                    }
                });
            return;
        }
        string nextValue;
        if (spec.Kind == "bool") nextValue = current == "true" ? "false" : "true";
        else
        {
            string desc = OptionDescription(m, spec);
            string prompt = string.IsNullOrEmpty(desc) ? OptionLabel(m, spec) : $"{OptionLabel(m, spec)}\n{desc}";
            Predicate<string>? validator = null;
            if (spec.Kind == "number")
            {
                prompt += "\n" + L10n.T("ui.lists.options.range", Options.Format(spec.Min), spec.Unit, Options.Format(spec.Max), Options.Format(spec.Step));
                validator = s => Options.TryParseOptionNumber(spec, s, snapToBounds: false, out _);
            }
            string? result = await TwoButtonTextEntryDialog.Show(StringTools.EscapeForXml(prompt), current, L10n.T("ui.lists.actions.ok"), L10n.T("ui.lists.actions.cancel"), validator);
            if (result == null) return;
            nextValue = spec.Kind == "number" && Options.TryParseOptionNumber(spec, result, snapToBounds: false, out string normalized)
                ? normalized : result;
        }
        if (activeSyncOptionStates != null && selected == m)
            ApplyInPlaceChange(m, spec, nextValue, activeSyncOptionStates);
        else
        {
            m.Set(spec, nextValue);
            DrawList();
            DrawDetails();
            UpdateStatus();
        }
    }
}
