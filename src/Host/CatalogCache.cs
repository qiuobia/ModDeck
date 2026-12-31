using System.Diagnostics;
using System.Globalization;
using Cosmoteer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.IO;
using Halfling.Logging;
using Steamworks;
using Steam = Cosmoteer.Steamworks.Steam;

namespace ModDeck;

[Flags]
internal enum UserDataDirtyFlags
{
    None = 0,
    Aliases = 1,
    Options = 2,
    Profiles = 4,
    Language = 8,
    All = Aliases | Options | Profiles | Language
}

internal sealed class CatalogCache(Func<Task<Deck>> read, Func<HashSet<AbsolutePath>> enabled) : IDisposable
{
    private const int WatcherBufferBytes = 64 * 1024;
    private const int MaxSupersededRetries = 3;
    private const int SupersededDebounceMs = 150;
    internal static readonly CatalogCache Game = new(ReadGame, () => new(Settings.EnabledMods));
    private static readonly object GameInitGate = new();
    private static string? gameRoot;
    private static bool workshopCallbacks;
    private static int preloadStarted;
    private static readonly object knownWorkshopGate = new();
    private static readonly HashSet<ulong> knownWorkshopModIds = [];
    private static bool knownWorkshopPopulated;

    private sealed record UserDataWatchState(string Root, string RootWithSep, bool IsFallback);

    private readonly object gate = new();
    private readonly object snapshotGate = new();
    private readonly HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Root, string RootWithSep, bool IsWorkshopRoot)> rootPrefixes = [];
    private readonly Dictionary<string, (FileSystemWatcher Watcher, bool IsParentFallback)> watchers = new(StringComparer.OrdinalIgnoreCase);
    private volatile UserDataWatchState? userDataState;
    private FileSystemWatcher? userDataWatcher;
    private volatile bool userDataWatchFailed;
    private int userDataDirtyMask;
    private int userDataUpgradeQueued;
    private int catalogUpgradeQueued;
    internal static event Action<ulong>? WorkshopModInstalled;
    private Task<Deck>? pending;
    private long generation, pendingGeneration;
    private bool watchFailed;
    private volatile bool disposed;

    private static void SetGameRoot()
    {
        GameLanguage.Sync();
        string root = Entry.Root;
        bool changed;
        lock (GameInitGate)
        {
            changed = !string.Equals(gameRoot, root, StringComparison.OrdinalIgnoreCase);
            if (changed) gameRoot = root;
        }
        if (changed)
        {
            Game.WatchUserData(root);
            Game.Invalidate();
        }
        else
        {
            Game.EnsureUserDataWatcher();
        }
    }

    internal static Task<Deck> LoadGame(CancellationToken token, bool refresh = false)
    {
        SetGameRoot();
        return Game.GetAsync(token, refresh);
    }

    internal static bool TryGetWarmGame(out Deck? deck)
    {
        SetGameRoot();
        return Game.TryGetCached(out deck);
    }

    // The first title screen runs after native loading has finished and on the
    // Director's synchronization context. Later title screens reuse this work.
    internal static void PreloadGame()
    {
        if (GameApp.IsDemo || GameApp.IsNoModsMode || Interlocked.Exchange(ref preloadStarted, 1) != 0) return;
        _ = PreloadGameAsync();
    }

    private static async Task PreloadGameAsync()
    {
        var timer = Stopwatch.StartNew();
        try
        {
            SetGameRoot();
            Logger.Log("[ModDeck] " + L10n.T("log.cache.preloadStart"));
            int count = await Game.PreloadCountAsync();
            Logger.Log("[ModDeck] " + L10n.T("log.cache.preloadReady", count, timer.ElapsedMilliseconds));
            await DeckImages.PrewarmAsync();
            await DeckDialog.PrewarmStandbyAsync();
        }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.cache.preloadFailed", e)); }
    }

    internal Task<Deck> PreloadAsync() => GetAsync(CancellationToken.None);

    private async Task<int> PreloadCountAsync()
    {
        var snapshot = await ResolveSnapshotAsync(CancellationToken.None, refresh: false);
        return snapshot.All.Count;
    }

    private static async Task<Deck> ReadGame()
    {
        // Let the title screen or loading message draw before game/Steam discovery.
        await App.Director.UntilNewFrame(1);
        bool registerCallbacks = false;
        if (Steam.IsInitialized)
        {
            lock (GameInitGate)
            {
                if (!workshopCallbacks)
                {
                    workshopCallbacks = true;
                    registerCallbacks = true;
                }
            }
        }
        if (registerCallbacks)
        {
            // These are process-wide invalidation signals, independent of windows.
            Steam.RegisterCallback<RemoteStoragePublishedFileSubscribed_t>(OnSubscribed);
            Steam.RegisterCallback<RemoteStoragePublishedFileUnsubscribed_t>(OnUnsubscribed);
            Steam.RegisterCallback<ItemInstalled_t>(OnInstalled);
        }
        Game.WatchUserData(Entry.Root);
        Game.Watch([Paths.UserModsFolder.ToString(), Paths.BuiltInModsFolder.ToString()]);
        var deck = await Deck.ScanAsync(CancellationToken.None);
        var cloudSync = CloudPresets.Sync(deck.Store, deck.Root, deck.CloudPresets);
        if (cloudSync.LocalChanged) deck.ReloadProfiles();
        lock (knownWorkshopGate)
        {
            knownWorkshopModIds.Clear();
            knownWorkshopPopulated = true;
            foreach (var mod in deck.All)
            {
                if (mod.Info.InstallSource == ModInstallSource.Workshop &&
                    PresetSync.TryParseWorkshopId(mod.Info.SteamID, out ulong wid))
                    knownWorkshopModIds.Add(wid);
            }
        }
        return deck;
    }

    private static bool IsWorkshopModFolder(ulong workshopId)
    {
        if (!Steam.IsInitialized) return true;
        if (!SteamUGC.GetItemInstallInfo(new PublishedFileId_t(workshopId), out _, out string folder, 10240u, out _))
            return true;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return true;
        return HasModManifest(folder);
    }

    private static bool HasModManifest(string folder)
    {
        try
        {
            if (File.Exists(Path.Combine(folder, "mod.rules"))) return true;
            foreach (string _ in Directory.EnumerateFiles(folder, "mod_*.rules", SearchOption.TopDirectoryOnly))
                return true;
            return false;
        }
        catch { return true; }
    }

    private static void OnSubscribed(RemoteStoragePublishedFileSubscribed_t e)
    {
        if (IsWorkshopModFolder(e.m_nPublishedFileId.m_PublishedFileId)) Game.Invalidate();
    }

    private static void OnUnsubscribed(RemoteStoragePublishedFileUnsubscribed_t e)
    {
        ulong id = e.m_nPublishedFileId.m_PublishedFileId;
        bool known;
        lock (knownWorkshopGate) known = !knownWorkshopPopulated || knownWorkshopModIds.Contains(id);
        if (known) Game.Invalidate();
    }

    private static void OnInstalled(ItemInstalled_t e)
    {
        if (Steam.IsInitialized && e.m_unAppID != Steam.AppID) return;
        ulong id = e.m_nPublishedFileId.m_PublishedFileId;
        bool known;
        lock (knownWorkshopGate) known = knownWorkshopModIds.Contains(id);
        if (known || IsWorkshopModFolder(id))
        {
            Game.Invalidate();
            try { WorkshopModInstalled?.Invoke(id); }
            catch (Exception ex) { Logger.Log("[ModDeck] WorkshopModInstalled handler error: " + ex.Message); }
        }
    }

    internal void Invalidate()
    {
        lock (gate) generation++;
    }

    internal void MarkUserDataDirty(UserDataDirtyFlags flags = UserDataDirtyFlags.All)
    {
        if (flags != UserDataDirtyFlags.None)
            Interlocked.Or(ref userDataDirtyMask, (int)flags);
        EnsureUserDataWatcher();
    }

    internal void EnsureUserDataWatcher()
    {
        FileSystemWatcher? toDispose = null;
        lock (gate)
        {
            if (disposed || userDataState == null) return;
            if (!userDataWatchFailed && userDataWatcher != null && !userDataState.IsFallback) return;
            if (userDataWatchFailed || userDataWatcher == null || Directory.Exists(userDataState.Root))
                toDispose = SetupUserDataWatcherLocked(userDataState.Root);
        }
        DisposeWatcherSafe(toDispose);
    }

    internal bool TryGetCached(out Deck? deck)
    {
        Deck? snapshot = null;
        lock (gate)
        {
            if (disposed || watchFailed) { deck = null; return false; }
            if (pending is { IsCompletedSuccessfully: true } && pendingGeneration == generation)
                snapshot = pending.Result;
        }
        if (snapshot == null) { deck = null; return false; }
        deck = MaterializeCopy(snapshot);
        return true;
    }

    private Deck MaterializeCopy(Deck snapshot)
    {
        if (userDataWatchFailed) EnsureUserDataWatcher();
        lock (snapshotGate)
        {
            var dirty = (UserDataDirtyFlags)Interlocked.Exchange(ref userDataDirtyMask, 0);
            if (dirty != UserDataDirtyFlags.None)
                snapshot.RefreshUserData(dirty);
            return snapshot.Copy(enabled());
        }
    }

    internal async Task<Deck> GetAsync(CancellationToken token, bool refresh = false)
    {
        var snapshot = await ResolveSnapshotAsync(token, refresh);
        return MaterializeCopy(snapshot);
    }

    private async Task<Deck> ResolveSnapshotAsync(CancellationToken token, bool refresh)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (refresh || watchFailed) generation++;
        }
        int supersededAttempts = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task<Deck> task;
            long version;
            TaskCompletionSource<Deck>? starter = null;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (pending == null || pendingGeneration != generation || pending.IsFaulted || pending.IsCanceled)
                {
                    long started = generation;
                    starter = new TaskCompletionSource<Deck>(TaskCreationOptions.RunContinuationsAsynchronously);
                    pendingGeneration = started;
                    pending = starter.Task;
                    // Fresh scan reads up-to-date user data; clear pre-existing dirty bits so
                    // the first warm open does not trigger a redundant synchronous RefreshUserData.
                    Interlocked.Exchange(ref userDataDirtyMask, 0);
                }
                task = pending;
                version = pendingGeneration;
            }
            if (starter != null) StartReadInto(starter);
            // Closing one window only cancels its wait, not another window's scan.
            Deck snapshot;
            try { snapshot = await task.WaitAsync(token); }
            catch
            {
                token.ThrowIfCancellationRequested();
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (version != generation || task != pending) continue;
                }
                throw;
            }
            token.ThrowIfCancellationRequested();
            bool superseded;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                superseded = version != generation || task != pending;
            }
            if (!superseded) return snapshot;
            if (++supersededAttempts > MaxSupersededRetries) return snapshot;
            await Task.Delay(SupersededDebounceMs, token);
        }
    }

    private void StartReadInto(TaskCompletionSource<Deck> target)
    {
        Task<Deck> actual;
        try { actual = read(); }
        catch (Exception ex)
        {
            target.TrySetException(ex);
            ObserveFaulted(target.Task);
            return;
        }
        _ = actual.ContinueWith(static (t, state) =>
        {
            var tcs = (TaskCompletionSource<Deck>)state!;
            if (t.IsCompletedSuccessfully) tcs.TrySetResult(t.Result);
            else if (t.IsCanceled) tcs.TrySetCanceled();
            else if (t.Exception != null) tcs.TrySetException(t.Exception.InnerExceptions);
        }, target, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        ObserveFaulted(target.Task);
    }

    private static void ObserveFaulted(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static void DisposeWatcherSafe(FileSystemWatcher? watcher)
    {
        if (watcher == null) return;
        try { watcher.Dispose(); }
        catch { }
    }

    internal void WatchUserData(string root)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        FileSystemWatcher? toDispose = null;
        lock (gate)
        {
            if (disposed) return;
            var cur = userDataState;
            if (!userDataWatchFailed && cur != null &&
                string.Equals(cur.Root, normalized, StringComparison.OrdinalIgnoreCase) &&
                userDataWatcher != null && (!cur.IsFallback || !Directory.Exists(normalized)))
                return;
            toDispose = SetupUserDataWatcherLocked(normalized);
        }
        DisposeWatcherSafe(toDispose);
    }

    private FileSystemWatcher? SetupUserDataWatcherLocked(string normalized)
    {
        var previous = userDataWatcher;
        userDataWatcher = null;
        string withSep = normalized.EndsWith(Path.DirectorySeparatorChar) ? normalized : normalized + Path.DirectorySeparatorChar;

        string? watchFolder = normalized;
        bool isFallback = false;
        while (watchFolder != null && !Directory.Exists(watchFolder))
        {
            watchFolder = Path.GetDirectoryName(watchFolder);
            isFallback = true;
        }
        userDataState = new UserDataWatchState(normalized, withSep, isFallback);
        if (watchFolder == null)
        {
            userDataWatchFailed = true;
            Interlocked.Or(ref userDataDirtyMask, (int)UserDataDirtyFlags.All);
            return previous;
        }

        FileSystemWatcher? w = null;
        try
        {
            w = new FileSystemWatcher(watchFolder)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = WatcherBufferBytes,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            w.Created += (_, e) => OnUserDataChanged(e.FullPath);
            w.Changed += (_, e) => OnUserDataChanged(e.FullPath);
            w.Deleted += (_, e) => OnUserDataChanged(e.FullPath);
            w.Renamed += (_, e) => { OnUserDataChanged(e.OldFullPath); OnUserDataChanged(e.FullPath); };
            w.Error += (_, _) =>
            {
                userDataWatchFailed = true;
                Interlocked.Or(ref userDataDirtyMask, (int)UserDataDirtyFlags.All);
                ScheduleUserDataWatcherUpgrade();
            };
            w.EnableRaisingEvents = true;
            userDataWatcher = w;
            userDataWatchFailed = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            DisposeWatcherSafe(w);
            userDataWatchFailed = true;
            Interlocked.Or(ref userDataDirtyMask, (int)UserDataDirtyFlags.All);
            Logger.Log("[ModDeck] " + L10n.T("log.cache.watchFailed", e.Message));
        }
        return previous;
    }

    private void ScheduleUserDataWatcherUpgrade()
    {
        if (disposed || Interlocked.CompareExchange(ref userDataUpgradeQueued, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(static state =>
        {
            var self = (CatalogCache)state!;
            try { self.EnsureUserDataWatcher(); }
            finally { Volatile.Write(ref self.userDataUpgradeQueued, 0); }
        }, this);
    }

    private static bool StartsWithPathSegment(ReadOnlySpan<char> rel, ReadOnlySpan<char> segment) =>
        rel.StartsWith(segment, StringComparison.OrdinalIgnoreCase) &&
        (rel.Length == segment.Length || rel[segment.Length] == Path.DirectorySeparatorChar || rel[segment.Length] == Path.AltDirectorySeparatorChar);

    private void OnUserDataChanged(string path)
    {
        if (disposed || string.IsNullOrEmpty(path)) return;
        var st = userDataState;
        if (st == null) return;
        string root = st.Root;
        string prefix = st.RootWithSep;
        bool inside = string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        bool ancestor = !inside && root.Length > path.Length &&
            root.StartsWith(path, StringComparison.OrdinalIgnoreCase) &&
            (path.EndsWith(Path.DirectorySeparatorChar) || root[path.Length] == Path.DirectorySeparatorChar);
        if (!inside && !ancestor) return;

        if (st.IsFallback && Directory.Exists(root))
            ScheduleUserDataWatcherUpgrade();

        string name = Path.GetFileName(path);
        if (name.EndsWith(".seen", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, UiState.FileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, CloudPresetSync.TombstoneFileName, StringComparison.OrdinalIgnoreCase))
            return;

        UserDataDirtyFlags flag = UserDataDirtyFlags.All;
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> rel = path.AsSpan(prefix.Length);
            if (StartsWithPathSegment(rel, "History\\Backups") ||
                StartsWithPathSegment(rel, "Presets\\Trash") ||
                StartsWithPathSegment(rel, "History\\Presets\\Trash"))
                return;
            if (rel.Equals("aliases.json", StringComparison.OrdinalIgnoreCase))
                flag = UserDataDirtyFlags.Aliases;
            else if (rel.StartsWith("options-", StringComparison.OrdinalIgnoreCase) &&
                     rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                flag = UserDataDirtyFlags.Options;
            else if (StartsWithPathSegment(rel, "Presets") || StartsWithPathSegment(rel, "History"))
                flag = UserDataDirtyFlags.Profiles;
        }
        Interlocked.Or(ref userDataDirtyMask, (int)flag);
    }

    internal void Watch(IEnumerable<string> paths, bool isWorkshopRoot = false)
    {
        List<FileSystemWatcher>? toDispose = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (watchFailed)
            {
                toDispose = new List<FileSystemWatcher>(watchers.Count);
                foreach (var entry in watchers.Values) toDispose.Add(entry.Watcher);
                watchers.Clear();
                watchFailed = false;
            }
            bool added = false;
            foreach (string path in paths)
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (roots.Add(full))
                {
                    string withSep = full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
                    rootPrefixes.Add((full, withSep, isWorkshopRoot));
                    added = true;
                }
                else if (isWorkshopRoot)
                {
                    for (int i = 0; i < rootPrefixes.Count; i++)
                    {
                        if (string.Equals(rootPrefixes[i].Root, full, StringComparison.OrdinalIgnoreCase) && !rootPrefixes[i].IsWorkshopRoot)
                        {
                            rootPrefixes[i] = (rootPrefixes[i].Root, rootPrefixes[i].RootWithSep, true);
                            break;
                        }
                    }
                }
            }
            RefreshWatchersLocked(added, ref toDispose);
        }
        if (toDispose != null)
            for (int i = 0; i < toDispose.Count; i++) DisposeWatcherSafe(toDispose[i]);
    }

    private void RefreshWatchersLocked(bool forceCheck, ref List<FileSystemWatcher>? toDispose)
    {
        if (!forceCheck && watchers.Count > 0 && !watchers.Values.Any(v => v.IsParentFallback)) return;
        var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots)
        {
            // Watch the nearest existing parent if missing, and upgrade to the exact folder once it exists.
            string? folder = root;
            bool isFallback = false;
            while (folder != null && !Directory.Exists(folder))
            {
                folder = Path.GetDirectoryName(folder);
                isFallback = true;
            }
            if (folder == null) { watchFailed = true; continue; }
            string key = Path.TrimEndingDirectorySeparator(folder);
            if (!desired.TryGetValue(key, out bool existingFallback))
                desired[key] = isFallback;
            else
                desired[key] = existingFallback && isFallback;
        }

        // Collect stale parent-fallback watchers to dispose after releasing gate.
        foreach (string existing in watchers.Keys.ToArray())
        {
            if (!desired.ContainsKey(existing))
            {
                toDispose ??= [];
                toDispose.Add(watchers[existing].Watcher);
                watchers.Remove(existing);
            }
        }

        foreach (var (folder, isFallback) in desired)
        {
            if (watchers.TryGetValue(folder, out var current))
            {
                if (current.IsParentFallback != isFallback) watchers[folder] = (current.Watcher, isFallback);
                continue;
            }
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = WatcherBufferBytes,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watcher.Created += Changed;
                watcher.Changed += Changed;
                watcher.Deleted += Changed;
                watcher.Renamed += Renamed;
                watcher.Error += (_, _) =>
                {
                    lock (gate) { watchFailed = true; generation++; }
                };
                watcher.EnableRaisingEvents = true;
                watchers.Add(folder, (watcher, isFallback));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                DisposeWatcherSafe(watcher);
                watchFailed = true;
                Logger.Log("[ModDeck] " + L10n.T("log.cache.watchFailed", e.Message));
            }
        }
    }

    private void ScheduleCatalogWatcherUpgrade()
    {
        if (disposed || Interlocked.CompareExchange(ref catalogUpgradeQueued, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(static state =>
        {
            var self = (CatalogCache)state!;
            List<FileSystemWatcher>? toDispose = null;
            try
            {
                lock (self.gate)
                {
                    if (!self.disposed && self.watchers.Values.Any(v => v.IsParentFallback))
                        self.RefreshWatchersLocked(forceCheck: true, ref toDispose);
                }
            }
            finally
            {
                Volatile.Write(ref self.catalogUpgradeQueued, 0);
                if (toDispose != null)
                    for (int i = 0; i < toDispose.Count; i++) DisposeWatcherSafe(toDispose[i]);
            }
        }, this);
    }

    private static bool IsRelevantCatalogFile(string path)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith(".ship.png", StringComparison.OrdinalIgnoreCase)) return false;
        string ext = Path.GetExtension(name);
        if (ext.Length == 0) return true; // Deleted/renamed directory or extensionless folder entry
        return name.EndsWith(".rules", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "moddeck.json", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRelevantForRoot(string path, string root, string rootWithSep, bool isWorkshopRoot, bool isChangeEvent)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return !isChangeEvent;
        if (root.Length > path.Length && root.StartsWith(path, StringComparison.OrdinalIgnoreCase) &&
            (path.EndsWith(Path.DirectorySeparatorChar) || root[path.Length] == Path.DirectorySeparatorChar))
            return !isChangeEvent;
        if (!path.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) return false;

        ReadOnlySpan<char> rel = path.AsSpan(rootWithSep.Length);
        if (rel.IsEmpty) return !isChangeEvent;
        int sep = rel.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (isWorkshopRoot)
        {
            string itemName = (sep < 0 ? rel : rel[..sep]).ToString();
            string itemFolder = Path.Combine(root, itemName);
            if (Directory.Exists(itemFolder))
            {
                if (!HasModManifest(itemFolder)) return false;
            }
            else if (ulong.TryParse(itemName, NumberStyles.None, CultureInfo.InvariantCulture, out ulong wid))
            {
                lock (knownWorkshopGate)
                {
                    if (knownWorkshopPopulated && !knownWorkshopModIds.Contains(wid))
                        return false;
                }
            }
        }

        // Ignore directory LastWriteTime Changed events caused by non-manifest child writes;
        // directory Created/Deleted/Renamed events still invalidate the catalog.
        if (Directory.Exists(path)) return !isChangeEvent;
        return IsRelevantCatalogFile(path);
    }

    private void Changed(object sender, FileSystemEventArgs e) => Changed(e.FullPath, e.ChangeType == WatcherChangeTypes.Changed);
    private void Renamed(object sender, RenamedEventArgs e)
    {
        Changed(e.OldFullPath, isChangeEvent: false);
        Changed(e.FullPath, isChangeEvent: false);
    }

    private void Changed(string path, bool isChangeEvent)
    {
        if (disposed || string.IsNullOrEmpty(path)) return;
        string name = Path.GetFileName(path);
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(".moddeck-import-", StringComparison.OrdinalIgnoreCase))
            return;

        (string Root, string RootWithSep, bool IsWorkshopRoot)[] snapshot;
        bool hasFallback;
        lock (gate)
        {
            if (disposed || rootPrefixes.Count == 0) return;
            snapshot = rootPrefixes.ToArray();
            hasFallback = watchers.Values.Any(v => v.IsParentFallback);
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            var (root, rootWithSep, isWorkshopRoot) = snapshot[i];
            if (IsRelevantForRoot(path, root, rootWithSep, isWorkshopRoot, isChangeEvent))
            {
                lock (gate)
                {
                    if (disposed) return;
                    generation++;
                }
                if (hasFallback) ScheduleCatalogWatcherUpgrade();
                return;
            }
        }
    }

    internal void WatchWorkshop(IEnumerable<ModInfo> mods) => Watch(mods
        .Where(m => m.InstallSource == ModInstallSource.Workshop)
        .Select(m => Path.GetDirectoryName(m.Folder.ToString())!).Where(p => p != null), isWorkshopRoot: true);

    public void Dispose()
    {
        List<FileSystemWatcher>? toDispose = null;
        FileSystemWatcher? userWatcher = null;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (watchers.Count > 0)
            {
                toDispose = new List<FileSystemWatcher>(watchers.Count);
                foreach (var entry in watchers.Values) toDispose.Add(entry.Watcher);
                watchers.Clear();
            }
            userWatcher = userDataWatcher;
            userDataWatcher = null;
        }
        if (toDispose != null)
            for (int i = 0; i < toDispose.Count; i++) DisposeWatcherSafe(toDispose[i]);
        DisposeWatcherSafe(userWatcher);
    }
}
