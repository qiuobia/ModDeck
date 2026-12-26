using Cosmoteer.Mods;
using Halfling.IO;
using Halfling.ObjectText;
using Halfling.Serialization.ObjectText;
using ModDeck;

internal static partial class Test
{
    private static async Task CheckCatalogCache(Deck source, string scratch)
    {
        var snapshot = source.Copy(source.Initial);
        var extra = snapshot.All.Single(m => m.Id == "test.extra");
        snapshot.Profiles = [new("缓存样板", [extra.Id], new()
        {
            [extra.Id] = new() { ["value"] = "saved" }
        }, new() { [extra.Id] = extra.SourceKey }, new() { [extra.Id] = "123456789" })];
        snapshot.Previous = snapshot.Profiles[0];
        snapshot.Invalid = ["invalid preset"];
        var enabled = new HashSet<AbsolutePath>(snapshot.Initial);
        int reads = 0;
        using var cache = new CatalogCache(() => { reads++; return Task.FromResult(snapshot); }, () => new(enabled));
        var first = await cache.GetAsync(CancellationToken.None);
        var firstExtra = first.All.Single(m => m.Id == extra.Id);
        first.Toggle(firstExtra, true);
        first.Approved.Add(firstExtra.Libraries.Single());
        firstExtra.Alias = "draft alias";
        firstExtra.ConfigExpanded = false;
        var own = first.All.Single(m => m.Id == Entry.Id);
        own.Set(own.Specs.Single(s => s.Key == "compact"), "true");
        first.Profiles[0].Mods[0] = "draft.id";
        first.Profiles[0].Options[extra.Id]["value"] = "draft";
        first.Profiles[0].Sources![extra.Id] = "draft/source";
        first.Profiles[0].Workshop![extra.Id] = "999999999";
        first.Previous!.Options[extra.Id]["value"] = "draft history";
        first.Invalid.Clear();
        first.Issues.Clear();
        first.Initial.Clear();
        first.Active = "draft";
        var second = await cache.GetAsync(CancellationToken.None);
        var secondExtra = second.All.Single(m => m.Id == extra.Id);
        Check(reads == 1 && !ReferenceEquals(first, second) && !second.Dirty && !secondExtra.On,
            "cached opens reuse one scan and discard uncommitted selection, options and trust");
        Check(secondExtra.Alias == extra.Alias && secondExtra.ConfigExpanded && second.Active == null &&
            second.Initial.SetEquals(snapshot.Initial) && second.Invalid.SequenceEqual(snapshot.Invalid) && second.Issues.SequenceEqual(snapshot.Issues),
            "cached windows have independent aliases, folds, initial paths and diagnostics");
        Check(second.Profiles[0].Mods[0] == extra.Id && second.Profiles[0].Options[extra.Id]["value"] == "saved" &&
            second.Profiles[0].Sources![extra.Id] == extra.SourceKey && second.Profiles[0].Workshop![extra.Id] == "123456789" &&
            second.Previous!.Options[extra.Id]["value"] == "saved",
            "cached profiles, history, option maps, sources and workshop IDs are deep copied");
        enabled = [extra.Folder];
        var third = await cache.GetAsync(CancellationToken.None);
        Check(reads == 1 && third.Initial.SetEquals(enabled) && third.SelectedCount == 1 &&
            third.All.Single(m => m.Id == extra.Id).WasOn && !third.Dirty && !third.Issues.Any(s => s.Contains("未被游戏识别")),
            "cached opens use current native enabled paths and recompute unknown-path diagnostics");
        _ = await cache.GetAsync(CancellationToken.None, refresh: true);
        Check(reads == 2, "explicit refresh forces another scan");
        cache.Invalidate();
        _ = await cache.GetAsync(CancellationToken.None);
        Check(reads == 3, "invalidated catalogs are rebuilt before reuse");

        var stale = new TaskCompletionSource<Deck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fresh = new TaskCompletionSource<Deck>(TaskCreationOptions.RunContinuationsAsynchronously);
        int scans = 0;
        using var shared = new CatalogCache(() => ++scans == 1 ? stale.Task : fresh.Task, () => new(enabled));
        var preloading = shared.PreloadAsync();
        Check(scans == 1 && !preloading.IsCompleted, "startup preloading starts the scan before any window requests a model");
        var waiting = shared.GetAsync(CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        var closedWindow = shared.GetAsync(cancelled.Token);
        cancelled.Cancel();
        try { await closedWindow; throw new Exception("Cancelled window completed"); }
        catch (OperationCanceledException) { }
        Check(scans == 1 && !stale.Task.IsCompleted && !waiting.IsCompleted,
            "closing one window cancels only its wait and preserves the shared scan");
        shared.Invalidate();
        var newerWindow = shared.GetAsync(CancellationToken.None);
        var updated = snapshot.Copy(snapshot.Initial);
        updated.All.Single(m => m.Id == extra.Id).Alias = "updated files";
        fresh.SetResult(updated);
        var newer = await newerWindow.WaitAsync(TimeSpan.FromSeconds(5));
        stale.SetResult(snapshot);
        var older = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        var preloaded = await preloading.WaitAsync(TimeSpan.FromSeconds(5));
        Check(scans == 2 && newer.All.Single(m => m.Id == extra.Id).Alias == "updated files" &&
            older.All.Single(m => m.Id == extra.Id).Alias == "updated files" &&
            preloaded.All.Single(m => m.Id == extra.Id).Alias == "updated files",
            "startup preloading and windows share the latest scan even when files change mid-read");

        var rejected = new TaskCompletionSource<Deck>(TaskCreationOptions.RunContinuationsAsynchronously);
        int failureReads = 0;
        using var superseded = new CatalogCache(() => ++failureReads == 1 ? rejected.Task : Task.FromResult(updated), () => new(enabled));
        var oldWindow = superseded.GetAsync(CancellationToken.None);
        superseded.Invalidate();
        _ = await superseded.GetAsync(CancellationToken.None);
        rejected.SetException(new IOException("old files removed during update"));
        var recovered = await oldWindow.WaitAsync(TimeSpan.FromSeconds(5));
        Check(failureReads == 2 && recovered.All.Single(m => m.Id == extra.Id).Alias == "updated files",
            "a superseded failed scan joins the new catalog instead of failing its waiting window");

        int syncReads = 0;
        using var synchronous = new CatalogCache(() => ++syncReads switch
        {
            1 => Task.FromResult(snapshot),
            2 => throw new IOException("native discovery failed"),
            _ => Task.FromResult(updated)
        }, () => new(enabled));
        _ = await synchronous.GetAsync(CancellationToken.None);
        synchronous.Invalidate();
        try { await synchronous.GetAsync(CancellationToken.None); throw new Exception("Failed synchronous scan completed"); }
        catch (IOException) { }
        var afterFailure = await synchronous.GetAsync(CancellationToken.None);
        Check(syncReads == 3 && afterFailure.All.Single(m => m.Id == extra.Id).Alias == "updated files",
            "a synchronous discovery failure cannot relabel the previous snapshot as current");

        int attempts = 0;
        using var retry = new CatalogCache(() => ++attempts == 1
            ? Task.FromException<Deck>(new IOException("scan interrupted")) : Task.FromResult(snapshot), () => new(enabled));
        try { await retry.PreloadAsync(); throw new Exception("Failed scan completed"); }
        catch (IOException) { }
        _ = await retry.GetAsync(CancellationToken.None);
        Check(attempts == 2, "failed startup reads can be retried on the next open");
        retry.Dispose();
        Expect<ObjectDisposedException>(() => retry.GetAsync(CancellationToken.None).GetAwaiter().GetResult(),
            "disposed catalog cannot publish or start another scan");

        string watchedRoot = Path.Combine(scratch, "watched-catalog", "Mods");
        int watchedReads = 0;
        using var watched = new CatalogCache(() => { watchedReads++; return Task.FromResult(snapshot); }, () => new(enabled));
        watched.Watch([watchedRoot]);
        _ = await watched.GetAsync(CancellationToken.None);
        async Task Detect(Action change, string name)
        {
            int before = watchedReads;
            change();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            do
            {
                await Task.Delay(20, limit.Token);
                _ = await watched.GetAsync(limit.Token);
            } while (watchedReads == before);
            Check(true, name);
        }
        await Detect(() => Directory.CreateDirectory(watchedRoot), "creating a previously missing mod directory invalidates the catalog");
        string file = Path.Combine(watchedRoot, "mod.rules");
        await Detect(() => File.WriteAllText(file, "Version = 1"), "installing mod files invalidates the catalog");
        await Detect(() => File.AppendAllText(file, "\nName = Updated"), "updating mod files invalidates the catalog");
        string renamed = Path.Combine(watchedRoot, "renamed.rules");
        await Detect(() => File.Move(file, renamed), "renaming mod files invalidates the catalog");
        await Detect(() => File.Delete(renamed), "removing mod files invalidates the catalog");

        string target = Directory.CreateDirectory(Path.Combine(scratch, "ancestor-move-target")).FullName;
        string incoming = Directory.CreateDirectory(Path.Combine(scratch, "incoming-mod-tree")).FullName;
        Directory.CreateDirectory(Path.Combine(incoming, "Mods"));
        File.WriteAllText(Path.Combine(incoming, "Mods", "mod.rules"), "ID = test.moved");
        int movedReads = 0;
        using var moved = new CatalogCache(() => { movedReads++; return Task.FromResult(snapshot); }, () => new(enabled));
        moved.Watch([Path.Combine(target, "Container", "Mods")]);
        _ = await moved.GetAsync(CancellationToken.None);
        Directory.Move(incoming, Path.Combine(target, "Container"));
        using var movedLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (movedReads == 1)
        {
            await Task.Delay(20, movedLimit.Token);
            _ = await moved.GetAsync(movedLimit.Token);
        }
        Check(movedReads > 1, "moving a whole ancestor directory into place invalidates a missing nested mod root");

        // Warm synchronous cache reuse & two-layer user-data refresh without mod rescan
        string userRoot = Directory.CreateDirectory(Path.Combine(scratch, "userdata-cache-root")).FullName;
        var userMod = new Mod(extra.Info, userRoot, false, true);
        var userDeck = new Deck(userRoot, [userMod], []);
        int userScans = 0;
        using var twoLayer = new CatalogCache(() => { userScans++; return Task.FromResult(userDeck); }, () => new());
        twoLayer.WatchUserData(userRoot);
        Check(!twoLayer.TryGetCached(out _), "cold cache returns false from synchronous TryGetCached");
        _ = await twoLayer.GetAsync(CancellationToken.None);
        Check(userScans == 1 && twoLayer.TryGetCached(out var warmCopy) && warmCopy != null && userScans == 1,
            "warm cache returns synchronously without rescanning mods");
        // Writing .seen markers, .tmp files, History/Backups, or Presets/Trash must NOT trigger a mod catalog rescan
        File.WriteAllText(Path.Combine(userRoot, "sidebar-hint-v1.seen"), "");
        File.WriteAllText(Path.Combine(userRoot, "original-ui-hint.seen"), "");
        Directory.CreateDirectory(Path.Combine(userRoot, "History", "Backups", "20261222-test"));
        File.WriteAllText(Path.Combine(userRoot, "History", "Backups", "20261222-test", "settings.rules"), "");
        await Task.Delay(80);
        Check(twoLayer.TryGetCached(out var afterNoise) && afterNoise != null && userScans == 1,
            "UI marker files and backup writes never invalidate the scanned mod catalog");
        // Renaming an alias marks only user data dirty and refreshes aliases on next open without rescanning mods
        Options.WriteMap(Path.Combine(userRoot, "aliases.json"), new() { [userMod.AliasKey] = "缓存复用别名" });
        twoLayer.MarkUserDataDirty();
        Check(twoLayer.TryGetCached(out var refreshedAlias) && refreshedAlias != null && userScans == 1 &&
            refreshedAlias.All.Single().Alias == "缓存复用别名",
            "user-data changes refresh aliases on warm catalog without re-running mod discovery or DLL hashing");
    }

    private static void CheckFusionDocking(string project, string scratch, Trust trust)
    {
        string folder = Path.GetFullPath(Path.Combine(ResolveLoaderDir(project), "..", "3823079366"));
        string manifest = Path.Combine(folder, "mod.rules");
        if (!File.Exists(manifest))
        {
            Console.WriteLine("SKIP: Fusion Docking Workshop package is not installed");
            return;
        }
        var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(manifest));
        var info = new ModInfo(new AbsolutePath(folder), ModInstallSource.Workshop, "3823079366", reader, false);
        var mod = new Mod(info, Path.Combine(scratch, "fusion-docking"), false, info.IsCompatibleWithGameVersion());
        Check(mod.Id == "mangodachs.cosmoteer_fusion" && mod.Name == "Fusion Docking (YAML)" &&
            mod.ScanError == null && mod.IsYamlMod && mod.Kind == "YAML" &&
            mod.Libraries.Length == 1 && mod.Libraries[0].Name == "CosmoteerFusion.dll",
            "installed Fusion Docking parses native metadata and keeps its plugin without bundled Harmony");
        var deck = new Deck(Path.Combine(scratch, "fusion-docking"), [mod], []);
        deck.Toggle(mod, true);
        Trust.CheckSelection(deck);
        Check(trust.Pending(deck).All(item => item.Lib.Name == "CosmoteerFusion.dll") &&
            mod.Libraries.All(lib => lib.Digest.Length == 64),
            "Fusion Docking can be selected with only its plugin in the pending trust list");
    }

    private static void CheckBundledLibraries(string scratch)
    {
        string folder = Directory.CreateDirectory(Path.Combine(scratch, "bundled-harmony")).FullName;
        string harmony = Path.Combine(folder, "0Harmony.dll");
        File.Copy(typeof(HarmonyLib.Harmony).Assembly.Location, harmony);
        File.Copy(typeof(Test).Assembly.Location, Path.Combine(folder, "plugin.DLL"));
        string bin = Path.GetDirectoryName(typeof(Cosmoteer.GameApp).Assembly.Location)!;
        File.Copy(Path.Combine(bin, "winmm.dll"), Path.Combine(folder, "native.dll"));
        var libraries = Library.Scan(folder);
        Check(libraries.Length == 1 && libraries[0].Name == "plugin.DLL" && libraries[0].Digest.Length == 64,
            "bundled identical Harmony and native files are skipped while managed DLLs remain indexed");
        using (var stream = File.Open(harmony, FileMode.Append)) stream.WriteByte(0);
        Expect<InvalidDataException>(() => Library.Scan(folder), "bundled Harmony with changed bytes is not silently skipped");
        File.Delete(harmony);
        File.Copy(Path.Combine(bin, "ModLoader.dll"), Path.Combine(folder, "host.dll"));
        Expect<InvalidDataException>(() => Library.Scan(folder), "bundled host assemblies retain the stock trust fallback");
    }
}
