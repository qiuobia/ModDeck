using System.Globalization;
using System.Text;
using Halfling;
using Halfling.Gui.Dialogs;

namespace ModDeck;

internal sealed partial class DeckDialog
{
    private const int MaxSyncPreviewItems = 8;

    private Task SelectProfile(Profile profile, bool keepActive = true) =>
        SelectProfileCore(profile, keepActive, PresetSync.SteamClient,
            token => CatalogCache.LoadGame(token, refresh: true));

    internal async Task SelectProfileCore(
        Profile profile,
        bool keepActive,
        IWorkshopSyncClient client,
        Func<CancellationToken, Task<Deck>> scan,
        int pollIntervalMs = 500)
    {
        var plan = PresetSync.Analyze(deck, profile);
        if (plan.MissingWorkshop.Count == 0)
        {
            ApplySelectedProfile(profile, keepActive);
            return;
        }
        if (!client.IsAvailable)
        {
            string sep = L10n.T("ui.action.compatibility.separator");
            string allMissing = string.Join(sep, plan.MissingWorkshop.Select(item => item.ModId).Concat(plan.MissingOther));
            throw new InvalidOperationException(L10n.T("ui.action.presetSync.steamUnavailable", allMissing));
        }

        var uniqueIds = plan.MissingWorkshop.Select(item => item.WorkshopId).Distinct().ToArray();
        Dictionary<ulong, string> titles;
        SetPanesEnabled(false);
        try { titles = await client.QueryTitlesAsync(uniqueIds, lifetime.Token); }
        finally
        {
            if (!loading && !lifetime.IsCancellationRequested && App.Director.ContainsState(this)) SetPanesEnabled(true);
        }
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;

        string prompt = BuildSyncConfirmPrompt(profile.Name, plan, titles);
        if (!await Ask(prompt, L10n.T("ui.action.presetSync.subscribeAction"))) return;
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;

        using var waitCts = new CancellationTokenSource();
        var progress = new OneButtonDialog(
            StringTools.EscapeForXml(L10n.T("ui.action.presetSync.progress", 0, uniqueIds.Length)),
            StringTools.EscapeForXml(L10n.T("ui.action.presetSync.background")));
        progress.ButtonClicked += (_, _) => waitCts.Cancel();
        _ = App.Director.PushState(progress);

        PresetSyncResult result;
        try
        {
            result = await PresetSync.SyncAsync(
                plan.MissingWorkshop,
                client,
                (done, total) => progress.MessageLabel.Text = StringTools.EscapeForXml(L10n.T("ui.action.presetSync.progress", done, total)),
                waitCts.Token,
                lifetime.Token,
                pollIntervalMs);
        }
        finally
        {
            if (App.Director.ContainsState(progress)) App.Director.PopState(progress);
        }
        if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;

        if (result.Subscribed > 0 && result.Installed == 0) CatalogCache.Game.Invalidate();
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
            await OneButtonDialog.Show(
                StringTools.EscapeForXml(L10n.P("ui.action.presetSync.complete", result.Installed, result.Installed, profile.Name)),
                StringTools.EscapeForXml(L10n.T("ui.action.ok")));
            return;
        }

        string summary = BuildSyncSummary(profile.Name, plan, result);
        await OneButtonDialog.Show(StringTools.EscapeForXml(summary), StringTools.EscapeForXml(L10n.T("ui.action.ok")));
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
