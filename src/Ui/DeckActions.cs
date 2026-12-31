using Cosmoteer;
using Cosmoteer.Gui;
using Halfling;
using Halfling.Geometry;
using Halfling.Gui;
using Halfling.Gui.Dialogs;

namespace ModDeck;

internal sealed partial class DeckDialog
{
    private static async Task<bool> Ask(string message, string yes, string? no = null) =>
        await TwoButtonDialog.Show(StringTools.EscapeForXml(message), StringTools.EscapeForXml(yes),
            StringTools.EscapeForXml(no ?? L10n.T("ui.action.cancel"))) == TwoButtonDialog.DialogResponse.Option1;

    private string? lastStatusHint, lastMoreHint, lastTrustHint, lastFinishHint;

    private static void SetHintIfChanged(Widget widget, ref string? cached, string next)
    {
        if (string.Equals(cached, next, StringComparison.Ordinal)) return;
        cached = next;
        Hint(widget, next);
    }

    private static string CapitalizeFirst(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        char first = text[0];
        char upper = char.ToUpperInvariant(first);
        return upper == first ? text : string.Concat(upper.ToString(), text.AsSpan(1));
    }

    private void UpdateStatus()
    {
        var summary = deck.Summarize(trust, includeSkipped: false);
        string nextStatus;
        if (!summary.Save && !summary.Dirty)
        {
            nextStatus = summary.AutoTrust
                ? L10n.T("ui.action.details.autoTrust")
                : Apply.RestartPending
                    ? L10n.T("ui.action.details.restartPending")
                    : L10n.T("ui.action.status.noChanges");
        }
        else
        {
            var changes = new List<string>(5);
            if (summary.Added > 0) changes.Add(L10n.T("ui.action.status.enabled", summary.Added));
            if (summary.Removed > 0) changes.Add(L10n.T("ui.action.status.disabled", summary.Removed));
            if (summary.Edited > 0) changes.Add(L10n.P("ui.action.status.edited", summary.Edited, summary.Edited));
            if (deck.Approved.Count > 0) changes.Add(L10n.T("ui.action.status.pendingTrust"));
            if (summary.Automatic > 0) changes.Add(L10n.T("ui.action.status.autoTrust"));
            nextStatus = changes.Count == 0 ? L10n.T("ui.action.status.noChanges") : string.Join("    ", changes) + "  ▴";
        }
        bool statusTextChanged = !string.Equals(status.Text, nextStatus, StringComparison.Ordinal);
        if (statusTextChanged) status.Text = nextStatus;
        status.SelfInputActive = summary.Save;
        SetHintIfChanged(status, ref lastStatusHint, L10n.T("ui.action.status.hint"));
        detailTitle.Text = L10n.T("ui.action.details.title");
        detailTitle.TextRenderer.Color = profileTitle.TextRenderer.Color;
        int issues = deck.Issues.Count + deck.Invalid.Count + (yamlDisconnected ? 1 : 0) +
            Entry.MultiplayerPatchWarnings.Count + DeclarativeRules.Diagnostics.Count;
        SetHintIfChanged(moreButton, ref lastMoreHint, issues == 0 ? L10n.T("ui.action.settings") : L10n.P("ui.action.settings.issues", issues, issues));
        bool hasTrustWork = trust == null || deck.Approved.Count > 0 || trust.HasPending(deck);
        string nextTrust = trust == null ? L10n.T("ui.action.trust.original") : L10n.T("ui.action.trust.all");
        bool trustTextChanged = !string.Equals(trustButton.Text, nextTrust, StringComparison.Ordinal);
        if (trustTextChanged) trustButton.Text = nextTrust;
        trustButton.SelfInputActive = hasTrustWork;
        SetHintIfChanged(trustButton, ref lastTrustHint, hasTrustWork ? L10n.T("ui.action.trust.hint") : L10n.T("ui.action.trust.noPending"));
        finishButton.Text = summary.Save ? L10n.T("ui.action.done") : L10n.T("ui.action.close");
        SetHintIfChanged(finishButton, ref lastFinishHint, summary.Save && !summary.NeedsRestart ? L10n.T("ui.action.finish.liveHint") : L10n.T("ui.dialog.finishHint"));
        discardButton.SelfInputActive = summary.Save;
        resetButton.SelfInputActive = summary.Dirty;
        if (statusTextChanged || trustTextChanged) LayoutListDocks(force: true);
    }

    private static Task Help() => OneButtonDialog.Show(StringTools.EscapeForXml(L10n.T("ui.action.help", FirstOpen.Message)), StringTools.EscapeForXml(L10n.T("ui.action.gotIt")));

    private static string ShortText(string value, int length)
    {
        string line = value.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
        if (line.Length <= length) return line;
        int end = char.IsHighSurrogate(line[length - 1]) ? length - 1 : length;
        return line[..end] + "…";
    }

    private ContextMenu? activeMenu;

    private void ShowMenu(ContextMenu menu, Widget anchor, bool above = false, bool right = false, bool pageChange = false)
    {
        if (activeMenu is { } previous)
        {
            bool toggle = !pageChange && previous.RectController.SourceRectProvider == anchor;
            previous.FocusController.RelinquishFocus();
            if (toggle) return;
        }

        var source = above ? (right ? Corner.TopRight : Corner.TopLeft) : (right ? Corner.BottomRight : Corner.BottomLeft);
        var target = above ? (right ? Corner.BottomRight : Corner.BottomLeft) : (right ? Corner.TopRight : Corner.TopLeft);
        var position = menu.RectController;
        position.SourceRectProvider = anchor;
        position.PositionOffset = new Vector2(0, above ? -3 : 3);
        position.RestrictAutoSizeBounds = true;
        var screen = RootWidget.ScreenRect;
        var rect = anchor.ScreenRect;
        menu.AutoSize.MaxWidth = Math.Max(1, Math.Max(screen.Right - rect.Left, rect.Right - screen.Left) - 4);
        menu.AutoSize.MaxHeight = Math.Max(1, Math.Max(screen.Bottom - rect.Bottom, rect.Top - screen.Top) - 6);

        // A second press on the owner must reach its Clicked handler before defocus.
        var focus = menu.FocusController;
        focus.EnableClickOutsideToDefocus = false;
        menu.AfterFrameInput += (_, _) =>
        {
            if (anchor.Root != this || !anchor.IsInputActive || (focus.MouseButton.WasPressed &&
                !anchor.IsMouseOver && !menu.IsMouseOver && !menu.GetChainedWidgets(true).Any(w => w.IsMouseOver)))
                focus.RelinquishFocus();
        };
        focus.Defocused += (_, _) => { if (activeMenu == menu) activeMenu = null; };
        activeMenu = menu;
        menu.ShowNear(this, rect, source, target);
    }

    private void PagedMenu(Widget anchor, int count, int start, Func<int, string> label, Action<int> pick,
        bool pageChange = false)
    {
        if (count == 0) return;
        var screen = RootWidget.ScreenRect;
        var rect = anchor.ScreenRect;
        float below = screen.Bottom - rect.Bottom, above = rect.Top - screen.Top;
        bool upward = anchor == status || (below < Math.Min(count + 1, 14) * 40 && above > below);
        int page = Math.Clamp((int)((upward ? above : below) / 40) - 2, 2, 12);
        var menu = new ContextMenu();
        void Go(int next) => Guard(() => PagedMenu(anchor, count, next, label, pick, pageChange: true));
        if (start > 0) menu.AddItem(L10n.T("ui.action.page.previous"), null, (_, _) => Go(Math.Max(0, start - page)));
        foreach (int i in Enumerable.Range(start, Math.Min(page, count - start)))
        {
            string text = label(i);
            var item = menu.AddItem(ShortText(text, 46), null, (_, _) => Guard(() => pick(i)));
            if (text.Length > 46) Hint(item, ShortText(text, 300));
        }
        if (start + page < count) menu.AddItem(L10n.T("ui.action.page.next", start + page, count), null,
            (_, _) => Go(start + page));
        ShowMenu(menu, anchor, above: upward, right: anchor != status, pageChange: pageChange);
    }

    private void ReviewChanges()
    {
        var changes = new List<(Mod Mod, OptionSpec? Spec, string Text)>();
        foreach (var m in deck.All)
        {
            if (m.On != m.WasOn) changes.Add((m, null, m.On ? L10n.T("ui.action.enable") : L10n.T("ui.action.disable")));
            if (!m.On) continue;
            foreach (var spec in m.Specs.Where(s => m.Original[s.Key] != m.Values[s.Key]))
                changes.Add((m, spec, $"{OptionLabel(m, spec)}    {ValueText(spec, m.Original[spec.Key], m)} → {ValueText(spec, m.Values[spec.Key], m)}"));
            foreach (var lib in m.Libraries.Where(deck.Approved.Contains)) changes.Add((m, null, L10n.T("ui.action.review.pendingTrust", lib.Name)));
        }
        if (deck.AutoTrust && trust != null)
            foreach (var (m, lib) in trust.Pending(deck)) changes.Add((m, null, L10n.T("ui.action.review.autoTrust", lib.Name)));
        PagedMenu(status, changes.Count, 0, i => $"{ShortText(changes[i].Mod.DisplayName, 16)}  ·  {changes[i].Text}", i =>
        {
            var (m, spec, _) = changes[i];
            var previous = selected;
            selected = m;
            if (spec != null) { m.ConfigExpanded = true; m.IntroExpanded = false; m.CollapsedGroups.Remove(OptionGroup(m, spec)); }
            UpdateSelectionRows(previous, m);
            DrawDetails(true);
            if (spec == null || !optionRows.TryGetValue(spec.Key, out var row)) return;
            void Reveal(object? sender, EventArgs e)
            {
                details.BeforeFrameDraw -= Reveal;
                if (selected == m && optionRows.GetValueOrDefault(spec.Key) == row)
                    details.ScrollBarController.ScrollTo(row.ScreenRect);
            }
            details.BeforeFrameDraw += Reveal;
        });
    }

    private async Task SaveNew()
    {
        var name = await TwoButtonTextEntryDialog.Show(StringTools.EscapeForXml(L10n.T("ui.action.profile.savePrompt")), "", L10n.T("ui.action.save"), L10n.T("ui.action.cancel"), s => !string.IsNullOrWhiteSpace(s));
        if (name == null || lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        var profile = deck.Snapshot(name.Trim());
        deck.Store.Save(profile, false);
        CloudPresets.SyncAfterSave(deck.Store, deck.Root, profile.Name, deck.CloudPresets);
        CatalogCache.Game.MarkUserDataDirty();
        deck.Active = profile.Name;
        deck.ReloadProfiles();
        if (!VisibleProfiles().Any(p => p.Name == profile.Name)) profileSearch.Text = "";
        DrawProfiles(true);
        UpdateStatus();
    }

    private async Task Replace(Profile p)
    {
        if (!await Ask(L10n.T("ui.action.profile.replacePrompt", p.Name), L10n.T("ui.action.overwrite"))) return;
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        deck.Store.Save(deck.Snapshot(p.Name), true);
        CloudPresets.SyncAfterSave(deck.Store, deck.Root, p.Name, deck.CloudPresets);
        CatalogCache.Game.MarkUserDataDirty();
        deck.ReloadProfiles();
        DrawProfiles();
        UpdateStatus();
    }

    private async Task Delete(Profile p)
    {
        if (!await Ask(L10n.T("ui.action.profile.deletePrompt", p.Name), L10n.T("ui.action.profile.moveToTrash"))) return;
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        DateTime prevModified = p.ModifiedUtc;
        deck.Store.Delete(p.Name);
        CloudPresets.SyncAfterDelete(deck.Store, deck.Root, p.Name, prevModified, deck.CloudPresets);
        CatalogCache.Game.MarkUserDataDirty();
        deck.Active = null;
        deck.ReloadProfiles();
        DrawProfiles();
        UpdateStatus();
    }

    internal static Task RunOnStaThreadAsync(Action action, int timeoutMs = 3000)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        { IsBackground = true, Name = "ModDeck.Clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        // Observe any late exception after timeout so it never escalates to TaskScheduler.UnobservedTaskException.
        _ = tcs.Task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    internal static Task SetClipboardTextAsync(string text) => RunOnStaThreadAsync(() =>
    {
        System.Windows.Forms.Clipboard.SetDataObject(text, copy: true, retryTimes: 5, retryDelay: 40);
    });

    internal static async Task<string> GetClipboardTextAsync()
    {
        string result = "";
        await RunOnStaThreadAsync(() =>
        {
            if (System.Windows.Forms.Clipboard.ContainsText(System.Windows.Forms.TextDataFormat.UnicodeText))
                result = System.Windows.Forms.Clipboard.GetText(System.Windows.Forms.TextDataFormat.UnicodeText);
            else if (System.Windows.Forms.Clipboard.ContainsText())
                result = System.Windows.Forms.Clipboard.GetText();
        });
        return result;
    }

    private Task CopyPresetToClipboard() => CopyPresetToClipboardCore(SetClipboardTextAsync);

    internal async Task CopyPresetToClipboardCore(Func<string, Task> writeClipboard)
    {
        string name = string.IsNullOrWhiteSpace(deck.Active)
            ? L10n.T("ui.action.profile.clipboardDefaultName")
            : deck.Active;
        var profile = deck.Snapshot(name);
        string text = ProfileStore.FormatText(profile);
        await writeClipboard(text);
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        ShowBanner(L10n.T("ui.action.profile.copiedClipboard", profile.Name), BannerTone.Success, autoDismissSeconds: 3.5, key: "clipboard");
    }

    private Task ImportPresetFromClipboard() => ImportPresetFromClipboardCore(GetClipboardTextAsync);

    internal async Task ImportPresetFromClipboardCore(Func<Task<string>> readClipboard)
    {
        string text = await readClipboard();
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowBanner(L10n.T("ui.action.profile.clipboardEmpty"), BannerTone.Warning, autoDismissSeconds: 4.0, key: "clipboard");
            return;
        }
        var profile = ProfileStore.ParseText(text);
        bool exists = deck.Profiles.Any(p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        bool applyImmediately = false;
        if (exists)
        {
            var decision = await ThreeButtonDialog.Show(
                StringTools.EscapeForXml(L10n.T("ui.action.profile.replacePrompt", profile.Name)),
                StringTools.EscapeForXml(L10n.T("ui.action.profile.overwriteAndApply")),
                StringTools.EscapeForXml(L10n.T("ui.action.overwrite")),
                StringTools.EscapeForXml(L10n.T("ui.action.cancel")));
            if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
            if (decision is not (ThreeButtonDialog.DialogResponse.Option1 or ThreeButtonDialog.DialogResponse.Option2))
                return;
            applyImmediately = decision == ThreeButtonDialog.DialogResponse.Option1;
        }
        deck.Store.Save(profile, overwrite: true);
        CloudPresets.SyncAfterSave(deck.Store, deck.Root, profile.Name, deck.CloudPresets);
        CatalogCache.Game.MarkUserDataDirty();
        deck.ReloadProfiles();
        if (!VisibleProfiles().Any(p => p.Name == profile.Name)) profileSearch.Text = "";
        DrawProfiles(true);
        UpdateStatus();
        var saved = deck.Profiles.Find(p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)) ?? profile;
        if (applyImmediately)
        {
            await SelectProfile(saved);
            return;
        }
        ShowBanner(
            L10n.T("ui.action.profile.importedClipboardBanner", profile.Name),
            BannerTone.Success,
            actionText: L10n.T("ui.action.profile.applyNow"),
            onAction: () => SelectProfile(saved),
            autoDismissSeconds: 8.0,
            key: "clipboard");
    }

    private async Task ShowIssues()
    {
        var items = (yamlDisconnected ? [L10n.T("ui.dialog.yamlDisconnected", FirstOpen.ReturnItem)] : Array.Empty<string>())
            .Concat(Entry.MultiplayerPatchWarnings.Select(w => L10n.T("ui.action.issues.mpPatchDegraded", w)))
            .Concat(DeclarativeRules.Diagnostics)
            .Concat(deck.Issues).Concat(deck.Invalid).Concat(deck.All.Where(m => m.On && !m.Compatible)
                .Select(m => L10n.T("ui.action.issues.missingCompatibility", m.Name))).ToList();
        try { Trust.CheckSelection(deck); deck.EnsureUniqueSelectedIds(); }
        catch (Exception e) { items.Add(e.Message); }
        if (items.Count == 0)
        {
            ShowBanner(L10n.T("ui.action.issues.none"), BannerTone.Success, autoDismissSeconds: 3.5, key: "issues");
            return;
        }
        await ScrollableDialog.ShowInfo(
            L10n.P("ui.action.issues.dialogTitle", items.Count, items.Count),
            header: null,
            items: items,
            closeText: L10n.T("ui.action.close"));
    }

    private async Task<bool> Discard() => !deck.Dirty || await Ask(L10n.T("ui.action.discard.prompt"), L10n.T("ui.action.discard.confirm"), L10n.T("ui.action.continueEditing"));

    private async Task DiscardAndClose()
    {
        if (!await Discard()) return;
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        App.Director.TryPopState(this);
    }

    private async Task Reload()
    {
        if (!await Discard()) return;
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        ShowLoadStatus(L10n.T("ui.dialog.loading"), spinning: true);
        try { await LoadCatalog(token => CatalogCache.LoadGame(token, refresh: true), progressive: true); }
        catch
        {
            spinnerActive = false;
            loadSpinner = null;
            DrawList();
            throw;
        }
    }

    private static async Task<bool> ConfirmAutoTrust()
    {
        string warning = L10n.T("ui.action.autoTrust.warning");
        var dialog = new TwoButtonDialog(StringTools.EscapeForXml(warning),
            StringTools.EscapeForXml(L10n.T("ui.action.autoTrust.confirm")),
            StringTools.EscapeForXml(L10n.T("ui.action.autoTrust.keepOff")));
        dialog.MessageLabel.TextRenderer.Color = WidgetRules.Instance.BadTextColor;
        var confirm = dialog.Option1Button;
        var plain = dialog.Option2Button;
        confirm.StateNormalNineSlice.CopySettingsFrom(plain.StateNormalNineSlice);
        confirm.StateHighlightedNineSlice.CopySettingsFrom(plain.StateHighlightedNineSlice);
        confirm.StatePressedNineSlice.CopySettingsFrom(plain.StatePressedNineSlice);
        confirm.StateDisabledNineSlice.CopySettingsFrom(plain.StateDisabledNineSlice);
        ForEachTextState(confirm, renderer => renderer.Color = WidgetRules.Instance.BadTextColor);
        confirm.Hotkey = null;
        await App.Director.PushState(dialog);
        return dialog.Response == TwoButtonDialog.DialogResponse.Option1;
    }

    private async Task ApproveAll()
    {
        if (trust == null) { await Finish(true); return; }
        var pending = trust.Pending(deck).ToArray();
        if (pending.Length == 0)
        {
            if (deck.Approved.Count == 0)
            {
                ShowBanner(L10n.T("ui.action.trust.noPending"), BannerTone.Info, autoDismissSeconds: 4.0, key: "trust");
                return;
            }
            if (await Ask(L10n.P("ui.action.trust.revokePrompt", deck.Approved.Count, deck.Approved.Count), L10n.T("ui.action.trust.revokeAll"), L10n.T("ui.action.keep")))
            {
                if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
                deck.Approved.Clear();
                DrawList();
                DrawDetails();
                UpdateStatus();
            }
            return;
        }
        await Approve(pending);
    }

    private async Task Approve((Mod Mod, Library Lib)[] requested)
    {
        if (trust == null || requested.Length == 0) return;
        Trust.CheckSelection(deck);
        int total = requested.Length, count = requested.Select(t => t.Mod).Distinct().Count();
        string modsPart = L10n.P("ui.action.trust.modCount", count, count);
        string dllsPart = L10n.P("ui.action.trust.dllCount", total, total);
        var items = new string[total];
        for (int i = 0; i < total; i++)
        {
            var (mod, lib) = requested[i];
            string rel = Path.GetRelativePath(mod.Folder.ToString(), lib.Path);
            string digest = lib.Digest.Length > 12 ? lib.Digest[..12] : lib.Digest;
            items[i] = L10n.T("ui.action.trust.dllDetails", mod.Name, mod.Source, $"{rel}  ·  SHA-256 {digest}");
        }
        string confirmLabel = total == 1 ? L10n.T("ui.action.trust.oneDll") : L10n.P("ui.action.trust.manyDlls", total, total);
        bool confirmed = await ScrollableDialog.Confirm(
            title: L10n.T("ui.action.trust.dialogTitle"),
            header: L10n.T("ui.action.trust.confirmHeader", modsPart, dllsPart),
            items: items,
            confirmText: confirmLabel,
            cancelText: L10n.T("ui.action.cancel"),
            footer: null,
            confirmIsDanger: false,
            confirmHotkey: false);
        if (!confirmed || lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        trust.Stage(deck, requested);
        DrawList();
        DrawDetails();
        UpdateStatus();
    }

    private async Task Finish(bool original = false)
    {
        focusedInlineField?.FocusController.RelinquishFocus();
        if (loading)
        {
            CloseWindow(original);
            return;
        }
        var summary = deck.Summarize(trust);
        if (summary.Save)
        {
            bool restart = false;
            if (summary.NeedsRestart)
            {
                string sep = L10n.T("ui.action.compatibility.separator");
                var parts = new List<string>(3);
                if (summary.Added > 0) parts.Add(L10n.P("ui.action.finish.enabledPart", summary.Added, summary.Added));
                if (summary.Removed > 0) parts.Add(L10n.P("ui.action.finish.disabledPart", summary.Removed, summary.Removed));
                if (summary.Edited > 0) parts.Add(L10n.P("ui.action.finish.editedPart", summary.Edited, summary.Edited));
                string text = parts.Count > 0 ? L10n.T("ui.action.finish.summary", CapitalizeFirst(string.Join(sep, parts))) : "";
                if (deck.Approved.Count > 0) text += L10n.P("ui.action.finish.approved", deck.Approved.Count, deck.Approved.Count);
                if (summary.Automatic > 0) text += L10n.P("ui.action.finish.autoTrust", summary.Automatic, summary.Automatic);
                if (summary.Skipped > 0) text += L10n.P("ui.action.finish.skipped", summary.Skipped, summary.Skipped);
                var incompatible = deck.All.Where(m => m.On && !m.WasOn && !m.Compatible).Select(m => m.Name).ToArray();
                if (incompatible.Length > 0)
                    text += "\n" + L10n.T("ui.action.finish.incompatibleNote", string.Join(sep, incompatible));
                text = text.TrimStart('\n');

                string later = original ? L10n.T("ui.action.finish.saveStock") : L10n.T("ui.action.finish.saveLater");
                var decision = await ThreeButtonDialog.Show(
                    StringTools.EscapeForXml(L10n.T("ui.action.finish.confirm", text)),
                    StringTools.EscapeForXml(L10n.T("ui.action.finish.saveRestart")),
                    StringTools.EscapeForXml(later),
                    StringTools.EscapeForXml(L10n.T("ui.action.continueEditing")));
                if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
                if (decision is not (ThreeButtonDialog.DialogResponse.Option1 or ThreeButtonDialog.DialogResponse.Option2)) return;
                restart = decision == ThreeButtonDialog.DialogResponse.Option1;
            }
            SaveUiStateNow(flushToDisk: true);
            Apply.Game(deck, trust, restart);
            if (restart) return;
        }
        CloseWindow(original);
    }

    private void CloseWindow(bool original)
    {
        var stock = original ? new ModsDialog() : null;
        if (!App.Director.TryPopState(this) && App.Director.ContainsState(this)) return;
        if (stock != null) _ = App.Director.PushState(stock);
    }

    private async Task RestartSaved()
    {
        if (deck.CanApply(trust)) { await Finish(); return; }
        if (await Ask(L10n.T("ui.action.restart.prompt"), L10n.T("ui.action.restart.now")))
        {
            if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
            SaveUiStateNow(flushToDisk: true);
            Apply.Restart();
        }
    }
}
