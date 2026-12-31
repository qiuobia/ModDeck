using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Cosmoteer.Mods;
using Halfling.IO;
using TrustMap = System.Collections.Generic.Dictionary<Halfling.IO.AbsolutePath, (string Version, System.Collections.Generic.HashSet<(string Name, System.Guid Id)> Libs)>;
using FileMap = System.Collections.Generic.Dictionary<System.Guid, (string File, bool Duplicate, bool Consented, bool FromFolder, string? Error)>;

namespace ModDeck;

// No Assembly.Load: browsing a mod must not execute its code.
internal sealed record Library(string Path, Guid Id, string Digest)
{
    internal string Name => System.IO.Path.GetFileName(Path);
    private static readonly Lazy<Library> HostHarmony = new(() =>
    {
        var assembly = typeof(HarmonyLib.Harmony).Assembly;
        using var file = File.OpenRead(assembly.Location);
        return new(assembly.Location, assembly.ManifestModule.ModuleVersionId, Convert.ToHexString(SHA256.HashData(file)));
    }, LazyThreadSafetyMode.PublicationOnly);

    private const int MaxDllCacheEntries = 4096;
    private static readonly BoundedFileCache<Library?> DllCache = new(MaxDllCacheEntries);

    internal static int DllCacheCount => DllCache.Count;

    internal static Library[] Scan(string folder, bool useCache = true)
    {
        List<Library> files = [];
        var policy = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        foreach (string path in Directory.EnumerateFiles(folder, "*.dll", policy))
        {
            string fullPath = System.IO.Path.GetFullPath(path);
            if (useCache)
            {
                var info = new FileInfo(fullPath);
                if (info.Exists && DllCache.TryGet(fullPath, new FileStamp(info.LastWriteTimeUtc.Ticks, info.Length), out var cached))
                {
                    if (cached != null) files.Add(cached);
                    continue;
                }
            }

            long cacheVersion = useCache ? DllCache.Version : 0;
            using var file = File.OpenRead(fullPath);
            FileStamp stamp = useCache ? AtomicFile.ReadStamp(file.SafeFileHandle, file.Length) : default;
            try
            {
                using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
                if (!pe.HasMetadata)
                {
                    if (useCache) DllCache.Set(fullPath, stamp, null, cacheVersion);
                    continue;
                }
                var md = pe.GetMetadataReader();
                if (!md.IsAssembly)
                {
                    if (useCache) DllCache.Set(fullPath, stamp, null, cacheVersion);
                    continue;
                }
                string assembly = md.GetString(md.GetAssemblyDefinition().Name);
                if (assembly is "ModLoader" or "Cosmoteer")
                    throw new InvalidDataException(L10n.T("error.trust.host-library", assembly));
                Guid id = md.GetGuid(md.GetModuleDefinition().Mvid);
                if (assembly == "0Harmony")
                {
                    // Some mods bundle the loader's Harmony. Check MVID before hashing.
                    var host = HostHarmony.Value;
                    if (id != host.Id) throw new InvalidDataException(L10n.T("error.trust.harmony-mismatch"));
                    file.Position = 0;
                    string harmonyDigest = Convert.ToHexString(SHA256.HashData(file));
                    if (harmonyDigest == host.Digest)
                    {
                        if (useCache) DllCache.Set(fullPath, stamp, null, cacheVersion);
                        continue;
                    }
                    throw new InvalidDataException(L10n.T("error.trust.harmony-mismatch"));
                }
                file.Position = 0;
                string digest = Convert.ToHexString(SHA256.HashData(file));
                var lib = new Library(fullPath, id, digest);
                if (useCache) DllCache.Set(fullPath, stamp, lib, cacheVersion);
                files.Add(lib);
            }
            catch (BadImageFormatException)
            {
                // Native libraries aren't YAML-managed.
                if (useCache) DllCache.Set(fullPath, stamp, null, cacheVersion);
            }
        }
        if (files.Count > 1)
            files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return files.Count == 0 ? [] : files.ToArray();
    }
}

// A narrow adapter for the installed loader. Unknown versions retain the stock trust UI.
internal sealed class Trust
{
    private const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly Version MinSupportedVersion = new(1, 4, 4, 0);
    private static readonly object ConnectGate = new();
    private static bool connectAttempted;
    private static Trust? cachedConnection;
    private readonly TrustMap known;
    private readonly HashSet<AbsolutePath> folders;
    private readonly FileMap files;
    private readonly Dictionary<AbsolutePath, HashSet<Guid>> seen;
    private readonly HashSet<AbsolutePath> problems;
    private readonly Action<ModInfo, string, Guid> accept;
    private readonly Func<ModInfo, string?> scan;

    internal static bool IsCompatibleLoaderVersion(Version? version) =>
        version != null && version.Major == 1 && version.Minor == 4 && version >= MinSupportedVersion;

    public static Trust? Connect()
    {
        lock (ConnectGate)
        {
            if (connectAttempted) return cachedConnection;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var name = assembly.GetName();
                if (name.Name != "ModLoader") continue;
                connectAttempted = true;
                if (IsCompatibleLoaderVersion(name.Version) && assembly.GetType("ModLoader.ModLoader") is { } type)
                {
                    try { return cachedConnection = new Trust(type); }
                    catch (Exception e)
                    {
                        Halfling.Logging.Logger.Log($"[ModDeck] YAML {name.Version} signature mismatch, falling back to stock trust UI: {e.Message}");
                        return cachedConnection = null;
                    }
                }
                return cachedConnection = null;
            }
            connectAttempted = true;
            return cachedConnection = null;
        }
    }

    internal Trust(Type type)
    {
        T Get<T>(string name) => type.GetField(name, Flags)?.GetValue(null) is T value
            ? value : throw new MissingFieldException(type.FullName, name);
        known = Get<TrustMap>("TrustedLibraries");
        folders = Get<HashSet<AbsolutePath>>("TrustedMods");
        files = Get<FileMap>("LibraryFiles");
        seen = Get<Dictionary<AbsolutePath, HashSet<Guid>>>("EncounteredLibraries");
        problems = Get<HashSet<AbsolutePath>>("ModsWithProblematicLibs");
        if (type.GetMethod("SettingsWritePostfix", Flags) == null)
            throw new MissingMethodException(type.FullName, "SettingsWritePostfix");
        var acceptMethod = type.GetMethod("AddTrustedLibrary", Flags, null, [typeof(ModInfo), typeof(string), typeof(Guid)], null)
            ?? throw new MissingMethodException(type.FullName, "AddTrustedLibrary");
        var scanMethod = type.GetMethod("LoadLibsForMod", Flags, null, [typeof(ModInfo)], null)
            ?? throw new MissingMethodException(type.FullName, "LoadLibsForMod");
        accept = acceptMethod.CreateDelegate<Action<ModInfo, string, Guid>>();
        scan = scanMethod.CreateDelegate<Func<ModInfo, string?>>();
    }

    internal bool Trusted(Mod m, Library file) => folders.Contains(m.Folder) ||
        known.TryGetValue(m.Folder, out var entry) && entry.Libs.Contains((file.Name, file.Id));

    internal IEnumerable<(Mod Mod, Library Lib)> Pending(Deck deck)
    {
        foreach (var m in deck.All)
        {
            if (!m.On || m.Libraries.Length == 0) continue;
            for (int i = 0; i < m.Libraries.Length; i++)
            {
                var f = m.Libraries[i];
                if (!Trusted(m, f) && !deck.Approved.Contains(f)) yield return (m, f);
            }
        }
    }

    internal int CountPending(Deck deck)
    {
        int total = 0;
        foreach (var m in deck.All)
        {
            if (!m.On || m.Libraries.Length == 0) continue;
            for (int i = 0; i < m.Libraries.Length; i++)
            {
                var f = m.Libraries[i];
                if (!Trusted(m, f) && !deck.Approved.Contains(f)) total++;
            }
        }
        return total;
    }

    internal bool HasPending(Deck deck)
    {
        foreach (var m in deck.All)
        {
            if (!m.On || m.Libraries.Length == 0) continue;
            for (int i = 0; i < m.Libraries.Length; i++)
            {
                var f = m.Libraries[i];
                if (!Trusted(m, f) && !deck.Approved.Contains(f)) return true;
            }
        }
        return false;
    }

    internal HashSet<Library> Grants(Deck deck)
    {
        var result = deck.Approved.ToHashSet();
        if (deck.AutoTrust) result.UnionWith(Pending(deck).Select(item => item.Lib));
        return result;
    }

    internal void Stage(Deck deck, IReadOnlyCollection<(Mod Mod, Library Lib)> confirmed)
    {
        CheckSelection(deck);
        var pending = Pending(deck).ToHashSet();
        if (!confirmed.All(pending.Contains)) throw new InvalidOperationException(L10n.T("error.trust.selection-changed"));
        deck.Approved.UnionWith(confirmed.Select(item => item.Lib));
    }

    internal static void CheckSelection(Deck deck)
    {
        HashSet<Guid> ids = [];
        foreach (var mod in deck.All)
        {
            if (!mod.On) continue;
            if (mod.ScanError != null && !mod.WasOn) throw new InvalidDataException(L10n.T("error.trust.scan-failed", mod.Name, mod.ScanError));
            if (mod.Libraries.Length == 0) continue;
            // YAML records file names without their subdirectories.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in mod.Libraries)
            {
                if (!names.Add(f.Name)) throw new InvalidDataException(L10n.T("error.trust.duplicate-library-name", mod.Name, f.Name));
                if (f.Id == Guid.Empty || !ids.Add(f.Id)) throw new InvalidDataException(L10n.T("error.trust.invalid-library-id", mod.Name, f.Name));
            }
        }
    }

    // Snapshot even loader bookkeeping. LoadLibsForMod updates these collections when it
    // encounters a previously disabled mod. Nothing runs until a normal game restart.
    internal Action RollbackPoint()
    {
        var oldKnown = known.ToDictionary(kv => kv.Key, kv => (kv.Value.Version, kv.Value.Libs.ToHashSet()));
        var oldFolders = folders.ToArray();
        var oldFiles = files.ToArray();
        var oldSeen = seen.ToDictionary(kv => kv.Key, kv => kv.Value.ToHashSet());
        var oldProblems = problems.ToArray();
        return () =>
        {
            known.Clear(); foreach (var pair in oldKnown) known.Add(pair.Key, pair.Value);
            folders.Clear(); folders.UnionWith(oldFolders);
            files.Clear(); foreach (var pair in oldFiles) files.Add(pair.Key, pair.Value);
            seen.Clear(); foreach (var pair in oldSeen) seen.Add(pair.Key, pair.Value);
            problems.Clear(); problems.UnionWith(oldProblems);
        };
    }

    private static bool IsPathInsideFolder(string filePath, string folderPath)
    {
        if (string.IsNullOrEmpty(filePath)) return false;
        string fullFile = Path.GetFullPath(filePath);
        string fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        string prefix = fullFolder.EndsWith(Path.DirectorySeparatorChar)
            ? fullFolder : fullFolder + Path.DirectorySeparatorChar;
        return fullFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private bool NeedsRescan(Mod m, IReadOnlySet<Library> grants)
    {
        if (!seen.TryGetValue(m.Folder, out var existingList)) return true;
        for (int i = 0; i < m.Libraries.Length; i++)
        {
            var lib = m.Libraries[i];
            if (!grants.Contains(lib)) continue;
            if (!existingList.Contains(lib.Id) ||
                !files.TryGetValue(lib.Id, out var state) ||
                state.Duplicate || (state.Consented && state.Error != null) ||
                !string.Equals(Path.GetFullPath(state.File), lib.Path, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal void Commit(Deck deck, IReadOnlySet<Library> grants)
    {
        CheckSelection(deck);
        var remaining = new HashSet<Library>(grants);
        foreach (var m in deck.All.Where(m => m.On && m.Libraries.Any(grants.Contains)))
        {
            // Always verify live disk bytes before recording trust.
            if (!m.Libraries.SequenceEqual(Library.Scan(m.Folder.ToString(), useCache: false)))
                throw new IOException(L10n.T("error.trust.files-changed", m.Name));
            if (NeedsRescan(m, grants))
            {
                string folderPath = m.Folder.ToString();
                problems.Remove(m.Folder);
                if (seen.Remove(m.Folder, out var oldIds))
                {
                    foreach (var oldId in oldIds)
                    {
                        if (files.TryGetValue(oldId, out var oldState) &&
                            (IsPathInsideFolder(oldState.File, folderPath) || !File.Exists(oldState.File)))
                            files.Remove(oldId);
                    }
                }
                for (int i = 0; i < m.Libraries.Length; i++)
                {
                    var lib = m.Libraries[i];
                    if (files.TryGetValue(lib.Id, out var prevState) &&
                        !string.Equals(Path.GetFullPath(prevState.File), lib.Path, StringComparison.OrdinalIgnoreCase) &&
                        !File.Exists(prevState.File))
                    {
                        files.Remove(lib.Id);
                        foreach (var kv in seen)
                            kv.Value.Remove(lib.Id);
                    }
                }
                scan(m.Info);
            }
            foreach (var lib in m.Libraries.Where(grants.Contains))
            {
                if (!seen.TryGetValue(m.Folder, out var list) || !list.Contains(lib.Id) ||
                    !files.TryGetValue(lib.Id, out var state) || state.Duplicate || (state.Consented && state.Error != null) ||
                    !string.Equals(Path.GetFullPath(state.File), lib.Path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(L10n.T("error.trust.yaml-unconfirmed-library", m.Name, lib.Name));
                if (!Trusted(m, lib)) accept(m.Info, lib.Name, lib.Id);
                if (!Trusted(m, lib)) throw new IOException(L10n.T("error.trust.yaml-unrecorded-library", lib.Name));
                remaining.Remove(lib);
            }
        }
        if (remaining.Count != 0) throw new InvalidOperationException(L10n.T("error.trust.pending-selection-mismatch"));
    }
}
