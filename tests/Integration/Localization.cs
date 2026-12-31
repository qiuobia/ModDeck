using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Cosmoteer;
using Cosmoteer.Gui;
using Cosmoteer.Localization;
using Cosmoteer.Mods;
using Halfling;
using Halfling.Geometry;
using Halfling.Gui;
using Halfling.Gui.Dialogs;
using Halfling.IO;
using Halfling.ObjectText;
using Halfling.Serialization.ObjectText;
using ModDeck;

internal static partial class Test
{
    private static void CheckLocalization(Mod sample, Mod local, Mod manager, string root)
    {
        CheckAllLocalizationTables();
        CheckPluralization();

        string? previousLanguage = Settings.Language;
        var previousCulture = CultureInfo.CurrentCulture;
        var dialog = new DeckDialog(new Deck(root, [new Mod(sample, true), new Mod(local, false), new Mod(manager, true)], [sample.Folder, manager.Folder]));
        var model = (Deck)typeof(DeckDialog).GetField("deck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        model.Profiles = [new("Zulu", [sample.Id, local.Id], new()), new("Alpha", [sample.Id], new())];
        _ = App.Director.PushState(dialog);
        // Activate dialog identically to Widgets.cs so AutoSize and ContextMenu positioning run under NullGraphics.
        dialog.RootWidget.Triggers.Clear();
        typeof(DialogBase).GetMethod("PushedDelayed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
        dialog.Input();

        T Field<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        void Redraw() => typeof(DeckDialog).GetMethod("RefreshLanguage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
        ContextMenu Menu(string field)
        {
            Field<Button>(field).ClickController.InvokeClicked();
            dialog.Input();
            return Field<ContextMenu>("activeMenu");
        }
        string[] Values() => Field<ScrollBox>("details").Children.OfType<SimpleBox>()
            .SelectMany(row => row.Children).OfType<TextEditField>().Select(field => field.Text).ToArray();
        string[] Cards() => Field<ScrollBox>("presets").Children.OfType<Button>().Select(button => button.Text).ToArray();
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Strings.LoadLanguage("en");
            Check(L10n.Language == "en" && L10n.T("ui.dialog.title") == "Mod Manager",
                "native language load event selects English independently of OS culture");
            Redraw();
            Check(Field<WindowBox>("window").TitleText == "Mod Manager" && Field<Label>("profileTitle").Text == "Presets" &&
                Field<Button>("importButton").ToolTips.Text == "Import local mod", "open manager refreshes headers and tooltips into English");
            Check(model.All.Single(m => m.Id == Entry.Id).Name == "ModDeck · Mod Manager" &&
                model.All.Single(m => m.Id == Entry.Id).Description.Contains("Save, search, and switch presets"),
                "ModDeck localizes its own name and description in English");
            var sampleMod = model.All.Single(m => m.Id == sample.Id);
            var localMod = model.All.Single(m => m.Id == local.Id);
            Field<ScrollBox>("list").Children.OfType<SimpleBox>()
                .SelectMany(row => row.Children).OfType<Button>().Single(b => b.Text == sampleMod.DisplayName)
                .ClickController.InvokeClicked();
            dialog.Input();
            Check(Values().Take(3).SequenceEqual(new[] { sample.Info.Version, sample.Info.Author, "Steam Workshop" }) &&
                !Field<ToggleButton>("detailsToggle").IsSelected, "English collapsed details retain version, unchanged author attribution and translated source");
            Check(sampleMod.Matches("Steam Workshop") && sampleMod.Matches("Workshop") && !sampleMod.Matches("Steam 创意工坊"),
                "cached catalog searches use the current translated source without stale language tags");
            Check(sampleMod.Matches("Steam\u3000Workshop"), "search splits full-width ideographic spaces");
            var filter = Menu("filterButton");
            filter.Children.OfType<MenuItem>().Single(item => item.Text == "Local").ClickController.InvokeClicked();
            Check(Field<ScrollBox>("list").Children.Count == 2 && Field<Button>("filterButton").Text == "Local  ▾",
                "English source filter selects by installation source");
            var sort = Menu("sortButton");
            sort.Children.OfType<MenuItem>().Single(item => item.Text == "Fewest mods first").ClickController.InvokeClicked();
            Check(Cards().First() == "Alpha\n2 Mods", "English preset sorting uses stable sort identifiers and pluralization");
            model.Toggle(localMod, true);
            var draft = model.Snapshot("language-draft");
            Field<ToggleButton>("detailsToggle").IsSelected = true;
            Field<TextSearchField>("profileSearch").Text = "Alpha";
            Strings.LoadLanguage("zh-cn");
            Redraw();
            Check(L10n.Language == "zh-cn" && Field<WindowBox>("window").TitleText == "模组管理" &&
                Field<Button>("filterButton").Text == "本地  ▾" && Field<ScrollBox>("list").Children.Count == 2,
                "native Chinese language event retranslates an open window while retaining its source filter");
            Check(model.Dirty && model.Snapshot("language-draft").Mods.ToHashSet().SetEquals(draft.Mods) &&
                Field<ToggleButton>("detailsToggle").IsSelected && Field<TextSearchField>("profileSearch").Text == "Alpha" &&
                Field<Button>("sortButton").ToolTips.Text!.Contains("模组数量从少到多"),
                "language switching preserves selections, draft, expanded details, preset query and ordering");
            Check(Values().Contains(sample.Info.Author) && Values().Contains(sample.Id) && sampleMod.Matches("Steam 创意工坊"),
                "retranslated details retain author and IDs and update cached catalog search");

            // Verify all 8 official Cosmoteer languages load cleanly through native Strings.LoadLanguage.
            foreach (var (code, expectedTitle) in new (string Code, string Title)[]
            {
                ("de", "Mod-Verwaltung"),
                ("es", "Administrador de mods"),
                ("fr", "Gestionnaire de mods"),
                ("ja", "MOD管理"),
                ("pt-br", "Gerenciador de mods"),
                ("ru", "Менеджер модов"),
                ("en", "Mod Manager"),
                ("zh-cn", "模组管理")
            })
            {
                Strings.LoadLanguage(code);
                Redraw();
                Check(L10n.Language == code && Field<WindowBox>("window").TitleText == expectedTitle &&
                    model.All.Single(m => m.Id == Entry.Id).Name.StartsWith("ModDeck", StringComparison.Ordinal),
                    $"native Cosmoteer language '{code}' updates open window to '{expectedTitle}'");
            }

            // Verify normalization for regional variants, Traditional Chinese, and unsupported languages.
            foreach (string id in new[] { "zh", "zh-CN", "zh_CN", "zh-Hans", "zh-Hans-CN", "zh-SG" })
                Check(L10n.Normalize(id) == "zh-cn", "Simplified Chinese language ID recognized: " + id);
            foreach (string id in new[] { "zh-TW", "zh_TW", "zh-HK", "zh-MO", "zh-Hant", "zh-Hant-TW" })
                Check(L10n.Normalize(id) == "zh-tw", "Traditional Chinese language ID recognized: " + id);
            foreach (var (input, expected) in new (string? Input, string Expected)[]
            {
                ("de-AT", "de"), ("es-419", "es"), ("fr-CA", "fr"), ("ja-JP", "ja"),
                ("pt", "pt-br"), ("pt-PT", "pt-br"), ("ru-RU", "ru"),
                ("ko", "en"), ("pl", "en"), ("devlish", "en"), (null, "en"), ("", "en")
            })
                Check(L10n.Normalize(input) == expected, $"language ID '{input ?? "null"}' normalizes to '{expected}'");

            L10n.SetLanguage("ko");
            Redraw();
            Check(L10n.Language == "en" && L10n.RawLanguage == "ko" && Field<WindowBox>("window").TitleText == "Mod Manager" &&
                FirstOpen.ReturnItem == "Return to stock UI", "unsupported game language falls back to English while preserving RawLanguage");
            Check(L10n.T("missing.translation.key") == "missing.translation.key", "unknown translation keys have deterministic fallbacks");
            Check(L10n.T("ui.lists.mods.selectedCount", 1.5m) == "Load 1.5 mods", "localized formatting keeps invariant numeric values under German OS culture");

            var optionLabel = typeof(DeckDialog).GetMethod("OptionLabel", BindingFlags.Static | BindingFlags.NonPublic)!;
            var compact = manager.Specs.Single(spec => spec.Key == "compact");
            Check((string)optionLabel.Invoke(null, [manager, compact])! == "Compact layout" &&
                (string)optionLabel.Invoke(null, [sample, sample.Specs[0]])! == sample.Specs[0].Label,
                "manager option labels translate while plain third-party option labels keep author text");

            L10n.SetLanguage("en");
            var confirm = typeof(DeckDialog).GetMethod("ConfirmAutoTrust", BindingFlags.Static | BindingFlags.NonPublic)!;
            var decision = (Task<bool>)confirm.Invoke(null, null)!;
            var warning = (TwoButtonDialog)App.Director.PeekState()!;
            Check(warning.MessageLabel.Text.Contains("malicious code") && warning.MessageLabel.Text.Contains("Disclaimer") &&
                warning.MessageLabel.Text.Contains("delete files") && warning.Option1Button.Hotkey == null,
                "English automatic-trust warning retains risk disclosure, disclaimer and deliberate confirmation");
            warning.Option2Button.ClickController.InvokeClicked();
            Check(!decision.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(), "English cancel keeps automatic DLL trust off");

            // Check layout geometry across ALL 9 supported languages at 1x, 1.5x, and 1.75x scales!
            var window = Field<WindowBox>("window");
            var listPane = Field<ScrollBox>("list");
            var detailsPane = Field<ScrollBox>("details");
            foreach (string lang in L10n.SupportedLanguages)
            {
                L10n.SetLanguage(lang);
                Redraw();
                foreach (float scale in new[] { 1f, 1.5f, 1.75f })
                {
                    dialog.OverrideUIScale = scale;
                    Rect screen = dialog.RootWidget.ScreenRect;
                    window.Size = new Vector2(Math.Max(800, screen.Width - 64), Math.Max(480, screen.Height - 56));
                    window.Location = screen.Center - window.Size / 2;
                    dialog.Input();

                    var pTitle = Field<Label>("profileTitle").ScreenRect;
                    var pSave = Field<Button>("saveButton").ScreenRect;
                    var lSide = Field<Button>("sidebarButton").ScreenRect;
                    var lCap = Field<Label>("listCaption").ScreenRect;
                    var lImp = Field<Button>("importButton").ScreenRect;
                    var lTitle = Field<Label>("listTitle").ScreenRect;
                    var dTog = Field<ToggleButton>("detailsToggle").ScreenRect;
                    var dAlias = Field<Button>("aliasButton").ScreenRect;
                    var dDir = Field<Button>("folderButton").ScreenRect;
                    var dWork = Field<Button>("workshopButton").ScreenRect;
                    Check(pSave.Left >= pTitle.Right && pSave.Right <= listPane.ScreenRect.Left + 2 &&
                        lSide.Right <= lImp.Left && lImp.Right <= lCap.Left && lTitle.Left >= lCap.Right &&
                        dTog.Right <= dAlias.Left && dAlias.Right <= dDir.Left && dDir.Right <= dWork.Left,
                        $"[{lang}] header and detail action layout has zero overlap at {scale}x");

                    var sBtn = Field<Button>("status").ScreenRect;
                    var rBtn = Field<Button>("resetButton").ScreenRect;
                    var tBtn = Field<Button>("trustButton").ScreenRect;
                    var lDock = Field<SimpleBox>("listActionDock").ScreenRect;
                    Check(Math.Abs(sBtn.Center.Y - rBtn.Center.Y) < 1f && Math.Abs(rBtn.Center.Y - tBtn.Center.Y) < 1f &&
                        sBtn.Right < rBtn.Left && rBtn.Right < tBtn.Left &&
                        sBtn.Left >= lDock.Left - 1f && tBtn.Right <= lDock.Right + 1f,
                        $"[{lang}] single-row bottom bar has zero overlap at {scale}x (status={sBtn}, reset={rBtn}, trust={tBtn})");

                    var metaRows = detailsPane.Children.OfType<SimpleBox>().Where(r => r.Children.OfType<TextEditField>().Any()).ToArray();
                    Check(metaRows.Length >= 3 && metaRows.All(r =>
                    {
                        var val = r.Children.OfType<TextEditField>().Single();
                        var lbl = r.Children.OfType<Label>().Single();
                        float gap = val.ScreenRect.Left - lbl.ScreenRect.Right;
                        return val.ScreenRect.Width >= 160 && gap >= 4 && gap <= 12 && val.ScreenRect.Right <= r.ScreenRect.Right;
                    }), $"[{lang}] expanded metadata rows keep readable value width and clean gap at {scale}x");

                    foreach (string ownerField in new[] { "filterButton", "sortButton", "moreButton", "manageButton" })
                    {
                        var menu = Menu(ownerField);
                        Rect bounds = menu.ScreenRect;
                        Check(bounds.Width > 0 && bounds.Height > 0 &&
                            bounds.Left >= screen.Left && bounds.Right <= screen.Right &&
                            bounds.Top >= screen.Top && bounds.Bottom <= screen.Bottom,
                            $"[{lang}] {ownerField} menu stays within screen at {scale}x (screen {screen}, menu {bounds})");
                        menu.FocusController.RelinquishFocus();
                    }
                }
            }
            dialog.OverrideUIScale = null;

            CheckThirdPartyLocalizedMod(root);
        }
        finally
        {
            App.Director.PopState(dialog);
            Strings.LoadLanguage("zh-cn");
            Settings.Language = previousLanguage;
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    private static void CheckAllLocalizationTables()
    {
        var english = L10n.Entries("en");
        var baseKeys = english.Keys.Where(k => !k.EndsWith(".one", StringComparison.Ordinal) && !k.EndsWith(".few", StringComparison.Ordinal)).ToArray();
        var enOneKeys = english.Keys.Where(k => k.EndsWith(".one", StringComparison.Ordinal)).ToArray();
        var placeholderRegex = new Regex(@"\{(\d+)\}", RegexOptions.Compiled);
        string[] Placeholders(string value) => placeholderRegex.Matches(value).Select(m => m.Groups[1].Value).Distinct().Order().ToArray();

        foreach (string lang in L10n.SupportedLanguages)
        {
            var table = L10n.Entries(lang);
            var missing = baseKeys.Where(k => !table.TryGetValue(k, out var v) || string.IsNullOrEmpty(v)).ToArray();
            var invalidKeys = new List<string>();
            var emptyKeys = new List<string>();
            var badPlaceholders = new List<string>();
            foreach (string key in table.Keys)
            {
                string baseKey = key.EndsWith(".one", StringComparison.Ordinal) || key.EndsWith(".few", StringComparison.Ordinal)
                    ? key[..^4] : key;
                if (!english.ContainsKey(baseKey)) { invalidKeys.Add(key); continue; }
                if (string.IsNullOrEmpty(table[key])) emptyKeys.Add(key);
                var expectedPh = Placeholders(english[baseKey]);
                var actualPh = Placeholders(table[key]);
                if (!expectedPh.SequenceEqual(actualPh))
                    badPlaceholders.Add($"{key} (expected [{string.Join(",", expectedPh)}], got [{string.Join(",", actualPh)}])");
            }
            Check(missing.Length == 0 && invalidKeys.Count == 0 && emptyKeys.Count == 0 && badPlaceholders.Count == 0,
                $"[{lang}] all {table.Count} keys valid with exact placeholder parity (missing: {missing.Length}, invalid: {invalidKeys.Count}, empty: {emptyKeys.Count}, placeholders: {string.Join("; ", badPlaceholders)})");
            if (lang is "en" or "de" or "es" or "fr" or "pt-br")
            {
                var missingOne = enOneKeys.Where(k => !table.ContainsKey(k)).ToArray();
                Check(missingOne.Length == 0, $"[{lang}] has all {enOneKeys.Length} singular .one keys (missing: {string.Join(", ", missingOne)})");
            }
            if (lang == "ru")
            {
                var missingRuOne = enOneKeys.Where(k => !table.ContainsKey(k)).ToArray();
                var missingRuFew = enOneKeys.Select(k => k[..^4] + ".few").Where(k => !table.ContainsKey(k)).ToArray();
                Check(missingRuOne.Length == 0 && missingRuFew.Length == 0,
                    $"[ru] has all Slavic .one and .few keys (missing .one: {string.Join(", ", missingRuOne)}; .few: {string.Join(", ", missingRuFew)})");
            }
            string zipFilter = DeckDialog.BuildZipFilter(table["ui.action.import.filter"]);
            Check(table["mod.self.name"].StartsWith("ModDeck", StringComparison.Ordinal) &&
                zipFilter.Contains("|*.zip", StringComparison.Ordinal) && zipFilter.IndexOf('|') > 0,
                $"[{lang}] brand name and WinForms ZIP filter valid");
        }
    }

    private static void CheckPluralization()
    {
        L10n.SetLanguage("en");
        Check(L10n.P("ui.lists.mods.selectedCount", 0, 0) == "Load 0 mods" &&
            L10n.P("ui.lists.mods.selectedCount", 1, 1) == "Load 1 mod" &&
            L10n.P("ui.lists.mods.selectedCount", 2, 2) == "Load 2 mods",
            "English CLDR pluralization handles 0, 1, and 2+");

        L10n.SetLanguage("fr");
        Check(L10n.PluralForm("fr", 0) == "one" && L10n.PluralForm("fr", 1) == "one" && L10n.PluralForm("fr", 2) == "other",
            "French CLDR pluralization treats 0 and 1 as singular");
        string fr0 = L10n.P("ui.lists.mods.selectedCount", 0, 0);
        string fr1 = L10n.P("ui.lists.mods.selectedCount", 1, 1);
        string fr2 = L10n.P("ui.lists.mods.selectedCount", 2, 2);
        Check(fr0 != fr2 && fr1 != fr2, $"French plural forms differ cleanly: '{fr0}' / '{fr1}' / '{fr2}'");

        L10n.SetLanguage("ru");
        Check(L10n.PluralForm("ru", 1) == "one" && L10n.PluralForm("ru", 21) == "one" &&
            L10n.PluralForm("ru", 2) == "few" && L10n.PluralForm("ru", 24) == "few" &&
            L10n.PluralForm("ru", 0) == "many" && L10n.PluralForm("ru", 5) == "many" &&
            L10n.PluralForm("ru", 11) == "many" && L10n.PluralForm("ru", 14) == "many",
            "Russian CLDR pluralization distinguishes one, few, and many including teens");
        string ru1 = L10n.P("ui.lists.mods.selectedCount", 1, 1);
        string ru2 = L10n.P("ui.lists.mods.selectedCount", 2, 2);
        string ru5 = L10n.P("ui.lists.mods.selectedCount", 5, 5);
        Check(ru1 != ru2 && ru2 != ru5 && ru1 != ru5, $"Russian produces three distinct plural forms: '{ru1}' / '{ru2}' / '{ru5}'");
    }

    private static void CheckThirdPartyLocalizedMod(string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "i18n-thirdparty")).FullName;
        string manifestPath = Path.Combine(dir, "mod.rules");
        File.WriteAllText(manifestPath, "ID = test.i18n.mod\nName = \"Fallback Mod\"\nVersion = \"1.0\"\nDescription = \"Fallback desc\"\n");
        File.WriteAllText(Path.Combine(dir, "moddeck.json"), """
            {
              "name": {"en": "Localized Mod", "zh-cn": "多语言模组", "de": "Lokalisierter Mod", "pl": "Zlokalizowany mod"},
              "description": {"en": "English body", "zh-cn": "中文正文", "de": "Deutscher Text"},
              "options": [
                {
                  "key": "quality",
                  "group": {"en": "Graphics", "zh-cn": "画面"},
                  "label": {"en": "Quality", "zh-cn": "画质", "pl": "Jakość"},
                  "kind": "choice",
                  "choices": ["low", "high"],
                  "choiceLabels": {
                    "low": {"en": "Low", "zh-cn": "低", "pl": "Niska"},
                    "high": {"en": "High", "zh-cn": "高", "pl": "Wysoka"}
                  },
                  "default": "low"
                }
              ]
            }
            """);
        var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(manifestPath));
        var info = new ModInfo(new AbsolutePath(dir), ModInstallSource.User, null, reader, false);
        var mod = new Mod(info, root, true, true);
        var model = new Deck(Path.Combine(root, "i18n-thirdparty-state"), [mod], [mod.Folder]);
        var dialog = new DeckDialog(model);
        _ = App.Director.PushState(dialog);
        try
        {
            dialog.RootWidget.Triggers.Clear();
            typeof(DialogBase).GetMethod("PushedDelayed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
            void Redraw() => typeof(DeckDialog).GetMethod("RefreshLanguage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
            var details = (ScrollBox)typeof(DeckDialog).GetField("details", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            var rows = (Dictionary<string, SimpleBox>)typeof(DeckDialog).GetField("optionRows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;

            L10n.SetLanguage("zh-cn");
            Redraw();
            Check(mod.Name == "多语言模组" && mod.Description == "中文正文" &&
                rows["quality"].Children.OfType<Label>().Single().Text == "画质" &&
                rows["quality"].GetChainedWidgets(true).OfType<Button>().Any(b => b.Text == "低"),
                "third-party moddeck.json renders Simplified Chinese name, option label and choiceLabel");

            L10n.SetLanguage("pl");
            Redraw();
            Check(L10n.Language == "en" && mod.Name == "Zlokalizowany mod" &&
                rows["quality"].Children.OfType<Label>().Single().Text == "Jakość" &&
                rows["quality"].GetChainedWidgets(true).OfType<Button>().Any(b => b.Text == "Niska") &&
                mod.Values["quality"] == "low",
                "third-party moddeck.json matches community language 'pl' while preserving canonical stored choice value");
            Check(mod.Matches("Localized") && mod.Matches("多语言") && mod.Matches("Zlokalizowany"),
                "localized third-party mod is searchable across all declared language names");

            // 1.3.0: Live language switch re-sorts deck.All and re-localizes dynamic issues (minModDeckVersion)
            string resortDirA = Directory.CreateDirectory(Path.Combine(root, "resort-a")).FullName;
            string resortDirB = Directory.CreateDirectory(Path.Combine(root, "resort-b")).FullName;
            File.WriteAllText(Path.Combine(resortDirA, "mod.rules"), "ID = test.resort.a\nName = \"Resort A\"\nVersion = \"1.0\"\n");
            File.WriteAllText(Path.Combine(resortDirA, "moddeck.json"), """{"name":{"en":"Zebra Mod","zh-cn":"A 开头模组"},"minModDeckVersion":"9.9.0"}""");
            File.WriteAllText(Path.Combine(resortDirB, "mod.rules"), "ID = test.resort.b\nName = \"Resort B\"\nVersion = \"1.0\"\n");
            File.WriteAllText(Path.Combine(resortDirB, "moddeck.json"), """{"name":{"en":"Alpha Mod","zh-cn":"Z 结尾模组"}}""");
            var modA = new Mod(new ModInfo(new AbsolutePath(resortDirA), ModInstallSource.User, null,
                new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(Path.Combine(resortDirA, "mod.rules"))), false), root, false, true);
            var modB = new Mod(new ModInfo(new AbsolutePath(resortDirB), ModInstallSource.User, null,
                new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(Path.Combine(resortDirB, "mod.rules"))), false), root, false, true);
            L10n.SetLanguage("zh-cn");
            var resortDeck = new Deck(Path.Combine(root, "resort-state"), [modA, modB], []);
            Check(resortDeck.All[0].Id == "test.resort.a" && resortDeck.Issues.Any(i => i.Contains("需要 ModDeck")),
                "initial zh-cn sort orders by zh-cn display names and localizes issues in Chinese");
            L10n.SetLanguage("en");
            resortDeck.ResortForLanguage();
            resortDeck.RefreshIssues();
            Check(resortDeck.All[0].Id == "test.resort.b" && resortDeck.Issues.Any(i => i.Contains("Requires ModDeck")),
                "live language switch re-sorts deck.All and re-localizes dynamic catalog issues into English");
        }
        finally
        {
            App.Director.PopState(dialog);
        }
    }
}
