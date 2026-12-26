using System.Buffers;
using System.IO.Compression;
using Halfling.Logging;

namespace ModDeck;

internal static class LocalImport
{
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    internal static string Destination(string source, string modsFolder)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsFolder));
        string name = Path.GetFileNameWithoutExtension(source);
        if (!string.Equals(Path.GetExtension(source), ".zip", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(name) || name is "." or ".." || name != name.TrimEnd('.', ' ') ||
            name.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0)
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

    // If an archive wraps the mod in a single top-level directory containing mod.rules / mod_*.rules,
    // promote that directory so moddeck.json and mod.rules sit directly at the installed mod root.
    private static void UnwrapSingleModFolder(string content)
    {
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
    }

    internal static async Task<string> InstallAsync(string source, string modsFolder, bool overwrite, Action<string> validate)
    {
        string target = Destination(source, modsFolder);
        if (Directory.Exists(target) && !overwrite) throw new IOException(L10n.T("error.import.target-exists"));
        string root = Path.GetDirectoryName(target)!;
        string workspace = Path.Combine(Path.GetDirectoryName(root)!, ".moddeck-import-" + Guid.NewGuid().ToString("N"));
        string content = Path.Combine(workspace, "content"), backup = Path.Combine(workspace, "previous");
        bool keepBackup = false;
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(content);
                using var zip = ZipFile.OpenRead(source);
                foreach (var entry in zip.Entries)
                {
                    string path = entry.FullName.Replace('\\', '/');
                    var parts = path.TrimEnd('/').Split('/');
                    if (Path.IsPathRooted(path) || parts.Any(part => part is "." or ".." || part.Contains(':') ||
                            part.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0 || part != part.TrimEnd('.', ' ')) ||
                        (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 ||
                        (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException(L10n.T("error.import.unsafe-entry"));
                }
                zip.ExtractToDirectory(content);
                UnwrapSingleModFolder(content);
            });
            // The native manifest reader runs on the caller's game-thread context.
            validate(content);
            await Task.Run(() =>
            {
                Destination(source, modsFolder);
                Directory.CreateDirectory(root);
                if (Directory.Exists(target))
                {
                    if (!overwrite) throw new IOException(L10n.T("error.import.target-appeared"));
                    Directory.Move(target, backup);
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
            });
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
