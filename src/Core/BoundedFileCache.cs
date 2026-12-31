using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;

namespace ModDeck;

internal readonly record struct FileStamp(long Ticks, long Length);

internal sealed class BoundedFileCache<T>
{
    private sealed class Entry(FileStamp stamp, T value, long lastUsed)
    {
        internal readonly FileStamp Stamp = stamp;
        internal readonly T Value = value;
        internal long LastUsed = lastUsed;
    }

    private readonly ConcurrentDictionary<string, Entry> entries;
    private readonly int maxEntries;
    private long clock;
    private long version;
    private int evicting;

    internal BoundedFileCache(int maxEntries, IEqualityComparer<string>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        this.maxEntries = maxEntries;
        entries = new ConcurrentDictionary<string, Entry>(comparer ?? StringComparer.OrdinalIgnoreCase);
    }

    internal int Count => entries.Count;
    internal long Version => Volatile.Read(ref version);

    internal long BumpVersion() => Interlocked.Increment(ref version);

    internal bool TryGet(string key, FileStamp stamp, [MaybeNullWhen(false)] out T value)
    {
        if (entries.TryGetValue(key, out var entry) && entry.Stamp == stamp)
        {
            Volatile.Write(ref entry.LastUsed, Interlocked.Increment(ref clock));
            value = entry.Value;
            return true;
        }
        value = default;
        return false;
    }

    internal bool TryGet(string key, FileStamp stamp, Func<T, bool> predicate, [MaybeNullWhen(false)] out T value)
    {
        if (entries.TryGetValue(key, out var entry) && entry.Stamp == stamp && predicate(entry.Value))
        {
            Volatile.Write(ref entry.LastUsed, Interlocked.Increment(ref clock));
            value = entry.Value;
            return true;
        }
        value = default;
        return false;
    }

    internal void Set(string key, FileStamp stamp, T value, long? expectedVersion = null)
    {
        if (expectedVersion.HasValue && Volatile.Read(ref version) != expectedVersion.Value)
            return;

        if (entries.Count >= maxEntries && !entries.ContainsKey(key))
            EvictOldestBatch();

        var entry = new Entry(stamp, value, Interlocked.Increment(ref clock));
        entries[key] = entry;

        if (expectedVersion.HasValue && Volatile.Read(ref version) != expectedVersion.Value)
            entries.TryRemove(key, out _);
    }

    internal bool Remove(string key)
    {
        Interlocked.Increment(ref version);
        return entries.TryRemove(key, out _);
    }

    internal void Clear()
    {
        Interlocked.Increment(ref version);
        entries.Clear();
    }

    private void EvictOldestBatch()
    {
        if (Interlocked.CompareExchange(ref evicting, 1, 0) != 0) return;
        try
        {
            int count = entries.Count;
            if (count < maxEntries) return;
            var snapshot = new List<KeyValuePair<string, long>>(count);
            foreach (var pair in entries)
                snapshot.Add(new KeyValuePair<string, long>(pair.Key, Volatile.Read(ref pair.Value.LastUsed)));
            if (snapshot.Count < maxEntries) return;
            snapshot.Sort(static (a, b) => a.Value.CompareTo(b.Value));
            int toRemove = Math.Max(1, Math.Max(snapshot.Count - maxEntries + 1, maxEntries / 4));
            if (toRemove > snapshot.Count) toRemove = snapshot.Count;
            for (int i = 0; i < toRemove; i++)
                entries.TryRemove(snapshot[i].Key, out _);
        }
        finally
        {
            Volatile.Write(ref evicting, 0);
        }
    }
}

internal static class AtomicFile
{
    internal static FileStamp ReadStamp(SafeFileHandle handle, long length) =>
        new(File.GetLastWriteTimeUtc(handle).Ticks, length);

    private static void PublishTempFile(string temp, string dest, bool overwrite)
    {
        if (!overwrite)
        {
            File.Move(temp, dest, overwrite: false);
            return;
        }
        try
        {
            File.Replace(temp, dest, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        catch (FileNotFoundException)
        {
            File.Move(temp, dest, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(temp))
                File.Move(temp, dest, overwrite: true);
            else
                throw;
        }
    }

    internal static void WriteBytes(string dest, ReadOnlySpan<byte> data, bool flushToDisk = true, bool overwrite = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dest);
        string? dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = $"{dest}.{Guid.NewGuid():N}.tmp";
        bool moved = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(data);
                if (flushToDisk) output.Flush(flushToDisk: true);
            }
            PublishTempFile(temp, dest, overwrite);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                try { File.Delete(temp); }
                catch { }
            }
        }
    }

    internal static void WriteStream(string dest, Action<FileStream> write, bool flushToDisk = true, bool overwrite = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dest);
        ArgumentNullException.ThrowIfNull(write);
        string? dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = $"{dest}.{Guid.NewGuid():N}.tmp";
        bool moved = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(output);
                if (flushToDisk) output.Flush(flushToDisk: true);
            }
            PublishTempFile(temp, dest, overwrite);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                try { File.Delete(temp); }
                catch { }
            }
        }
    }

    internal static void CopyAtomic(string sourceFile, string destFile, bool flushToDisk = true)
    {
        using var input = File.Open(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        WriteStream(destFile, output => input.CopyTo(output), flushToDisk: flushToDisk, overwrite: true);
    }
}
