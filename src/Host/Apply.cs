using System.Globalization;
using Cosmoteer;
using Halfling.IO;
using Halfling.Logging;
using Halfling.ObjectText;
using Halfling.Serialization.ObjectText;

namespace ModDeck;

internal static class Apply
{
    private const int MaxBackupsToKeep = 15;
    private static readonly ObjectTextSerializer Serializer = new();
    internal static bool RestartPending { get; private set; }

    internal static void Restart()
    {
        var target = Path.ChangeExtension(Environment.GetCommandLineArgs()[0], ".exe");
        if (!File.Exists(target)) throw new IOException(L10n.T("error.apply.missing-launcher"));
        Logger.Log("[ModDeck] " + L10n.T("log.apply.restartRequested"));
        GameApp.RestartApp("--no-mods"); // The game removes this argument on restart.
    }

    internal static void Game(Deck deck, Trust? trust, bool restart)
    {
        if (!Settings.EnabledMods.SetEquals(deck.Initial))
            throw new InvalidOperationException(L10n.T("error.apply.enabled-list-changed"));
        Run(deck, trust, Paths.SettingsFile.ToString(), () => Settings.EnabledMods,
            value => Settings.EnabledMods = value, () => GameApp.Instance.SaveSettings(), restart ? Restart : null);
    }

    // The native game serializer owns settings.rules. Only change its in-memory mod list.
    internal static void Run(Deck deck, Trust? trust, string settings, Func<HashSet<AbsolutePath>> get,
        Action<HashSet<AbsolutePath>> set, Action save, Action? restart = null)
    {
        if (!deck.CanApply(trust)) return;
        bool needsRestart = deck.PlanClose(trust).NeedsRestart;
        Trust.CheckSelection(deck);
        if ((deck.Approved.Count > 0 || deck.AutoTrust) && trust == null) throw new InvalidOperationException(L10n.T("error.apply.yaml-unavailable"));
        var grants = trust?.Grants(deck) ?? [];
        deck.EnsureUniqueSelectedIds();
        var enabled = deck.Enabled();
        var original = get();
        // Two previously active copies cannot be represented by an ID-based preset.
        // Keep their exact settings backup and let the user resolve that conflict.
        var previous = deck.HasDuplicateIds(before: true)
            ? null : deck.Snapshot(Deck.HistoryName, before: true);
        var rollback = trust?.RollbackPoint();
        var edited = deck.All.Where(m => m.On && m.Edited).ToArray();
        bool cloudPresetsJustEnabled = false;
        for (int i = 0; i < edited.Length; i++)
        {
            var mod = edited[i];
            if (mod.Id == Entry.Id &&
                mod.Original.TryGetValue(Deck.CloudPresetsKey, out string? oldCloud) &&
                string.Equals(oldCloud, "false", StringComparison.OrdinalIgnoreCase) &&
                mod.Values.TryGetValue(Deck.CloudPresetsKey, out string? newCloud) &&
                string.Equals(newCloud, "true", StringComparison.OrdinalIgnoreCase))
            {
                cloudPresetsJustEnabled = true;
                break;
            }
        }
        var backup = Path.Combine(deck.Root, "History", "Backups",
            $"{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(backup);
        var toRestore = new Stack<(string File,string? Backup)>();
        string? Copy(string path)
        {
            if (!File.Exists(path)) return null;
            string dest = Path.Combine(backup,Path.GetFileName(path));
            File.Copy(path,dest);
            return dest;
        }
        var oldSettings = Copy(settings);
        string history = Path.Combine(deck.History.Folder, Deck.HistoryName + ".yaml");
        var oldHistory = Copy(history);
        string legacyHistory = Path.Combine(deck.History.Folder, Deck.LegacyHistoryName + ".yaml");
        var oldLegacyHistory = Copy(legacyHistory);
        try
        {
            foreach (var mod in edited)
            {
                string dest = Options.FileFor(deck.Root,mod.Id);
                var old = Copy(dest);
                Options.Write(deck.Root,mod.Id,mod.Values);
                toRestore.Push((dest,old));
            }
            if (previous != null) deck.History.Save(previous, overwrite: true);
            else if (oldHistory != null)
            {
                File.Delete(history);
                ProfileStore.InvalidateCache(history);
            }
            toRestore.Push((history, oldHistory));
            if (oldLegacyHistory != null)
            {
                File.Delete(legacyHistory);
                ProfileStore.InvalidateCache(legacyHistory);
                toRestore.Push((legacyHistory, oldLegacyHistory));
            }
            if (grants.Count > 0) trust!.Commit(deck, grants);
            set(enabled);
            toRestore.Push((settings,oldSettings));
            save();
            Verify(settings, enabled, deck, grants);
            CatalogCache.Game.MarkUserDataDirty(UserDataDirtyFlags.Options | UserDataDirtyFlags.Profiles);
            PruneOldBackupsAsync(Path.Combine(deck.Root, "History", "Backups"));
        }
        catch (Exception e)
        {
            set(original);
            rollback?.Invoke();
            List<string> failed = [];
            foreach (var (file, copy) in toRestore)
            {
                try
                {
                    if (copy == null) File.Delete(file);
                    else if (!File.Exists(file) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(copy)))
                        AtomicFile.CopyAtomic(copy, file, flushToDisk: true);
                    ModDeckApi.InvalidateCache(file);
                    ProfileStore.InvalidateCache(file);
                }
                catch { failed.Add(Path.GetFileName(file)); }
            }
            if (failed.Count != 0) throw new IOException(L10n.T("error.apply.restore-incomplete", string.Join(L10n.T("ui.action.compatibility.separator"), failed), backup, e.Message), e);
            throw;
        }
        deck.CommitApplied(enabled);
        foreach (var mod in edited)
            ModDeckApi.NotifyChanged(mod.Id, mod.Values, ex => Logger.Log($"[ModDeck] OptionsChanged listener error for {mod.Id}: {ex}"));
        if (cloudPresetsJustEnabled)
        {
            var res = CloudPresets.Sync(deck.Store, deck.Root, enabled: true);
            if (res.LocalChanged)
            {
                deck.ReloadProfiles();
                CatalogCache.Game.MarkUserDataDirty(UserDataDirtyFlags.Profiles);
            }
        }
        // Restart failures must not undo a verified save. Keep the UI alive for retry.
        if (!needsRestart) return;
        RestartPending = true;
        try { restart?.Invoke(); }
        catch (Exception e) { throw new IOException(L10n.T("error.apply.restart-failed-saved", e.Message), e); }
    }

    // SaveSettings can log a write error without throwing. Read the file back like YAML does.
    internal static void Verify(string settings, HashSet<AbsolutePath> expected, Deck deck, IReadOnlySet<Library>? grants = null)
    {
        var reader = Serializer.GetGenericReaderForPath(new OTFile(settings), "GameSettings");
        if (!reader.ReadFromPath<HashSet<AbsolutePath>>("EnabledMods").SetEquals(expected))
            throw new IOException(L10n.T("error.apply.enabled-list-mismatch"));
        grants ??= deck.Approved;
        if (grants.Count == 0) return;
        var saved = reader.ReadFromPath<Dictionary<AbsolutePath, (string Version, HashSet<(string, Guid)> Libs)>>("TrustedLibraries");
        foreach (var m in deck.All.Where(m => m.On))
            foreach (var lib in m.Libraries.Where(grants.Contains))
                if (!saved.TryGetValue(m.Folder, out var item) || !item.Libs.Contains((lib.Name, lib.Id)))
                    throw new IOException(L10n.T("error.apply.unverified-trust", lib.Name));
    }

    private static void PruneOldBackupsAsync(string backupsRoot)
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(backupsRoot)) return;
                var dirs = Directory.GetDirectories(backupsRoot);
                if (dirs.Length <= MaxBackupsToKeep) return;
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dirs.Length - MaxBackupsToKeep; i++)
                {
                    try { Directory.Delete(dirs[i], recursive: true); }
                    catch { }
                }
            }
            catch { }
        });
    }
}
