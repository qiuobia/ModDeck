using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ModDeck;

internal interface ICloudPresetStorage
{
    bool IsAvailable { get; }
    byte[]? Read(string fileName);
    bool Write(string fileName, byte[] data);
}

internal readonly record struct CloudPresetSyncResult(
    bool Attempted,
    bool Succeeded,
    int Pulled,
    int DeletedLocal,
    int Pushed,
    bool LocalChanged,
    bool CloudChanged,
    string? SkippedReason);

internal static class CloudPresetSync
{
    internal const string CloudFileName = "moddeck/presets.v1.json";
    internal const string TombstoneFileName = "cloud-tombstones.json";
    internal const int SchemaVersion = 1;
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal const int MaxTombstones = 512;
    internal static readonly TimeSpan TombstoneTtl = TimeSpan.FromDays(90);
    internal const string SelfModId = "moddeck.manager";

    private readonly record struct TombstoneEntry(string Name, DateTime Utc);
    private static readonly DateTime MinFileTimeUtc = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false
    };
    private static readonly object SyncGate = new();

    internal static Profile SanitizeForCloud(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        string[] mods = profile.Mods == null ? [] : profile.Mods.ToArray();
        var modSet = new HashSet<string>(mods, StringComparer.Ordinal);

        var options = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (profile.Options != null)
        {
            foreach (var (modId, rawOpts) in profile.Options)
            {
                if (rawOpts == null || !modSet.Contains(modId)) continue;
                bool isSelf = string.Equals(modId, SelfModId, StringComparison.Ordinal);
                var filtered = new Dictionary<string, string>(rawOpts.Count, StringComparer.Ordinal);
                foreach (var (key, value) in rawOpts)
                {
                    if (isSelf && IsLocalOnlySelfKey(key)) continue;
                    filtered[key] = value;
                }
                if (filtered.Count > 0) options[modId] = filtered;
            }
        }

        Dictionary<string, string>? workshop = null;
        if (profile.Workshop != null)
        {
            foreach (var (modId, rawWid) in profile.Workshop)
            {
                if (!modSet.Contains(modId)) continue;
                if (ulong.TryParse(rawWid, NumberStyles.None, CultureInfo.InvariantCulture, out ulong wid) && wid != 0)
                {
                    workshop ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    workshop[modId] = wid.ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        return new Profile(profile.Name, mods, options, Sources: null, Workshop: workshop)
        {
            ModifiedUtc = NormalizeUtc(profile.ModifiedUtc)
        };
    }

    internal static bool ContentEquals(Profile a, Profile b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        var sa = SanitizeForCloud(a);
        var sb = SanitizeForCloud(b);

        if (!string.Equals(sa.Name, sb.Name, StringComparison.Ordinal)) return false;
        if (sa.Mods.Length != sb.Mods.Length) return false;
        for (int i = 0; i < sa.Mods.Length; i++)
        {
            if (!string.Equals(sa.Mods[i], sb.Mods[i], StringComparison.Ordinal)) return false;
        }

        if (sa.Options.Count != sb.Options.Count) return false;
        foreach (var (modId, aOpts) in sa.Options)
        {
            if (!sb.Options.TryGetValue(modId, out var bOpts) || aOpts.Count != bOpts.Count) return false;
            foreach (var (key, value) in aOpts)
            {
                if (!bOpts.TryGetValue(key, out string? other) || !string.Equals(value, other, StringComparison.Ordinal))
                    return false;
            }
        }

        int aWorkshopCount = sa.Workshop?.Count ?? 0;
        int bWorkshopCount = sb.Workshop?.Count ?? 0;
        if (aWorkshopCount != bWorkshopCount) return false;
        if (aWorkshopCount > 0)
        {
            foreach (var (modId, wid) in sa.Workshop!)
            {
                if (!sb.Workshop!.TryGetValue(modId, out string? other) || !string.Equals(wid, other, StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    internal static void RecordLocalDelete(
        string root,
        string name,
        DateTime? deletedFileModifiedUtc = null,
        Func<DateTime>? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(name)) return;
        DateTime now = NormalizeUtc((utcNow ?? GetUtcNow)());
        DateTime floor = deletedFileModifiedUtc.HasValue
            ? SafeAddMillisecond(NormalizeUtc(deletedFileModifiedUtc.Value))
            : DateTime.MinValue;
        DateTime tombstoneUtc = now >= floor ? now : floor;

        lock (SyncGate)
        {
            var tombstones = ReadLocalTombstones(root, log: null);
            if (tombstones.TryGetValue(name, out var existing) && existing.Utc > tombstoneUtc)
                tombstoneUtc = existing.Utc;
            tombstones[name] = new TombstoneEntry(name, tombstoneUtc);
            PruneTombstones(tombstones, now);
            WriteLocalTombstones(root, tombstones);
        }
    }

    internal static void ClearLocalTombstone(string root, string name, out DateTime? previousTombstone)
    {
        previousTombstone = null;
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(name)) return;

        lock (SyncGate)
        {
            string path = Path.Combine(root, TombstoneFileName);
            if (!File.Exists(path)) return;
            var tombstones = ReadLocalTombstones(root, log: null);
            if (!tombstones.TryGetValue(name, out var existing))
                return;
            previousTombstone = existing.Utc;
            tombstones.Remove(name);
            WriteLocalTombstones(root, tombstones);
        }
    }

    internal static void BumpMtimePast(ProfileStore store, string name, DateTime floorUtc)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(name)) return;

        string path = Path.Combine(store.Folder, name + ".yaml");
        if (!File.Exists(path)) return;
        DateTime floor = NormalizeUtc(floorUtc);
        DateTime current = File.GetLastWriteTimeUtc(path);
        if (current <= floor)
        {
            DateTime bumped = SafeAddMillisecond(floor);
            if (bumped >= MinFileTimeUtc)
            {
                File.SetLastWriteTimeUtc(path, bumped);
                ProfileStore.InvalidateCache(path);
            }
        }
    }

    internal static CloudPresetSyncResult Sync(
        ProfileStore store,
        string root,
        ICloudPresetStorage storage,
        bool enabled,
        Func<DateTime>? utcNow = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(storage);

        if (!enabled)
            return new CloudPresetSyncResult(false, false, 0, 0, 0, false, false, "disabled");

        bool available;
        try
        {
            available = storage.IsAvailable;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Storage availability check failed: {ex.Message}");
            return new CloudPresetSyncResult(false, false, 0, 0, 0, false, false, "unavailable");
        }
        if (!available)
            return new CloudPresetSyncResult(false, false, 0, 0, 0, false, false, "unavailable");

        DateTime now = NormalizeUtc((utcNow ?? GetUtcNow)());

        lock (SyncGate)
        {
            byte[]? rawCloudBytes;
            try
            {
                rawCloudBytes = storage.Read(CloudFileName);
            }
            catch (Exception ex)
            {
                log?.Invoke($"Failed to read cloud presets: {ex.Message}");
                return new CloudPresetSyncResult(true, false, 0, 0, 0, false, false, "read-failed");
            }

            if (rawCloudBytes != null && rawCloudBytes.Length > MaxBytes)
            {
                log?.Invoke($"Cloud presets file exceeds {MaxBytes} bytes ({rawCloudBytes.Length}); refusing to overwrite.");
                return new CloudPresetSyncResult(true, false, 0, 0, 0, false, false, "cloud-too-large");
            }

            if (!TryParseCloudDocument(
                    rawCloudBytes,
                    log,
                    out var cloudPresets,
                    out var cloudTombstones,
                    out bool cloudNormalized,
                    out string? parseFailureReason))
            {
                return new CloudPresetSyncResult(true, false, 0, 0, 0, false, false, parseFailureReason);
            }

            bool cloudDirty = cloudNormalized;
            if (PruneTombstones(cloudTombstones, now))
                cloudDirty = true;

            var localList = store.List(out var localErrors);
            for (int i = 0; i < localErrors.Count; i++)
                log?.Invoke($"Local preset read issue: {localErrors[i]}");

            var localPresets = new Dictionary<string, Profile>(localList.Count, Names);
            for (int i = 0; i < localList.Count; i++)
                localPresets[localList[i].Name] = localList[i];

            var localTombstones = ReadLocalTombstones(root, log);
            bool localTombstonesDirty = PruneTombstones(localTombstones, now);

            var allNames = new HashSet<string>(Names);
            foreach (string k in localPresets.Keys) allNames.Add(k);
            foreach (string k in cloudPresets.Keys) allNames.Add(k);
            foreach (string k in localTombstones.Keys) allNames.Add(k);
            foreach (string k in cloudTombstones.Keys) allNames.Add(k);

            var resultCloudPresets = new Dictionary<string, Profile>(Names);
            var resultCloudTombstones = new Dictionary<string, TombstoneEntry>(Names);

            int pulled = 0;
            int deletedLocal = 0;
            int pushed = 0;
            bool localDirty = false;

            foreach (string nameKey in allNames)
            {
                bool hasL = localPresets.TryGetValue(nameKey, out Profile? local);
                bool hasC = cloudPresets.TryGetValue(nameKey, out Profile? cloud);
                bool hasLT = localTombstones.TryGetValue(nameKey, out TombstoneEntry ltEntry);
                bool hasCT = cloudTombstones.TryGetValue(nameKey, out TombstoneEntry ctEntry);

                if (hasL && hasLT && NormalizeUtc(local!.ModifiedUtc) > ltEntry.Utc)
                {
                    localTombstones.Remove(nameKey);
                    hasLT = false;
                    localTombstonesDirty = true;
                }

                if (hasL && hasC)
                {
                    if (ContentEquals(local!, cloud!))
                    {
                        resultCloudPresets[cloud!.Name] = cloud;
                    }
                    else
                    {
                        DateTime localMtime = NormalizeUtc(local!.ModifiedUtc);
                        DateTime cloudMtime = NormalizeUtc(cloud!.ModifiedUtc);
                        bool cloudWins = cloudMtime.Ticks > localMtime.Ticks ||
                            (cloudMtime.Ticks == localMtime.Ticks &&
                             string.CompareOrdinal(CanonicalContentJson(cloud), CanonicalContentJson(SanitizeForCloud(local))) > 0);
                        if (cloudWins)
                        {
                            resultCloudPresets[cloud.Name] = cloud;
                            if (TryOverwriteLocalFromCloud(store, local.Name, cloud, log, out bool movedOldToTrash))
                            {
                                pulled++;
                                localDirty = true;
                            }
                            else if (movedOldToTrash)
                            {
                                localDirty = true;
                            }
                        }
                        else
                        {
                            Profile sanitized = SanitizeForCloud(local);
                            resultCloudPresets[sanitized.Name] = sanitized;
                            pushed++;
                            cloudDirty = true;
                        }
                    }
                }
                else if (hasL)
                {
                    DateTime localMtime = NormalizeUtc(local!.ModifiedUtc);
                    if (hasCT && ctEntry.Utc > localMtime)
                    {
                        resultCloudTombstones[ctEntry.Name] = ctEntry;
                        if (TryDeleteLocalToTrash(store, local.Name, log))
                        {
                            deletedLocal++;
                            localDirty = true;
                        }
                        if (!hasLT || ctEntry.Utc > ltEntry.Utc)
                        {
                            localTombstones[ctEntry.Name] = ctEntry;
                            localTombstonesDirty = true;
                        }
                    }
                    else
                    {
                        Profile sanitized = SanitizeForCloud(local);
                        resultCloudPresets[sanitized.Name] = sanitized;
                        pushed++;
                        cloudDirty = true;
                    }
                }
                else if (hasC)
                {
                    DateTime cloudMtime = NormalizeUtc(cloud!.ModifiedUtc);
                    if (hasLT && ltEntry.Utc > cloudMtime)
                    {
                        resultCloudTombstones[ltEntry.Name] = ltEntry;
                        cloudDirty = true;
                    }
                    else
                    {
                        resultCloudPresets[cloud.Name] = cloud;
                        if (TrySavePulledPreset(store, cloud, log))
                        {
                            pulled++;
                            localDirty = true;
                        }
                        if (hasLT)
                        {
                            localTombstones.Remove(nameKey);
                            localTombstonesDirty = true;
                        }
                    }
                }
                else if (hasLT || hasCT)
                {
                    TombstoneEntry merged = hasLT && hasCT
                        ? (ctEntry.Utc >= ltEntry.Utc ? ctEntry : ltEntry)
                        : (hasLT ? ltEntry : ctEntry);
                    resultCloudTombstones[merged.Name] = merged;
                    if (!hasCT || ltEntry.Utc > ctEntry.Utc)
                        cloudDirty = true;
                    if (!hasLT || ctEntry.Utc > ltEntry.Utc)
                    {
                        localTombstones[merged.Name] = merged;
                        localTombstonesDirty = true;
                    }
                }
            }

            if (PruneTombstones(resultCloudTombstones, now))
                cloudDirty = true;
            if (PruneTombstones(localTombstones, now))
                localTombstonesDirty = true;

            bool cloudWritten = false;
            bool succeeded = true;
            string? failureReason = null;

            if (cloudDirty)
            {
                byte[] payload = SerializeCloudDocument(resultCloudPresets, resultCloudTombstones, now);
                if (payload.Length > MaxBytes)
                {
                    log?.Invoke($"Serialized cloud presets payload exceeds {MaxBytes} bytes ({payload.Length}); upload skipped.");
                    succeeded = false;
                    failureReason = "payload-too-large";
                }
                else
                {
                    try
                    {
                        if (storage.Write(CloudFileName, payload))
                        {
                            cloudWritten = true;
                        }
                        else
                        {
                            log?.Invoke("Cloud storage write returned false (quota or Steam Cloud failure).");
                            succeeded = false;
                            failureReason = "write-failed";
                        }
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"Failed to write cloud presets: {ex.Message}");
                        succeeded = false;
                        failureReason = "write-failed";
                    }
                }
            }

            if (localTombstonesDirty)
            {
                try
                {
                    WriteLocalTombstones(root, localTombstones);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"Failed to persist local cloud tombstones: {ex.Message}");
                }
            }

            return new CloudPresetSyncResult(
                Attempted: true,
                Succeeded: succeeded,
                Pulled: pulled,
                DeletedLocal: deletedLocal,
                Pushed: cloudWritten ? pushed : 0,
                LocalChanged: localDirty,
                CloudChanged: cloudWritten,
                SkippedReason: failureReason);
        }
    }

    private static bool IsLocalOnlySelfKey(string key) =>
        key is "autoTrustAll" or "cloudPresets" or "showIds";

    private static DateTime GetUtcNow() => DateTime.UtcNow;

    private static DateTime NormalizeUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
    };

    private static DateTime SafeAddMillisecond(DateTime dt) =>
        dt.Ticks >= DateTime.MaxValue.Ticks - TimeSpan.TicksPerMillisecond
            ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
            : DateTime.SpecifyKind(dt.AddMilliseconds(1), DateTimeKind.Utc);

    private static bool TryParseUtc(string? text, out DateTime result)
    {
        if (!string.IsNullOrWhiteSpace(text) &&
            DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed))
        {
            result = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            return true;
        }
        result = default;
        return false;
    }

    private static bool PruneTombstones(Dictionary<string, TombstoneEntry> tombstones, DateTime now)
    {
        if (tombstones.Count == 0) return false;
        bool changed = false;
        DateTime cutoff = now.Ticks > TombstoneTtl.Ticks
            ? DateTime.SpecifyKind(now - TombstoneTtl, DateTimeKind.Utc)
            : DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

        List<string>? expired = null;
        foreach (var (key, entry) in tombstones)
        {
            if (NormalizeUtc(entry.Utc) < cutoff)
            {
                expired ??= [];
                expired.Add(key);
            }
        }
        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
                tombstones.Remove(expired[i]);
            changed = true;
        }

        if (tombstones.Count > MaxTombstones)
        {
            var ordered = tombstones
                .OrderByDescending(kv => NormalizeUtc(kv.Value.Utc).Ticks)
                .ThenBy(kv => kv.Value.Name, StringComparer.Ordinal)
                .Skip(MaxTombstones)
                .Select(kv => kv.Key)
                .ToArray();
            for (int i = 0; i < ordered.Length; i++)
                tombstones.Remove(ordered[i]);
            changed = true;
        }

        return changed;
    }

    private static bool TryParseCloudDocument(
        byte[]? rawBytes,
        Action<string>? log,
        out Dictionary<string, Profile> presets,
        out Dictionary<string, TombstoneEntry> tombstones,
        out bool normalized,
        out string? failureReason)
    {
        presets = new Dictionary<string, Profile>(Names);
        tombstones = new Dictionary<string, TombstoneEntry>(Names);
        normalized = false;
        failureReason = null;

        if (rawBytes == null || rawBytes.Length == 0) return true;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawBytes);
        }
        catch (JsonException ex)
        {
            log?.Invoke($"Corrupt cloud presets JSON (refusing to overwrite): {ex.Message}");
            failureReason = "corrupt-cloud";
            return false;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                log?.Invoke("Cloud presets root JSON is not an object; refusing to overwrite.");
                failureReason = "corrupt-cloud";
                return false;
            }

            if (!root.TryGetProperty("version", out JsonElement verEl) ||
                verEl.ValueKind != JsonValueKind.Number ||
                !verEl.TryGetInt32(out int version) ||
                version < 1)
            {
                log?.Invoke("Cloud presets JSON missing valid schema version; refusing to overwrite.");
                failureReason = "corrupt-cloud";
                return false;
            }

            if (version > SchemaVersion)
            {
                log?.Invoke($"Cloud presets schema version {version} is newer than supported version {SchemaVersion}; skipping sync.");
                failureReason = "future-version";
                return false;
            }

            if (root.TryGetProperty("presets", out JsonElement presetsEl))
            {
                if (presetsEl.ValueKind != JsonValueKind.Array)
                {
                    log?.Invoke("Cloud presets 'presets' property is not an array; refusing to overwrite.");
                    failureReason = "corrupt-cloud";
                    return false;
                }

                int index = 0;
                foreach (JsonElement item in presetsEl.EnumerateArray())
                {
                    try
                    {
                        Profile parsed = ParseCloudPresetItem(item);
                        ProfileStore.ValidateProfile(parsed);
                        Profile sanitized = SanitizeForCloud(parsed);

                        if (presets.TryGetValue(sanitized.Name, out Profile? existing))
                        {
                            normalized = true;
                            DateTime existingMtime = NormalizeUtc(existing.ModifiedUtc);
                            DateTime nextMtime = NormalizeUtc(sanitized.ModifiedUtc);
                            bool replace = nextMtime.Ticks > existingMtime.Ticks ||
                                (nextMtime.Ticks == existingMtime.Ticks &&
                                 string.CompareOrdinal(CanonicalContentJson(sanitized), CanonicalContentJson(existing)) > 0);
                            if (replace)
                            {
                                presets.Remove(existing.Name);
                                presets[sanitized.Name] = sanitized;
                            }
                        }
                        else
                        {
                            presets[sanitized.Name] = sanitized;
                        }
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"Skipping invalid cloud preset entry #{index}: {ex.Message}");
                    }
                    index++;
                }
            }

            if (root.TryGetProperty("tombstones", out JsonElement tombstonesEl))
            {
                if (tombstonesEl.ValueKind != JsonValueKind.Object)
                {
                    log?.Invoke("Cloud presets 'tombstones' property is not an object; refusing to overwrite.");
                    failureReason = "corrupt-cloud";
                    return false;
                }

                foreach (JsonProperty prop in tombstonesEl.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(prop.Name) ||
                        prop.Value.ValueKind != JsonValueKind.String ||
                        !TryParseUtc(prop.Value.GetString(), out DateTime ts))
                    {
                        log?.Invoke($"Skipping invalid cloud tombstone entry '{prop.Name}'.");
                        continue;
                    }
                    if (tombstones.TryGetValue(prop.Name, out TombstoneEntry existing))
                    {
                        normalized = true;
                        if (ts > existing.Utc)
                            tombstones[prop.Name] = new TombstoneEntry(prop.Name, ts);
                    }
                    else
                    {
                        tombstones[prop.Name] = new TombstoneEntry(prop.Name, ts);
                    }
                }
            }
        }

        // Resolve intra-cloud conflicts when the same preset name appears in both presets and tombstones.
        if (presets.Count > 0 && tombstones.Count > 0)
        {
            List<string>? dropPresets = null;
            List<string>? dropTombstones = null;
            foreach (var (presetName, preset) in presets)
            {
                if (!tombstones.TryGetValue(presetName, out TombstoneEntry tomb))
                    continue;
                normalized = true;
                if (tomb.Utc > NormalizeUtc(preset.ModifiedUtc))
                {
                    dropPresets ??= [];
                    dropPresets.Add(presetName);
                }
                else
                {
                    dropTombstones ??= [];
                    dropTombstones.Add(presetName);
                }
            }
            if (dropPresets != null)
            {
                for (int i = 0; i < dropPresets.Count; i++) presets.Remove(dropPresets[i]);
            }
            if (dropTombstones != null)
            {
                for (int i = 0; i < dropTombstones.Count; i++) tombstones.Remove(dropTombstones[i]);
            }
        }

        return true;
    }

    private static Profile ParseCloudPresetItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Preset entry must be a JSON object.");

        if (!item.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Preset entry missing string 'name'.");
        string name = nameEl.GetString()!;

        if (!item.TryGetProperty("modifiedUtc", out JsonElement modTimeEl) ||
            modTimeEl.ValueKind != JsonValueKind.String ||
            !TryParseUtc(modTimeEl.GetString(), out DateTime modifiedUtc))
            throw new InvalidDataException($"Preset '{name}' missing valid 'modifiedUtc'.");

        if (!item.TryGetProperty("mods", out JsonElement modsEl) || modsEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Preset '{name}' missing array 'mods'.");
        var mods = new List<string>(modsEl.GetArrayLength());
        foreach (JsonElement m in modsEl.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Preset '{name}' contains non-string mod ID.");
            mods.Add(m.GetString()!);
        }

        var options = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (item.TryGetProperty("options", out JsonElement optionsEl) && optionsEl.ValueKind != JsonValueKind.Null)
        {
            if (optionsEl.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Preset '{name}' has non-object 'options'.");
            foreach (JsonProperty modProp in optionsEl.EnumerateObject())
            {
                if (modProp.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"Preset '{name}' options for '{modProp.Name}' must be an object.");
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty kv in modProp.Value.EnumerateObject())
                {
                    if (kv.Value.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException($"Preset '{name}' option '{modProp.Name}.{kv.Name}' must be a string.");
                    map[kv.Name] = kv.Value.GetString()!;
                }
                options[modProp.Name] = map;
            }
        }

        Dictionary<string, string>? workshop = null;
        if (item.TryGetProperty("workshop", out JsonElement workshopEl) && workshopEl.ValueKind != JsonValueKind.Null)
        {
            if (workshopEl.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Preset '{name}' has non-object 'workshop'.");
            foreach (JsonProperty kv in workshopEl.EnumerateObject())
            {
                if (kv.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException($"Preset '{name}' workshop entry '{kv.Name}' must be a string.");
                workshop ??= new Dictionary<string, string>(StringComparer.Ordinal);
                workshop[kv.Name] = kv.Value.GetString()!;
            }
        }

        // Explicitly ignore any "sources" field in cloud payloads.
        return new Profile(name, mods.ToArray(), options, Sources: null, Workshop: workshop)
        {
            ModifiedUtc = modifiedUtc
        };
    }

    private static byte[] SerializeCloudDocument(
        Dictionary<string, Profile> presets,
        Dictionary<string, TombstoneEntry> tombstones,
        DateTime updatedUtc)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", SchemaVersion);
            writer.WriteString("updatedUtc", NormalizeUtc(updatedUtc).ToString("O", CultureInfo.InvariantCulture));

            writer.WriteStartArray("presets");
            foreach (Profile p in presets.Values
                         .OrderBy(x => x.Name, Names)
                         .ThenBy(x => x.Name, StringComparer.Ordinal))
            {
                Profile sanitized = SanitizeForCloud(p);
                WritePresetJson(writer, sanitized, includeModifiedUtc: true);
            }
            writer.WriteEndArray();

            writer.WriteStartObject("tombstones");
            foreach (TombstoneEntry entry in tombstones.Values
                         .OrderBy(e => e.Name, Names)
                         .ThenBy(e => e.Name, StringComparer.Ordinal))
            {
                writer.WriteString(entry.Name, NormalizeUtc(entry.Utc).ToString("O", CultureInfo.InvariantCulture));
            }
            writer.WriteEndObject();

            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static string CanonicalContentJson(Profile sanitized)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            WritePresetJson(writer, sanitized, includeModifiedUtc: false);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WritePresetJson(Utf8JsonWriter writer, Profile sanitized, bool includeModifiedUtc)
    {
        writer.WriteStartObject();
        writer.WriteString("name", sanitized.Name);
        if (includeModifiedUtc)
            writer.WriteString("modifiedUtc", NormalizeUtc(sanitized.ModifiedUtc).ToString("O", CultureInfo.InvariantCulture));

        writer.WriteStartArray("mods");
        for (int i = 0; i < sanitized.Mods.Length; i++)
            writer.WriteStringValue(sanitized.Mods[i]);
        writer.WriteEndArray();

        writer.WriteStartObject("options");
        foreach (var (modId, opts) in sanitized.Options.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject(modId);
            foreach (var (key, value) in opts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                writer.WriteString(key, value);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();

        if (sanitized.Workshop is { Count: > 0 })
        {
            writer.WriteStartObject("workshop");
            foreach (var (modId, wid) in sanitized.Workshop.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                writer.WriteString(modId, wid);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static Dictionary<string, TombstoneEntry> ReadLocalTombstones(string root, Action<string>? log)
    {
        var result = new Dictionary<string, TombstoneEntry>(Names);
        if (string.IsNullOrWhiteSpace(root)) return result;

        string path = Path.Combine(root, TombstoneFileName);
        if (!File.Exists(path)) return result;

        try
        {
            var info = new FileInfo(path);
            if (info.Length == 0 || info.Length > MaxBytes) return result;
            byte[] bytes = File.ReadAllBytes(path);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            if (!doc.RootElement.TryGetProperty("tombstones", out JsonElement tombstonesEl) ||
                tombstonesEl.ValueKind != JsonValueKind.Object)
                return result;

            foreach (JsonProperty prop in tombstonesEl.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(prop.Name) ||
                    prop.Value.ValueKind != JsonValueKind.String ||
                    !TryParseUtc(prop.Value.GetString(), out DateTime ts))
                    continue;
                if (result.TryGetValue(prop.Name, out TombstoneEntry existing))
                {
                    if (ts > existing.Utc)
                        result[prop.Name] = new TombstoneEntry(prop.Name, ts);
                }
                else
                {
                    result[prop.Name] = new TombstoneEntry(prop.Name, ts);
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"Failed to read local cloud tombstones (starting fresh): {ex.Message}");
        }

        return result;
    }

    private static void WriteLocalTombstones(string root, Dictionary<string, TombstoneEntry> tombstones)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, TombstoneFileName);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", SchemaVersion);
            writer.WriteStartObject("tombstones");
            foreach (TombstoneEntry entry in tombstones.Values
                         .OrderBy(e => e.Name, Names)
                         .ThenBy(e => e.Name, StringComparer.Ordinal))
            {
                writer.WriteString(entry.Name, NormalizeUtc(entry.Utc).ToString("O", CultureInfo.InvariantCulture));
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        AtomicFile.WriteBytes(path, ms.ToArray(), flushToDisk: true, overwrite: true);
    }

    private static bool TrySavePulledPreset(ProfileStore store, Profile cloud, Action<string>? log)
    {
        try
        {
            store.Save(cloud, overwrite: true);
            string path = Path.Combine(store.Folder, cloud.Name + ".yaml");
            DateTime mtime = NormalizeUtc(cloud.ModifiedUtc);
            if (mtime >= MinFileTimeUtc)
                File.SetLastWriteTimeUtc(path, mtime);
            ProfileStore.InvalidateCache(path);
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Failed to save pulled preset '{cloud.Name}': {ex.Message}");
            return false;
        }
    }

    private static bool TryOverwriteLocalFromCloud(
        ProfileStore store,
        string existingLocalName,
        Profile cloud,
        Action<string>? log,
        out bool movedOldToTrash)
    {
        movedOldToTrash = false;
        try
        {
            // Move the superseded local preset into Presets/Trash first so user data is never lost.
            store.Delete(existingLocalName);
            movedOldToTrash = true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Failed to back up local preset '{existingLocalName}' before cloud overwrite: {ex.Message}");
            return false;
        }
        return TrySavePulledPreset(store, cloud, log);
    }

    private static bool TryDeleteLocalToTrash(ProfileStore store, string localName, Action<string>? log)
    {
        try
        {
            store.Delete(localName);
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Failed to move deleted preset '{localName}' to Trash: {ex.Message}");
            return false;
        }
    }
}
