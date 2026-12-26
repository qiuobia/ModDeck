using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Cosmoteer;
using Cosmoteer.Gui;
using Cosmoteer.Gui.Multiplayer;
using Cosmoteer.Multiplayer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.IO;
using Halfling.ObjectText;
using Halfling.Platforms;
using Halfling.Serialization.ObjectText;
using HarmonyLib;
using ModDeck;

internal static partial class Test
{
    private static int checks;
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception("Failed: " + name);
        Console.WriteLine($"{++checks}. {name}");
    }

    private static void Expect<T>(Action act, string name) where T : Exception
    {
        try { act(); }
        catch (T) { Check(true, name); return; }
        throw new Exception("Exception expected: " + name);
    }

    private static string ResolveGameBin(string project) =>
        Environment.GetEnvironmentVariable("COSMOTEER_BIN") is { Length: > 0 } env
            ? Path.GetFullPath(env)
            : Path.GetFullPath(Path.Combine(project, "../../Bin"));

    private static string ResolveLoaderDir(string project) =>
        Environment.GetEnvironmentVariable("COSMOTEER_LOADER_DIR") is { Length: > 0 } env
            ? Path.GetFullPath(env)
            : Path.GetFullPath(Path.Combine(project, "../../../../workshop/content/799600/3577650065"));

    public static void Main(string[] args)
    {
        string project = Path.GetFullPath(args.Length > 0 ? args[0] : "ModDeck");
        string bin = ResolveGameBin(project);
        string loader = ResolveLoaderDir(project);
        // Native Paths and language discovery resolve Data from the game's working directory.
        Directory.SetCurrentDirectory(Path.GetDirectoryName(bin)!);
        AssemblyLoadContext.Default.Resolving += (alc, name) =>
        {
            string path = Path.Combine(name.Name == "0Harmony" ? loader : bin, name.Name + ".dll");
            return File.Exists(path) ? alc.LoadFromAssemblyPath(path) : null;
        };
        var yaml = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(bin, "ModLoader.dll"));
        NativeLibrary.SetDllImportResolver(yaml, (name, _, _) => name == "winmm.dll" ? NativeLibrary.Load(Path.Combine(bin, name)) : 0);
        // Gui.DefaultResources uses the FreeImage library shipped with the game.
        NativeLibrary.Load(Path.Combine(bin, "FreeImage.dll"));
        string scratch = Path.Combine(project, "obj", "tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        Run(project, scratch, yaml.GetType("ModLoader.ModLoader", true)!);
        Console.WriteLine($"PASS: {checks} integration checks");
    }

    private static async Task CheckHint(string scratch)
    {
        string player = Path.Combine(scratch, "first-player", "ModDeck");
        string marker = Path.Combine(player, "original-ui-hint.seen");
        var hint = new FirstOpen();
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int opened = 0;
        Task Display(string message)
        {
            opened++;
            Check(message.Contains("设置齿轮") && message.Contains(FirstOpen.ReturnItem) && FirstOpen.ReturnItem == "回到原版界面", "hint matches stock menu command");
            return acknowledged.Task;
        }
        var initial = hint.ShowOnce(player, Display);
        Check(opened == 1 && !initial.IsCompleted && !File.Exists(marker), "do not dismiss the hint until acknowledged");
        await hint.ShowOnce(player, Display);
        Check(opened == 1, "no second dialog while the first is visible");
        acknowledged.SetResult();
        await initial;
        Check(File.Exists(marker) && new FileInfo(marker).Length == 0 && Directory.GetFiles(player).Length == 1, "only creates a per-player acknowledgment marker");
        await hint.ShowOnce(player, Display);
        await new FirstOpen().ShowOnce(player, Display);
        Check(opened == 1, "reopen and fresh session both skip previously acknowledged hint");
        var other = Path.Combine(scratch, "second-player", "ModDeck");
        await hint.ShowOnce(other, Display);
        Check(opened == 2, "second player has an independent hint");
        var retry = Path.Combine(scratch, "failed-display", "ModDeck");
        try { await hint.ShowOnce(retry, _ => Task.FromException(new IOException("dialog interrupted"))); }
        catch (IOException) { }
        Check(!Directory.Exists(retry), "interrupted dialog leaves no marker");
        await hint.ShowOnce(retry, Display);
        Check(opened == 3, "hint is retried after a failed display");
    }

    private static void CheckImages(string project, string scratch)
    {
        using var builtin = DeckImages.BuiltInBitmap(Path.GetFullPath(Path.Combine(project, "../../Data/icon.ico")));
        using var computer = DeckImages.ComputerBitmap();
        foreach (var image in new[] { builtin, computer })
        {
            int opaque = 0, transparent = 0;
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                var pixel = image.GetPixel(x, y);
                if (pixel.A == 0) transparent++;
                if (pixel.A >= 180 && pixel.B > pixel.G && pixel.G > pixel.R) opaque++;
            }
            Check(opaque > 50 && transparent > 0, image == builtin ? "tinted game icon with transparency" : "computer icon with transparency");
        }
        using var steam = new System.Drawing.Bitmap(Path.GetFullPath(Path.Combine(project, "../../Data/gui/icon_steam.png")));
        foreach (var image in new[] { builtin, computer, steam })
        {
            using var normalized = DeckImages.NormalizeSource(image);
            var pixels = (from x in Enumerable.Range(0, normalized.Width)
                          from y in Enumerable.Range(0, normalized.Height)
                          where normalized.GetPixel(x,y).A >= 128 select (x,y)).ToArray();
            int left = pixels.Min(p => p.x), top = pixels.Min(p => p.y);
            int right = pixels.Max(p => p.x), bottom = pixels.Max(p => p.y);
            Check(Math.Abs(left + right - 63) <= 2 && Math.Abs(top + bottom - 63) <= 2 &&
                Math.Abs(Math.Max(right - left, bottom - top) - 57) <= 2, "source artwork centered and normalized");
        }
        string dir = Directory.CreateDirectory(Path.Combine(scratch, "icon-only")).FullName;
        computer.Save(Path.Combine(dir, "icon.png"), System.Drawing.Imaging.ImageFormat.Png);
        File.WriteAllText(Path.Combine(dir, "moddeck.json"), """{"icon":"icon.png"}""");
        Check(Options.Schema(dir, out var path).Length == 0 && path == Path.Combine(dir, "icon.png"), "author icon without options is valid");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string project, string scratch, Type loader)
    {
        L10n.SetLanguage("zh-cn");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        typeof(App).GetProperty("Platform")!.SetValue(null, Platform.Create());
        App.Setters.ObjectTextSerializer = new ObjectTextSerializer();
        CheckHint(scratch).GetAwaiter().GetResult();
        CheckImages(project, scratch);
        var trust = Trust.Connect() ?? throw new Exception("YAML 1.4.4 missing");
        Check(loader.GetMethod("SettingsWritePostfix", flags) != null, "YAML 1.4.4 adapter and settings hook");
        Entry.InstallMenus();
        Entry.InstallMenus();
        foreach (var type in new[] { typeof(TitleScreen), typeof(LobbyScreen) })
        {
            var target = AccessTools.DeclaredMethod(type, "OnModsClicked", [typeof(object), typeof(EventArgs)]);
            Check(Harmony.GetPatchInfo(target).Prefixes.Count(p => p.owner == Entry.Id) == 1, type.Name + " entry installed once");
        }
        var startup = AccessTools.DeclaredMethod(typeof(TitleScreen), "Pushed");
        Check(Harmony.GetPatchInfo(startup).Postfixes.Count(p => p.owner == Entry.Id && p.PatchMethod.Name == nameof(CatalogCache.PreloadGame)) == 1,
            "startup title screen starts catalog preloading once without opening the manager");
        Check(!AccessTools.GetDeclaredConstructors(typeof(ModsDialog)).Any(ctor => Harmony.GetPatchInfo(ctor)?.Owners.Contains(Entry.Id) == true), "stock dialog construction stays unpatched");
        var hostJoin = AccessTools.DeclaredMethod(typeof(GameSetupScreen), "OnJoinRequested");
        Check(Harmony.GetPatchInfo(hostJoin).Transpilers.Count(p => p.owner == Entry.Id) == 1, "host join check has one YAML compatibility adapter");
        var loadReplay = AccessTools.AsyncMoveNext(AccessTools.DeclaredMethod(typeof(GameSetupScreen), "OnLoadReplayClicked"));
        Check(Harmony.GetPatchInfo(loadReplay).Transpilers.Count(p => p.owner == Entry.Id) == 1, "replay load check uses YAML compatibility adapter");
        var gameItem = typeof(GameListBox).GetNestedType("GameItem", BindingFlags.NonPublic)!;
        var reasonsMoveNext = AccessTools.EnumeratorMoveNext(AccessTools.Method(gameItem, "GetIncompatibleReasons", [typeof(LobbyGameInfo)]));
        Check(Harmony.GetPatchInfo(reasonsMoveNext).Transpilers.Count(p => p.owner == Entry.Id) == 1, "lobby reasons iterator MoveNext uses YAML compatibility transpiler");
        var reasonsTextMoveNext = AccessTools.EnumeratorMoveNext(AccessTools.Method(gameItem, "GetIncompatibleReasonsText", Type.EmptyTypes));
        Check(Harmony.GetPatchInfo(reasonsTextMoveNext).Transpilers.Count(p => p.owner == Entry.Id) == 1, "lobby reasons text iterator MoveNext skips loaded YAML");
        Check(Harmony.GetPatchInfo(AccessTools.PropertyGetter(gameItem, "HasIncompatibleMods"))
            .Transpilers.Count(p => p.owner == Entry.Id) == 1, "lobby mod flag uses YAML compatibility transpiler");
        var syncCtor = AccessTools.Constructor(typeof(ModsSyncDialog),
            [typeof(IReadOnlyCollection<ModData>), typeof(ModsSyncDialog.ModsSyncMode), typeof(bool)]);
        Check(Harmony.GetPatchInfo(syncCtor).Prefixes.Count(p => p.owner == Entry.Id) == 1, "mods sync dialog filters loaded YAML");
        var joinGame = AccessTools.Method(typeof(LobbyScreen), "JoinGame", [typeof(System.Net.EndPoint), typeof(bool), typeof(bool)]);
        Check(Harmony.GetPatchInfo(joinGame).Prefixes.Count(p => p.owner == Entry.Id) == 1 &&
            Harmony.GetPatchInfo(joinGame).Finalizers.Count(p => p.owner == Entry.Id) == 1, "JoinGame installs prefix and finalizer to prevent AsyncLocal leaks");
        string root = Path.Combine(scratch, "ModDeck");
        ModDeckApi.Configure(root);
        Mod Fixture(string id, bool on, bool library = false, string? workshop = null)
        {
            string dir = Path.Combine(scratch, "Mods", workshop ?? id);
            Directory.CreateDirectory(dir);
            string manifest = Path.Combine(dir, "mod.rules");
            if (id == Entry.Id)
            {
                File.Copy(Path.Combine(project, "mod.rules"), manifest);
                File.Copy(Path.Combine(project, "examples/moddeck.json"), Path.Combine(dir, "moddeck.json"));
            }
            else File.WriteAllText(manifest, $"ID = {id}\nName = \"测试 {id}\"\nVersion = \"1.0\"\n");
            if (library) File.Copy(typeof(Test).Assembly.Location, Path.Combine(dir, "fixture.dll"));
            var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(manifest));
            var info = new ModInfo(new AbsolutePath(dir), workshop == null ? ModInstallSource.User : ModInstallSource.Workshop, workshop, reader, false);
            return new Mod(info, root, on, true);
        }
        Mod manager = Fixture(Entry.Id, true), yaml = Fixture(Entry.Yaml, true), extra = Fixture("test.extra", false, true), original = Fixture("test.prev", true);
        var official = Fixture(Entry.Yaml, true, workshop: Entry.YamlWorkshopId);
        var different = Fixture(Entry.Yaml, true, workshop: "99999999");
        var rulesFile = new OTFile();
        foreach (var item in new[] { extra, yaml, different, official }) item.Info.ApplyPreLoadMods(rulesFile);
        Check(!official.Info.ModifiesGameplay && !yaml.Info.ModifiesGameplay && !different.Info.ModifiesGameplay &&
            Entry.ClientLoaderFolder == official.Folder.ToString(), "both Workshop and local YAML loaders are classified as client-only at pre-load");
        Check(extra.Info.ModifiesGameplay, "regular C# mods keep gameplay metadata");
        var published = ResolveLoaderDir(project);
        var loaderManifest = new OTFile(Path.Combine(published, "mod.rules"));
        var publishedLoader = new ModInfo(new AbsolutePath(published), ModInstallSource.Workshop, Entry.YamlWorkshopId,
            new ObjectTextSerializer().CreateGenericSerialReader(loaderManifest), true);
        publishedLoader.ApplyPreLoadMods(rulesFile);
        Check(!publishedLoader.ModifiesGameplay && publishedLoader.ID == Entry.Yaml, "installed Workshop YAML manifest runs through the native pre-load hook");
        Entry.ClassifyLoader(publishedLoader);
        var loaderData = new ModData(publishedLoader);
        var extraData = new ModData(extra.Info);
        var originalData = new ModData(original.Info);
        var yamlOnlySet = new HashSet<ModData> { extraData, loaderData };
        var noYamlSet = new HashSet<ModData> { extraData };
        Check(Entry.GameplaySetsCompatible(yamlOnlySet, noYamlSet), "YAML-only difference is compatible");
        Check(Entry.GameplaySetsCompatible(noYamlSet, yamlOnlySet), "YAML-only difference is symmetric");
        Check(!Entry.GameplaySetsCompatible(yamlOnlySet, new HashSet<ModData> { originalData }), "other gameplay mod difference remains incompatible");
        var localYaml = new ModData(yaml.Info);
        Check(Entry.GameplaySetsCompatible(new HashSet<ModData> { localYaml }, Array.Empty<ModData>()), "local or different-version YAML loader is also compatible");
        Check(Entry.GameplaySetsCompatible(new HashSet<ModData> { loaderData, extraData }, new HashSet<ModData> { localYaml, extraData }), "different YAML versions on both sides remain compatible when other gameplay mods match");
        Check(manager.Id == Entry.Id && manager.Specs.Length == 2 && manager.Name.Contains("ModDeck") && manager.Info.IsCompatibleWithGameVersion(), "native mod.rules, game version and options");
        var initial = new HashSet<AbsolutePath> { manager.Folder, yaml.Folder, original.Folder, new(Path.Combine(scratch,"unknown")) };
        var deck = new Deck(root, [manager, yaml, extra, original], initial);
        Check(!deck.Dirty && !deck.Compact && !manager.Values.ContainsKey("showIds"), "default single-line list");
        Check(manager.Info.Version == typeof(Deck).Assembly.GetName().Version?.ToString(3) && manager.Info.Author == "阡陌", "native manifest and DLL version match, credit retained");
        Check(deck.SelectedCount == 3 && deck.ProfileCount(new("空白", [], new())) == 2, "load count includes pinned mods and excludes unrecognized entries");
        Check(manager.ConfigExpanded && !manager.IntroExpanded && original.IntroExpanded, "initial folding follows the presence of settings");
        manager.IntroExpanded = true;
        manager.ConfigExpanded = false;
        deck.Select(new("旧版样板", [manager.Id, original.Id], new() { [manager.Id] = new() { ["showIds"] = "true", ["compact"] = "true" } }));
        Check(deck.Compact && !deck.Snapshot("更新").Options[manager.Id].ContainsKey("showIds"), "legacy preset skips retired display preference but applies other options");
        Check(deck.Edited == 1 && manager.ChangedOptions == 1 && !deck.PlanClose(trust).NeedsRestart, "only compact mode is changed without restart");
        deck.Reset();
        Check(manager.IntroExpanded && !manager.ConfigExpanded && original.ConfigExpanded && !deck.Compact, "folds independent per mod, resetting draft keeps fold state");
        Check(manager.IconPath == null && original.IconPath == null, "no author icon inferred from the install source");
        deck.Toggle(manager, false); deck.Toggle(yaml, false);
        Check(manager.On && yaml.On, "manager and loader pinned");
        Check(extra.Matches("EXTRA 本地") && !extra.Matches("不存在"), "search and source");
        Check(extra.IsYamlMod && extra.Matches("YaML DLL fixture") && !yaml.IsYamlMod && yaml.Kind == "YAML 加载器", "managed library tags, loader and search");
        var catalog = deck.All.Select(m => (m.Info, m.On, m.Compatible)).ToArray();
        var loaded = Deck.ReadAsync(root, catalog, new(initial), [("test.invalid", "格式错误\n详情")], CancellationToken.None).GetAwaiter().GetResult();
        var scanned = loaded.All.Single(m => m.Id == extra.Id);
        Check(loaded.SelectedCount == deck.SelectedCount && loaded.Enabled().SetEquals(initial) && loaded.Issues.Contains("test.invalid  格式错误"), "background scan preserves enabled, unknown and invalid entries");
        Check(!scanned.On && scanned.Libraries.SequenceEqual(extra.Libraries) && scanned.Libraries.Single().Digest.Length == 64 && scanned.Matches("YAML fixture.dll"), "background scan indexes disabled files with complete digests");
        Expect<OperationCanceledException>(() => Deck.ReadAsync(root, catalog, new(initial), [], new CancellationToken(true)).GetAwaiter().GetResult(), "cancelled read cannot publish a partial model");
        CheckCatalogCache(loaded, scratch).GetAwaiter().GetResult();
        CheckBundledLibraries(scratch);
        CheckFusionDocking(project, scratch, trust);
        Check(!deck.AutoTrust && !deck.PlanClose(trust).Save && !deck.PlanClose(trust).NeedsRestart, "no changes close immediately");
        var auto = manager.Specs.Single(s => s.Key == Mod.AutoTrustKey);
        Expect<InvalidOperationException>(() => manager.Set(auto, "true"), "generic option editor cannot skip warning");
        int warnings = 0;
        void Consent(bool yes) => manager.ToggleAutoTrust(() => { warnings++; return Task.FromResult(yes); }).GetAwaiter().GetResult();
        Consent(false);
        Check(warnings == 1 && !deck.AutoTrust && !deck.Dirty, "declining warning keeps default off");
        Consent(true);
        Check(warnings == 2 && deck.AutoTrust && deck.PlanClose(trust) == new ClosePlan(true, false, 0, 0), "warning required, preferences alone do not restart");
        Check(!deck.Snapshot("本机").Options[Entry.Id].ContainsKey(auto.Key), "permission not exported");
        Consent(false);
        Check(warnings == 2 && !deck.AutoTrust && !deck.Dirty, "turn off without warning");
        Expect<InvalidDataException>(() => deck.Select(new("许可", [manager.Id], new() { [manager.Id] = new() { [auto.Key] = "true" } })), "preset cannot enable trust");
        var fav = new Profile("联机", [extra.Id, manager.Id], new() { [manager.Id] = new() { ["compact"] = "true" } });
        deck.Store.Save(fav, false);
        deck.ReloadProfiles();
        deck.Select(deck.Profiles.Single());
        Check(deck.SelectedCount == deck.ProfileCount(fav) && deck.SelectedCount == 3, "profile and header counts agree without double counting pinned IDs");
        Check(deck.Added == 1 && deck.Removed == 1 && deck.Edited == 1 && deck.Compact && yaml.On, "profile preview");
        Check(deck.Enabled().Count == 4 && deck.Enabled().Contains(initial.Last()), "unrecognized entry preserved");
        Check(deck.Approved.Count == 0 && trust.Pending(deck).Count() == 1, "profile does not grant trust");
        var lib = extra.Libraries.Single();
        deck.Approved.Add(lib);
        Expect<InvalidDataException>(() => deck.Select(new("缺失", ["test.missing"], new())), "missing ID");
        Expect<InvalidDataException>(() => deck.Select(new("错误", [manager.Id], new() { [manager.Id] = new() { ["compact"] = "invalid" } })), "invalid option");
        Check(deck.Approved.Contains(lib) && deck.Active == fav.Name && deck.Compact && extra.On, "failed preview preserves draft");
        deck.Toggle(extra, false);
        Check(deck.Approved.Count == 0, "uncheck revokes draft");
        deck.Select(fav);
        deck.Approved.Add(lib);
        deck.Select(fav);
        Check(deck.Approved.Count == 0, "preview revokes draft");
        deck.Approved.Add(lib);
        string settings = Path.Combine(scratch, "settings.rules");
        Settings.EnabledMods = new(initial);
        void Save()
        {
            var file = new OTFile();
            var writer = new ObjectTextSerializer().GetGenericWriterForPath(file, "GameSettings");
            writer.WriteToPath("EnabledMods", Settings.EnabledMods);
            loader.GetMethod("SettingsWritePostfix", flags)!.Invoke(null, [writer]);
            file.Format(OTFormatters.HumanReadable);
            file.SaveAs(settings);
        }
        void ApplyToTemp(Action save) => Apply.Run(deck, trust, settings, () => Settings.EnabledMods, value => Settings.EnabledMods = value, save);
        Save();
        var old = File.ReadAllBytes(settings);
        var bytes = File.ReadAllBytes(lib.Path);
        File.WriteAllBytes(lib.Path, [..bytes, 0]);
        Expect<IOException>(() => ApplyToTemp(Save), "DLL changed after confirmation");
        File.WriteAllBytes(lib.Path, bytes);
        Check(!trust.Trusted(extra, lib), "failed recheck grants nothing");
        Expect<IOException>(() => ApplyToTemp(() => { Save(); throw new IOException("injected failure"); }), "save failed after write");
        Check(Settings.EnabledMods.SetEquals(initial) && old.SequenceEqual(File.ReadAllBytes(settings)), "restore memory and settings");
        Check(!trust.Trusted(extra, lib) && !File.Exists(Options.FileFor(root, manager.Id)), "restore YAML and options");
        Check(deck.History.List(out _).Count == 0, "rollback history");
        Expect<IOException>(() => ApplyToTemp(() => { }), "detect silent save failure");
        ApplyToTemp(Save);
        Check(trust.Trusted(extra, lib) && !trust.Pending(deck).Any(), "native YAML per-library trust");
        Check(Settings.EnabledMods.SetEquals(deck.Enabled()), "apply selection");
        Check(ModDeckApi.Get(manager.Id, "compact", "false") == "true", "public option API");
        deck.ReloadProfiles();
        Check(deck.Previous!.Mods.Contains(original.Id) && !deck.Previous.Mods.Contains(extra.Id), "previous profile saved");
        Apply.Verify(settings, deck.Enabled(), deck);
        Check(Directory.EnumerateFiles(Path.Combine(root, "History/Backups"), "settings.rules", SearchOption.AllDirectories).Any(f => File.ReadAllBytes(f).SequenceEqual(old)), "backup bytes");
        deck.Reset();
        Check(!deck.Dirty && !deck.Compact, "reset draft");
        var alt = Fixture(original.Id, false, workshop: "123456789");
        Check(alt.Source == "工坊" && alt.Matches("Steam 创意工坊") && original.SourceLabel == "本地", "Steam and local sources searchable separately");
        var copies = new Deck(root, [original, alt], [original.Folder]);
        copies.Store.Save(copies.Snapshot("本地版"), false);
        copies.Toggle(alt, true);
        Check(alt.On && !original.On, "selecting one copy deselects the other");
        copies.Store.Save(copies.Snapshot("工坊版"), false);
        copies.ReloadProfiles();
        copies.Select(copies.Profiles.Single(p => p.Name == "本地版"));
        Check(!alt.On && original.On, "local copy round trip");
        copies.Select(copies.Profiles.Single(p => p.Name == "工坊版"));
        Check(alt.On && !original.On, "workshop copy round trip");
        Expect<InvalidDataException>(() => copies.Select(new("旧预设", [original.Id], new())), "ambiguous old profile");
        Expect<InvalidDataException>(() => copies.Select(new("已移除", [original.Id], new(), new() { [original.Id] = "workshop/removed" })), "no silent substitution");
        Check(alt.On && !original.On, "conflict retains choice");
        copies.Mark(copies.All, false);
        Check(copies.Mark(copies.All, true) == 1 && !original.On && !alt.On, "bulk selection skips unresolved copies");
        copies.Mark([original], true);
        Check(original.On && !alt.On && copies.Mark(copies.All, true) == 0 && original.On, "bulk selection keeps chosen copy");

        copies.Rename(alt, "  联机 Beta  ");
        copies.Rename(original, "本机独用");
        var localCopy = new Mod(original.Info, root, true, true);
        var remoteCopy = new Mod(alt.Info, root, false, true);
        var reopened = new Deck(root, [localCopy, remoteCopy], [localCopy.Folder]);
        Check(localCopy.DisplayName == "本机独用" && remoteCopy.DisplayName == "联机 Beta", "aliases persist by ID and source, including disabled copies");
        Check(remoteCopy.Matches("联机 beta 测试 工坊") && !localCopy.Matches("联机") && !remoteCopy.Matches("本机独用"), "alias, original and source match together");
        Check(!reopened.Dirty && !reopened.PlanClose(trust).NeedsRestart, "alias edits need no restart");
        Expect<InvalidDataException>(() => reopened.Rename(localCopy, "a\nb"), "no multiline alias");
        Expect<InvalidDataException>(() => reopened.Rename(localCopy, new string('x',65)), "alias length cap");
        reopened.Rename(remoteCopy, "  ");
        Check(remoteCopy.DisplayName == remoteCopy.Name && !remoteCopy.Matches("联机"), "empty alias restores original name");
        string aliasPath = Path.Combine(root,"aliases.json");
        File.WriteAllText(aliasPath, "{");
        Expect<InvalidDataException>(() => reopened.Rename(localCopy,"new"), "corrupt alias file preserved");
        Check(File.ReadAllText(aliasPath) == "{" && localCopy.DisplayName == "本机独用", "failed write leaves alias untouched");
        File.WriteAllText(aliasPath, "{}");

        Mod WithLibrary(string id, string dll, bool on)
        {
            var mod = Fixture(id,on);
            File.Copy(dll,Path.Combine(mod.Folder.ToString(),Path.GetFileName(dll)));
            return new Mod(mod.Info,root,on,true);
        }
        var a = WithLibrary("test.a",typeof(Deck).Assembly.Location,true);
        var b = WithLibrary("test.b",typeof(System.Text.Json.JsonDocument).Assembly.Location,true);
        var inactive = WithLibrary("test.disabled",typeof(System.Xml.XmlDocument).Assembly.Location,false);
        var active = new HashSet<AbsolutePath> { manager.Folder, yaml.Folder, a.Folder, b.Folder };
        var batch = new Deck(root,[manager,yaml,a,b,inactive],active);
        Settings.EnabledMods = new(active);
        var selected = trust.Pending(batch).ToArray();
        Check(selected.Length == 2 && selected.All(t => t.Mod.On), "batch spans enabled mods only");
        Expect<InvalidOperationException>(() => trust.Stage(batch, [(inactive, inactive.Libraries[0])]), "disabled file cannot be granted");
        trust.Stage(batch,[selected[0]]);
        Check(batch.PlanClose(trust) == new ClosePlan(true,true,0,1) && trust.Pending(batch).Single() == selected[1], "individual consent leaves the other DLL pending");
        trust.Stage(batch,[selected[1]]);
        Check(batch.PlanClose(trust) == new ClosePlan(true,true,0,0) && selected.All(t => !trust.Trusted(t.Mod,t.Lib)), "two confirmations stage only, single close planned");
        batch.Reset();
        trust.Stage(batch,selected);
        Check(batch.Approved.Count == 2 && batch.Added + batch.Removed == 0, "bulk consent without enabling another mod");
        int restarts = 0;
        void SaveBatch(Action save, Action? restart) => Apply.Run(batch, trust, settings, () => Settings.EnabledMods, value => Settings.EnabledMods = value, save, restart);
        Expect<IOException>(() => SaveBatch(() => { throw new IOException("save"); }, () => restarts++), "write error aborts close");
        Check(restarts == 0 && selected.All(t => !trust.Trusted(t.Mod,t.Lib)), "no restart or grant on failed save");
        batch.Reset();
        Consent(true);
        Check(batch.AutoTrust && batch.PlanClose(trust) == new ClosePlan(true,true,2,0) && batch.Approved.Count == 0, "automatic grants computed only on close");
        // The failed save above may have opened a file through YAML. Use a
        // different copy that the loader has never touched to test the recheck.
        var changed = WithLibrary("test.changed", typeof(Test).Assembly.Location, true);
        var changedDeck = new Deck(root, [manager, yaml, changed], [manager.Folder, yaml.Folder, changed.Folder]);
        var baseline = changed.Libraries.Single();
        var baselineBytes = File.ReadAllBytes(baseline.Path);
        File.WriteAllBytes(baseline.Path, [..baselineBytes, 0]);
        try
        {
            var changedFile = Library.Scan(changed.Folder.ToString()).Single();
            Check(changedFile.Id == baseline.Id && changedFile.Digest != baseline.Digest, "changed bytes preserve module ID but change SHA-256");
            Expect<IOException>(() => trust.Commit(changedDeck, trust.Grants(changedDeck)), "automatic consent rejects changed bytes with the same module ID");
            Check(!trust.Trusted(changed, baseline) && trust.Grants(changedDeck).SetEquals([baseline]), "failed automatic consent retains original snapshot");
        }
        finally { File.WriteAllBytes(baseline.Path, baselineBytes); }
        Consent(false);
        Check(!batch.CanApply(trust) && trust.Grants(batch).Count == 0, "switching off discards automatic grants");
        Consent(true);
        SaveBatch(Save, () => { Apply.Verify(settings,active,batch,selected.Select(t=>t.Lib).ToHashSet()); restarts++; });
        Check(restarts == 1 && selected.All(t => trust.Trusted(t.Mod,t.Lib)) && !trust.Trusted(inactive,inactive.Libraries[0]), "one restart after verified grants, disabled stays untouched");
        var restored = new Mod(manager.Info,root,true,true);
        var after = new Deck(root,[restored,yaml,a,b,inactive],active);
        Check(after.AutoTrust && !after.CanApply(trust) && !after.PlanClose(trust).NeedsRestart, "saved preference persists with no repeated restart");
        after.Toggle(inactive,true);
        Check(after.PlanClose(trust).Automatic == 1, "newly selected mod automatically covered");
        restored.ToggleAutoTrust(() => throw new Exception("no warning to disable")).GetAwaiter().GetResult();
        after.Select(after.Snapshot("本机独立"));
        Check(!after.AutoTrust && after.PlanClose(trust).Skipped == 1, "preset preview preserves a pending opt-out");

        var conflict = Fixture("test.samefile", true, true);
        string nested = Path.Combine(conflict.Folder.ToString(), "nested");
        Directory.CreateDirectory(nested);
        File.Copy(typeof(Deck).Assembly.Location, Path.Combine(nested, "Fixture.dll"));
        var rescanned = new Mod(conflict.Info, root, true, true);
        Check(rescanned.Libraries.Select(f => f.Id).Distinct().Count() == 2, "distinct assemblies in nested folders");
        Expect<InvalidDataException>(() => Trust.CheckSelection(new Deck(root, [rescanned], [rescanned.Folder])), "reject ambiguous library file names");

        var settingsMod = Fixture("test.controls", true, workshop: "3141592653");
        settingsMod.Info.Name = "控件示例";
        settingsMod.Info.Author = "作者 A B";
        settingsMod.Info.Description = "这是简介内容";
        string demo = settingsMod.Folder.ToString();
        File.WriteAllText(Path.Combine(demo, "moddeck.json"), """
            {"icon":"example.png", "options":[
              {"key":"enabled","kind":"bool","default":false},
              {"key":"level","kind":"choice","choices":["低","中","高","最高"],"default":"中"},
              {"key":"ratio","kind":"number","min":-0.75,"max":1.25,"step":0.5,"default":0.25,"unit":"×"},
              {"key":"title","kind":"text","default":"中文"}
            ]}
            """);
        File.Copy(Path.Combine(scratch, "icon-only", "icon.png"), Path.Combine(demo, "example.png"));
        var sample = new Mod(settingsMod.Info, root, true, true);
        Check(sample.IconPath != null && sample.Specs.Length == 4, "opt-in image and controls coexist");
        var ui = new Deck(Path.Combine(scratch, "ui-player"), [sample, original], [sample.Folder, original.Folder]);
        ui.Store.Save(new("Alpha", [sample.Id], new()), false);
        ui.Store.Save(new("Beta 联机", [sample.Id, original.Id], new()), false);
        File.SetLastWriteTimeUtc(Path.Combine(ui.Store.Folder, "Alpha.yaml"), DateTime.UtcNow.AddMinutes(-10));
        ui.History.Save(ui.Snapshot("上次应用前"), false);
        ui.ReloadProfiles();
        CheckWidgets(ui, sample, Path.GetFullPath(Path.Combine(ResolveGameBin(project), "../Data")));
        CheckThirdPartyApiAndUiControls(scratch);
        CheckLocalization(sample, original, manager, Path.Combine(scratch, "localization-ui"));
        CheckWorkshopMenus(original, sample, Path.Combine(scratch, "workshop-ui"));
        CheckLibraryDetails(inactive, Path.Combine(scratch, "library-ui"), trust);
        var many = Enumerable.Range(0, 100).Select(i => Fixture($"row.item{i:D3}", false)).ToList();
        var large = new Deck(Path.Combine(scratch, "large"), many, []);
        large.Profiles = many.Select((m, i) => new Profile($"preset{i:D3}", [m.Id], new())).ToList();
        CheckLargeList(large);
        CheckImportRefresh(large);
        CheckLocalImport(scratch).GetAwaiter().GetResult();
        CheckImportedDraft(project, scratch).GetAwaiter().GetResult();
        CheckMultiplayerR2R(publishedLoader, yaml.Info, extra.Info);
        CheckPresetSync(project, scratch).GetAwaiter().GetResult();
        CheckDeclarativeRules(scratch, root);
    }

    private static void CheckDeclarativeRules(string scratch, string root)
    {
        var applyMethod = AccessTools.DeclaredMethod(typeof(ModInfo), nameof(ModInfo.ApplyPreLoadMods));
        Check(Harmony.GetPatchInfo(applyMethod).Postfixes.Count(p => p.owner == Entry.Id && p.PatchMethod.Name == nameof(Entry.ApplyDeclarativeRules)) == 1,
            "ApplyPreLoadMods installs declarative rules postfix once");

        string modDir = Directory.CreateDirectory(Path.Combine(scratch, "declarative-drag-mod")).FullName;
        string subDir = Directory.CreateDirectory(Path.Combine(modDir, "moddeck")).FullName;
        string manifestPath = Path.Combine(modDir, "mod.rules");
        File.WriteAllText(manifestPath, """
            ID = test.declarative.drag
            Name = "Declarative Drag"
            Version = "1.0.0"
            CompatibleGameVersions = ["0.30.5a"]
            ModifiesGameplay = true
            Actions
            [
                {
                    Action = Overrides
                    OverrideIn = "<ships/terran/terran.rules>/Terran"
                    Overrides
                    {
                        LinearDrag { Type = Viscous; Coefficient = 0 }
                        AngularDrag { Type = Viscous; Coefficient = 0 }
                    }
                }
            ]
            """);
        File.WriteAllText(Path.Combine(subDir, "linear_viscous.rules"), """
            Actions
            [
                {
                    Action = Overrides
                    OverrideIn = "<ships/terran/terran.rules>/Terran"
                    Overrides
                    {
                        LinearDrag { Type = Viscous; Coefficient = 40% }
                    }
                }
            ]
            """);
        File.WriteAllText(Path.Combine(subDir, "linear_vanilla.rules"), """
            Actions
            [
                {
                    Action = Overrides
                    OverrideIn = "<ships/terran/terran.rules>/Terran"
                    Overrides
                    {
                        LinearDrag = &<./Data/ships/base_ship.rules>/LinearDrag
                    }
                }
            ]
            """);
        File.WriteAllText(Path.Combine(subDir, "angular_vanilla.rules"), """
            Actions
            [
                {
                    Action = Overrides
                    OverrideIn = "<ships/terran/terran.rules>/Terran"
                    Overrides
                    {
                        AngularDrag = &<./Data/ships/base_ship.rules>/AngularDrag
                    }
                }
            ]
            """);
        File.WriteAllText(Path.Combine(modDir, "moddeck.json"), """
            {
              "options": [
                {
                  "key": "linearMode",
                  "kind": "choice",
                  "choices": ["zero", "linear", "vanilla"],
                  "default": "zero",
                  "rules": {
                    "zero": "",
                    "linear": "moddeck/linear_viscous.rules",
                    "vanilla": "moddeck/linear_vanilla.rules"
                  }
                },
                {
                  "key": "linearDragPercent",
                  "kind": "number",
                  "min": 5,
                  "max": 100,
                  "step": 5,
                  "default": 40,
                  "ruleOverride": {
                    "in": "<ships/terran/terran.rules>/Terran/LinearDrag",
                    "key": "Coefficient",
                    "suffix": "%",
                    "when": { "linearMode": "linear" }
                  }
                },
                {
                  "key": "angularMode",
                  "kind": "choice",
                  "choices": ["zero", "vanilla"],
                  "default": "zero",
                  "rules": {
                    "zero": "",
                    "vanilla": "moddeck/angular_vanilla.rules"
                  }
                },
                {
                  "key": "maxSpeed",
                  "kind": "number",
                  "min": 0,
                  "max": 500,
                  "step": 25,
                  "default": 0,
                  "ruleOverride": {
                    "in": "<ships/terran/terran.rules>/Terran",
                    "key": "MaxAbsLinearVelocity",
                    "map": { "0": "Infinity" }
                  }
                }
              ]
            }
            """);

        ModInfo LoadPureMod()
        {
            var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(manifestPath));
            return new ModInfo(new AbsolutePath(modDir), ModInstallSource.User, null, reader, readActions: true);
        }

        // Case 1: Defaults (zero drag + Infinity speed)
        ModDeckApi.Configure(root);
        var rules1 = new OTFile(Paths.RulesFile);
        LoadPureMod().ApplyPreLoadMods(rules1);
        var ser = App.ObjectTextSerializer;
        var lin1 = ser.CreateGenericSerialReader(rules1).ReadFromPath<Halfling.Physics2D.Dynamics.Drag.ILinearDragSolverRules>("<ships/terran/terran.rules>/Terran/LinearDrag");
        var ang1 = ser.CreateGenericSerialReader(rules1).ReadFromPath<Halfling.Physics2D.Dynamics.Drag.IAngularDragSolverRules>("<ships/terran/terran.rules>/Terran/AngularDrag");
        float cap1 = ser.CreateGenericSerialReader(rules1).ReadFromPath<float>("<ships/terran/terran.rules>/Terran/MaxAbsLinearVelocity");
        Check(lin1 is Halfling.Physics2D.Dynamics.Drag.ViscousLinearDragSolver.ViscousLinearDragSolverRules { Coefficient: 0f } &&
            ang1 is Halfling.Physics2D.Dynamics.Drag.ViscousAngularDragSolver.ViscousAngularDragSolverRules { Coefficient: 0f } &&
            float.IsPositiveInfinity(cap1),
            "declarative rules default preserves zero linear/angular drag and infinite speed cap");

        // Case 2: Saved option switches to linear mode at 25% + vanilla angular drag + 200 m/s hard cap
        Options.Write(root, "test.declarative.drag", new()
        {
            ["linearMode"] = "linear",
            ["linearDragPercent"] = "25",
            ["angularMode"] = "vanilla",
            ["maxSpeed"] = "200"
        });
        var rules2 = new OTFile(Paths.RulesFile);
        LoadPureMod().ApplyPreLoadMods(rules2);
        var lin2 = ser.CreateGenericSerialReader(rules2).ReadFromPath<Halfling.Physics2D.Dynamics.Drag.ILinearDragSolverRules>("<ships/terran/terran.rules>/Terran/LinearDrag");
        var ang2 = ser.CreateGenericSerialReader(rules2).ReadFromPath<Halfling.Physics2D.Dynamics.Drag.IAngularDragSolverRules>("<ships/terran/terran.rules>/Terran/AngularDrag");
        float cap2 = ser.CreateGenericSerialReader(rules2).ReadFromPath<float>("<ships/terran/terran.rules>/Terran/MaxAbsLinearVelocity");
        Check(lin2 is Halfling.Physics2D.Dynamics.Drag.ViscousLinearDragSolver.ViscousLinearDragSolverRules v2 && Math.Abs(v2.Coefficient - 0.25f) < 1e-5f &&
            ang2 is Halfling.Physics2D.Dynamics.Drag.ViscousAngularDragSolver.ViscousAngularDragSolverRules a2 && Math.Abs(a2.Coefficient - 0.40f) < 1e-5f &&
            Math.Abs(cap2 - 200f) < 1e-4f,
            "declarative rules apply .rules actions, conditional numeric percentage override, vanilla restore and speed cap");

        // Case 3: Restore vanilla exponential linear drag while verifying asteroid drag remained untouched
        Options.Write(root, "test.declarative.drag", new() { ["linearMode"] = "vanilla", ["angularMode"] = "zero", ["maxSpeed"] = "0" });
        var rules3 = new OTFile(Paths.RulesFile);
        LoadPureMod().ApplyPreLoadMods(rules3);
        var lin3 = ser.CreateGenericSerialReader(rules3).ReadFromPath<Halfling.Physics2D.Dynamics.Drag.ILinearDragSolverRules>("<ships/terran/terran.rules>/Terran/LinearDrag");
        var ast3 = ser.CreateGenericSerialReader(rules3).ReadFromPath<Halfling.Physics2D.Dynamics.Drag.ILinearDragSolverRules>("<ships/asteroid/asteroid.rules>/Asteroid/LinearDrag");
        Check(lin3.GetType().Name.Contains("Exponential", StringComparison.Ordinal) &&
            ast3.GetType().Name.Contains("Exponential", StringComparison.Ordinal),
            "declarative rules can restore inherited base_ship.rules Exponential drag cleanly without mutating Asteroid");

        // Case 4: Option-level when gates both rules and ruleOverride, and newer minModDeckVersion logs warning without failing
        File.WriteAllText(Path.Combine(modDir, "moddeck.json"), """
            {
              "minModDeckVersion": "9.9.0",
              "options": [
                { "key": "enableExtra", "kind": "bool", "default": false },
                {
                  "key": "linearMode",
                  "kind": "choice",
                  "choices": ["zero", "linear"],
                  "default": "linear",
                  "when": { "enableExtra": true },
                  "rules": { "linear": "moddeck/linear_viscous.rules" }
                }
              ]
            }
            """);
        Options.Write(root, "test.declarative.drag", new() { ["enableExtra"] = "false", ["linearMode"] = "linear" });
        var gatedLogs = new List<string>();
        var rules4Direct = new OTFile(Paths.RulesFile);
        var gatedModDirect = LoadPureMod();
        foreach (var act in gatedModDirect.Actions!) act.ApplyAction(rules4Direct);
        bool gatedApplied = DeclarativeRules.Apply(gatedModDirect, rules4Direct, root, gatedLogs.Add);
        var lin4 = ser.CreateGenericSerialReader(rules4Direct).ReadFromPath<Halfling.Physics2D.Dynamics.Drag.ILinearDragSolverRules>("<ships/terran/terran.rules>/Terran/LinearDrag");
        Check(gatedApplied && gatedLogs.Count == 1 && gatedLogs[0].Contains("9.9.0") &&
            lin4 is Halfling.Physics2D.Dynamics.Drag.ViscousLinearDragSolver.ViscousLinearDragSolverRules { Coefficient: 0f },
            "option-level when gates rules files and newer minModDeckVersion logs non-fatal warning");

        // Case 5: Broken moddeck.json logs gracefully without throwing during startup
        File.WriteAllText(Path.Combine(modDir, "moddeck.json"), "{");
        var logged = new List<string>();
        bool applied = DeclarativeRules.Apply(LoadPureMod(), new OTFile(Paths.RulesFile), root, logged.Add);
        Check(!applied && logged.Count == 1, "broken moddeck.json logs error and preserves stock pre-load startup");
    }
}
