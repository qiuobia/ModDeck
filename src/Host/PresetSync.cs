using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Halfling;
using Halfling.Logging;
using Steamworks;
using Steam = Cosmoteer.Steamworks.Steam;

namespace ModDeck;

internal readonly record struct WorkshopTarget(string ModId, ulong WorkshopId);

internal sealed record PresetSyncPlan(IReadOnlyList<WorkshopTarget> MissingWorkshop, IReadOnlyList<string> MissingOther)
{
    public bool HasMissing => MissingWorkshop.Count > 0 || MissingOther.Count > 0;
}

internal sealed record PresetSyncResult(
    int Subscribed,
    int Installed,
    int Pending,
    int Failed,
    bool Backgrounded,
    IReadOnlyList<ulong>? PendingIds = null)
{
    public IReadOnlyList<ulong> EffectivePendingIds => PendingIds ?? Array.Empty<ulong>();
}

internal interface IWorkshopSyncClient
{
    bool IsAvailable { get; }
    Task<Dictionary<ulong, string>> QueryTitlesAsync(IReadOnlyList<ulong> workshopIds, CancellationToken token);
    Task<bool> SubscribeAsync(ulong workshopId, CancellationToken token);
    bool IsInstalled(ulong workshopId);
    bool StartDownload(ulong workshopId);
    IDisposable OnItemInstalled(Action<ulong> callback);
    IDisposable OnDownloadFailed(Action<ulong, string> callback) => PresetSync.NoopSubscription;
    bool IsDownloadingOrPending(ulong workshopId) => true;
}

internal static class PresetSync
{
    internal static readonly IDisposable NoopSubscription = new NoopDisposable();
    internal static readonly IWorkshopSyncClient SteamClient = new SteamWorkshopSyncClient();
    private const int PollIntervalMs = 500;
    private const int DefaultSubscribeTimeoutMs = 15_000;
    private const int DefaultStallTimeoutMs = 30_000;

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
        int pollIntervalMs = PollIntervalMs,
        int subscribeTimeoutMs = DefaultSubscribeTimeoutMs,
        Action<ulong>? onLateFailure = null,
        Action<ulong>? onLateInstalled = null,
        int stallTimeoutMs = DefaultStallTimeoutMs)
    {
        var ids = targets.Select(t => t.WorkshopId).Distinct().ToArray();
        if (ids.Length == 0) return new(0, 0, 0, 0, false, Array.Empty<ulong>());

        var gate = new object();
        var installedByEvent = new HashSet<ulong>();
        var failedByEvent = new Dictionary<ulong, string>();
        var installed = new HashSet<ulong>();
        var failed = new HashSet<ulong>();
        var waiting = new HashSet<ulong>();
        int subscribed = 0;
        int lastReported = 0;
        bool foregroundActive = true;
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void WakeLocked()
        {
            var current = signal;
            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            current.TrySetResult();
        }

        void ReportProgressIfForeground(int doneCount)
        {
            bool notify = false;
            lock (gate)
            {
                if (foregroundActive && doneCount != lastReported)
                {
                    lastReported = doneCount;
                    notify = true;
                }
            }
            if (notify) onProgress?.Invoke(doneCount, ids.Length);
        }

        void SignalInstalled(ulong workshopId)
        {
            lock (gate)
            {
                installedByEvent.Add(workshopId);
                WakeLocked();
            }
        }

        void SignalDownloadFailed(ulong workshopId, string reason)
        {
            lock (gate)
            {
                failedByEvent[workshopId] = reason;
                WakeLocked();
            }
        }

        using var subscription = client.OnItemInstalled(SignalInstalled);
        using var failureSubscription = client.OnDownloadFailed(SignalDownloadFailed);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(waitToken, lifetimeToken);

        onProgress?.Invoke(0, ids.Length);

        // Decouple subscribe+download pump from waitToken: clicking "Continue in background"
        // exits foreground wait immediately while remaining (>6) items still finish subscribing in background.
        // Only an explicit lifetime cancellation while foreground is active aborts the pump.
        var pumpCts = new CancellationTokenSource();
        using var lifetimeReg = lifetimeToken.Register(() =>
        {
            lock (gate)
            {
                if (foregroundActive)
                {
                    try { pumpCts.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
        });

        Task pumpTask = RunSubscribePumpAsync();
        bool backgroundedDuringSubscribe = false;
        try
        {
            await pumpTask.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!lifetimeToken.IsCancellationRequested && waitToken.IsCancellationRequested)
        {
            backgroundedDuringSubscribe = true;
        }

        lifetimeToken.ThrowIfCancellationRequested();

        if (backgroundedDuringSubscribe)
        {
            ulong[] pendingIds;
            int subscribedNow, installedNow, failedNow;
            lock (gate)
            {
                foregroundActive = false;
                subscribedNow = subscribed;
                installedNow = installed.Count;
                failedNow = failed.Count;
                var pendingList = new List<ulong>(ids.Length);
                for (int i = 0; i < ids.Length; i++)
                {
                    ulong id = ids[i];
                    if (!installed.Contains(id) && !failed.Contains(id)) pendingList.Add(id);
                }
                pendingIds = pendingList.ToArray();
            }
            return new(subscribedNow, installedNow, pendingIds.Length, failedNow, pendingIds.Length > 0, pendingIds);
        }

        var pendingCheck = new List<ulong>(ids.Length);
        var stalledSince = new Dictionary<ulong, long>();
        var retriedDownload = new HashSet<ulong>();

        while (!linked.IsCancellationRequested)
        {
            Task wake;
            bool changed = false;
            bool doneLoop = false;
            bool emitOnExit = false;
            int installedCountSnapshot;
            pendingCheck.Clear();
            lock (gate)
            {
                foreach (ulong id in waiting)
                {
                    if (installedByEvent.Contains(id))
                    {
                        installed.Add(id);
                        stalledSince.Remove(id);
                        changed = true;
                    }
                    else if (failedByEvent.TryGetValue(id, out string? reason))
                    {
                        Logger.Log($"[ModDeck] Workshop download {id} failed: {reason}");
                        failed.Add(id);
                        stalledSince.Remove(id);
                        changed = true;
                    }
                    else
                    {
                        pendingCheck.Add(id);
                    }
                }
                if (changed)
                {
                    waiting.ExceptWith(installed);
                    waiting.ExceptWith(failed);
                }
                installedCountSnapshot = installed.Count;
                wake = signal.Task;
                if (waiting.Count == 0)
                {
                    ReportProgressLocked(installedCountSnapshot, out bool emitNow);
                    emitOnExit = emitNow;
                    doneLoop = true;
                }
            }
            if (doneLoop)
            {
                if (emitOnExit) onProgress?.Invoke(installedCountSnapshot, ids.Length);
                break;
            }

            if (changed) ReportProgressIfForeground(installedCountSnapshot);

            for (int i = 0; i < pendingCheck.Count; i++)
            {
                ulong id = pendingCheck[i];
                if (client.IsInstalled(id))
                {
                    lock (gate)
                    {
                        waiting.Remove(id);
                        installed.Add(id);
                        installedCountSnapshot = installed.Count;
                    }
                    stalledSince.Remove(id);
                    changed = true;
                    continue;
                }

                if (stallTimeoutMs <= 0) continue;
                if (client.IsDownloadingOrPending(id))
                {
                    stalledSince.Remove(id);
                    continue;
                }

                long now = Stopwatch.GetTimestamp();
                if (!stalledSince.TryGetValue(id, out long since))
                {
                    stalledSince[id] = now;
                }
                else
                {
                    double elapsedMs = Stopwatch.GetElapsedTime(since, now).TotalMilliseconds;
                    if (elapsedMs >= stallTimeoutMs / 2.0 && retriedDownload.Add(id))
                    {
                        Logger.Log($"[ModDeck] Workshop download {id} inactive; retrying DownloadItem.");
                        client.StartDownload(id);
                    }
                    else if (elapsedMs >= stallTimeoutMs)
                    {
                        Logger.Log($"[ModDeck] Workshop download {id} stalled for {elapsedMs:F0}ms; marking failed.");
                        lock (gate)
                        {
                            waiting.Remove(id);
                            failed.Add(id);
                        }
                        stalledSince.Remove(id);
                        changed = true;
                    }
                }
            }

            int remaining;
            lock (gate)
            {
                remaining = waiting.Count;
                installedCountSnapshot = installed.Count;
            }
            if (changed) ReportProgressIfForeground(installedCountSnapshot);
            if (remaining == 0) break;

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
        ulong[] remainingIds;
        int finalSubscribed, finalInstalled, finalFailed;
        lock (gate)
        {
            foregroundActive = false;
            finalSubscribed = subscribed;
            finalInstalled = installed.Count;
            finalFailed = failed.Count;
            remainingIds = waiting.Count == 0 ? Array.Empty<ulong>() : waiting.ToArray();
        }
        return new(finalSubscribed, finalInstalled, remainingIds.Length, finalFailed,
            remainingIds.Length > 0 && waitToken.IsCancellationRequested, remainingIds);

        void ReportProgressLocked(int doneCount, out bool shouldInvoke)
        {
            if (foregroundActive && doneCount != lastReported)
            {
                lastReported = doneCount;
                shouldInvoke = true;
            }
            else
            {
                shouldInvoke = false;
            }
        }

        async Task RunSubscribePumpAsync()
        {
            var pumpToken = pumpCts.Token;
            bool anyBackgroundSubscribed = false;
            try
            {
                using var concurrency = new SemaphoreSlim(6);
                var subscribeTasks = new Task[ids.Length];
                for (int i = 0; i < ids.Length; i++)
                {
                    ulong id = ids[i];
                    subscribeTasks[i] = SubscribeOneAsync(id, concurrency, pumpToken);
                }
                await Task.WhenAll(subscribeTasks);
            }
            catch (OperationCanceledException) when (pumpToken.IsCancellationRequested) { }
            catch (Exception e) { Logger.Log("[ModDeck] Workshop background subscribe pump error: " + e.Message); }
            finally
            {
                lock (gate)
                {
                    anyBackgroundSubscribed = !foregroundActive && subscribed > 0;
                    pumpCts.Dispose();
                }
                if (anyBackgroundSubscribed) CatalogCache.Game.Invalidate();
            }
        }

        async Task SubscribeOneAsync(ulong id, SemaphoreSlim concurrency, CancellationToken pumpToken)
        {
            try { await concurrency.WaitAsync(pumpToken); }
            catch (OperationCanceledException) { return; }

            bool ok = false;
            try
            {
                pumpToken.ThrowIfCancellationRequested();
                using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(pumpToken);
                if (subscribeTimeoutMs > 0) itemCts.CancelAfter(subscribeTimeoutMs);
                ok = await client.SubscribeAsync(id, itemCts.Token);
            }
            catch (OperationCanceledException) when (pumpToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                Logger.Log($"[ModDeck] Workshop subscribe {id} timed out.");
                ok = false;
            }
            catch (Exception e)
            {
                Logger.Log($"[ModDeck] Workshop subscribe {id} failed: {e.Message}");
                ok = false;
            }
            finally
            {
                concurrency.Release();
            }

            if (!ok)
            {
                bool late;
                lock (gate)
                {
                    failed.Add(id);
                    late = !foregroundActive;
                    WakeLocked();
                }
                if (late) onLateFailure?.Invoke(id);
                return;
            }

            bool alreadyInstalled;
            lock (gate)
            {
                subscribed++;
                alreadyInstalled = installedByEvent.Contains(id);
            }

            if (alreadyInstalled || client.IsInstalled(id))
            {
                int doneCount;
                bool late;
                lock (gate)
                {
                    installed.Add(id);
                    doneCount = installed.Count;
                    late = !foregroundActive;
                    WakeLocked();
                }
                if (late) onLateInstalled?.Invoke(id);
                else ReportProgressIfForeground(doneCount);
                return;
            }

            bool started = client.StartDownload(id);
            if (!started && !client.IsInstalled(id) && !client.IsDownloadingOrPending(id))
            {
                Logger.Log($"[ModDeck] Workshop DownloadItem({id}) returned false and item is not downloading.");
                bool late;
                lock (gate)
                {
                    failed.Add(id);
                    late = !foregroundActive;
                    WakeLocked();
                }
                if (late) onLateFailure?.Invoke(id);
                return;
            }

            bool lateInstalled = false;
            lock (gate)
            {
                if (installedByEvent.Contains(id))
                {
                    installed.Add(id);
                    lateInstalled = !foregroundActive;
                }
                else
                {
                    waiting.Add(id);
                }
                WakeLocked();
            }
            if (lateInstalled) onLateInstalled?.Invoke(id);
        }
    }

    private sealed class SteamWorkshopSyncClient : IWorkshopSyncClient
    {
        private const int MaxTitleCacheEntries = 512;
        private static readonly ConcurrentDictionary<ulong, string> TitleCache = new();
        private static readonly ConcurrentDictionary<object, byte> ActiveCallResults = new();
        public bool IsAvailable => Steam.IsInitialized;

        private static void DispatchMainThread(Action action)
        {
            var director = App.Director;
            if (director?.MainThread != null && Thread.CurrentThread != director.MainThread)
                director.ExecuteOnMainThread(action);
            else
                action();
        }

        private static Task<T?> SendCallResultAsync<T>(Func<SteamAPICall_t> invoke, CancellationToken token) where T : struct
        {
            if (!Steam.IsInitialized) return Task.FromResult<T?>(null);
            if (token.IsCancellationRequested) return Task.FromCanceled<T?>(token);
            var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
            DispatchMainThread(() =>
            {
                if (!Steam.IsInitialized) { tcs.TrySetResult(null); return; }
                if (token.IsCancellationRequested) { tcs.TrySetCanceled(token); return; }

                SteamAPICall_t call;
                try { call = invoke(); }
                catch (Exception ex) { tcs.TrySetException(ex); return; }

                if (call == SteamAPICall_t.Invalid)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                int completed = 0;
                CallResult<T> cr = CallResult<T>.Create();
                CancellationTokenRegistration reg = default;
                ActiveCallResults[cr] = 0;
                cr.Set(call, (result, ioFailure) =>
                {
                    if (Interlocked.Exchange(ref completed, 1) != 0) return;
                    reg.Dispose();
                    ActiveCallResults.TryRemove(cr, out _);
                    try { cr.Dispose(); } catch { }
                    tcs.TrySetResult(ioFailure ? (T?)null : result);
                });

                if (token.CanBeCanceled)
                {
                    reg = token.Register(() => DispatchMainThread(() =>
                    {
                        if (Interlocked.Exchange(ref completed, 1) != 0) return;
                        ActiveCallResults.TryRemove(cr, out _);
                        try { cr.Cancel(); cr.Dispose(); } catch { }
                        tcs.TrySetCanceled(token);
                    }));
                }
            });
            return tcs.Task;
        }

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
                if (handle == UGCQueryHandle_t.Invalid) break;
                try
                {
                    var result = await SendCallResultAsync<SteamUGCQueryCompleted_t>(
                        () => SteamUGC.SendQueryUGCRequest(handle), timeout.Token);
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
                                if (TitleCache.Count >= MaxTitleCacheEntries) TitleCache.Clear();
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
            var result = await SendCallResultAsync<RemoteStorageSubscribePublishedFileResult_t>(
                () => SteamUGC.SubscribeItem(new PublishedFileId_t(workshopId)), token);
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

        public bool IsDownloadingOrPending(ulong workshopId)
        {
            if (!Steam.IsInitialized) return false;
            uint state = SteamUGC.GetItemState(new PublishedFileId_t(workshopId));
            return (state & (uint)(EItemState.k_EItemStateDownloading | EItemState.k_EItemStateDownloadPending)) != 0;
        }

        public bool StartDownload(ulong workshopId) =>
            Steam.IsInitialized && SteamUGC.DownloadItem(new PublishedFileId_t(workshopId), true);

        public IDisposable OnItemInstalled(Action<ulong> callback)
        {
            if (!Steam.IsInitialized) return NoopSubscription;
            void Handler(ItemInstalled_t e)
            {
                if (e.m_unAppID == Steam.AppID) callback(e.m_nPublishedFileId.m_PublishedFileId);
            }
            return RegisterMainThreadCallback<ItemInstalled_t>(Handler);
        }

        public IDisposable OnDownloadFailed(Action<ulong, string> callback)
        {
            if (!Steam.IsInitialized) return NoopSubscription;
            void Handler(DownloadItemResult_t e)
            {
                if (e.m_unAppID == Steam.AppID && e.m_eResult != EResult.k_EResultOK)
                    callback(e.m_nPublishedFileId.m_PublishedFileId, e.m_eResult.ToString());
            }
            return RegisterMainThreadCallback<DownloadItemResult_t>(Handler);
        }

        private static IDisposable RegisterMainThreadCallback<T>(Action<T> action)
        {
            var sub = new CallbackSubscription<T>(action);
            DispatchMainThread(sub.Register);
            return sub;
        }

        private sealed class CallbackSubscription<T>(Action<T> action) : IDisposable
        {
            private int disposed;
            private int registered;

            public void Register()
            {
                if (Volatile.Read(ref disposed) != 0 || !Steam.IsInitialized) return;
                if (Interlocked.Exchange(ref registered, 1) != 0) return;
                try { Steam.RegisterCallback(action); }
                catch { Volatile.Write(ref registered, 0); }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0 || !Steam.IsInitialized) return;
                DispatchMainThread(() =>
                {
                    if (Interlocked.Exchange(ref registered, 0) == 0 || !Steam.IsInitialized) return;
                    try { Steam.UnregisterCallback(action); }
                    catch { }
                });
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
