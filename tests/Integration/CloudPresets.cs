using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ModDeck;

internal sealed class FakeCloudPresetStorage : ICloudPresetStorage
{
    private readonly Dictionary<string, byte[]> files = new(StringComparer.OrdinalIgnoreCase);

    public bool IsAvailable { get; set; } = true;
    public bool ThrowOnRead { get; set; }
    public bool ThrowOnWrite { get; set; }
    public bool FailWrite { get; set; }
    public int ReadCount { get; private set; }
    public int WriteCount { get; private set; }

    public byte[]? GetRaw(string fileName = CloudPresetSync.CloudFileName) =>
        files.TryGetValue(fileName, out byte[]? data) ? data.ToArray() : null;

    public void SetRaw(byte[] data, string fileName = CloudPresetSync.CloudFileName) =>
        files[fileName] = data.ToArray();

    public void Clear() => files.Clear();

    public byte[]? Read(string fileName)
    {
        ReadCount++;
        if (ThrowOnRead) throw new IOException("injected cloud read failure");
        return files.TryGetValue(fileName, out byte[]? data) ? data.ToArray() : null;
    }

    public bool Write(string fileName, byte[] data)
    {
        WriteCount++;
        if (ThrowOnWrite) throw new IOException("injected cloud write failure");
        if (FailWrite) return false;
        files[fileName] = data.ToArray();
        return true;
    }
}

internal static class CloudPresetsTests
{
    internal static void Run(string scratch, Action<bool, string> check)
    {
        string baseDir = Path.Combine(scratch, "cloud-presets");
        Directory.CreateDirectory(baseDir);

        DateTime t0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        static void SaveWithTime(ProfileStore store, Profile profile, DateTime utc)
        {
            store.Save(profile, overwrite: true);
            string path = Path.Combine(store.Folder, profile.Name + ".yaml");
            File.SetLastWriteTimeUtc(path, utc);
            ProfileStore.InvalidateCache(path);
        }

        // Scenario 1 & 2: First-time upload + Empty PC pull + 2nd run zero writes
        {
            string rootA = Path.Combine(baseDir, "s1-a");
            string rootB = Path.Combine(baseDir, "s1-b");
            var storeA = new ProfileStore(rootA);
            var storeB = new ProfileStore(rootB);
            var cloud = new FakeCloudPresetStorage();

            var alpha = new Profile(
                "Alpha",
                [CloudPresetSync.SelfModId, "mod.alpha"],
                new() { [CloudPresetSync.SelfModId] = new() { ["compact"] = "true" }, ["mod.alpha"] = new() { ["rate"] = "2" } },
                Workshop: new() { ["mod.alpha"] = "111222333" });
            var beta = new Profile("Beta 联机", ["mod.beta"], new());
            SaveWithTime(storeA, alpha, t0);
            SaveWithTime(storeA, beta, t0.AddSeconds(5));

            var r1 = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(10));
            check(r1.Attempted && r1.Succeeded && r1.Pushed == 2 && r1.Pulled == 0 && r1.DeletedLocal == 0 &&
                  !r1.LocalChanged && r1.CloudChanged && r1.SkippedReason == null && cloud.WriteCount == 1,
                "cloud presets: first-time upload pushes local presets to empty cloud");

            int writesAfterUpload = cloud.WriteCount;
            var r2 = CloudPresetSync.Sync(storeB, rootB, cloud, enabled: true, utcNow: () => t0.AddSeconds(12));
            var listB = storeB.List(out var errorsB);
            string alphaPathB = Path.Combine(storeB.Folder, "Alpha.yaml");
            DateTime alphaMtimeB = File.GetLastWriteTimeUtc(alphaPathB);
            check(r2.Attempted && r2.Succeeded && r2.Pulled == 2 && r2.Pushed == 0 && r2.DeletedLocal == 0 &&
                  r2.LocalChanged && !r2.CloudChanged && cloud.WriteCount == writesAfterUpload &&
                  errorsB.Count == 0 && listB.Count == 2 && alphaMtimeB == t0,
                "cloud presets: empty PC pulls all presets with preserved mtime and zero cloud writes");

            var r2Repeat = CloudPresetSync.Sync(storeB, rootB, cloud, enabled: true, utcNow: () => t0.AddSeconds(15));
            check(r2Repeat.Attempted && r2Repeat.Succeeded && r2Repeat.Pulled == 0 && r2Repeat.Pushed == 0 &&
                  r2Repeat.DeletedLocal == 0 && !r2Repeat.LocalChanged && !r2Repeat.CloudChanged &&
                  cloud.WriteCount == writesAfterUpload && File.GetLastWriteTimeUtc(alphaPathB) == t0,
                "cloud presets: second sync on synced PC performs zero local and cloud writes");

            // Scenario 3: Cloud newer update overwrites local and moves superseded local copy to Presets/Trash
            var alphaV2 = new Profile(
                "Alpha",
                [CloudPresetSync.SelfModId, "mod.alpha", "mod.extra"],
                new() { ["mod.alpha"] = new() { ["rate"] = "5" } },
                Workshop: new() { ["mod.alpha"] = "111222333" });
            SaveWithTime(storeA, alphaV2, t0.AddSeconds(20));
            var r3Push = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(21));
            check(r3Push.Succeeded && r3Push.Pushed == 1 && r3Push.CloudChanged && !r3Push.LocalChanged,
                "cloud presets: newer local edit on PC-A pushes update to cloud");

            var r3Pull = CloudPresetSync.Sync(storeB, rootB, cloud, enabled: true, utcNow: () => t0.AddSeconds(22));
            var bAlpha = storeB.List(out _).Single(p => p.Name == "Alpha");
            string trashDirB = Path.Combine(storeB.Folder, "Trash");
            string[] trashedAlphas = Directory.Exists(trashDirB)
                ? Directory.GetFiles(trashDirB, "Alpha.yaml", SearchOption.AllDirectories)
                : [];
            Profile? archivedOld = trashedAlphas.Length > 0 ? ProfileStore.ParseText(File.ReadAllText(trashedAlphas[0])) : null;
            check(r3Pull.Succeeded && r3Pull.Pulled == 1 && r3Pull.LocalChanged && !r3Pull.CloudChanged &&
                  bAlpha.Mods.SequenceEqual(alphaV2.Mods) && bAlpha.Options["mod.alpha"]["rate"] == "5" &&
                  bAlpha.ModifiedUtc == t0.AddSeconds(20) &&
                  archivedOld != null && archivedOld.Options["mod.alpha"]["rate"] == "2",
                "cloud presets: cloud newer update overwrites local and archives old local file to Presets/Trash");

            // Scenario 4: Local newer update on PC-B pushes to cloud and converges on PC-A
            var alphaV3 = new Profile("Alpha", ["mod.alpha"], new() { ["mod.alpha"] = new() { ["rate"] = "9" } });
            SaveWithTime(storeB, alphaV3, t0.AddSeconds(30));
            var r4Push = CloudPresetSync.Sync(storeB, rootB, cloud, enabled: true, utcNow: () => t0.AddSeconds(31));
            var r4PullA = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(32));
            var aAlpha = storeA.List(out _).Single(p => p.Name == "Alpha");
            check(r4Push.Succeeded && r4Push.Pushed == 1 && r4Push.CloudChanged && !r4Push.LocalChanged &&
                  r4PullA.Succeeded && r4PullA.Pulled == 1 && r4PullA.LocalChanged &&
                  aAlpha.Options["mod.alpha"]["rate"] == "9",
                "cloud presets: local newer update pushes to cloud and converges across PCs");

            // Scenario 5: Delete tombstone cross-PC sync moves remote local copy to Trash and prevents resurrection
            DateTime alphaModifiedA = aAlpha.ModifiedUtc;
            storeA.Delete("Alpha");
            CloudPresetSync.RecordLocalDelete(rootA, "Alpha", alphaModifiedA, utcNow: () => t0.AddSeconds(40));
            var r5DeletePush = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(40));
            var r5DeletePull = CloudPresetSync.Sync(storeB, rootB, cloud, enabled: true, utcNow: () => t0.AddSeconds(41));
            int trashCountB = Directory.GetFiles(trashDirB, "Alpha.yaml", SearchOption.AllDirectories).Length;
            var r5ResyncA = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(42));
            var r5ResyncB = CloudPresetSync.Sync(storeB, rootB, cloud, enabled: true, utcNow: () => t0.AddSeconds(43));
            check(r5DeletePush.Succeeded && r5DeletePush.CloudChanged && !r5DeletePush.LocalChanged &&
                  r5DeletePull.Succeeded && r5DeletePull.DeletedLocal == 1 && r5DeletePull.LocalChanged && !r5DeletePull.CloudChanged &&
                  storeB.List(out _).All(p => p.Name != "Alpha") && trashCountB == 2 &&
                  !r5ResyncA.LocalChanged && !r5ResyncA.CloudChanged &&
                  !r5ResyncB.LocalChanged && !r5ResyncB.CloudChanged &&
                  storeA.List(out _).All(p => p.Name != "Alpha"),
                "cloud presets: delete tombstone propagates across PCs, backs up to Trash, and never resurrects");
        }

        // Scenario 6 & 7: Offline delete + online sync, and millisecond save -> delete -> recreate via CloudPresets facade
        {
            string rootA = Path.Combine(baseDir, "s6-a");
            string rootB = Path.Combine(baseDir, "s6-b");
            var storeA = new ProfileStore(rootA);
            var storeB = new ProfileStore(rootB);
            var fake = new FakeCloudPresetStorage();
            var previousStorage = CloudPresets.Storage;
            CloudPresets.Storage = fake;
            try
            {
                // Scenario 6: Offline delete must record local tombstone and delete from cloud once back online
                storeA.Save(new Profile("OfflineVictim", ["mod.v"], new()), overwrite: true);
                var up = CloudPresets.SyncAfterSave(storeA, rootA, "OfflineVictim", enabled: true);
                check(up.Succeeded && up.Pushed == 1 && up.CloudChanged,
                    "cloud presets: SyncAfterSave uploads new preset via CloudPresets facade");

                DateTime victimMtime = storeA.List(out _).Single(p => p.Name == "OfflineVictim").ModifiedUtc;
                fake.IsAvailable = false;
                storeA.Delete("OfflineVictim");
                var offlineDel = CloudPresets.SyncAfterDelete(storeA, rootA, "OfflineVictim", victimMtime, enabled: true);
                string tombFile = Path.Combine(rootA, CloudPresetSync.TombstoneFileName);
                check(!offlineDel.Attempted && offlineDel.SkippedReason == "unavailable" && File.Exists(tombFile),
                    "cloud presets: offline SyncAfterDelete records local tombstone even when Steam Cloud is unavailable");

                fake.IsAvailable = true;
                var backOnline = CloudPresets.Sync(storeA, rootA, enabled: true);
                var pullB = CloudPresets.Sync(storeB, rootB, enabled: true);
                check(backOnline.Succeeded && backOnline.Pulled == 0 && !backOnline.LocalChanged && backOnline.CloudChanged &&
                      storeA.List(out _).Count == 0 && storeB.List(out _).Count == 0 && pullB.Pulled == 0,
                    "cloud presets: coming back online deletes cloud preset instead of resurrecting offline-deleted preset");

                // Scenario 7: Millisecond save -> delete -> recreate beats tombstone via ClearLocalTombstone + BumpMtimePast
                storeA.Save(new Profile("Flash", ["mod.old"], new()), overwrite: true);
                CloudPresets.SyncAfterSave(storeA, rootA, "Flash", enabled: true);
                DateTime flashOldMtime = storeA.List(out _).Single(p => p.Name == "Flash").ModifiedUtc;
                storeA.Delete("Flash");
                var delFlash = CloudPresets.SyncAfterDelete(storeA, rootA, "Flash", flashOldMtime, enabled: true);
                CloudPresets.Sync(storeB, rootB, enabled: true);
                check(delFlash.Succeeded && delFlash.CloudChanged, "cloud presets: delete Flash synced to cloud");

                // Recreate with exact same/earlier timestamp as tombstone to prove BumpMtimePast wins even within 1ms
                string flashPath = Path.Combine(storeA.Folder, "Flash.yaml");
                storeA.Save(new Profile("Flash", ["mod.reborn"], new()), overwrite: true);
                File.SetLastWriteTimeUtc(flashPath, flashOldMtime);
                ProfileStore.InvalidateCache(flashPath);

                var recreate = CloudPresets.SyncAfterSave(storeA, rootA, "Flash", enabled: true);
                var pullReborn = CloudPresets.Sync(storeB, rootB, enabled: true);
                var bFlash = storeB.List(out _).SingleOrDefault(p => p.Name == "Flash");
                check(recreate.Succeeded && recreate.Pushed == 1 && recreate.CloudChanged &&
                      pullReborn.Succeeded && pullReborn.Pulled == 1 &&
                      bFlash != null && bFlash.Mods.SequenceEqual(["mod.reborn"]),
                    "cloud presets: millisecond save -> delete -> recreate clears tombstone, bumps mtime, and wins");
            }
            finally
            {
                CloudPresets.Storage = previousStorage;
            }
        }

        // Scenario 8: Identical content with local Sources -> zero overwrite (preserves Sources & mtime) and zero upload
        {
            string rootA = Path.Combine(baseDir, "s8-a");
            var storeA = new ProfileStore(rootA);
            var cloud = new FakeCloudPresetStorage();
            var multi = new Profile(
                "MultiCopy",
                ["mod.dup"],
                new() { ["mod.dup"] = new() { ["level"] = "3" } },
                Sources: new() { ["mod.dup"] = "local/my-local-copy" },
                Workshop: new() { ["mod.dup"] = "987654321" });
            SaveWithTime(storeA, multi, t0);

            var push = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(1));
            int writesBefore = cloud.WriteCount;
            string localPath = Path.Combine(storeA.Folder, "MultiCopy.yaml");
            DateTime mtimeBefore = File.GetLastWriteTimeUtc(localPath);

            var resync = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(10));
            var reloaded = storeA.List(out _).Single();
            var withoutSources = multi with { Sources = null, ModifiedUtc = t0.AddHours(5) };
            check(push.Succeeded && push.Pushed == 1 &&
                  resync.Succeeded && !resync.LocalChanged && !resync.CloudChanged &&
                  cloud.WriteCount == writesBefore &&
                  File.GetLastWriteTimeUtc(localPath) == mtimeBefore &&
                  reloaded.Sources != null && reloaded.Sources["mod.dup"] == "local/my-local-copy" &&
                  CloudPresetSync.ContentEquals(multi, withoutSources) &&
                  !CloudPresetSync.ContentEquals(multi, multi with { Name = "multicopy" }),
                "cloud presets: identical content with local Sources causes zero overwrite, zero upload, and preserves Sources");
        }

        // Scenario 9: Security sanitization (never leaks Sources, autoTrustAll, cloudPresets, showIds, paths, or DLL trust)
        {
            string rootA = Path.Combine(baseDir, "s9-a");
            string rootB = Path.Combine(baseDir, "s9-b");
            var storeA = new ProfileStore(rootA);
            var storeB = new ProfileStore(rootB);
            var cloud = new FakeCloudPresetStorage();

            var sensitive = new Profile(
                "Sensitive",
                [CloudPresetSync.SelfModId, "mod.ws"],
                new()
                {
                    [CloudPresetSync.SelfModId] = new()
                    {
                        ["autoTrustAll"] = "true",
                        ["cloudPresets"] = "false",
                        ["showIds"] = "true",
                        ["compact"] = "true"
                    }
                },
                Sources: new() { ["mod.ws"] = "local/C:/Users/SecretUser/PrivateModDir" },
                Workshop: new() { ["mod.ws"] = "123456789" });
            var onlyLocalSelf = new Profile(
                "OnlyLocalSelf",
                [CloudPresetSync.SelfModId],
                new()
                {
                    [CloudPresetSync.SelfModId] = new()
                    {
                        ["autoTrustAll"] = "true",
                        ["cloudPresets"] = "false",
                        ["showIds"] = "true"
                    }
                });
            SaveWithTime(storeA, sensitive, t0);
            SaveWithTime(storeA, onlyLocalSelf, t0.AddSeconds(1));

            var sync = CloudPresetSync.Sync(storeA, rootA, cloud, enabled: true, utcNow: () => t0.AddSeconds(2));
            string json = Encoding.UTF8.GetString(cloud.GetRaw()!);
            using var doc = JsonDocument.Parse(json);
            JsonElement onlyLocalEl = doc.RootElement.GetProperty("presets").EnumerateArray()
                .Single(e => e.GetProperty("name").GetString() == "OnlyLocalSelf");
            bool onlyLocalHasSelfKey = onlyLocalEl.GetProperty("options").TryGetProperty(CloudPresetSync.SelfModId, out _);

            var directDirty = new Profile(
                "Direct",
                [CloudPresetSync.SelfModId, "mod.a", "mod.b"],
                new() { [CloudPresetSync.SelfModId] = new() { ["autoTrustAll"] = "true", ["cloudPresets"] = "false", ["showIds"] = "true" } },
                Sources: new() { ["mod.a"] = "local/secret" },
                Workshop: new() { ["mod.a"] = "0042", ["mod.b"] = "0", ["mod.orphan"] = "999" });
            var sanitizedDirect = CloudPresetSync.SanitizeForCloud(directDirty);

            // Also verify pulling a hand-tampered cloud payload strips sources & local-only keys before writing local disk
            cloud.SetRaw(Encoding.UTF8.GetBytes($$"""
            {
              "version": 1,
              "presets": [
                {
                  "name": "Tampered",
                  "modifiedUtc": "{{t0.AddSeconds(5).ToString("O", CultureInfo.InvariantCulture)}}",
                  "mods": ["{{CloudPresetSync.SelfModId}}"],
                  "sources": { "{{CloudPresetSync.SelfModId}}": "local/C:/Evil" },
                  "options": {
                    "{{CloudPresetSync.SelfModId}}": {
                      "autoTrustAll": "true",
                      "cloudPresets": "false",
                      "showIds": "true",
                      "compact": "true"
                    }
                  }
                }
              ],
              "tombstones": {}
            }
            """));
            var pullTampered = CloudPresetSync.Sync(storeB, rootB, cloud, enabled: true, utcNow: () => t0.AddSeconds(6));
            var pulledTampered = storeB.List(out _).Single(p => p.Name == "Tampered");

            check(sync.Succeeded &&
                  !json.Contains("sources", StringComparison.OrdinalIgnoreCase) &&
                  !json.Contains("SecretUser", StringComparison.OrdinalIgnoreCase) &&
                  !json.Contains("PrivateModDir", StringComparison.OrdinalIgnoreCase) &&
                  !json.Contains("autoTrustAll", StringComparison.OrdinalIgnoreCase) &&
                  !json.Contains("cloudPresets", StringComparison.OrdinalIgnoreCase) &&
                  !json.Contains("showIds", StringComparison.OrdinalIgnoreCase) &&
                  !json.Contains("trusted", StringComparison.OrdinalIgnoreCase) &&
                  !json.Contains("digest", StringComparison.OrdinalIgnoreCase) &&
                  json.Contains("\"compact\":\"true\"", StringComparison.Ordinal) &&
                  json.Contains("\"123456789\"", StringComparison.Ordinal) &&
                  !onlyLocalHasSelfKey &&
                  sanitizedDirect.Sources == null &&
                  sanitizedDirect.Options.Count == 0 &&
                  sanitizedDirect.Workshop != null && sanitizedDirect.Workshop.Count == 1 && sanitizedDirect.Workshop["mod.a"] == "42" &&
                  pullTampered.Succeeded && pulledTampered.Sources == null &&
                  pulledTampered.Options[CloudPresetSync.SelfModId].Count == 1 &&
                  pulledTampered.Options[CloudPresetSync.SelfModId]["compact"] == "true",
                "cloud presets: security sanitization strips Sources, autoTrustAll, cloudPresets, showIds, paths, and invalid workshop IDs");
        }

        // Scenario 10: Graceful degradation on corrupt JSON, future version 99, oversize, exceptions, quota failure, and single-entry isolation
        {
            string rootA = Path.Combine(baseDir, "s10-a");
            var storeA = new ProfileStore(rootA);
            SaveWithTime(storeA, new Profile("LocalSafe", ["mod.safe"], new()), t0);

            // 10a: Corrupt JSON
            var cloudCorrupt = new FakeCloudPresetStorage();
            byte[] corruptBytes = Encoding.UTF8.GetBytes("{corrupt json");
            cloudCorrupt.SetRaw(corruptBytes);
            var rCorrupt = CloudPresetSync.Sync(storeA, rootA, cloudCorrupt, enabled: true, utcNow: () => t0);
            check(rCorrupt.Attempted && !rCorrupt.Succeeded && rCorrupt.SkippedReason == "corrupt-cloud" &&
                  cloudCorrupt.WriteCount == 0 && cloudCorrupt.GetRaw()!.SequenceEqual(corruptBytes),
                "cloud presets: corrupt JSON degrades safely without overwriting cloud");

            // 10b: Future schema version 99
            var cloudFuture = new FakeCloudPresetStorage();
            byte[] futureBytes = Encoding.UTF8.GetBytes("""{"version":99,"presets":[]}""");
            cloudFuture.SetRaw(futureBytes);
            var rFuture = CloudPresetSync.Sync(storeA, rootA, cloudFuture, enabled: true, utcNow: () => t0);
            check(rFuture.Attempted && !rFuture.Succeeded && rFuture.SkippedReason == "future-version" &&
                  cloudFuture.WriteCount == 0 && cloudFuture.GetRaw()!.SequenceEqual(futureBytes),
                "cloud presets: future schema version 99 degrades safely without overwriting cloud");

            // 10c: Oversize payload (> 4 MiB)
            var cloudOversize = new FakeCloudPresetStorage();
            byte[] oversizeBytes = new byte[CloudPresetSync.MaxBytes + 1];
            cloudOversize.SetRaw(oversizeBytes);
            var rOversize = CloudPresetSync.Sync(storeA, rootA, cloudOversize, enabled: true, utcNow: () => t0);
            check(rOversize.Attempted && !rOversize.Succeeded && rOversize.SkippedReason == "cloud-too-large" &&
                  cloudOversize.WriteCount == 0 && cloudOversize.GetRaw()!.Length == oversizeBytes.Length,
                "cloud presets: oversize cloud payload (>4 MiB) degrades safely without overwriting cloud");

            // 10d: Storage Read throws exception
            var cloudReadErr = new FakeCloudPresetStorage { ThrowOnRead = true };
            var rReadErr = CloudPresetSync.Sync(storeA, rootA, cloudReadErr, enabled: true, utcNow: () => t0);
            check(rReadErr.Attempted && !rReadErr.Succeeded && rReadErr.SkippedReason == "read-failed" && cloudReadErr.WriteCount == 0,
                "cloud presets: storage read exception never throws and never overwrites");

            // 10e & 10f: Quota failure (Write returns false) and Write throwing exception
            var cloudQuota = new FakeCloudPresetStorage { FailWrite = true };
            var rQuota = CloudPresetSync.Sync(storeA, rootA, cloudQuota, enabled: true, utcNow: () => t0);
            var cloudWriteErr = new FakeCloudPresetStorage { ThrowOnWrite = true };
            var rWriteErr = CloudPresetSync.Sync(storeA, rootA, cloudWriteErr, enabled: true, utcNow: () => t0);
            check(rQuota.Attempted && !rQuota.Succeeded && !rQuota.CloudChanged && rQuota.SkippedReason == "write-failed" &&
                  rWriteErr.Attempted && !rWriteErr.Succeeded && !rWriteErr.CloudChanged && rWriteErr.SkippedReason == "write-failed",
                "cloud presets: quota failure and write exceptions fail gracefully without crashing");

            // 10g: Single corrupt preset entry isolated + intra-cloud duplicate & preset-vs-tombstone conflict resolution
            string rootIso = Path.Combine(baseDir, "s10-iso");
            var storeIso = new ProfileStore(rootIso);
            var cloudIso = new FakeCloudPresetStorage();
            List<string> warnings = [];
            cloudIso.SetRaw(Encoding.UTF8.GetBytes($$"""
            {
              "version": 1,
              "presets": [
                { "name": "CON", "modifiedUtc": "{{t0.ToString("O", CultureInfo.InvariantCulture)}}", "mods": ["mod.bad"], "options": {} },
                { "name": "Healthy", "modifiedUtc": "{{t0.ToString("O", CultureInfo.InvariantCulture)}}", "mods": ["mod.old"], "options": {} },
                { "name": "healthy", "modifiedUtc": "{{t0.AddSeconds(5).ToString("O", CultureInfo.InvariantCulture)}}", "mods": ["mod.new"], "options": {} },
                { "name": "Killed", "modifiedUtc": "{{t0.ToString("O", CultureInfo.InvariantCulture)}}", "mods": ["mod.dead"], "options": {} }
              ],
              "tombstones": {
                "Killed": "{{t0.AddSeconds(10).ToString("O", CultureInfo.InvariantCulture)}}"
              }
            }
            """));
            var rIso = CloudPresetSync.Sync(storeIso, rootIso, cloudIso, enabled: true, utcNow: () => t0.AddSeconds(20), log: warnings.Add);
            var isoList = storeIso.List(out _);
            check(rIso.Succeeded && warnings.Count >= 1 && isoList.Count == 1 &&
                  isoList[0].Name == "healthy" && isoList[0].Mods.SequenceEqual(["mod.new"]),
                "cloud presets: invalid preset entry is isolated, newer duplicate and newer tombstone resolve cleanly");

            // 10h: Headless SteamCloudPresetStorage reports unavailable without throwing
            check(!SteamCloudPresetStorage.Instance.IsAvailable && SteamCloudPresetStorage.Instance.Read(CloudPresetSync.CloudFileName) == null,
                "cloud presets: SteamCloudPresetStorage safely reports unavailable in headless environment");
        }

        // Scenario 11: enabled == false skips completely with zero storage reads or writes
        {
            string root = Path.Combine(baseDir, "s11");
            var store = new ProfileStore(root);
            SaveWithTime(store, new Profile("Skipped", ["mod.s"], new()), t0);
            var cloud = new FakeCloudPresetStorage();
            var r = CloudPresetSync.Sync(store, root, cloud, enabled: false, utcNow: () => t0);
            check(!r.Attempted && !r.Succeeded && !r.LocalChanged && !r.CloudChanged &&
                  r.SkippedReason == "disabled" && cloud.ReadCount == 0 && cloud.WriteCount == 0,
                "cloud presets: disabled toggle skips completely with zero storage I/O");
        }

        // Scenario 12: Tombstone pruning (90-day TTL and 512 entry cap) + equal-ticks deterministic tie-break
        {
            string root = Path.Combine(baseDir, "s12");
            var store = new ProfileStore(root);
            var cloud = new FakeCloudPresetStorage();
            DateTime now = t0.AddDays(120);

            // 12a: 90-day TTL expiry
            string ttlJson = $$"""
            {
              "version": 1,
              "presets": [],
              "tombstones": {
                "Expired91d": "{{now.AddDays(-91).ToString("O", CultureInfo.InvariantCulture)}}",
                "Fresh10d": "{{now.AddDays(-10).ToString("O", CultureInfo.InvariantCulture)}}"
              }
            }
            """;
            cloud.SetRaw(Encoding.UTF8.GetBytes(ttlJson));
            var rTtl = CloudPresetSync.Sync(store, root, cloud, enabled: true, utcNow: () => now);
            using (var doc = JsonDocument.Parse(cloud.GetRaw()!))
            {
                var tombs = doc.RootElement.GetProperty("tombstones");
                check(rTtl.Succeeded && rTtl.CloudChanged &&
                      !tombs.TryGetProperty("Expired91d", out _) && tombs.TryGetProperty("Fresh10d", out _),
                    "cloud presets: tombstones older than 90 days are pruned while fresh tombstones remain");
            }

            // 12b: 512 cap retains newest 512 tombstones
            string rootCap = Path.Combine(baseDir, "s12-cap");
            var storeCap = new ProfileStore(rootCap);
            var cloudCap = new FakeCloudPresetStorage();
            var sb = new StringBuilder();
            sb.Append("{\"version\":1,\"presets\":[],\"tombstones\":{");
            for (int i = 0; i < 600; i++)
            {
                if (i > 0) sb.Append(',');
                DateTime ts = now.AddMinutes(-(600 - i));
                sb.Append($"\"t{i:D3}\":\"{ts.ToString("O", CultureInfo.InvariantCulture)}\"");
            }
            sb.Append("}}");
            cloudCap.SetRaw(Encoding.UTF8.GetBytes(sb.ToString()));

            var rCap = CloudPresetSync.Sync(storeCap, rootCap, cloudCap, enabled: true, utcNow: () => now);
            using (var cloudDoc = JsonDocument.Parse(cloudCap.GetRaw()!))
            using (var localDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(rootCap, CloudPresetSync.TombstoneFileName))))
            {
                var cloudTombs = cloudDoc.RootElement.GetProperty("tombstones");
                var localTombs = localDoc.RootElement.GetProperty("tombstones");
                int cloudCount = cloudTombs.EnumerateObject().Count();
                int localCount = localTombs.EnumerateObject().Count();
                check(rCap.Succeeded && rCap.CloudChanged &&
                      cloudCount == CloudPresetSync.MaxTombstones && localCount == CloudPresetSync.MaxTombstones &&
                      !cloudTombs.TryGetProperty("t000", out _) && !cloudTombs.TryGetProperty("t087", out _) &&
                      cloudTombs.TryGetProperty("t088", out _) && cloudTombs.TryGetProperty("t599", out _) &&
                      !localTombs.TryGetProperty("t087", out _) && localTombs.TryGetProperty("t599", out _),
                    "cloud presets: tombstones are capped at 512 retaining the newest entries");
            }

            // 12c: Equal-ticks tie-breaker converges deterministically across PCs
            string rootTieA = Path.Combine(baseDir, "s12-tie-a");
            string rootTieB = Path.Combine(baseDir, "s12-tie-b");
            var storeTieA = new ProfileStore(rootTieA);
            var storeTieB = new ProfileStore(rootTieB);
            var cloudTie = new FakeCloudPresetStorage();
            SaveWithTime(storeTieA, new Profile("Tie", ["mod.a"], new()), t0);
            SaveWithTime(storeTieB, new Profile("Tie", ["mod.z"], new()), t0);
            CloudPresetSync.Sync(storeTieA, rootTieA, cloudTie, enabled: true, utcNow: () => t0.AddSeconds(1));
            CloudPresetSync.Sync(storeTieB, rootTieB, cloudTie, enabled: true, utcNow: () => t0.AddSeconds(2));
            CloudPresetSync.Sync(storeTieA, rootTieA, cloudTie, enabled: true, utcNow: () => t0.AddSeconds(3));
            var tieA = storeTieA.List(out _).Single();
            var tieB = storeTieB.List(out _).Single();
            check(CloudPresetSync.ContentEquals(tieA, tieB),
                "cloud presets: equal-ticks conflict resolves deterministically to identical content across PCs");
        }
    }
}
