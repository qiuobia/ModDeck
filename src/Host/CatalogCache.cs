using System.Diagnostics;
using Cosmoteer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.IO;
using Halfling.Logging;
using Steamworks;
using Steam = Cosmoteer.Steamworks.Steam;

namespace ModDeck;

internal sealed class CatalogCache(Func<Task<Deck>> read, Func<HashSet<AbsolutePath>> enabled) : IDisposable
{
    private const int WatcherBufferBytes = 64 * 1024;
    internal static readonly CatalogCache Game = new(ReadGame, () => new(Settings.EnabledMods));
    private static string? gameRoot;
    private static bool workshopCallbacks;
    private static int preloadStarted;
    private static readonly object knownWorkshopGate = new();
    private static readonly HashSet<ulong> knownWorkshopModIds = [];
    private readonly object gate = new();
    private readonly object snapshotGate = new();
    private readonly HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Root, string RootWithSep)> rootPrefixes = [];
    private readonly Dictionary<string, (FileSystemWatcher Watcher, bool IsParentFallback)> watchers = new(StringComparer.OrdinalIgnoreCase);
    private string? userDataRoot;
    private string? userDataRootWithSep;
    private FileSystemWatcher? userDataWatcher;
    private volatile bool userDataDirty;
    private Task<Deck>? pending;
    private long generation, pendingGeneration;
    private bool watchFailed, disposed;

    private static void SetGameRoot()
    {
        GameLanguage.Sync();
        string root = Entry.Root;
        if (!string.Equals(gameRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            gameRoot = root;
            Game.WatchUserData(root);
            Game.Invalidate();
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
        if (!workshopCallbacks && Steam.IsInitialized)
        {
            // These are process-wide invalidation signals, independent of windows.
            Steam.RegisterCallback<RemoteStoragePublishedFileSubscribed_t>(OnSubscribed);
            Steam.RegisterCallback<RemoteStoragePublishedFileUnsubscribed_t>(OnUnsubscribed);
            Steam.RegisterCallback<ItemInstalled_t>(OnInstalled);
            workshopCallbacks = true;
        }
        Game.WatchUserData(Entry.Root);
        Game.Watch([Paths.UserModsFolder.ToString(), Paths.BuiltInModsFolder.ToString()]);
        var deck = await Deck.ScanAsync(CancellationToken.None);
        lock (knownWorkshopGate)
        {
            knownWorkshopModIds.Clear();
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
        lock (knownWorkshopGate) known = knownWorkshopModIds.Count == 0 || knownWorkshopModIds.Contains(id);
        if (known) Game.Invalidate();
    }

    private static void OnInstalled(ItemInstalled_t e)
    {
        if (Steam.IsInitialized && e.m_unAppID != Steam.AppID) return;
        ulong id = e.m_nPublishedFileId.m_PublishedFileId;
        bool known;
        lock (knownWorkshopGate) known = knownWorkshopModIds.Contains(id);
        if (known || IsWorkshopModFolder(id)) Game.Invalidate();
    }

    internal void Invalidate()
    {
        lock (gate) generation++;
    }

    internal void MarkUserDataDirty() => userDataDirty = true;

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
        lock (snapshotGate)
        {
            if (userDataDirty)
            {
                userDataDirty = false;
                snapshot.RefreshUserData();
            }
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
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task<Deck> task;
            long version;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (pending == null || pendingGeneration != generation || pending.IsFaulted || pending.IsCanceled)
                {
                    long started = generation;
                    var next = read();
                    pendingGeneration = started;
                    pending = next;
                }
                task = pending;
                version = pendingGeneration;
            }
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
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (version != generation || task != pending) continue;
                return snapshot;
            }
        }
    }

    internal void WatchUserData(string root)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        lock (gate)
        {
            if (disposed) return;
            if (string.Equals(userDataRoot, normalized, StringComparison.OrdinalIgnoreCase) && userDataWatcher != null)
                return;
            userDataWatcher?.Dispose();
            userDataWatcher = null;
            userDataRoot = normalized;
            userDataRootWithSep = normalized.EndsWith(Path.DirectorySeparatorChar) ? normalized : normalized + Path.DirectorySeparatorChar;
            if (!Directory.Exists(normalized)) return;
            try
            {
                var w = new FileSystemWatcher(normalized)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = WatcherBufferBytes,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                w.Created += (_, e) => OnUserDataChanged(e.FullPath);
                w.Changed += (_, e) => OnUserDataChanged(e.FullPath);
                w.Deleted += (_, e) => OnUserDataChanged(e.FullPath);
                w.Renamed += (_, e) => { OnUserDataChanged(e.OldFullPath); OnUserDataChanged(e.FullPath); };
                w.Error += (_, _) => userDataDirty = true;
                w.EnableRaisingEvents = true;
                userDataWatcher = w;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                userDataDirty = true;
                Logger.Log("[ModDeck] " + L10n.T("log.cache.watchFailed", e.Message));
            }
        }
    }

    private void OnUserDataChanged(string path)
    {
        if (disposed || string.IsNullOrEmpty(path)) return;
        string name = Path.GetFileName(path);
        if (name.EndsWith(".seen", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return;
        if (userDataRootWithSep is { } prefix && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> rel = path.AsSpan(prefix.Length);
            if (rel.StartsWith("History\\Backups", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("Presets\\Trash", StringComparison.OrdinalIgnoreCase))
                return;
        }
        userDataDirty = true;
    }

    internal void Watch(IEnumerable<string> paths)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (watchFailed)
            {
                foreach (var entry in watchers.Values) entry.Watcher.Dispose();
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
                    rootPrefixes.Add((full, withSep));
                    added = true;
                }
            }
            RefreshWatchersLocked(added);
        }
    }

    private void RefreshWatchersLocked(bool forceCheck)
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

        // Dispose stale parent-fallback watchers once their target child directories exist.
        foreach (string existing in watchers.Keys.ToArray())
        {
            if (!desired.ContainsKey(existing))
            {
                watchers[existing].Watcher.Dispose();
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
                watcher?.Dispose();
                watchFailed = true;
                Logger.Log("[ModDeck] " + L10n.T("log.cache.watchFailed", e.Message));
            }
        }
    }

    private void Changed(object sender, FileSystemEventArgs e) => Changed(e.FullPath);
    private void Renamed(object sender, RenamedEventArgs e)
    {
        Changed(e.OldFullPath);
        Changed(e.FullPath);
    }

    private void Changed(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        string name = Path.GetFileName(path);
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(".moddeck-import-", StringComparison.OrdinalIgnoreCase))
            return;
        lock (gate)
        {
            if (disposed) return;
            for (int i = 0; i < rootPrefixes.Count; i++)
            {
                var (root, rootWithSep) = rootPrefixes[i];
                bool matches = string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) ||
                    (root.Length > path.Length && root.StartsWith(path, StringComparison.OrdinalIgnoreCase) &&
                     (path.EndsWith(Path.DirectorySeparatorChar) || root[path.Length] == Path.DirectorySeparatorChar));
                if (matches)
                {
                    generation++;
                    if (watchers.Values.Any(v => v.IsParentFallback)) RefreshWatchersLocked(forceCheck: true);
                    return;
                }
            }
        }
    }

    internal void WatchWorkshop(IEnumerable<ModInfo> mods) => Watch(mods
        .Where(m => m.InstallSource == ModInstallSource.Workshop)
        .Select(m => Path.GetDirectoryName(m.Folder.ToString())!).Where(p => p != null));

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var entry in watchers.Values) entry.Watcher.Dispose();
            watchers.Clear();
            userDataWatcher?.Dispose();
            userDataWatcher = null;
        }
    }
}
