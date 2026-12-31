using System.Globalization;
using System.Text;
using Cosmoteer.Multiplayer;
using Halfling;
using Halfling.Gui.Dialogs;
using Halfling.Logging;

namespace ModDeck;

internal sealed partial class DeckDialog
{
    private const int MaxSyncPreviewItems = 8;

    private readonly object backgroundSyncGate = new();
    private readonly HashSet<ulong> pendingBackgroundDownloads = [];
    private bool anyBackgroundModInstalled;
    private volatile bool backgroundDownloadFinishedNoticePending;

    private static string FlattenForBanner(string text) =>
        string.Join("  ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private void TickSyncProgress()
    {
        if (backgroundDownloadFinishedNoticePending && !busy && !loading && App.Director.PeekState() == this)
        {
            backgroundDownloadFinishedNoticePending = false;
            ShowBanner(
                L10n.T("ui.action.presetSync.backgroundReadyBanner"),
                BannerTone.Info,
                actionText: L10n.T("ui.lists.menu.reloadMods"),
                onAction: () => LoadCatalog(token => CatalogCache.LoadGame(token, refresh: true), preserveDraft: true, progressive: true),
                autoDismissSeconds: null,
                key: "bg-sync-ready");
        }
    }

    private void OnBackgroundWorkshopModInstalled(ulong workshopId)
    {
        bool allDone = false;
        lock (backgroundSyncGate)
        {
            if (pendingBackgroundDownloads.Count == 0 || !pendingBackgroundDownloads.Remove(workshopId)) return;
            anyBackgroundModInstalled = true;
            allDone = pendingBackgroundDownloads.Count == 0;
            if (allDone) anyBackgroundModInstalled = false;
        }
        if (allDone) backgroundDownloadFinishedNoticePending = true;
    }

    private void OnBackgroundWorkshopModFailed(ulong workshopId)
    {
        bool allDoneWithSuccess = false;
        lock (backgroundSyncGate)
        {
            if (pendingBackgroundDownloads.Count == 0 || !pendingBackgroundDownloads.Remove(workshopId)) return;
            if (pendingBackgroundDownloads.Count == 0)
            {
                allDoneWithSuccess = anyBackgroundModInstalled;
                anyBackgroundModInstalled = false;
            }
        }
        if (allDoneWithSuccess) backgroundDownloadFinishedNoticePending = true;
    }

    private void TrackBackgroundDownloads(PresetSyncResult result, IWorkshopSyncClient client)
    {
        var pendingIds = result.EffectivePendingIds;
        if (pendingIds.Count == 0) return;

        bool alreadyAllInstalled = false;
        lock (backgroundSyncGate)
        {
            for (int i = 0; i < pendingIds.Count; i++)
                pendingBackgroundDownloads.Add(pendingIds[i]);
            // Close the race window if any pending item finished installing right as SyncAsync returned.
            for (int i = 0; i < pendingIds.Count; i++)
            {
                ulong id = pendingIds[i];
                if (pendingBackgroundDownloads.Contains(id) && client.IsInstalled(id))
                {
                    pendingBackgroundDownloads.Remove(id);
                    anyBackgroundModInstalled = true;
                }
            }
            if (pendingBackgroundDownloads.Count == 0 && anyBackgroundModInstalled)
            {
                anyBackgroundModInstalled = false;
                alreadyAllInstalled = true;
            }
        }
        if (alreadyAllInstalled) backgroundDownloadFinishedNoticePending = true;
    }

    private Task SelectProfile(Profile profile, bool keepActive = true) =>
        SelectProfileCore(profile, keepActive, PresetSync.SteamClient,
            token => CatalogCache.LoadGame(token, refresh: true));

    internal async Task SelectProfileCore(
        Profile profile,
        bool keepActive,
        IWorkshopSyncClient client,
        Func<CancellationToken, Task<Deck>> scan,
        int pollIntervalMs = 500,
        int subscribeTimeoutMs = 15_000,
        int stallTimeoutMs = 30_000)
    {
        var plan = PresetSync.Analyze(deck, profile);
        if (plan.MissingWorkshop.Count == 0)
        {
            ApplySelectedProfile(profile, keepActive);
            return;
        }
        // Pre-flight check installed entries before downloading so ambiguous copies or invalid options fail fast.
        deck.ValidateInstalledPresetEntries(profile);

        if (!client.IsAvailable)
        {
            string sep = L10n.T("ui.action.compatibility.separator");
            string allMissing = string.Join(sep, plan.MissingWorkshop.Select(item => item.ModId).Concat(plan.MissingOther));
            throw new InvalidOperationException(L10n.T("ui.action.presetSync.steamUnavailable", allMissing));
        }

        var uniqueIds = plan.MissingWorkshop.Select(item => item.WorkshopId).Distinct().ToArray();
        Dictionary<ulong, string> titles;
        string prevTitle = listTitle.Text;
        listTitle.Text = L10n.T("ui.dialog.refreshing");
        SetPanesEnabled(false);
        try { titles = await client.QueryTitlesAsync(uniqueIds, lifetime.Token); }
        finally
        {
            if (!loading && !lifetime.IsCancellationRequested && App.Director.ContainsState(this))
            {
                listTitle.Text = prevTitle;
                SetPanesEnabled(true);
            }
        }
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;

        string prompt = BuildSyncConfirmPrompt(profile.Name, plan, titles);
        if (!await Ask(prompt, L10n.T("ui.action.presetSync.subscribeAction"))) return;
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;

        var result = await RunWorkshopSyncDialogAsync(plan.MissingWorkshop, client, pollIntervalMs, subscribeTimeoutMs, stallTimeoutMs);
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;

        if (result.Subscribed > 0 && result.Installed == 0) CatalogCache.Game.Invalidate();
        TrackBackgroundDownloads(result, client);

        bool canApply = result.Failed == 0 && result.Pending == 0 && plan.MissingOther.Count == 0;
        if (result.Installed > 0)
        {
            await LoadCatalog(scan, preserveDraft: !canApply, beforeRefresh: canApply
                ? loaded =>
                {
                    var refreshed = loaded.Profiles.Find(p => p.Name == profile.Name) ?? profile;
                    loaded.Select(refreshed);
                    if (!keepActive) loaded.Active = null;
                }
                : null);
            if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
        }

        if (canApply)
        {
            if (result.Installed == 0)
            {
                var refreshed = deck.Profiles.Find(p => p.Name == profile.Name) ?? profile;
                ApplySelectedProfile(refreshed, keepActive);
            }
            string completeKey = deck.PlanClose(trust).NeedsRestart
                ? "ui.action.presetSync.complete"
                : "ui.action.presetSync.completeLive";
            ShowBanner(
                L10n.P(completeKey, result.Installed, result.Installed, profile.Name),
                BannerTone.Success,
                autoDismissSeconds: 5.0,
                key: "preset-sync");
            return;
        }

        string summary = BuildSyncSummary(profile.Name, plan, result);
        if (result.Failed == 0 && plan.MissingOther.Count == 0)
        {
            ShowBanner(
                FlattenForBanner(summary),
                BannerTone.Info,
                autoDismissSeconds: 7.0,
                key: "preset-sync");
            return;
        }
        await OneButtonDialog.Show(StringTools.EscapeForXml(summary), StringTools.EscapeForXml(L10n.T("ui.action.ok")));
    }

    private async Task<PresetSyncResult> RunWorkshopSyncDialogAsync(
        IReadOnlyList<WorkshopTarget> targets,
        IWorkshopSyncClient client,
        int pollIntervalMs,
        int subscribeTimeoutMs,
        int stallTimeoutMs = 30_000)
    {
        int totalUnique = targets.Select(t => t.WorkshopId).Distinct().Count();
        int doneVolatile = 0;
        int totalVolatile = totalUnique;
        int paintedDone = 0;
        int paintedTotal = totalUnique;

        using var waitCts = new CancellationTokenSource();
        var progress = new OneButtonDialog(
            StringTools.EscapeForXml(L10n.T("ui.action.presetSync.progress", 0, totalUnique)),
            StringTools.EscapeForXml(L10n.T("ui.action.presetSync.background")));
        progress.ButtonClicked += (_, _) => waitCts.Cancel();
        // Attach frame updates directly to the top-of-stack progress dialog (DeckDialog.Input() is suspended while covered).
        progress.RootWidget.BeforeFrameInput += (_, _) =>
        {
            int d = Volatile.Read(ref doneVolatile);
            int t = Volatile.Read(ref totalVolatile);
            if (d >= 0 && t > 0 && (d != paintedDone || t != paintedTotal))
            {
                paintedDone = d;
                paintedTotal = t;
                progress.MessageLabel.Text = StringTools.EscapeForXml(L10n.T("ui.action.presetSync.progress", d, t));
            }
        };
        _ = App.Director.PushState(progress);
        try
        {
            return await PresetSync.SyncAsync(
                targets,
                client,
                (done, total) =>
                {
                    Volatile.Write(ref doneVolatile, done);
                    Volatile.Write(ref totalVolatile, total);
                },
                waitCts.Token,
                lifetime.Token,
                pollIntervalMs,
                subscribeTimeoutMs,
                onLateFailure: OnBackgroundWorkshopModFailed,
                onLateInstalled: OnBackgroundWorkshopModInstalled,
                stallTimeoutMs: stallTimeoutMs);
        }
        finally
        {
            App.Director.TryPopState(progress);
        }
    }

    internal static void OpenForHostSync(HostSyncContext ctx, ModData[] enableMods, ModData[] disableMods)
    {
        var clickTimer = System.Diagnostics.Stopwatch.StartNew();
        var dialog = TakeStandbyOrCreate(out bool fromStandby);
        App.Director.PushState(dialog);
        _ = dialog.LoadAndSyncWithHostAsync(clickTimer, fromStandby, ctx, enableMods, disableMods);
    }

    private async Task LoadAndSyncWithHostAsync(
        System.Diagnostics.Stopwatch clickTimer,
        bool fromStandby,
        HostSyncContext ctx,
        ModData[] enableMods,
        ModData[] disableMods)
    {
        try
        {
            await LoadInitial(clickTimer, fromStandby, suppressOnboarding: true);
            if (loading || lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
            Run(() => SyncWithHostCoreAsync(ctx, enableMods, disableMods, PresetSync.SteamClient,
                token => CatalogCache.LoadGame(token, refresh: true)));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) { }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] LoadAndSyncWithHostAsync failed: " + e);
            if (!lifetime.IsCancellationRequested && App.Director.ContainsState(this))
                ShowBanner(e.Message, BannerTone.Error, autoDismissSeconds: null, key: "host-sync");
        }
    }

    internal async Task SyncWithHostCoreAsync(
        HostSyncContext ctx,
        ModData[] enableMods,
        ModData[] disableMods,
        IWorkshopSyncClient client,
        Func<CancellationToken, Task<Deck>> scan,
        int pollIntervalMs = 500,
        int subscribeTimeoutMs = 15_000,
        int stallTimeoutMs = 30_000,
        Action<Deck, Trust?, bool>? applyGame = null)
    {
        var missingWorkshop = new List<WorkshopTarget>();
        var missingUnlinked = new List<string>();
        var versionMismatch = new List<string>();
        var versionMismatchSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in enableMods)
        {
            if (target.ID is Entry.Id or Entry.Yaml) continue;
            bool installedExact = deck.All.Any(m => m.Id == target.ID &&
                string.Equals(m.Info.Version ?? "", target.Version ?? "", StringComparison.Ordinal));
            if (installedExact) continue;
            if (PresetSync.TryParseWorkshopId(target.SteamID, out ulong wid))
                missingWorkshop.Add(new(target.ID, wid));
            else if (deck.All.Any(m => m.Id == target.ID))
            {
                string label = string.IsNullOrWhiteSpace(target.Name) ? target.ID : target.Name;
                if (versionMismatchSet.Add(label)) versionMismatch.Add(label);
            }
            else
                missingUnlinked.Add(target.Name);
        }

        PresetSyncResult? syncResult = null;
        if (missingWorkshop.Count > 0 && client.IsAvailable)
        {
            syncResult = await RunWorkshopSyncDialogAsync(missingWorkshop, client, pollIntervalMs, subscribeTimeoutMs, stallTimeoutMs);
            if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
            if (syncResult.Subscribed > 0 && syncResult.Installed == 0) CatalogCache.Game.Invalidate();
            TrackBackgroundDownloads(syncResult, client);
            if (syncResult.Installed > 0)
            {
                await LoadCatalog(scan, preserveDraft: false);
                if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
            }
        }
        else if (missingWorkshop.Count > 0 && !client.IsAvailable)
        {
            foreach (var t in missingWorkshop)
            {
                if (deck.All.Any(m => m.Id == t.ModId))
                {
                    if (versionMismatchSet.Add(t.ModId)) versionMismatch.Add(t.ModId);
                }
                else
                {
                    missingUnlinked.Add(t.ModId);
                }
            }
        }

        // Stage mod enables/disables onto the ModDeck draft (never unchecking pinned ModDeck / YAML).
        int enabledCount = 0, disabledCount = 0;
        var pendingWorkshopIds = syncResult != null ? new HashSet<ulong>(syncResult.EffectivePendingIds) : [];
        var missingUnlinkedSet = new HashSet<string>(missingUnlinked, StringComparer.Ordinal);
        var disableIds = new HashSet<string>(disableMods.Select(m => m.ID), StringComparer.Ordinal);
        foreach (var mod in deck.All)
        {
            if (mod.Pinned) continue;
            if (disableIds.Contains(mod.Id) && mod.On)
            {
                deck.Toggle(mod, false);
                disabledCount++;
            }
        }
        foreach (var target in enableMods)
        {
            if (target.ID is Entry.Id or Entry.Yaml) continue;
            var match = deck.All.FirstOrDefault(m => m.Id == target.ID &&
                string.Equals(m.Info.Version ?? "", target.Version ?? "", StringComparison.Ordinal) &&
                (string.IsNullOrEmpty(target.SteamID) || string.Equals(m.Info.SteamID, target.SteamID, StringComparison.Ordinal)))
                ?? deck.All.FirstOrDefault(m => m.Id == target.ID &&
                    string.Equals(m.Info.Version ?? "", target.Version ?? "", StringComparison.Ordinal));
            if (match != null)
            {
                if (!match.On)
                {
                    deck.Toggle(match, true);
                    enabledCount++;
                }
            }
            else if (!missingUnlinkedSet.Contains(target.Name) && !missingUnlinkedSet.Contains(target.ID) &&
                     deck.All.Any(m => m.Id == target.ID))
            {
                bool stillDownloading = PresetSync.TryParseWorkshopId(target.SteamID, out ulong wid) && pendingWorkshopIds.Contains(wid);
                string label = string.IsNullOrWhiteSpace(target.Name) ? target.ID : target.Name;
                if (!stillDownloading && versionMismatchSet.Add(label))
                    versionMismatch.Add(label);
            }
        }

        bool allModsComplete = (syncResult == null || (syncResult.Pending == 0 && syncResult.Failed == 0)) &&
            missingUnlinked.Count == 0 && versionMismatch.Count == 0;

        // Compute and confirm ModDeck host option synchronization (strictly validated against local moddeck.json).
        int syncedOptions = 0;
        OptionSyncReport? optionReport = null;
        bool liveFastPath = false;
        if (ctx.HostOptions != null)
        {
            optionReport = MultiplayerOptions.ComputeDiffAgainstDeck(ctx.HostOptions, deck);
            if (optionReport.HasDiffs)
            {
                liveFastPath = allModsComplete && enabledCount == 0 && disabledCount == 0 &&
                    !optionReport.RequiresRestart && optionReport.InvalidEntries.Count == 0;
                string optPrompt = BuildHostOptionConfirmPrompt(optionReport);
                string confirmLabel = liveFastPath
                    ? L10n.T("ui.mp.syncOptionsApplyAndReturn")
                    : L10n.T("ui.mp.syncOptionsConfirm");
                bool accepted = await Ask(optPrompt, confirmLabel, L10n.T("ui.mp.syncOptionsSkip"));
                if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
                if (accepted)
                {
                    foreach (var diff in optionReport.Diffs)
                    {
                        var mod = deck.All.FirstOrDefault(m => m.Id == diff.ModId && m.On)
                            ?? deck.All.FirstOrDefault(m => m.Id == diff.ModId);
                        if (mod == null) continue;
                        mod.Set(diff.Spec, diff.HostValue);
                        syncedOptions++;
                    }
                }
                else
                {
                    liveFastPath = false;
                }
            }
        }

        Refresh();

        // Fast path: if ONLY live (restartRequired: false) ModDeck options changed with zero mod/DLL changes,
        // apply immediately with backup and return cleanly to the multiplayer lobby without a second popup.
        var summary = deck.Summarize(trust);
        if (liveFastPath && syncedOptions > 0 && summary.Save && !summary.NeedsRestart)
        {
            SaveUiStateNow(flushToDisk: true);
            (applyGame ?? Apply.Game)(deck, trust, false);
            CloseWindow(original: false);
            return;
        }

        string hostName = ctx.LobbyInfo?.GameName ?? L10n.T("ui.mp.hostRoomFallback");
        string report = BuildHostSyncSummary(hostName, enabledCount, disabledCount, syncedOptions, syncResult,
            missingUnlinked, versionMismatch, optionReport?.InvalidEntries, summary.NeedsRestart);
        bool hasWarnings = (syncResult is { Failed: > 0 }) || missingUnlinked.Count > 0 ||
            versionMismatch.Count > 0 || (optionReport is { InvalidEntries.Count: > 0 });
        ShowBanner(
            FlattenForBanner(report),
            hasWarnings ? BannerTone.Warning : BannerTone.Info,
            autoDismissSeconds: null,
            key: "host-sync");
    }

    private static string BuildHostOptionConfirmPrompt(OptionSyncReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L10n.P("ui.mp.syncOptionsHeader", report.Diffs.Count, report.Diffs.Count));
        foreach (var d in report.Diffs.Take(MaxSyncPreviewItems))
        {
            string localShown = MultiplayerOptions.SanitizeDisplayValue(FormatOptionDisplayValue(d.Spec, d.LocalValue));
            string hostShown = MultiplayerOptions.SanitizeDisplayValue(FormatOptionDisplayValue(d.Spec, d.HostValue));
            sb.AppendLine(L10n.T("ui.mp.optionDiffLine", d.ModName, d.Spec.Label, localShown, hostShown));
        }
        int extra = report.Diffs.Count - MaxSyncPreviewItems;
        if (extra > 0) sb.AppendLine(L10n.P("ui.mp.optionDiffMore", extra, extra));
        sb.AppendLine();
        sb.Append(L10n.T(report.RequiresRestart ? "ui.mp.syncOptionsRestartNote" : "ui.mp.syncOptionsLiveNote"));
        return sb.ToString();
    }

    private static string BuildHostSyncSummary(
        string roomName,
        int enabledCount,
        int disabledCount,
        int syncedOptions,
        PresetSyncResult? dlResult,
        List<string> missingUnlinked,
        List<string> versionMismatch,
        IReadOnlyList<string>? invalidEntries,
        bool needsRestart)
    {
        var parts = new List<string>();
        if (enabledCount > 0) parts.Add(L10n.T("ui.action.status.enabled", enabledCount));
        if (disabledCount > 0) parts.Add(L10n.T("ui.action.status.disabled", disabledCount));
        if (syncedOptions > 0) parts.Add(L10n.P("ui.action.status.edited", syncedOptions, syncedOptions));
        if (dlResult is { Pending: > 0 }) parts.Add(L10n.P("ui.action.presetSync.summaryPending", dlResult.Pending, dlResult.Pending));
        if (dlResult is { Failed: > 0 }) parts.Add(L10n.P("ui.action.presetSync.summaryFailed", dlResult.Failed, dlResult.Failed));

        string sep = L10n.T("ui.action.compatibility.separator");
        var sb = new StringBuilder();
        sb.Append(parts.Count > 0
            ? L10n.T("ui.mp.hostSyncStaged", roomName, string.Join(sep, parts))
            : L10n.T("ui.mp.hostSyncNoChanges", roomName));
        if (needsRestart)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(L10n.T("ui.mp.hostSyncFinishHint"));
        }
        if (versionMismatch.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(L10n.P("ui.mp.hostSyncVersionMismatch", versionMismatch.Count, versionMismatch.Count, string.Join(sep, versionMismatch)));
        }
        if (invalidEntries is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(L10n.T("ui.mp.optionInvalidHeader"));
            sb.Append(' ');
            sb.Append(string.Join(sep, invalidEntries.Take(4).Select(v => MultiplayerOptions.SanitizeDisplayValue(v))));
        }
        if (missingUnlinked.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(L10n.P("ui.action.presetSync.missingLocalNote", missingUnlinked.Count, missingUnlinked.Count, string.Join(sep, missingUnlinked)));
        }
        return sb.ToString();
    }

    private void ApplySelectedProfile(Profile profile, bool keepActive)
    {
        deck.Select(profile);
        if (!keepActive) deck.Active = null;
        Refresh();
    }

    private static string BuildSyncConfirmPrompt(string presetName, PresetSyncPlan plan, Dictionary<ulong, string> titles)
    {
        var text = new StringBuilder();
        text.Append(L10n.P("ui.action.presetSync.confirmHeader", plan.MissingWorkshop.Count, presetName, plan.MissingWorkshop.Count));
        text.AppendLine();
        foreach (var item in plan.MissingWorkshop.Take(MaxSyncPreviewItems))
        {
            string wid = item.WorkshopId.ToString(CultureInfo.InvariantCulture);
            string label = titles.TryGetValue(item.WorkshopId, out var title) && !string.IsNullOrWhiteSpace(title)
                ? title : item.ModId;
            text.AppendLine(L10n.T("ui.action.presetSync.itemLine", label, wid));
        }
        int overflow = plan.MissingWorkshop.Count - MaxSyncPreviewItems;
        if (overflow > 0) text.AppendLine(L10n.P("ui.action.presetSync.moreItems", overflow, overflow));
        if (plan.MissingOther.Count > 0)
        {
            string sep = L10n.T("ui.action.compatibility.separator");
            text.AppendLine();
            text.Append(L10n.P("ui.action.presetSync.missingLocalNote", plan.MissingOther.Count,
                plan.MissingOther.Count, string.Join(sep, plan.MissingOther)));
        }
        return text.ToString().TrimEnd();
    }

    private static string BuildSyncSummary(string presetName, PresetSyncPlan plan, PresetSyncResult result)
    {
        var parts = new List<string>();
        if (result.Installed > 0) parts.Add(L10n.P("ui.action.presetSync.summaryInstalled", result.Installed, result.Installed));
        if (result.Pending > 0) parts.Add(L10n.P("ui.action.presetSync.summaryPending", result.Pending, result.Pending));
        if (result.Failed > 0) parts.Add(L10n.P("ui.action.presetSync.summaryFailed", result.Failed, result.Failed));
        var text = new StringBuilder();
        text.Append(L10n.T("ui.action.presetSync.summaryHeader", presetName, string.Join(L10n.T("ui.action.compatibility.separator"), parts)));
        if (result.Pending > 0)
        {
            text.AppendLine();
            text.AppendLine();
            text.Append(L10n.T("ui.action.presetSync.backgroundHint"));
        }
        if (plan.MissingOther.Count > 0)
        {
            string sep = L10n.T("ui.action.compatibility.separator");
            text.AppendLine();
            text.AppendLine();
            text.Append(L10n.P("ui.action.presetSync.missingLocalNote", plan.MissingOther.Count,
                plan.MissingOther.Count, string.Join(sep, plan.MissingOther)));
        }
        return text.ToString();
    }
}
