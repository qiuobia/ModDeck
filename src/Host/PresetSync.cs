using System.Collections.Concurrent;
using System.Globalization;
using Halfling.Logging;
using Steamworks;
using Steam = Cosmoteer.Steamworks.Steam;

namespace ModDeck;

internal readonly record struct WorkshopTarget(string ModId, ulong WorkshopId);

internal sealed record PresetSyncPlan(IReadOnlyList<WorkshopTarget> MissingWorkshop, IReadOnlyList<string> MissingOther)
{
    public bool HasMissing => MissingWorkshop.Count > 0 || MissingOther.Count > 0;
}

internal sealed record PresetSyncResult(int Subscribed, int Installed, int Pending, int Failed, bool Backgrounded);

internal interface IWorkshopSyncClient
{
    bool IsAvailable { get; }
    Task<Dictionary<ulong, string>> QueryTitlesAsync(IReadOnlyList<ulong> workshopIds, CancellationToken token);
    Task<bool> SubscribeAsync(ulong workshopId, CancellationToken token);
    bool IsInstalled(ulong workshopId);
    bool StartDownload(ulong workshopId);
    IDisposable OnItemInstalled(Action<ulong> callback);
}

internal static class PresetSync
{
    internal static readonly IWorkshopSyncClient SteamClient = new SteamWorkshopSyncClient();
    private const int PollIntervalMs = 500;

    internal static PresetSyncPlan Analyze(Deck deck, Profile profile)
    {
        var byId = deck.All.ToLookup(m => m.Id, StringComparer.Ordinal);
        var missingWorkshop = new List<WorkshopTarget>();
        var missingOther = new List<string>();
        foreach (string id in profile.Mods)
        {
            if (profile.Sources?.TryGetValue(id, out string? source) == true)
            {
                bool hasExact = byId[id].Any(m => string.Equals(m.SourceKey, source, StringComparison.OrdinalIgnoreCase));
                if (hasExact) continue;
                if (TryParseWorkshopSource(source, out ulong wid)) missingWorkshop.Add(new(id, wid));
                else missingOther.Add(id);
                continue;
            }
            if (byId.Contains(id)) continue;
            if (profile.Workshop?.TryGetValue(id, out string? rawId) == true && TryParseWorkshopId(rawId, out ulong workshopId))
                missingWorkshop.Add(new(id, workshopId));
            else
                missingOther.Add(id);
        }
        return new(missingWorkshop, missingOther);
    }

    internal static bool TryParseWorkshopId(string? raw, out ulong id) =>
        ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;

    private static bool TryParseWorkshopSource(string source, out ulong id)
    {
        const string prefix = "workshop/";
        if (source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return TryParseWorkshopId(source[prefix.Length..], out id);
        id = 0;
        return false;
    }

    internal static async Task<PresetSyncResult> SyncAsync(
        IReadOnlyList<WorkshopTarget> targets,
        IWorkshopSyncClient client,
        Action<int, int>? onProgress,
        CancellationToken waitToken,
        CancellationToken lifetimeToken,
        int pollIntervalMs = PollIntervalMs)
    {
        var ids = targets.Select(t => t.WorkshopId).Distinct().ToArray();
        if (ids.Length == 0) return new(0, 0, 0, 0, false);

        var gate = new object();
        var installedByEvent = new HashSet<ulong>();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void SignalInstalled(ulong workshopId)
        {
            lock (gate)
            {
                installedByEvent.Add(workshopId);
                var current = signal;
                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                current.TrySetResult();
            }
        }

        int subscribed = 0, failed = 0;
        var installed = new HashSet<ulong>();
        var waiting = new HashSet<ulong>();
        using var subscription = client.OnItemInstalled(SignalInstalled);

        onProgress?.Invoke(0, ids.Length);
        int lastReported = 0;
        using (var concurrency = new SemaphoreSlim(6))
        {
            var subscribeTasks = new Task<(ulong Id, bool Ok)>[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                ulong id = ids[i];
                subscribeTasks[i] = SubscribeOneAsync(id);
            }
            var results = await Task.WhenAll(subscribeTasks);
            foreach (var (id, ok) in results)
            {
                if (!ok)
                {
                    failed++;
                    continue;
                }
                subscribed++;
                bool alreadyInstalled;
                lock (gate) alreadyInstalled = installedByEvent.Contains(id);
                if (alreadyInstalled || client.IsInstalled(id))
                {
                    installed.Add(id);
                }
                else
                {
                    waiting.Add(id);
                    client.StartDownload(id);
                }
            }
            if (installed.Count != lastReported)
            {
                lastReported = installed.Count;
                onProgress?.Invoke(lastReported, ids.Length);
            }

            async Task<(ulong Id, bool Ok)> SubscribeOneAsync(ulong id)
            {
                await concurrency.WaitAsync(lifetimeToken);
                try
                {
                    lifetimeToken.ThrowIfCancellationRequested();
                    bool ok = await client.SubscribeAsync(id, lifetimeToken);
                    return (id, ok);
                }
                finally { concurrency.Release(); }
            }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(waitToken, lifetimeToken);
        var pendingCheck = new List<ulong>(waiting.Count);
        while (waiting.Count > 0 && !linked.IsCancellationRequested)
        {
            Task wake;
            bool changed = false;
            pendingCheck.Clear();
            lock (gate)
            {
                foreach (ulong id in waiting)
                {
                    if (installedByEvent.Contains(id))
                    {
                        installed.Add(id);
                        changed = true;
                    }
                    else
                    {
                        pendingCheck.Add(id);
                    }
                }
                wake = signal.Task;
            }
            if (changed) waiting.ExceptWith(installed);
            for (int i = 0; i < pendingCheck.Count; i++)
            {
                ulong id = pendingCheck[i];
                if (client.IsInstalled(id))
                {
                    waiting.Remove(id);
                    installed.Add(id);
                    changed = true;
                }
            }
            if (changed && installed.Count != lastReported)
            {
                lastReported = installed.Count;
                onProgress?.Invoke(lastReported, ids.Length);
            }
            if (waiting.Count == 0) break;
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            try
            {
                await Task.WhenAny(wake, Task.Delay(pollIntervalMs, delayCts.Token));
                delayCts.Cancel();
            }
            catch (OperationCanceledException) when (!lifetimeToken.IsCancellationRequested)
            {
                break;
            }
        }

        lifetimeToken.ThrowIfCancellationRequested();
        return new(subscribed, installed.Count, waiting.Count, failed, waiting.Count > 0 && waitToken.IsCancellationRequested);
    }

    private sealed class SteamWorkshopSyncClient : IWorkshopSyncClient
    {
        private static readonly ConcurrentDictionary<ulong, string> TitleCache = new();
        public bool IsAvailable => Steam.IsInitialized;

        public async Task<Dictionary<ulong, string>> QueryTitlesAsync(IReadOnlyList<ulong> workshopIds, CancellationToken token)
        {
            var names = new Dictionary<ulong, string>();
            if (!Steam.IsInitialized || workshopIds.Count == 0) return names;
            var toQuery = new List<PublishedFileId_t>();
            var seen = new HashSet<ulong>();
            for (int i = 0; i < workshopIds.Count; i++)
            {
                ulong wid = workshopIds[i];
                if (!seen.Add(wid)) continue;
                if (TitleCache.TryGetValue(wid, out string? cached)) names[wid] = cached;
                else toQuery.Add(new PublishedFileId_t(wid));
            }
            if (toQuery.Count == 0) return names;
            var ids = toQuery.ToArray();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2.5));
            for (int start = 0; start < ids.Length; start += 50)
            {
                if (timeout.IsCancellationRequested) break;
                int count = Math.Min(50, ids.Length - start);
                var batch = new PublishedFileId_t[count];
                Array.Copy(ids, start, batch, 0, count);
                UGCQueryHandle_t handle = SteamUGC.CreateQueryUGCDetailsRequest(batch, (uint)count);
                try
                {
                    var result = await Steam.GetAsyncResult<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(handle))
                        .WaitAsync(timeout.Token);
                    if (result is { m_eResult: EResult.k_EResultOK } completed)
                    {
                        for (uint i = 0; i < completed.m_unNumResultsReturned; i++)
                        {
                            if (SteamUGC.GetQueryUGCResult(handle, i, out var details) &&
                                !string.IsNullOrWhiteSpace(details.m_rgchTitle))
                            {
                                ulong fid = details.m_nPublishedFileId.m_PublishedFileId;
                                string title = details.m_rgchTitle.Trim();
                                names[fid] = title;
                                TitleCache[fid] = title;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
                catch (Exception e) { Logger.Log("[ModDeck] " + e.Message); break; }
                finally { SteamUGC.ReleaseQueryUGCRequest(handle); }
            }
            return names;
        }

        public async Task<bool> SubscribeAsync(ulong workshopId, CancellationToken token)
        {
            if (!Steam.IsInitialized) return false;
            var result = await Steam.GetAsyncResult<RemoteStorageSubscribePublishedFileResult_t>(
                    SteamUGC.SubscribeItem(new PublishedFileId_t(workshopId)))
                .WaitAsync(token);
            return result is { m_eResult: EResult.k_EResultOK };
        }

        public bool IsInstalled(ulong workshopId)
        {
            if (!Steam.IsInitialized) return false;
            var id = new PublishedFileId_t(workshopId);
            uint state = SteamUGC.GetItemState(id);
            return (state & (uint)EItemState.k_EItemStateInstalled) != 0 &&
                   (state & (uint)EItemState.k_EItemStateNeedsUpdate) == 0 &&
                   SteamUGC.GetItemInstallInfo(id, out _, out _, 10240u, out _);
        }

        public bool StartDownload(ulong workshopId) =>
            Steam.IsInitialized && SteamUGC.DownloadItem(new PublishedFileId_t(workshopId), true);

        public IDisposable OnItemInstalled(Action<ulong> callback)
        {
            if (!Steam.IsInitialized) return NoopDisposable.Instance;
            void Handler(ItemInstalled_t e)
            {
                if (e.m_unAppID == Steam.AppID) callback(e.m_nPublishedFileId.m_PublishedFileId);
            }
            Action<ItemInstalled_t> action = Handler;
            Steam.RegisterCallback(action);
            return new CallbackSubscription(action);
        }

        private sealed class CallbackSubscription(Action<ItemInstalled_t> action) : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0 || !Steam.IsInitialized) return;
                try { Steam.UnregisterCallback(action); }
                catch { }
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
