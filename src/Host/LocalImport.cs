using System.Buffers;
using System.IO.Compression;
using Halfling.Logging;

namespace ModDeck;

internal static class LocalImport
{
    private const long MaxArchiveUncompressedBytes = 1L << 30; // 1 GiB
    internal const int MaxArchiveEntries = 16384;
    internal const string ImportWorkspacePrefix = ".moddeck-import-";
    private static readonly TimeSpan StaleWorkspaceAge = TimeSpan.FromHours(1);
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());
    private static readonly SearchValues<char> ReservedSuffixDigits = SearchValues.Create("123456789¹²³");
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    internal static long AddDeclaredLength(long currentTotal, long entryLength, long maxBytes)
    {
        if (entryLength < 0 || entryLength > maxBytes - currentTotal)
            throw new InvalidDataException(L10n.T("error.import.archive-too-large"));
        return currentTotal + entryLength;
    }

    internal static long CopyBounded(Stream src, Stream dst, byte[] buffer, long remainingBudget, CancellationToken token, out uint crc32)
    {
        long written = 0;
        uint crc = 0xFFFFFFFFu;
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (read > remainingBudget - written)
                throw new InvalidDataException(L10n.T("error.import.archive-too-large"));
            for (int i = 0; i < read; i++)
                crc = (crc >> 8) ^ Crc32Table[(crc ^ buffer[i]) & 0xFF];
            dst.Write(buffer, 0, read);
            written += read;
        }
        crc32 = ~crc;
        return written;
    }

    private static bool IsReservedWindowsName(ReadOnlySpan<char> name)
    {
        int dot = name.IndexOf('.');
        ReadOnlySpan<char> stem = (dot >= 0 ? name[..dot] : name).TrimEnd();
        if (stem.Length is < 3 or > 6) return false;
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
               (stem.Length == 4 &&
                (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)) &&
                ReservedSuffixDigits.Contains(stem[3]));
    }

    internal static string Destination(string source, string modsFolder)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsFolder));
        string name = Path.GetFileNameWithoutExtension(source);
        if (!string.Equals(Path.GetExtension(source), ".zip", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(name) || name is "." or ".." || name != name.TrimEnd('.', ' ') ||
            name.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0 || IsReservedWindowsName(name))
            throw new InvalidDataException(L10n.T("error.import.invalid-zip-name"));
        string target = Path.GetFullPath(Path.Combine(root, name));
        if (!string.Equals(Path.GetDirectoryName(target), root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L10n.T("error.import.outside-mods-folder"));
        CheckDirectory(root);
        CheckDirectory(target);
        return target;
    }

    private static void CheckDirectory(string path)
    {
        if (File.Exists(path) || Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(L10n.T("error.import.file-or-link-target", path));
    }

    internal static void CleanupStaleWorkspaces(string parentDir, string? skipWorkspace = null, TimeSpan? minAge = null)
    {
        try
        {
            if (!Directory.Exists(parentDir)) return;
            DateTime cutoff = DateTime.UtcNow - (minAge ?? StaleWorkspaceAge);
            foreach (string dir in Directory.EnumerateDirectories(parentDir, ImportWorkspacePrefix + "*"))
            {
                if (skipWorkspace != null && string.Equals(dir, skipWorkspace, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    if (Directory.GetLastWriteTimeUtc(dir) <= cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }

    // If an archive wraps the mod in a single top-level directory containing mod.rules / mod_*.rules
    // (ignoring macOS __MACOSX / .DS_Store clutter), promote that directory to the installed mod root.
    private static void UnwrapSingleModFolder(string content)
    {
        string macOsx = Path.Combine(content, "__MACOSX");
        if (Directory.Exists(macOsx) && (File.GetAttributes(macOsx) & FileAttributes.ReparsePoint) == 0)
            Directory.Delete(macOsx, recursive: true);
        string dsStore = Path.Combine(content, ".DS_Store");
        if (File.Exists(dsStore) && (File.GetAttributes(dsStore) & FileAttributes.ReparsePoint) == 0)
            File.Delete(dsStore);

        string[] top = Directory.GetFileSystemEntries(content);
        if (top.Length != 1 || !Directory.Exists(top[0])) return;
        string inner = top[0];
        if ((File.GetAttributes(inner) & FileAttributes.ReparsePoint) != 0) return;
        bool hasManifest = File.Exists(Path.Combine(inner, "mod.rules")) ||
            Directory.EnumerateFiles(inner, "mod_*.rules", SearchOption.TopDirectoryOnly).Any();
        if (!hasManifest) return;
        string promoted = Path.Combine(Path.GetDirectoryName(content)!, "promoted-" + Guid.NewGuid().ToString("N"));
        Directory.Move(inner, promoted);
        Directory.Delete(content, recursive: false);
        Directory.Move(promoted, content);
        string innerDsStore = Path.Combine(content, ".DS_Store");
        if (File.Exists(innerDsStore) && (File.GetAttributes(innerDsStore) & FileAttributes.ReparsePoint) == 0)
            File.Delete(innerDsStore);
    }

    private static void ValidateAndExtract(ZipArchive zip, string content, long maxUncompressedBytes, CancellationToken token)
    {
        if (zip.Entries.Count > MaxArchiveEntries)
            throw new InvalidDataException(L10n.T("error.import.archive-too-large"));

        long declaredTotal = 0;
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            declaredTotal = AddDeclaredLength(declaredTotal, entry.Length, maxUncompressedBytes);

            string normalized = entry.FullName.Replace('\\', '/');
            bool isDir = normalized.EndsWith('/');
            string trimmed = isDir ? normalized[..^1] : normalized;
            if (Path.IsPathRooted(normalized) || trimmed.Length == 0)
                throw new InvalidDataException(L10n.T("error.import.unsafe-entry"));

            var parts = trimmed.Split('/');
            if (parts.Any(part => string.IsNullOrEmpty(part) || part is "." or ".." || part.Contains(':') ||
                    part.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0 || part != part.TrimEnd('.', ' ') ||
                    IsReservedWindowsName(part)) ||
                (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(L10n.T("error.import.unsafe-entry"));

            // Track directory prefixes and files case-insensitively to catch duplicates and file/dir collisions before writing.
            int slash = trimmed.IndexOf('/');
            while (slash >= 0)
            {
                string prefix = trimmed[..slash];
                if (seenFiles.Contains(prefix))
                    throw new InvalidDataException(L10n.T("error.import.duplicate-entry"));
                seenDirs.Add(prefix);
                slash = trimmed.IndexOf('/', slash + 1);
            }
            if (isDir)
            {
                if (seenFiles.Contains(trimmed))
                    throw new InvalidDataException(L10n.T("error.import.duplicate-entry"));
                seenDirs.Add(trimmed);
            }
            else
            {
                if (seenDirs.Contains(trimmed) || !seenFiles.Add(trimmed))
                    throw new InvalidDataException(L10n.T("error.import.duplicate-entry"));
            }
        }

        string contentRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(content));
        string contentPrefix = contentRoot + Path.DirectorySeparatorChar;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        long actualTotal = 0;
        try
        {
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                string normalized = entry.FullName.Replace('\\', '/');
                bool isDir = normalized.EndsWith('/');
                string rel = (isDir ? normalized[..^1] : normalized).Replace('/', Path.DirectorySeparatorChar);
                string dest = Path.GetFullPath(Path.Combine(contentRoot, rel));
                if (!dest.StartsWith(contentPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(L10n.T("error.import.unsafe-entry"));
                if (isDir)
                {
                    Directory.CreateDirectory(dest);
                    continue;
                }
                string? parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                using var src = entry.Open();
                using var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                long written = CopyBounded(src, dst, buffer, maxUncompressedBytes - actualTotal, token, out uint crc);
                if (crc != entry.Crc32)
                    throw new InvalidDataException(L10n.T("error.import.unsafe-entry"));
                actualTotal += written;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static async Task<string> InstallAsync(
        string source,
        string modsFolder,
        bool overwrite,
        Action<string> validate,
        CancellationToken token = default,
        long maxUncompressedBytes = MaxArchiveUncompressedBytes)
    {
        if (maxUncompressedBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxUncompressedBytes));
        token.ThrowIfCancellationRequested();
        string target = Destination(source, modsFolder);
        if (Directory.Exists(target) && !overwrite) throw new IOException(L10n.T("error.import.target-exists"));
        string root = Path.GetDirectoryName(target)!;
        string workspaceParent = Path.GetDirectoryName(root) ?? root;
        string workspace = Path.Combine(workspaceParent, ImportWorkspacePrefix + Guid.NewGuid().ToString("N"));
        string content = Path.Combine(workspace, "content"), backup = Path.Combine(workspace, "previous");
        bool keepBackup = false;
        try
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                CleanupStaleWorkspaces(workspaceParent, skipWorkspace: workspace);
                Directory.CreateDirectory(content);
                using var zip = ZipFile.OpenRead(source);
                ValidateAndExtract(zip, content, maxUncompressedBytes, token);
                token.ThrowIfCancellationRequested();
                UnwrapSingleModFolder(content);
            }, token);
            token.ThrowIfCancellationRequested();
            // The native manifest reader runs on the caller's game-thread context.
            validate(content);
            token.ThrowIfCancellationRequested();
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                Destination(source, modsFolder);
                Directory.CreateDirectory(root);
                if (Directory.Exists(target))
                {
                    if (!overwrite) throw new IOException(L10n.T("error.import.target-appeared"));
                    try { Directory.Move(target, backup); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        throw new IOException(L10n.T("error.import.target-in-use", Path.GetFileName(target)), e);
                    }
                }
                try { Directory.Move(content, target); }
                catch
                {
                    if (Directory.Exists(backup))
                    {
                        try { Directory.Move(backup, target); }
                        catch (Exception e)
                        {
                            keepBackup = true;
                            throw new IOException(L10n.T("error.import.backup-preserved", backup), e);
                        }
                    }
                    throw;
                }
            }, token);
            return target;
        }
        finally
        {
            if (!keepBackup && Directory.Exists(workspace))
            {
                try { await Task.Run(() => Directory.Delete(workspace, recursive: true)); }
                catch (Exception e) { Logger.Log($"[ModDeck] {L10n.T("error.import.cleanup-failed", workspace, e.Message)}"); }
            }
        }
    }
}
