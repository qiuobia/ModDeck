using System.Globalization;
using Cosmoteer;
using Cosmoteer.Mods;
using Halfling.IO;

namespace ModDeck;

internal sealed class Mod
{
    internal const string AutoTrustKey = "autoTrustAll";
    private static readonly Dictionary<string, string> EmptyValues = new(0, StringComparer.Ordinal);

    internal bool LocalOnly(string key) => Id == Entry.Id && key == AutoTrustKey;
    public ModInfo Info { get; }
    public string Id => Info.ID;
    public LocalizedText? LocalizedName { get; }
    public LocalizedText? LocalizedDescription { get; }
    public string Name
    {
        get
        {
            if (Id == Entry.Id) return L10n.T("mod.self.name");
            if (LocalizedName?.Resolve() is { } text && !string.IsNullOrWhiteSpace(text)) return text;
            return Info.Name;
        }
    }
    public string Description => Id == Entry.Id ? L10n.T("mod.self.description")
        : LocalizedDescription?.Resolve() ?? Info.Description ?? "";
    public string Alias { get; internal set; } = "";
    public string DisplayName => Alias.Length == 0 ? Name : Alias;
    internal string AliasKey { get; }
    public bool IsYamlMod => Libraries.Length > 0;
    public string Kind => Id == Entry.Yaml ? L10n.T("mod.kind.loader") : IsYamlMod ? "YAML" :
        L10n.T(ScanError != null ? "mod.kind.check" : "mod.kind.regular");
    public AbsolutePath Folder => Info.Folder;
    public bool Compatible { get; }
    public bool Pinned => WasOn && Id is Entry.Id or Entry.Yaml;
    public bool WasOn { get; private set; }
    public bool On { get; private set; }
    public bool IntroExpanded { get; set; }
    public bool ConfigExpanded { get; set; } = true;
    private HashSet<string>? collapsedGroups;
    internal HashSet<string> CollapsedGroups => collapsedGroups ??= new(StringComparer.Ordinal);
    internal bool HasCollapsedGroups => collapsedGroups is { Count: > 0 };
    public string SourceLabel => Info.InstallSource == ModInstallSource.Workshop ? L10n.T("mod.source.workshopLabel") : Source;
    public string Source => L10n.T(Info.InstallSource switch
    {
        ModInstallSource.Workshop => "mod.source.workshop",
        ModInstallSource.BuiltIn => "mod.source.builtin",
        _ => "mod.source.local"
    });
    public string SourceKey { get; }
    public string? Problem { get; }
    internal IReadOnlyList<string> OptionWarnings { get; private set; } = [];
    public string? IconPath { get; }
    public string? MinModDeckVersion { get; }
    public bool RequiresNewerModDeck { get; }
    public bool HasDeclarativeRules { get; }
    public bool HasSyncableOptions { get; }
    internal bool RequiresRestart(OptionSpec spec) => Id != Entry.Id && spec.EffectiveRestartRequired;
    internal bool EffectiveSync(OptionSpec spec) => Id != Entry.Id && !LocalOnly(spec.Key) && spec.EffectiveSync(Info.ModifiesGameplay);
    public OptionSpec[] Specs { get; } = [];
    public Dictionary<string, string> Original { get; private set; } = EmptyValues;
    public Dictionary<string, string> Values { get; private set; } = EmptyValues;
    public bool Edited
    {
        get
        {
            for (int i = 0; i < Specs.Length; i++)
            {
                string key = Specs[i].Key;
                if (Original[key] != Values[key]) return true;
            }
            return false;
        }
    }
    internal int ChangedOptions
    {
        get
        {
            int count = 0;
            for (int i = 0; i < Specs.Length; i++)
            {
                string key = Specs[i].Key;
                if (Original[key] != Values[key]) count++;
            }
            return count;
        }
    }
    public Library[] Libraries { get; }
    public string? ScanError { get; }
    public string SearchText { get; }

    private string? cachedSearchLang, cachedSearchRawLang, cachedSearchAlias, cachedDynamicSearch;

    public Mod(ModInfo info, string root, bool enabled, bool compatible)
    {
        Info = info;
        WasOn = On = enabled;
        Compatible = compatible;
        SourceKey = info.InstallSource switch
        {
            ModInstallSource.Workshop => "workshop/" + (!string.IsNullOrWhiteSpace(info.SteamID) ? info.SteamID : info.Folder.Filename),
            ModInstallSource.BuiltIn => "builtin/" + info.Folder.Filename,
            _ => "local/" + info.Folder.Filename
        };
        AliasKey = $"{info.ID.Length}:{info.ID}/{SourceKey.ToUpperInvariant()}";
        string folderStr = Folder.ToString();
        try
        {
            var manifest = Options.ReadManifest(folderStr);
            var specs = manifest.Options;
            IconPath = manifest.Icon;
            LocalizedName = manifest.Name;
            LocalizedDescription = manifest.Description;
            MinModDeckVersion = manifest.MinModDeckVersion;
            RequiresNewerModDeck = Options.RequiresNewerModDeck(MinModDeckVersion);
            if (Id == Entry.Id) specs = specs.Where(s => s.Key != "showIds").ToArray();
            if (specs.Length > 0)
            {
                List<string>? warnings = null;
                Dictionary<string, string> saved;
                try { saved = Options.Read(root, Id); }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    saved = new Dictionary<string, string>(StringComparer.Ordinal);
                    warnings ??= [];
                    warnings.Add(L10n.T("log.rules.invalidSavedOptions", Id, e.Message));
                }
                if (Id == Entry.Id) saved.Remove("showIds");
                foreach (var spec in specs)
                {
                    if (LocalOnly(spec.Key) && (spec.Kind != "bool" || spec.Default != "false"))
                        throw new InvalidDataException(L10n.T("error.deck.invalid-auto-trust-option"));
                    if (saved.TryGetValue(spec.Key, out var raw))
                    {
                        try { saved[spec.Key] = Options.Validate(spec, raw); }
                        catch (InvalidDataException e)
                        {
                            saved[spec.Key] = spec.Default;
                            warnings ??= [];
                            warnings.Add(e.Message);
                        }
                    }
                    else
                    {
                        saved[spec.Key] = spec.Default;
                    }
                }
                Original = saved;
                Values = new(saved, StringComparer.Ordinal);
                Specs = specs;
                if (warnings != null) OptionWarnings = warnings;
                for (int i = 0; i < specs.Length; i++)
                {
                    if (specs[i].HasRuleActions) HasDeclarativeRules = true;
                    if (EffectiveSync(specs[i])) HasSyncableOptions = true;
                }
            }
        }
        catch (Exception e) { Problem = e.Message; }

        try { Libraries = Id == Entry.Yaml ? [] : Library.Scan(folderStr); }
        catch (Exception e) { Libraries = []; ScanError = e.Message; }
        IntroExpanded = Specs.Length == 0;
        string localizedNames = LocalizedName == null ? "" : "\n" + string.Join('\n', LocalizedName.AllValues());
        SearchText = $"{Info.Name}{localizedNames}\n{Id}\n{info.Author}\n{info.SteamID}\n{Folder.Filename}\n{string.Join('\n', Libraries.Select(lib => lib.Name))}";
    }

    internal Mod(Mod scanned, bool enabled)
    {
        Info = scanned.Info;
        WasOn = On = enabled;
        Compatible = scanned.Compatible;
        Alias = scanned.Alias;
        SourceKey = scanned.SourceKey;
        AliasKey = scanned.AliasKey;
        Problem = scanned.Problem;
        OptionWarnings = scanned.OptionWarnings;
        IconPath = scanned.IconPath;
        MinModDeckVersion = scanned.MinModDeckVersion;
        RequiresNewerModDeck = scanned.RequiresNewerModDeck;
        HasDeclarativeRules = scanned.HasDeclarativeRules;
        HasSyncableOptions = scanned.HasSyncableOptions;
        LocalizedName = scanned.LocalizedName;
        LocalizedDescription = scanned.LocalizedDescription;
        Specs = scanned.Specs;
        if (Specs.Length > 0)
        {
            Original = new(scanned.Original, StringComparer.Ordinal);
            Values = new(Original, StringComparer.Ordinal);
        }
        Libraries = scanned.Libraries;
        ScanError = scanned.ScanError;
        SearchText = scanned.SearchText;
        IntroExpanded = Specs.Length == 0;
    }

    internal void ReloadSavedOptions(string root)
    {
        if (Specs.Length == 0) return;
        try
        {
            List<string>? warnings = null;
            Dictionary<string, string> saved;
            try { saved = Options.Read(root, Id); }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                saved = new Dictionary<string, string>(StringComparer.Ordinal);
                warnings ??= [];
                warnings.Add(L10n.T("log.rules.invalidSavedOptions", Id, e.Message));
            }
            if (Id == Entry.Id) saved.Remove("showIds");
            foreach (var spec in Specs)
            {
                if (saved.TryGetValue(spec.Key, out var raw))
                {
                    try { saved[spec.Key] = Options.Validate(spec, raw); }
                    catch (InvalidDataException e)
                    {
                        saved[spec.Key] = spec.Default;
                        warnings ??= [];
                        warnings.Add(e.Message);
                    }
                }
                else
                {
                    saved[spec.Key] = spec.Default;
                }
            }
            Original = saved;
            Values = new(saved, StringComparer.Ordinal);
            OptionWarnings = warnings ?? (IReadOnlyList<string>)[];
        }
        catch { /* Keep existing baseline if saved file is inaccessible mid-write. */ }
    }

    internal void CommitApplied(bool enabled)
    {
        WasOn = On = enabled;
        if (enabled && Specs.Length > 0)
        {
            Original = new(Values, StringComparer.Ordinal);
            OptionWarnings = [];
        }
    }

    public void Enable(bool value) => On = Pinned || value;
    public void Reset()
    {
        On = WasOn;
        if (Specs.Length > 0 && Edited) Values = new(Original, StringComparer.Ordinal);
    }
    public void Set(OptionSpec spec, string value)
    {
        string next = Options.Validate(spec, value);
        if (LocalOnly(spec.Key) && next != "false") throw new InvalidOperationException(L10n.T("error.deck.auto-trust-consent-required"));
        Values[spec.Key] = next;
    }

    internal async Task ToggleAutoTrust(Func<Task<bool>> confirm)
    {
        if (Id != Entry.Id || !Pinned || !Specs.Any(s => s.Key == AutoTrustKey))
            throw new InvalidOperationException(L10n.T("error.deck.auto-trust-requires-enabled-manager"));
        if (Values[AutoTrustKey] == "true") Values[AutoTrustKey] = "false";
        else if (await confirm()) Values[AutoTrustKey] = "true";
    }
    public bool Matches(string query) => Matches(L10n.SplitSearchWords(query));

    private string GetDynamicSearchText()
    {
        string lang = L10n.Language, raw = L10n.RawLanguage;
        if (cachedDynamicSearch != null &&
            ReferenceEquals(cachedSearchLang, lang) &&
            ReferenceEquals(cachedSearchRawLang, raw) &&
            ReferenceEquals(cachedSearchAlias, Alias))
            return cachedDynamicSearch;
        cachedSearchLang = lang;
        cachedSearchRawLang = raw;
        cachedSearchAlias = Alias;
        return cachedDynamicSearch = $"{Name}\n{Alias}\n{SourceLabel}\n{Source}\n{Kind}";
    }

    internal bool Matches(string[] words)
    {
        if (words.Length == 0) return true;
        string dynamic = GetDynamicSearchText();
        for (int i = 0; i < words.Length; i++)
        {
            string word = words[i];
            if (!L10n.Contains(SearchText, word) && !L10n.Contains(dynamic, word)) return false;
        }
        return true;
    }
}

internal readonly record struct ClosePlan(bool Save, bool NeedsRestart, int Automatic, int Skipped);
internal readonly record struct DeckSummary(
    int SelectedCount, int Added, int Removed, int Edited, bool AutoTrust, bool Dirty,
    bool Save, bool NeedsRestart, int Automatic, int Skipped);

internal sealed class Deck
{
    internal const string HistoryName = "previous";
    internal const string LegacyHistoryName = "上次应用前";
    internal readonly List<Mod> All;
    internal readonly List<string> Issues = [];
    private readonly List<string> catalogIssues = [];
    private string? aliasReadError;
    private Mod? managerMod;
    private bool managerHasAutoTrust;
    private string[] pinnedIds;
    private string sortedLanguage;
    internal readonly ProfileStore Store;
    internal readonly ProfileStore History;
    internal readonly string Root;
    private string AliasFile => Path.Combine(Root, "aliases.json");
    internal readonly HashSet<AbsolutePath> Initial;
    internal readonly HashSet<string> MultipleSources;
    internal readonly HashSet<Library> Approved = [];
    internal List<Profile> Profiles = [];
    internal List<string> Invalid = [];
    internal Profile? Previous;
    internal string? Active;

    internal int SelectedCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < All.Count; i++) if (All[i].On) count++;
            return count;
        }
    }

    internal int ProfileCount(Profile p)
    {
        int count = p.Mods.Length;
        for (int i = 0; i < pinnedIds.Length; i++)
        {
            if (Array.IndexOf(p.Mods, pinnedIds[i]) < 0) count++;
        }
        return count;
    }

    internal int Added
    {
        get
        {
            int count = 0;
            for (int i = 0; i < All.Count; i++) if (All[i].On && !All[i].WasOn) count++;
            return count;
        }
    }

    internal int Removed
    {
        get
        {
            int count = 0;
            for (int i = 0; i < All.Count; i++) if (!All[i].On && All[i].WasOn) count++;
            return count;
        }
    }

    internal int Edited
    {
        get
        {
            int count = 0;
            for (int i = 0; i < All.Count; i++) if (All[i].On) count += All[i].ChangedOptions;
            return count;
        }
    }

    internal const string BarStyleKey = "barStyle";
    internal const string CloudPresetsKey = "cloudPresets";
    internal bool Dirty
    {
        get
        {
            if (Approved.Count != 0) return true;
            for (int i = 0; i < All.Count; i++)
            {
                var m = All[i];
                if (m.On != m.WasOn || (m.On && m.Edited)) return true;
            }
            return false;
        }
    }
    internal bool Compact => managerMod != null &&
        bool.TryParse(managerMod.Values.GetValueOrDefault("compact"), out bool v) && v;
    internal string BarStyle => managerMod?.Values.GetValueOrDefault(BarStyleKey) is { } s &&
        s is "docked" or "detailsFloating" or "floating" ? s : "docked";
    internal bool ListBarFloating => BarStyle == "floating";
    internal bool DetailsBarFloating => BarStyle is "detailsFloating" or "floating";
    internal bool AutoTrust => managerHasAutoTrust && managerMod!.Values[Mod.AutoTrustKey] == "true";
    internal bool CloudPresets => managerMod == null ||
        !managerMod.Values.TryGetValue(CloudPresetsKey, out string? v) ||
        !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
    internal bool CanApply(Trust? trust) => Dirty || (AutoTrust && trust?.HasPending(this) == true);

    internal DeckSummary Summarize(Trust? trust, bool includeSkipped = true)
    {
        int selected = 0, added = 0, removed = 0, edited = 0;
        bool editedRestart = false;
        for (int i = 0; i < All.Count; i++)
        {
            var m = All[i];
            if (m.On)
            {
                selected++;
                if (!m.WasOn) added++;
                var specs = m.Specs;
                for (int j = 0; j < specs.Length; j++)
                {
                    var spec = specs[j];
                    if (m.Original[spec.Key] != m.Values[spec.Key])
                    {
                        edited++;
                        if (!editedRestart && m.RequiresRestart(spec)) editedRestart = true;
                    }
                }
            }
            else if (m.WasOn)
            {
                removed++;
            }
        }
        bool autoTrust = AutoTrust;
        int pending = trust != null && (autoTrust || includeSkipped) ? trust.CountPending(this) : 0;
        int automatic = autoTrust ? pending : 0;
        bool dirty = added + removed + edited + Approved.Count != 0;
        bool restart = added + removed + Approved.Count + automatic > 0 || editedRestart;
        return new(selected, added, removed, edited, autoTrust, dirty, dirty || automatic > 0, restart, automatic, pending - automatic);
    }

    internal ClosePlan PlanClose(Trust? trust, bool includeSkipped = true)
    {
        var s = Summarize(trust, includeSkipped);
        return new(s.Save, s.NeedsRestart, s.Automatic, s.Skipped);
    }

    // Steam and the game's serializer belong to the game thread. The worker owns
    // its new model until all configuration, library and preset reads have finished.
    internal static Task<Deck> ScanAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var errors = new List<(string ModID, string Error)>();
        var mods = ModInfo.LoadMods(false, false, false, out _, errors);
        CatalogCache.Game.WatchWorkshop(mods);
        var initial = new HashSet<AbsolutePath>(Settings.EnabledMods);
        var catalog = new (ModInfo Info, bool Enabled, bool Compatible)[mods.Count];
        for (int i = 0; i < mods.Count; i++)
        {
            var m = mods[i];
            catalog[i] = (m, initial.Contains(m.Folder), m.IsCompatibleWithGameVersion());
        }
        return ReadAsync(Entry.Root, catalog, initial, errors, token);
    }

    internal static Task<Deck> ReadAsync(string root, (ModInfo Info, bool Enabled, bool Compatible)[] catalog,
        HashSet<AbsolutePath> initial, List<(string ModID, string Error)> errors, CancellationToken token) => Task.Run(() =>
    {
        var mods = new Mod[catalog.Length];
        if (catalog.Length <= 4)
        {
            for (int i = 0; i < catalog.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = catalog[i];
                mods[i] = new Mod(item.Info, root, item.Enabled, item.Compatible);
            }
        }
        else
        {
            var options = new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
            };
            Parallel.For(0, catalog.Length, options, i =>
            {
                var item = catalog[i];
                mods[i] = new Mod(item.Info, root, item.Enabled, item.Compatible);
            });
        }
        token.ThrowIfCancellationRequested();
        var deck = new Deck(root, mods, initial);
        var issues = errors.Select(e => $"{e.ModID}  {e.Error.Split('\n')[0]}").ToArray();
        deck.catalogIssues.AddRange(issues);
        deck.Issues.AddRange(issues);
        token.ThrowIfCancellationRequested();
        return deck;
    }, token);

    internal Deck(string root)
    {
        Root = root;
        Store = new(root);
        History = new(Path.Combine(root, "History"));
        Initial = [];
        All = [];
        MultipleSources = [];
        pinnedIds = [];
        sortedLanguage = L10n.Language;
    }

    private static (Mod? Manager, bool HasAutoTrust, string[] Pinned) IndexSpecialMods(List<Mod> all)
    {
        Mod? mgr = null;
        bool auto = false;
        List<string>? pinned = null;
        for (int i = 0; i < all.Count; i++)
        {
            var m = all[i];
            if (!m.Pinned) continue;
            pinned ??= new(2);
            if (!pinned.Contains(m.Id)) pinned.Add(m.Id);
            if (m.Id == Entry.Id)
            {
                mgr = m;
                for (int j = 0; j < m.Specs.Length; j++)
                    if (m.LocalOnly(m.Specs[j].Key)) { auto = true; break; }
            }
        }
        return (mgr, auto, pinned == null ? [] : pinned.ToArray());
    }

    internal Deck(string root, IEnumerable<Mod> mods, HashSet<AbsolutePath> initial) : this(root)
    {
        Initial = initial;
        sortedLanguage = L10n.Language;
        All = mods.OrderByDescending(m => m.WasOn).ThenBy(m => m.Name, L10n.StringComparer).ToList();
        (managerMod, managerHasAutoTrust, pinnedIds) = IndexSpecialMods(All);
        MultipleSources = All.GroupBy(m => m.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        LoadAliases(recordError: true);
        AddCatalogIssues();
        ReloadProfiles();
    }

    internal void ResortForLanguage()
    {
        if (ReferenceEquals(sortedLanguage, L10n.Language)) return;
        sortedLanguage = L10n.Language;
        All.Sort((a, b) =>
        {
            int byEnabled = b.WasOn.CompareTo(a.WasOn);
            return byEnabled != 0 ? byEnabled : L10n.StringComparer.Compare(a.Name, b.Name);
        });
    }

    private void LoadAliases(bool recordError)
    {
        try
        {
            var aliases = Options.ReadMap(AliasFile, L10n.T("error.deck.aliases-label"));
            if (recordError) aliasReadError = null;
            for (int i = 0; i < All.Count; i++)
            {
                var mod = All[i];
                mod.Alias = aliases.TryGetValue(mod.AliasKey, out var name) && ValidAlias(name) ? name.Trim() : "";
            }
        }
        catch (Exception e)
        {
            if (recordError) aliasReadError = e.Message;
        }
    }

    // Fast refresh of ModDeck user data (aliases, presets, history, saved options) on a warm cached catalog.
    internal void RefreshUserData(UserDataDirtyFlags flags = UserDataDirtyFlags.All)
    {
        if (flags == UserDataDirtyFlags.None) return;
        if ((flags & UserDataDirtyFlags.Aliases) != 0) LoadAliases(recordError: true);
        if ((flags & UserDataDirtyFlags.Options) != 0)
        {
            for (int i = 0; i < All.Count; i++)
                if (All[i].Specs.Length > 0) All[i].ReloadSavedOptions(Root);
        }
        if ((flags & UserDataDirtyFlags.Profiles) != 0) ReloadProfiles();
        if ((flags & UserDataDirtyFlags.Language) != 0) ResortForLanguage();
        RefreshIssues();
    }

    internal void CommitApplied(HashSet<AbsolutePath> appliedEnabled)
    {
        Initial.Clear();
        Initial.UnionWith(appliedEnabled);
        for (int i = 0; i < All.Count; i++)
            All[i].CommitApplied(appliedEnabled.Contains(All[i].Folder));
        Approved.Clear();
        (managerMod, managerHasAutoTrust, pinnedIds) = IndexSpecialMods(All);
    }

    // A cached catalog owns only committed data; every window gets fresh draft state.
    internal Deck Copy(HashSet<AbsolutePath> initial) => new(this, initial);

    private Deck(Deck scanned, HashSet<AbsolutePath> initial) : this(scanned.Root)
    {
        Initial = new(initial);
        sortedLanguage = L10n.Language;
        bool sameOrder = string.Equals(scanned.sortedLanguage, sortedLanguage, StringComparison.Ordinal) && scanned.Initial.SetEquals(Initial);
        var list = new List<Mod>(scanned.All.Count);
        for (int i = 0; i < scanned.All.Count; i++)
        {
            var m = scanned.All[i];
            list.Add(new Mod(m, Initial.Contains(m.Folder)));
        }
        All = sameOrder ? list : list.OrderByDescending(m => m.WasOn).ThenBy(m => m.Name, L10n.StringComparer).ToList();
        (managerMod, managerHasAutoTrust, pinnedIds) = IndexSpecialMods(All);
        MultipleSources = scanned.MultipleSources;
        catalogIssues.AddRange(scanned.catalogIssues);
        aliasReadError = scanned.aliasReadError;
        AddCatalogIssues();
        Profiles = scanned.Profiles.Select(CopyProfile).ToList();
        Invalid = new(scanned.Invalid);
        Previous = scanned.Previous is { } previous ? CopyProfile(previous) : null;
    }

    // Import refreshes file snapshots while this window keeps its uncommitted edits.
    internal void PreserveDraft(Deck previous)
    {
        var bySource = All.ToDictionary(m => (m.Id, m.Folder));
        foreach (var old in previous.All)
        {
            if (!bySource.TryGetValue((old.Id, old.Folder), out var current))
            {
                if (old.On != old.WasOn || old.Edited || old.Libraries.Any(previous.Approved.Contains))
                    throw new InvalidDataException(L10n.T("error.deck.draft-installation-changed", old.DisplayName));
                continue;
            }
            if (old.Specs.Length > 0)
            {
                Dictionary<string, OptionSpec>? currentSpecs = current.Specs.Length > 6
                    ? current.Specs.ToDictionary(s => s.Key, StringComparer.Ordinal) : null;
                foreach (var spec in old.Specs)
                {
                    if (!old.LocalOnly(spec.Key) && old.Values[spec.Key] == old.Original[spec.Key]) continue;
                    OptionSpec? next = currentSpecs != null
                        ? currentSpecs.GetValueOrDefault(spec.Key)
                        : current.Specs.FirstOrDefault(s => s.Key == spec.Key);
                    if (next == null || next.Kind != spec.Kind)
                        throw new InvalidDataException(L10n.T("error.deck.draft-option-changed", old.DisplayName, spec.Key));
                    // This carries an already confirmed local preference, without a second consent or preset import.
                    current.Values[spec.Key] = Options.Validate(next, old.Values[spec.Key]);
                }
            }
            current.Enable(old.On);
            current.IntroExpanded = old.IntroExpanded;
            current.ConfigExpanded = old.ConfigExpanded;
            if (current.HasCollapsedGroups) current.CollapsedGroups.Clear();
            if (old.HasCollapsedGroups) current.CollapsedGroups.UnionWith(old.CollapsedGroups);
            if (current.On && previous.Approved.Count > 0)
                Approved.UnionWith(current.Libraries.Where(lib => old.Libraries.Contains(lib) && previous.Approved.Contains(lib)));
        }
        Dictionary<string, HashSet<AbsolutePath>>? prevEnabledById = null;
        foreach (var group in All.Where(m => m.On).GroupBy(m => m.Id).Where(g => g.Count() > 1))
        {
            if (prevEnabledById == null)
            {
                prevEnabledById = new Dictionary<string, HashSet<AbsolutePath>>(StringComparer.Ordinal);
                for (int i = 0; i < previous.All.Count; i++)
                {
                    var pm = previous.All[i];
                    if (!pm.On) continue;
                    if (!prevEnabledById.TryGetValue(pm.Id, out var set))
                        prevEnabledById[pm.Id] = set = [];
                    set.Add(pm.Folder);
                }
            }
            if (!prevEnabledById.TryGetValue(group.Key, out var prevFolders) ||
                !prevFolders.SetEquals(group.Select(m => m.Folder)))
                throw new InvalidDataException(L10n.T("error.deck.draft-source-changed", group.Key));
        }
        Active = Profiles.FirstOrDefault(p => string.Equals(p.Name, previous.Active, StringComparison.OrdinalIgnoreCase))?.Name;
    }

    private static Profile CopyProfile(Profile profile) => profile with
    {
        Mods = profile.Mods.ToArray(),
        Options = profile.Options.ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value)),
        Sources = profile.Sources == null ? null : new(profile.Sources),
        Workshop = profile.Workshop == null ? null : new(profile.Workshop)
    };

    internal void RefreshIssues()
    {
        Issues.Clear();
        AddCatalogIssues();
    }

    private void AddCatalogIssues()
    {
        Issues.AddRange(catalogIssues);
        if (aliasReadError != null) Issues.Add(L10n.T("error.deck.read-aliases", aliasReadError));
        for (int i = 0; i < All.Count; i++)
        {
            var m = All[i];
            if (m.Problem != null || m.ScanError != null) Issues.Add($"{m.Name}  {m.Problem ?? m.ScanError}");
            for (int j = 0; j < m.OptionWarnings.Count; j++)
                Issues.Add($"{m.Name}  {m.OptionWarnings[j]}");
            if (m.RequiresNewerModDeck)
                Issues.Add(L10n.T("ui.action.issues.newerModDeckRequired", m.Name, m.MinModDeckVersion!, ModDeckApi.Version));
        }
        if (Initial.Count == 0) return;
        var known = new HashSet<AbsolutePath>(All.Count);
        for (int i = 0; i < All.Count; i++) known.Add(All[i].Folder);
        foreach (var path in Initial)
            if (!known.Contains(path)) Issues.Add(L10n.T("error.deck.unrecognized-enabled-mod", path.Filename));
    }

    internal static bool ValidAlias(string name)
    {
        if (name.Trim().Length > 64) return false;
        for (int i = 0; i < name.Length; i++) if (char.IsControl(name[i])) return false;
        return true;
    }

    internal void Rename(Mod mod, string text)
    {
        if (!ValidAlias(text)) throw new InvalidDataException(L10n.T("error.deck.invalid-alias"));
        string name = text.Trim();
        var aliases = Options.ReadMap(AliasFile, L10n.T("error.deck.aliases-label"));
        if (name.Length == 0) aliases.Remove(mod.AliasKey);
        else aliases[mod.AliasKey] = name;
        Options.WriteMap(AliasFile, aliases);
        CatalogCache.Game.MarkUserDataDirty(UserDataDirtyFlags.Aliases);
        mod.Alias = name;
    }

    internal void ReloadProfiles()
    {
        Profiles = Store.List(out Invalid);
        var history = History.List(out var errors);
        Previous = history.Find(p => p.Name == HistoryName) ?? history.Find(p => p.Name == LegacyHistoryName);
        Invalid.AddRange(errors);
    }

    internal void Toggle(Mod mod, bool active)
    {
        if (active && MultipleSources.Contains(mod.Id))
        {
            List<Mod>? others = null;
            for (int i = 0; i < All.Count; i++)
            {
                var other = All[i];
                if (other == mod || !other.On || other.Id != mod.Id) continue;
                if (other.Pinned) throw new InvalidOperationException(L10n.T("error.deck.pinned-copy-enabled"));
                others ??= [];
                others.Add(other);
            }
            if (others != null)
                for (int i = 0; i < others.Count; i++) Toggle(others[i], false);
        }
        mod.Enable(active);
        if (!mod.On && Approved.Count != 0 && mod.Libraries.Length > 0) Approved.ExceptWith(mod.Libraries);
    }

    internal int Mark(IEnumerable<Mod> visible, bool on)
    {
        int skipped = 0;
        if (!on)
        {
            foreach (var m in visible.ToArray()) Toggle(m, false);
            return 0;
        }
        var enabledIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < All.Count; i++)
            if (All[i].On) enabledIds.Add(All[i].Id);
        foreach (var group in visible.ToArray().GroupBy(m => m.Id))
        {
            if (enabledIds.Contains(group.Key)) continue;
            Mod? single = null;
            int count = 0;
            foreach (var m in group) { single = m; count++; }
            if (count > 1) { skipped++; continue; }
            Toggle(single!, true);
            enabledIds.Add(group.Key);
        }
        return skipped;
    }

    internal void Reset()
    {
        for (int i = 0; i < All.Count; i++) All[i].Reset();
        Active = null;
        Approved.Clear();
    }

    internal HashSet<AbsolutePath> Enabled()
    {
        var result = new HashSet<AbsolutePath>(Initial);
        for (int i = 0; i < All.Count; i++)
        {
            var mod = All[i];
            if (mod.On) result.Add(mod.Folder); else result.Remove(mod.Folder);
        }
        return result;
    }

    internal bool HasDuplicateIds(bool before = false)
    {
        if (MultipleSources.Count == 0) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < All.Count; i++)
        {
            var m = All[i];
            if (!(before ? m.WasOn : m.On)) continue;
            if (!seen.Add(m.Id)) return true;
        }
        return false;
    }

    internal void EnsureUniqueSelectedIds(bool before = false)
    {
        if (MultipleSources.Count == 0) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < All.Count; i++)
        {
            var m = All[i];
            if (!(before ? m.WasOn : m.On)) continue;
            if (!seen.Add(m.Id))
                throw new InvalidDataException(L10n.T("error.deck.duplicate-selected-id", m.Id));
        }
    }

    internal Profile Snapshot(string name, bool before = false)
    {
        EnsureUniqueSelectedIds(before);
        var selected = new List<Mod>();
        for (int i = 0; i < All.Count; i++)
            if (before ? All[i].WasOn : All[i].On) selected.Add(All[i]);
        var options = new Dictionary<string, Dictionary<string, string>>();
        foreach (var mod in selected)
        {
            if (mod.Specs.Length == 0) continue;
            var shared = new Dictionary<string, string>(mod.Specs.Length, StringComparer.Ordinal);
            var map = before ? mod.Original : mod.Values;
            for (int i = 0; i < mod.Specs.Length; i++)
            {
                var spec = mod.Specs[i];
                if (!mod.LocalOnly(spec.Key) && !(mod.Id == Entry.Id && spec.Key == CloudPresetsKey))
                    shared[spec.Key] = map[spec.Key];
            }
            if (shared.Count != 0) options[mod.Id] = shared;
        }
        Dictionary<string, string>? sources = null;
        Dictionary<string, string>? workshop = null;
        foreach (var mod in selected)
        {
            if (MultipleSources.Contains(mod.Id))
            {
                sources ??= new(StringComparer.Ordinal);
                sources[mod.Id] = mod.SourceKey;
            }
            if (mod.Info.InstallSource == ModInstallSource.Workshop)
            {
                string rawWorkshopId = !string.IsNullOrWhiteSpace(mod.Info.SteamID) ? mod.Info.SteamID : mod.Folder.Filename;
                if (ulong.TryParse(rawWorkshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong wid) && wid != 0)
                {
                    workshop ??= new(StringComparer.Ordinal);
                    workshop[mod.Id] = wid.ToString(CultureInfo.InvariantCulture);
                }
            }
        }
        var modIds = new string[selected.Count];
        for (int i = 0; i < selected.Count; i++) modIds[i] = selected[i].Id;
        return new(name, modIds, options, sources, workshop);
    }

    // Pre-flight check for installed mods in a preset before triggering Steam Workshop downloads,
    // so ambiguous copies, pinned conflicts, or invalid option keys/values fail fast before downloading.
    internal void ValidateInstalledPresetEntries(Profile profile)
    {
        var byId = All.ToLookup(m => m.Id, StringComparer.Ordinal);
        foreach (var id in profile.Mods)
        {
            if (!byId.Contains(id)) continue;
            var matches = byId[id];
            if (profile.Sources?.TryGetValue(id, out string? source) == true)
            {
                matches = matches.Where(m => string.Equals(m.SourceKey, source, StringComparison.OrdinalIgnoreCase));
                if (!matches.Any()) continue; // Missing exact source copy may still be synced from Workshop.
            }
            var choices = matches.ToArray();
            if (choices.Length > 1) throw new InvalidDataException(L10n.T("error.deck.ambiguous-preset-copy", id));
            var mod = choices[0];
            if (byId[id].Any(m => m != mod && m.Pinned)) throw new InvalidDataException(L10n.T("error.deck.pinned-preset-copy", id));
            if (!profile.Options.TryGetValue(id, out var values)) continue;
            Dictionary<string, OptionSpec>? specMap = mod.Specs.Length > 6
                ? mod.Specs.ToDictionary(s => s.Key, StringComparer.Ordinal) : null;
            foreach (var (key, value) in values)
            {
                if (mod.Id == Entry.Id && key is "showIds" or CloudPresetsKey) continue;
                if (mod.LocalOnly(key)) throw new InvalidDataException(L10n.T("error.deck.preset-auto-trust-forbidden"));
                var spec = (specMap != null ? specMap.GetValueOrDefault(key) : mod.Specs.FirstOrDefault(s => s.Key == key))
                    ?? throw new InvalidDataException(L10n.T("error.deck.missing-preset-option", mod.Name, key));
                _ = Options.Validate(spec, value);
            }
        }
    }

    // Resolve every ID and validate every value before touching the current draft.
    internal void Select(Profile profile)
    {
        var byId = All.ToLookup(m => m.Id, StringComparer.Ordinal);
        var missing = profile.Mods.Where(id => !byId.Contains(id)).ToList();
        if (missing.Count > 0) throw new InvalidDataException(L10n.T("error.deck.missing-mods", string.Join(L10n.T("ui.action.compatibility.separator"), missing)));
        var entries = new HashSet<Mod>();
        var edits = new List<(Mod Mod, OptionSpec Spec, string Value)>();
        foreach (var id in profile.Mods)
        {
            var matches = byId[id];
            if (profile.Sources?.TryGetValue(id, out string? source) == true)
                matches = matches.Where(m => string.Equals(m.SourceKey, source, StringComparison.OrdinalIgnoreCase));
            var choices = matches.ToArray();
            if (choices.Length == 0) throw new InvalidDataException(L10n.T("error.deck.missing-preset-copy", id));
            if (choices.Length > 1) throw new InvalidDataException(L10n.T("error.deck.ambiguous-preset-copy", id));
            var mod = choices[0];
            if (byId[id].Any(m => m != mod && m.Pinned)) throw new InvalidDataException(L10n.T("error.deck.pinned-preset-copy", id));
            entries.Add(mod);
            if (!profile.Options.TryGetValue(id, out var values)) continue;
            Dictionary<string, OptionSpec>? specMap = mod.Specs.Length > 6
                ? mod.Specs.ToDictionary(s => s.Key, StringComparer.Ordinal) : null;
            foreach (var (key, value) in values)
            {
                // Old ModDeck presets stored the list's ID display preference, and cloudPresets is per-machine.
                if (mod.Id == Entry.Id && key is "showIds" or CloudPresetsKey) continue;
                if (mod.LocalOnly(key)) throw new InvalidDataException(L10n.T("error.deck.preset-auto-trust-forbidden"));
                var spec = (specMap != null ? specMap.GetValueOrDefault(key) : mod.Specs.FirstOrDefault(s => s.Key == key))
                    ?? throw new InvalidDataException(L10n.T("error.deck.missing-preset-option", mod.Name, key));
                edits.Add((mod, spec, Options.Validate(spec, value)));
            }
        }
        // Local consent and cloud sync toggle are not preset options. Keep pending edits across previews as well.
        string? consent = managerHasAutoTrust ? managerMod!.Values[Mod.AutoTrustKey] : null;
        string? cloudDraft = managerMod != null && managerMod.Values.TryGetValue(CloudPresetsKey, out string? cloudVal) ? cloudVal : null;
        Reset();
        if (managerHasAutoTrust && consent != null) managerMod!.Values[Mod.AutoTrustKey] = consent;
        if (managerMod != null && cloudDraft != null && managerMod.Values.ContainsKey(CloudPresetsKey))
            managerMod.Values[CloudPresetsKey] = cloudDraft;
        for (int i = 0; i < All.Count; i++) All[i].Enable(entries.Contains(All[i]));
        foreach (var (mod, spec, value) in edits) mod.Set(spec, value);
        Active = profile.Name;
    }
}
