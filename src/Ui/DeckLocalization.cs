namespace ModDeck;

internal sealed partial class DeckDialog
{
    private static bool IsSelfOption(Mod mod, OptionSpec spec) =>
        mod.Id == Entry.Id && spec.Key is "compact" or Deck.BarStyleKey or Deck.CloudPresetsKey or Mod.AutoTrustKey;

    private static string OptionLabel(Mod mod, OptionSpec spec) => IsSelfOption(mod, spec)
        ? L10n.T("ui.option." + spec.Key + ".label") : spec.Label;

    private static string OptionDescription(Mod mod, OptionSpec spec) => IsSelfOption(mod, spec)
        ? L10n.T("ui.option." + spec.Key + ".description") : spec.Description;

    private static string OptionGroup(Mod mod, OptionSpec spec) => IsSelfOption(mod, spec)
        ? L10n.T("ui.option." + spec.Key + ".group") : spec.Group;

    private static string OptionChoiceLabel(Mod? mod, OptionSpec spec, string value) =>
        mod?.Id == Entry.Id && spec.Key == Deck.BarStyleKey && value.Length > 0
            ? L10n.T("ui.option." + spec.Key + ".choice." + value)
            : spec.ChoiceLabel(value);

    private void RefreshLanguage()
    {
        if (language == L10n.Language && rawLanguage == L10n.RawLanguage) return;
        language = L10n.Language;
        rawLanguage = L10n.RawLanguage;
        activeMenu?.FocusController.RelinquishFocus();
        window.TitleText = L10n.T("ui.dialog.title");
        profileTitle.Text = L10n.T("ui.dialog.presets");
        saveButton.Text = L10n.T("ui.dialog.savePreset");
        Hint(saveButton, L10n.T("ui.dialog.savePresetHint"));
        listCaption.Text = L10n.T("ui.dialog.mods");
        Hint(importButton, L10n.T("ui.dialog.import"));
        Hint(sidebarButton, L10n.T(sidebarOpen ? "ui.dialog.sidebarCloseHint" : "ui.dialog.sidebarOpenHint"));
        if (importButton.Text.Length != 0) importButton.Text = L10n.T("ui.dialog.importFallback");
        if (moreButton.Text.Length != 0) moreButton.Text = L10n.T("ui.action.settings");
        if (sortButton.Text.Length != 0) sortButton.Text = L10n.T("ui.dialog.sortFallback");
        if (workshopButton.Text.Length != 0) workshopButton.Text = L10n.T("ui.lists.menu.workshop");
        LayoutHeader();
        resetButton.Text = L10n.T("ui.dialog.revert");
        discardButton.Text = L10n.T("ui.dialog.discard");
        manageButton.Text = L10n.T("ui.dialog.managePresets");
        markButton.Text = L10n.T("ui.dialog.selectVisible");
        unmarkButton.Text = L10n.T("ui.dialog.deselectVisible");
        profileSearchPlaceholder.Text = L10n.T("ui.dialog.searchPresetsPlaceholder");
        searchPlaceholder.Text = L10n.T("ui.dialog.searchModsPlaceholder");
        Hint(profileSearch, L10n.T("ui.dialog.searchPresets"));
        Hint(search, L10n.T("ui.dialog.searchMods"));
        filterButton.Text = FilterLabel(filter) + "  ▾";
        Hint(filterButton, L10n.T("ui.dialog.filterHint"));
        detailsToggle.Text = L10n.T("ui.dialog.showDetails");
        aliasButton.Text = L10n.T("ui.dialog.alias");
        folderButton.Text = L10n.T("ui.dialog.openFolder");
        Hint(folderButton, L10n.T("ui.dialog.openFolderHint"));
        Hint(finishButton, L10n.T("ui.dialog.finishHint"));
        if (bannerDock.SelfActive && string.Equals(bannerKey, "first-open", StringComparison.Ordinal))
        {
            bannerLabel.Text = FirstOpen.BannerMessage;
            Hint(bannerLabel, FirstOpen.BannerMessage);
            bannerActionButton.Text = FirstOpen.ReturnItem;
            LayoutBanner();
        }
        profileRows.Clear();
        modRows.Clear();
        resizeColumns();
        if (loading)
        {
            detailTitle.Text = L10n.T("ui.dialog.details");
            finishButton.Text = L10n.T("ui.dialog.close");
            status.Text = L10n.T("ui.dialog.loading");
            ShowLoadStatus(L10n.T("ui.dialog.loading"), spinning: true);
        }
        else
        {
            deck.ResortForLanguage();
            deck.RefreshIssues();
            if (deck.Invalid.Count > 0) deck.ReloadProfiles();
            Refresh();
        }
    }
}
