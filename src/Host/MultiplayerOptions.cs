using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cosmoteer;
using Cosmoteer.Data;
using Cosmoteer.Mods;
using Cosmoteer.Multiplayer;
using Halfling.IO;
using Halfling.Logging;
using Steamworks;

namespace ModDeck;

internal sealed record HostOptionSnapshot(
    string Digest,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Mods);

internal sealed record OptionSyncDiff(
    string ModId,
    string ModName,
    OptionSpec Spec,
    string LocalValue,
    string HostValue,
    bool RequiresRestart);

internal sealed record OptionSyncReport(
    IReadOnlyList<OptionSyncDiff> Diffs,
    IReadOnlyList<string> InvalidEntries)
{
    internal bool HasDiffs => Diffs.Count > 0;
    internal bool RequiresRestart => Diffs.Any(d => d.RequiresRestart);
}

internal sealed record LoadedModRuntime(
    string Id,
    string Name,
    string Folder,
    bool ModifiesGameplay,
    ModManifest Manifest,
    IReadOnlyDictionary<string, string> EffectiveValues);

internal static class MultiplayerOptions
{
    internal const string SteamMemberKey = "ModDeckOptions";
    internal const int FrameHeaderBytes = 9;
    internal const int MaxLanBroadcastPayloadBytes = 1165; // 1200 (MaxPacketSize) - 14 - 12 - 8 (sid=0) - 1 (ChannelSplitter8)
    private const byte WireVersion = 1;
    private const int MaxWireCompressedBytes = 16 * 1024;
    private const int MaxWireUncompressedBytes = 64 * 1024;
    private const int MaxSteamMemberChars = 7000;
    private const int MaxWireDigestChars = 32;
    private const int MaxWireMods = 256;
    private const int MaxWireKeysPerMod = 256;
    private const int MaxWireKeyChars = 256;
    private const int MaxWireValueChars = 1024;
    private static readonly byte[] Magic = [(byte)'M', (byte)'D', (byte)'D', (byte)'K'];

    private static readonly ConditionalWeakTable<LobbyGameInfo, HostOptionSnapshot> LobbyOptions = new();

    private static readonly object LanOptionsGate = new();
    private static readonly Dictionary<string, (HostOptionSnapshot Snapshot, DateTime Utc)> LanEndpointOptions = new(StringComparer.Ordinal);
    private const int MaxLanEndpointEntries = 64;
    private static readonly TimeSpan LanEndpointTtl = TimeSpan.FromSeconds(15);

    private static readonly object RecentDeniedGate = new();
    private static readonly Dictionary<string, (HostOptionSnapshot Snapshot, DateTime Utc)> RecentDeniedOptions = new(StringComparer.Ordinal);
    private const int MaxRecentDeniedEntries = 32;
    private static readonly TimeSpan RecentDeniedTtl = TimeSpan.FromMinutes(5);

    private static readonly object RuntimeGate = new();
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> BootValues = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> LiveValues = new(StringComparer.Ordinal);
    private static bool liveTrackingInstalled;
    private static Assets? cachedAssets;
    private static Dictionary<ModData, AbsolutePath>? cachedLoadedModsRef;
    private static int cachedGameplayCount = -1;
    private static IReadOnlyList<LoadedModRuntime>? cachedRuntimeMods;
    private static HostOptionSnapshot? cachedLocalSnapshot;
    private static byte[]? cachedWireFrame;
    private static string? cachedSteamEncoded;

    private static Assets? cachedDllAssets;
    private static Dictionary<ModData, AbsolutePath>? cachedDllLoadedModsRef;
    private static int cachedDllGameplayCount = -1;
    private static bool cachedHasOtherGameplayDllMods;

    private static readonly object OversizeLogGate = new();
    private static readonly HashSet<string> LoggedOversizeEvents = new(StringComparer.Ordinal);

    // Optional test override so headless integration tests can supply deterministic loaded mods.
    internal static Func<IReadOnlyList<LoadedModRuntime>>? RuntimeProviderForTests { get; set; }

    private sealed class WirePayload
    {
        public int v { get; set; } = WireVersion;
        public string h { get; set; } = "";
        public Dictionary<string, Dictionary<string, string>> o { get; set; } = new(StringComparer.Ordinal);
    }

    internal static void InitializeLiveTracking()
    {
        lock (RuntimeGate)
        {
            if (liveTrackingInstalled) return;
            liveTrackingInstalled = true;
        }
        ModDeckApi.Changed += OnModOptionsChanged;
    }

    internal static void RecordBootModValues(string modId, IReadOnlyDictionary<string, string> resolvedValues)
    {
        if (string.IsNullOrWhiteSpace(modId) || modId is Entry.Id or Entry.Yaml) return;
        var copy = new Dictionary<string, string>(resolvedValues, StringComparer.Ordinal);
        lock (RuntimeGate)
        {
            BootValues[modId] = copy;
            InvalidateSnapshotCachesLocked();
        }
    }

    internal static void ResetRuntimeStateForTests()
    {
        lock (RuntimeGate)
        {
            BootValues.Clear();
            LiveValues.Clear();
            cachedAssets = null;
            cachedLoadedModsRef = null;
            cachedGameplayCount = -1;
            cachedRuntimeMods = null;
            cachedLocalSnapshot = null;
            cachedWireFrame = null;
            cachedSteamEncoded = null;
            cachedDllAssets = null;
            cachedDllLoadedModsRef = null;
            cachedDllGameplayCount = -1;
            cachedHasOtherGameplayDllMods = false;
        }
        lock (LanOptionsGate) LanEndpointOptions.Clear();
        lock (RecentDeniedGate) RecentDeniedOptions.Clear();
        lock (OversizeLogGate) LoggedOversizeEvents.Clear();
    }

    private static void OnModOptionsChanged(string modId, IReadOnlyDictionary<string, string> values)
    {
        if (string.IsNullOrWhiteSpace(modId) || modId is Entry.Id or Entry.Yaml) return;
        var copy = new Dictionary<string, string>(values, StringComparer.Ordinal);
        lock (RuntimeGate)
        {
            LiveValues[modId] = copy;
            InvalidateSnapshotCachesLocked();
        }
    }

    private static void InvalidateSnapshotCachesLocked()
    {
        cachedRuntimeMods = null;
        cachedLocalSnapshot = null;
        cachedWireFrame = null;
        cachedSteamEncoded = null;
    }

    internal static IReadOnlyList<LoadedModRuntime> ReadLoadedRuntimeMods()
    {
        if (RuntimeProviderForTests != null) return RuntimeProviderForTests();
        var assets = GameApp.s_assets;
        if (assets == null) return [];
        var loadedModsRef = assets.LoadedMods;
        int gameplayCount = assets.LoadedGameplayMods.Count;

        lock (RuntimeGate)
        {
            if (ReferenceEquals(cachedAssets, assets) &&
                ReferenceEquals(cachedLoadedModsRef, loadedModsRef) &&
                cachedGameplayCount == gameplayCount &&
                cachedRuntimeMods != null)
                return cachedRuntimeMods;
        }

        var list = new List<LoadedModRuntime>();
        string root = ModDeckApi.ConfiguredRoot ?? Entry.Root;
        var gameplayIds = new HashSet<string>(assets.LoadedGameplayMods.Select(m => m.ID), StringComparer.Ordinal);
        foreach (var (data, folderPath) in loadedModsRef)
        {
            if (data.ID is Entry.Id or Entry.Yaml) continue;
            if (!gameplayIds.Contains(data.ID)) continue;
            string folder = folderPath.ToString();
            ModManifest manifest;
            try { manifest = Options.ReadManifest(folder); }
            catch { continue; }
            if (manifest.Options.Length == 0) continue;

            IReadOnlyDictionary<string, string>? boot;
            IReadOnlyDictionary<string, string>? live;
            lock (RuntimeGate)
            {
                BootValues.TryGetValue(data.ID, out boot);
                LiveValues.TryGetValue(data.ID, out live);
            }
            if (boot == null)
            {
                Dictionary<string, string>? saved = null;
                try { saved = Options.Read(root, data.ID); }
                catch { }
                var resolvedBoot = Options.ResolveValues(manifest.Options, saved);
                lock (RuntimeGate)
                {
                    if (!BootValues.TryGetValue(data.ID, out boot))
                    {
                        boot = resolvedBoot;
                        BootValues[data.ID] = resolvedBoot;
                    }
                    LiveValues.TryGetValue(data.ID, out live);
                }
            }

            // Options that require restart remain pinned to the frozen boot-time values until the
            // process restarts; live options (restartRequired: false) overlay committed ModDeckApi.Changed updates.
            var effective = new Dictionary<string, string>(manifest.Options.Length, StringComparer.Ordinal);
            foreach (var spec in manifest.Options)
            {
                string val = boot.TryGetValue(spec.Key, out var bv) ? bv : spec.Default;
                if (!spec.EffectiveRestartRequired && live != null && live.TryGetValue(spec.Key, out var rawLive))
                {
                    try { val = Options.Validate(spec, rawLive); }
                    catch (InvalidDataException) { }
                }
                effective[spec.Key] = val;
            }
            list.Add(new(data.ID, data.Name, folder, ModifiesGameplay: true, manifest, effective));
        }

        lock (RuntimeGate)
        {
            cachedAssets = assets;
            cachedLoadedModsRef = loadedModsRef;
            cachedGameplayCount = gameplayCount;
            cachedRuntimeMods = list;
        }
        return list;
    }

    internal static HostOptionSnapshot CaptureLocalSnapshot()
    {
        if (RuntimeProviderForTests != null)
            return BuildSnapshot(RuntimeProviderForTests());
        var loaded = ReadLoadedRuntimeMods();
        lock (RuntimeGate)
        {
            if (cachedLocalSnapshot != null && ReferenceEquals(cachedRuntimeMods, loaded))
                return cachedLocalSnapshot;
        }
        var snapshot = BuildSnapshot(loaded);
        lock (RuntimeGate)
        {
            if (ReferenceEquals(cachedRuntimeMods, loaded))
                cachedLocalSnapshot = snapshot;
        }
        return snapshot;
    }

    internal static byte[] CaptureLocalWireFrame(int maxCompressedBytes = MaxWireCompressedBytes)
    {
        if (RuntimeProviderForTests != null)
            return EncodeFrame(CaptureLocalSnapshot(), maxCompressedBytes);
        var snapshot = CaptureLocalSnapshot();
        if (maxCompressedBytes >= MaxWireCompressedBytes)
        {
            lock (RuntimeGate)
            {
                if (cachedWireFrame != null && ReferenceEquals(cachedLocalSnapshot, snapshot))
                    return cachedWireFrame;
            }
            byte[] encoded = EncodeFrame(snapshot, MaxWireCompressedBytes);
            lock (RuntimeGate)
            {
                if (ReferenceEquals(cachedLocalSnapshot, snapshot))
                    cachedWireFrame = encoded;
            }
            return encoded;
        }
        return EncodeFrame(snapshot, maxCompressedBytes);
    }

    internal static string CaptureLocalSteamMemberData()
    {
        if (RuntimeProviderForTests != null)
            return EncodeSteamMemberData(CaptureLocalSnapshot());
        var snapshot = CaptureLocalSnapshot();
        lock (RuntimeGate)
        {
            if (cachedSteamEncoded != null && ReferenceEquals(cachedLocalSnapshot, snapshot))
                return cachedSteamEncoded;
        }
        string encoded = EncodeSteamMemberData(snapshot);
        lock (RuntimeGate)
        {
            if (ReferenceEquals(cachedLocalSnapshot, snapshot))
                cachedSteamEncoded = encoded;
        }
        return encoded;
    }

    internal static HostOptionSnapshot BuildSnapshot(IReadOnlyList<LoadedModRuntime> loadedMods)
    {
        var mods = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var canonical = new StringBuilder();
        foreach (var mod in loadedMods.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            if (!mod.ModifiesGameplay || mod.Id is Entry.Id or Entry.Yaml) continue;
            var byKey = new Dictionary<string, OptionSpec>(mod.Manifest.Options.Length, StringComparer.Ordinal);
            foreach (var s in mod.Manifest.Options) byKey[s.Key] = s;

            var syncSpecs = new List<OptionSpec>();
            foreach (var spec in mod.Manifest.Options)
            {
                if (spec.EffectiveSync(mod.ModifiesGameplay) &&
                    Options.IsOptionEffectivelyActive(spec, byKey, mod.EffectiveValues))
                    syncSpecs.Add(spec);
            }
            if (syncSpecs.Count == 0) continue;

            var nonDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var spec in syncSpecs.OrderBy(s => s.Key, StringComparer.Ordinal))
            {
                string val = mod.EffectiveValues.TryGetValue(spec.Key, out var current) ? current : spec.Default;
                canonical.Append(mod.Id).Append('\0').Append(spec.Key).Append('\0').Append(val).Append('\n');
                if (!string.Equals(val, spec.Default, StringComparison.Ordinal))
                    nonDefaults[spec.Key] = val;
            }
            mods[mod.Id] = nonDefaults;
        }
        string digest = ComputeShortDigest(canonical.ToString());
        return new(digest, mods);
    }

    private static string ComputeShortDigest(string text)
    {
        if (text.Length == 0) return "";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    private static void LogOversizeOnce(string channel, string digest, int actual, int limit)
    {
        string key = $"{channel}:{digest}:{limit}";
        lock (OversizeLogGate)
        {
            if (LoggedOversizeEvents.Count >= 64) LoggedOversizeEvents.Clear();
            if (!LoggedOversizeEvents.Add(key)) return;
        }
        Logger.Log($"[ModDeck] Multiplayer option payload skipped for '{channel}': {actual} exceeds limit {limit}.");
    }

    internal static void LogLanBudgetExceededOnce(int baseBytes, int remainingBudget) =>
        LogOversizeOnce("lan-base-mtu", baseBytes.ToString(), baseBytes, MaxLanBroadcastPayloadBytes);

    internal static byte[] EncodeFrame(HostOptionSnapshot snapshot, int maxCompressedBytes = MaxWireCompressedBytes)
    {
        if (snapshot.Mods.Count == 0) return [];
        int cap = Math.Min(maxCompressedBytes, MaxWireCompressedBytes);
        if (cap <= 0) return [];

        var payload = new WirePayload { v = WireVersion, h = snapshot.Digest };
        foreach (var (modId, map) in snapshot.Mods)
            payload.o[modId] = new Dictionary<string, string>(map, StringComparer.Ordinal);
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (jsonBytes.Length > MaxWireUncompressedBytes)
        {
            LogOversizeOnce("wire-json", snapshot.Digest, jsonBytes.Length, MaxWireUncompressedBytes);
            return [];
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                gz.Write(jsonBytes, 0, jsonBytes.Length);
            compressed = ms.ToArray();
        }
        if (compressed.Length > cap)
        {
            LogOversizeOnce(cap < MaxWireCompressedBytes ? "lan-mtu" : "wire-gzip", snapshot.Digest, compressed.Length, cap);
            return [];
        }

        byte[] frame = new byte[Magic.Length + 1 + 4 + compressed.Length];
        Buffer.BlockCopy(Magic, 0, frame, 0, Magic.Length);
        frame[4] = WireVersion;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5, 4), compressed.Length);
        Buffer.BlockCopy(compressed, 0, frame, 9, compressed.Length);
        return frame;
    }

    private static bool IsValidDigest(string? digest)
    {
        if (string.IsNullOrEmpty(digest)) return true;
        if (digest.Length > MaxWireDigestChars) return false;
        for (int i = 0; i < digest.Length; i++)
            if (!char.IsAsciiHexDigit(digest[i])) return false;
        return true;
    }

    internal static bool TryDecodeFrame(ReadOnlySpan<byte> frame, out HostOptionSnapshot? snapshot)
    {
        snapshot = null;
        if (frame.Length < FrameHeaderBytes) return false;
        if (!frame[..4].SequenceEqual(Magic)) return false;
        if (frame[4] != WireVersion) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(5, 4));
        if (len <= 0 || len > MaxWireCompressedBytes || FrameHeaderBytes + len > frame.Length) return false;
        try
        {
            using var input = new MemoryStream(frame.Slice(FrameHeaderBytes, len).ToArray(), writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] buf = new byte[4096];
            int total = 0;
            int read;
            while ((read = gz.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxWireUncompressedBytes) return false;
                output.Write(buf, 0, read);
            }
            var payload = JsonSerializer.Deserialize<WirePayload>(output.ToArray());
            if (payload == null || payload.v != WireVersion || payload.o == null) return false;
            if (!IsValidDigest(payload.h) || payload.o.Count > MaxWireMods) return false;
            var mods = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
            foreach (var (modId, map) in payload.o)
            {
                if (string.IsNullOrWhiteSpace(modId) || modId.Length > MaxWireKeyChars ||
                    modId is Entry.Id or Entry.Yaml || map == null) continue;
                if (map.Count > MaxWireKeysPerMod) return false;
                var clean = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in map)
                {
                    if (string.IsNullOrWhiteSpace(k) || v == null) continue;
                    if (k.Length > MaxWireKeyChars || v.Length > MaxWireValueChars) return false;
                    clean[k] = v;
                }
                mods[modId] = clean;
            }
            snapshot = new HostOptionSnapshot(payload.h ?? "", mods);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadTrailingFrame(BinaryReader reader, out HostOptionSnapshot? snapshot)
    {
        snapshot = null;
        if (!reader.BaseStream.CanSeek) return false;
        long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        if (remaining < FrameHeaderBytes || remaining > MaxWireCompressedBytes + 16) return false;
        long savedPos = reader.BaseStream.Position;
        try
        {
            byte[] tail = reader.ReadBytes((int)remaining);
            return TryDecodeFrame(tail, out snapshot);
        }
        catch { return false; }
        finally { reader.BaseStream.Position = savedPos; }
    }

    internal static string EncodeSteamMemberData(HostOptionSnapshot snapshot)
    {
        byte[] frame = EncodeFrame(snapshot);
        if (frame.Length == 0) return "";
        string b64 = Convert.ToBase64String(frame);
        if (b64.Length > MaxSteamMemberChars)
        {
            LogOversizeOnce("steam-member", snapshot.Digest, b64.Length, MaxSteamMemberChars);
            return "";
        }
        return b64;
    }

    internal static HostOptionSnapshot? DecodeSteamMemberData(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxSteamMemberChars) return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(raw);
            return TryDecodeFrame(bytes, out var snapshot) ? snapshot : null;
        }
        catch { return null; }
    }

    internal static bool AttachHostOptions(LobbyGameInfo info, HostOptionSnapshot? snapshot)
    {
        string prevDigest = LobbyOptions.TryGetValue(info, out var existing) ? existing.Digest : "";
        if (snapshot == null || snapshot.Mods.Count == 0)
        {
            LobbyOptions.Remove(info);
            return prevDigest.Length != 0;
        }
        LobbyOptions.AddOrUpdate(info, snapshot);
        return !string.Equals(prevDigest, snapshot.Digest, StringComparison.Ordinal);
    }

    internal static bool AttachLanEndpointOptions(EndPoint? endPoint, HostOptionSnapshot? snapshot)
    {
        string key = endPoint?.ToString() ?? "";
        if (key.Length == 0) return false;
        DateTime now = DateTime.UtcNow;
        lock (LanOptionsGate)
        {
            string prevDigest = LanEndpointOptions.TryGetValue(key, out var existing) && (now - existing.Utc) <= LanEndpointTtl
                ? existing.Snapshot.Digest : "";
            if (snapshot == null || snapshot.Mods.Count == 0)
            {
                LanEndpointOptions.Remove(key);
                return prevDigest.Length != 0;
            }
            if (!LanEndpointOptions.ContainsKey(key) && LanEndpointOptions.Count >= MaxLanEndpointEntries)
            {
                PruneExpiredOrOldestLocked(LanEndpointOptions, LanEndpointTtl, now);
            }
            LanEndpointOptions[key] = (snapshot, now);
            return !string.Equals(prevDigest, snapshot.Digest, StringComparison.Ordinal);
        }
    }

    internal static void RemoveLanEndpointOptions(EndPoint? endPoint)
    {
        string key = endPoint?.ToString() ?? "";
        if (key.Length == 0) return;
        lock (LanOptionsGate) LanEndpointOptions.Remove(key);
    }

    internal static void ClearLanEndpointOptions()
    {
        lock (LanOptionsGate) LanEndpointOptions.Clear();
    }

    internal static bool TryGetHostOptions(LobbyGameInfo? info, out HostOptionSnapshot? snapshot)
    {
        snapshot = null;
        if (info == null) return false;
        if (LobbyOptions.TryGetValue(info, out snapshot) && snapshot.Mods.Count > 0) return true;
        if (info.EndPoint != null)
        {
            string key = info.EndPoint.ToString() ?? "";
            if (key.Length > 0)
            {
                lock (LanOptionsGate)
                {
                    if (LanEndpointOptions.TryGetValue(key, out var entry))
                    {
                        if ((DateTime.UtcNow - entry.Utc) <= LanEndpointTtl && entry.Snapshot.Mods.Count > 0)
                        {
                            snapshot = entry.Snapshot;
                            return true;
                        }
                        LanEndpointOptions.Remove(key);
                    }
                }
            }
        }
        snapshot = null;
        return false;
    }

    internal static void RecordDeniedHostOptions(EndPoint? endPoint, HostOptionSnapshot? snapshot)
    {
        if (endPoint == null || snapshot == null || snapshot.Mods.Count == 0) return;
        string key = endPoint.ToString() ?? "";
        if (key.Length == 0) return;
        DateTime now = DateTime.UtcNow;
        lock (RecentDeniedGate)
        {
            if (!RecentDeniedOptions.ContainsKey(key) && RecentDeniedOptions.Count >= MaxRecentDeniedEntries)
                PruneExpiredOrOldestLocked(RecentDeniedOptions, RecentDeniedTtl, now);
            RecentDeniedOptions[key] = (snapshot, now);
        }
    }

    internal static HostOptionSnapshot? TryTakeRecentDeniedHostOptions(EndPoint? endPoint)
    {
        if (endPoint == null) return null;
        string key = endPoint.ToString() ?? "";
        if (key.Length == 0) return null;
        lock (RecentDeniedGate)
        {
            if (!RecentDeniedOptions.Remove(key, out var entry)) return null;
            if ((DateTime.UtcNow - entry.Utc) > RecentDeniedTtl) return null;
            return entry.Snapshot;
        }
    }

    private static void PruneExpiredOrOldestLocked(
        Dictionary<string, (HostOptionSnapshot Snapshot, DateTime Utc)> map,
        TimeSpan ttl,
        DateTime now)
    {
        List<string>? expired = null;
        string? oldestKey = null;
        DateTime oldestUtc = DateTime.MaxValue;
        foreach (var (k, v) in map)
        {
            if ((now - v.Utc) > ttl)
            {
                expired ??= [];
                expired.Add(k);
            }
            else if (v.Utc < oldestUtc)
            {
                oldestUtc = v.Utc;
                oldestKey = k;
            }
        }
        if (expired != null)
        {
            foreach (var k in expired) map.Remove(k);
        }
        else if (oldestKey != null)
        {
            map.Remove(oldestKey);
        }
    }

    internal static string SanitizeDisplayValue(string? value, int maxChars = 64)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, maxChars + 1));
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            sb.Append(char.IsControl(c) ? ' ' : c);
            if (sb.Length > maxChars) break;
        }
        string clean = sb.ToString();
        if (clean.Length <= maxChars && value.Length <= maxChars) return clean;
        int end = Math.Min(maxChars, clean.Length);
        if (end > 0 && char.IsHighSurrogate(clean[end - 1])) end--;
        return clean[..end] + "…";
    }

    internal static OptionSyncReport ComputeDiffAgainstRuntime(HostOptionSnapshot host) =>
        ComputeDiff(host, ReadLoadedRuntimeMods());

    internal static OptionSyncReport ComputeDiff(HostOptionSnapshot host, IReadOnlyList<LoadedModRuntime> localMods)
    {
        var byId = new Dictionary<string, LoadedModRuntime>(StringComparer.Ordinal);
        foreach (var m in localMods)
        {
            if (m.ModifiesGameplay) byId.TryAdd(m.Id, m);
        }
        var diffs = new List<OptionSyncDiff>();
        var invalid = new List<string>();
        foreach (var (modId, hostNonDefaults) in host.Mods)
        {
            if (modId is Entry.Id or Entry.Yaml) continue;
            if (!byId.TryGetValue(modId, out var local)) continue;
            var specMap = local.Manifest.Options.ToDictionary(s => s.Key, StringComparer.Ordinal);
            foreach (var key in hostNonDefaults.Keys)
            {
                if (!specMap.ContainsKey(key)) invalid.Add($"{local.Name}.{key}");
            }

            // Pass 1: validate every syncable option under the host's target values so transitive
            // `when` chains are evaluated in the host's effective configuration context.
            var hostResolved = new Dictionary<string, string>(local.Manifest.Options.Length, StringComparer.Ordinal);
            var invalidKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spec in local.Manifest.Options)
            {
                if (!spec.EffectiveSync(local.ModifiesGameplay))
                {
                    hostResolved[spec.Key] = local.EffectiveValues.TryGetValue(spec.Key, out var lv) ? lv : spec.Default;
                    continue;
                }
                string rawHost = hostNonDefaults.TryGetValue(spec.Key, out var hv) ? hv : spec.Default;
                try
                {
                    hostResolved[spec.Key] = Options.Validate(spec, rawHost);
                }
                catch (InvalidDataException)
                {
                    invalid.Add($"{local.Name}.{spec.Key}");
                    invalidKeys.Add(spec.Key);
                    hostResolved[spec.Key] = spec.Default;
                }
            }

            // Pass 2: only diff syncable options that are transitively active under host's configuration.
            foreach (var spec in local.Manifest.Options)
            {
                if (!spec.EffectiveSync(local.ModifiesGameplay) || invalidKeys.Contains(spec.Key)) continue;
                if (!Options.IsOptionEffectivelyActive(spec, specMap, hostResolved)) continue;
                string validatedHost = hostResolved[spec.Key];
                string localVal = local.EffectiveValues.TryGetValue(spec.Key, out var lv) ? lv : spec.Default;
                if (!string.Equals(localVal, validatedHost, StringComparison.Ordinal))
                    diffs.Add(new(modId, local.Name, spec, localVal, validatedHost, spec.EffectiveRestartRequired));
            }
        }
        return new(diffs, invalid);
    }

    internal static OptionSyncReport ComputeDiffAgainstDeck(HostOptionSnapshot host, Deck deck)
    {
        var list = new List<LoadedModRuntime>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in deck.All.OrderByDescending(x => x.On))
        {
            if (m.Id is Entry.Id or Entry.Yaml || !m.Info.ModifiesGameplay || m.Specs.Length == 0 || !seen.Add(m.Id)) continue;
            list.Add(new(m.Id, m.DisplayName, m.Folder.ToString(), m.Info.ModifiesGameplay,
                new ModManifest(m.Specs, m.IconPath, m.LocalizedName, m.LocalizedDescription, m.MinModDeckVersion),
                m.Values));
        }
        return ComputeDiff(host, list);
    }

    internal static bool HasSyncableOptionDiff(LobbyGameInfo? info)
    {
        if (!TryGetHostOptions(info, out var host) || host == null) return false;
        var local = CaptureLocalSnapshot();
        if (string.Equals(local.Digest, host.Digest, StringComparison.Ordinal) && local.Mods.Count == host.Mods.Count)
            return false;
        var report = ComputeDiffAgainstRuntime(host);
        return report.HasDiffs || report.InvalidEntries.Count > 0;
    }

    internal static IReadOnlyList<string> GetActiveModifiedDeclarativeModNames()
    {
        var loaded = ReadLoadedRuntimeMods();
        var names = new List<string>();
        foreach (var mod in loaded)
        {
            if (!mod.ModifiesGameplay) continue;
            var byKey = mod.Manifest.Options.ToDictionary(s => s.Key, StringComparer.Ordinal);
            bool hasModifiedRuleOption = false;
            foreach (var spec in mod.Manifest.Options)
            {
                if (!spec.HasRuleActions || !Options.IsOptionEffectivelyActive(spec, byKey, mod.EffectiveValues)) continue;
                string cur = mod.EffectiveValues.TryGetValue(spec.Key, out var v) ? v : spec.Default;
                if (!string.Equals(cur, spec.Default, StringComparison.Ordinal))
                {
                    hasModifiedRuleOption = true;
                    break;
                }
            }
            if (hasModifiedRuleOption) names.Add(mod.Name);
        }
        return names;
    }

    internal static bool HostOptionsDigestMatches(HostOptionSnapshot clientSnapshot)
    {
        var hostMods = ReadLoadedRuntimeMods();
        var hostSnapshot = BuildSnapshot(hostMods);
        if (hostSnapshot.Mods.Count == 0) return true;
        if (string.Equals(hostSnapshot.Digest, clientSnapshot.Digest, StringComparison.Ordinal) &&
            hostSnapshot.Mods.Count == clientSnapshot.Mods.Count)
            return true;

        // Compare per host gameplay mod and per transitively active syncable option so extra
        // client-only non-gameplay mods or inactive `when`-gated options never cause false rejections.
        foreach (var mod in hostMods)
        {
            if (!mod.ModifiesGameplay || mod.Id is Entry.Id or Entry.Yaml) continue;
            var byKey = new Dictionary<string, OptionSpec>(mod.Manifest.Options.Length, StringComparer.Ordinal);
            foreach (var s in mod.Manifest.Options) byKey[s.Key] = s;

            bool hasClientMod = clientSnapshot.Mods.TryGetValue(mod.Id, out var clientMap);
            bool hasAnyActiveSync = false;
            foreach (var spec in mod.Manifest.Options)
            {
                if (!spec.EffectiveSync(true) || !Options.IsOptionEffectivelyActive(spec, byKey, mod.EffectiveValues))
                    continue;
                hasAnyActiveSync = true;
                string hostVal = mod.EffectiveValues.TryGetValue(spec.Key, out var hv) ? hv : spec.Default;
                if (!hasClientMod)
                {
                    if (!string.Equals(hostVal, spec.Default, StringComparison.Ordinal)) return false;
                    continue;
                }
                string clientVal = clientMap!.TryGetValue(spec.Key, out var cv) ? cv : spec.Default;
                if (!string.Equals(hostVal, clientVal, StringComparison.Ordinal)) return false;
            }
            if (hasAnyActiveSync && hasClientMod)
            {
                foreach (var (k, v) in clientMap!)
                {
                    if (!byKey.TryGetValue(k, out var s)) return false;
                    if (!s.EffectiveSync(true) || !Options.IsOptionEffectivelyActive(s, byKey, mod.EffectiveValues)) continue;
                    string hostVal = mod.EffectiveValues.TryGetValue(k, out var hv) ? hv : s.Default;
                    if (!string.Equals(hostVal, v, StringComparison.Ordinal)) return false;
                }
            }
        }
        return true;
    }

    internal static bool HostHasOtherGameplayDllMods()
    {
        var assets = GameApp.s_assets;
        if (assets == null) return false;
        var loadedModsRef = assets.LoadedMods;
        int gameplayCount = assets.LoadedGameplayMods.Count;
        lock (RuntimeGate)
        {
            if (ReferenceEquals(cachedDllAssets, assets) &&
                ReferenceEquals(cachedDllLoadedModsRef, loadedModsRef) &&
                cachedDllGameplayCount == gameplayCount)
                return cachedHasOtherGameplayDllMods;
        }

        bool found = false;
        var gameplayIds = new HashSet<string>(assets.LoadedGameplayMods.Select(m => m.ID), StringComparer.Ordinal);
        foreach (var (data, folder) in loadedModsRef)
        {
            if (data.ID is Entry.Id or Entry.Yaml) continue;
            if (!gameplayIds.Contains(data.ID)) continue;
            try
            {
                if (Library.Scan(folder.ToString()).Length > 0) { found = true; break; }
            }
            catch { found = true; break; }
        }

        lock (RuntimeGate)
        {
            cachedDllAssets = assets;
            cachedDllLoadedModsRef = loadedModsRef;
            cachedDllGameplayCount = gameplayCount;
            cachedHasOtherGameplayDllMods = found;
        }
        return found;
    }
}
