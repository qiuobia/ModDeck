using Halfling.Logging;
using Steamworks;
using Steam = Cosmoteer.Steamworks.Steam;

namespace ModDeck;

internal sealed class SteamCloudPresetStorage : ICloudPresetStorage
{
    internal static readonly SteamCloudPresetStorage Instance = new();

    private SteamCloudPresetStorage() { }

    public bool IsAvailable
    {
        get
        {
            try
            {
                return Steam.IsInitialized &&
                    SteamRemoteStorage.IsCloudEnabledForAccount() &&
                    SteamRemoteStorage.IsCloudEnabledForApp();
            }
            catch
            {
                return false;
            }
        }
    }

    public byte[]? Read(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !IsAvailable) return null;
        if (!SteamRemoteStorage.FileExists(fileName)) return null;
        int size = SteamRemoteStorage.GetFileSize(fileName);
        if (size <= 0) return null;
        if (size > CloudPresetSync.MaxBytes)
            throw new InvalidDataException($"Steam Cloud file '{fileName}' size {size} exceeds {CloudPresetSync.MaxBytes} bytes.");
        byte[] data = new byte[size];
        int read = SteamRemoteStorage.FileRead(fileName, data, size);
        if (read != size)
            throw new IOException($"Steam Cloud read mismatch for '{fileName}': expected {size} bytes, got {read}.");
        return data;
    }

    public bool Write(string fileName, byte[] data)
    {
        if (string.IsNullOrWhiteSpace(fileName) || data == null || data.Length > CloudPresetSync.MaxBytes || !IsAvailable)
            return false;
        if (!SteamRemoteStorage.GetQuota(out _, out ulong availableBytes) || availableBytes < (ulong)data.Length)
        {
            Logger.Log($"[ModDeck] CloudPresets: insufficient Steam Cloud quota ({availableBytes} bytes available, need {data.Length}).");
            return false;
        }
        bool batchStarted = SteamRemoteStorage.BeginFileWriteBatch();
        try
        {
            return SteamRemoteStorage.FileWrite(fileName, data, data.Length);
        }
        finally
        {
            if (batchStarted) SteamRemoteStorage.EndFileWriteBatch();
        }
    }
}

internal static class CloudPresets
{
    internal static ICloudPresetStorage Storage { get; set; } = SteamCloudPresetStorage.Instance;

    internal static CloudPresetSyncResult Sync(ProfileStore store, string root, bool enabled)
    {
        var result = CloudPresetSync.Sync(store, root, Storage, enabled, log: Log);
        LogResult("Sync", result);
        return result;
    }

    internal static CloudPresetSyncResult SyncAfterSave(ProfileStore store, string root, string savedName, bool enabled)
    {
        try
        {
            CloudPresetSync.ClearLocalTombstone(root, savedName, out DateTime? previousTombstone);
            if (previousTombstone.HasValue)
                CloudPresetSync.BumpMtimePast(store, savedName, previousTombstone.Value);
        }
        catch (Exception ex)
        {
            Log($"ClearLocalTombstone/BumpMtimePast failed for '{savedName}': {ex.Message}");
        }

        var result = CloudPresetSync.Sync(store, root, Storage, enabled, log: Log);
        LogResult($"SyncAfterSave({savedName})", result);
        return result;
    }

    internal static CloudPresetSyncResult SyncAfterDelete(
        ProfileStore store,
        string root,
        string deletedName,
        DateTime? deletedModifiedUtc,
        bool enabled)
    {
        if (enabled)
        {
            try
            {
                CloudPresetSync.RecordLocalDelete(root, deletedName, deletedModifiedUtc);
            }
            catch (Exception ex)
            {
                Log($"RecordLocalDelete failed for '{deletedName}': {ex.Message}");
            }
        }

        var result = CloudPresetSync.Sync(store, root, Storage, enabled, log: Log);
        LogResult($"SyncAfterDelete({deletedName})", result);
        return result;
    }

    private static void Log(string message) => Logger.Log("[ModDeck] CloudPresets: " + message);

    private static void LogResult(string operation, CloudPresetSyncResult result)
    {
        if (!result.Attempted) return;
        if (!result.Succeeded)
        {
            Log($"{operation} skipped/failed ({result.SkippedReason ?? "error"}).");
            return;
        }
        if (result.LocalChanged || result.CloudChanged)
            Log($"{operation} ok: pulled={result.Pulled}, deletedLocal={result.DeletedLocal}, pushed={result.Pushed}.");
    }
}
