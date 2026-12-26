using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Data;
using Cosmoteer.Gui;
using Cosmoteer.Gui.Multiplayer;
using Cosmoteer.Mods;
using Cosmoteer.Multiplayer;
using Halfling;
using Halfling.Collections;
using Halfling.Graphics;
using Halfling.Graphics.Text;
using Halfling.Gui;
using Halfling.Gui.Components.DataBinding;
using Halfling.Gui.Dialogs;
using Halfling.IO;
using Halfling.ObjectText;
using Halfling.Serialization.ObjectText;
using Halfling.Timing;
using HarmonyLib;
using ModDeck;

internal static partial class Test
{
    private static bool SkipModesStaticInit()
    {
        typeof(Cosmoteer.Modes.MPModes).GetField("<ModesInOrder>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, new System.Collections.ObjectModel.ReadOnlyCollection<Cosmoteer.Modes.MPModes.ModeInfo>([]));
        typeof(Cosmoteer.Modes.MPModes).GetField("<ModesByID>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, new System.Collections.ObjectModel.ReadOnlyDictionary<string, Cosmoteer.Modes.MPModes.ModeInfo>(new Dictionary<string, Cosmoteer.Modes.MPModes.ModeInfo>()));
        return false;
    }

    // Execute the real Crossgen2 R2R-compiled Cosmoteer.dll lobby and sync types directly,
    // so inlined callers (GameItem.Update / PopulateGameInfo) are proven to hit our transpilers.
    private static void CheckMultiplayerR2R(ModInfo workshopYaml, ModInfo localYaml, ModInfo extraMod)
    {
        var testHarmony = new Harmony("moddeck.test.mpmodes");
        var modesCctor = typeof(Cosmoteer.Modes.MPModes).TypeInitializer!;
        testHarmony.Patch(modesCctor, prefix: new HarmonyMethod(typeof(Test), nameof(SkipModesStaticInit)));
        Entry.ClassifyLoader(workshopYaml);
        var assets = GameApp.s_assets!;
        var rules = assets.Rules!;
        var gameplayMods = new HashSet<ModData>();
        typeof(Assets).GetField("<LoadedGameplayMods>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(assets, gameplayMods);
        rules.p_rulesHash = 0x12345678;
        rules.Menus.LockIcon ??= rules.Menus.SettingsIcon;
        rules.Widgets.ShadowFont ??= Font.Default;
        rules.Widgets.GoodTextColor = Color.Green;

        var workshopYamlData = new ModData(workshopYaml);
        var localYamlData = new ModData(localYaml);
        var extraData = new ModData(extraMod);

        LobbyGameInfo MakeInfo(IEnumerable<ModData> mods, int rulesHash = 0x12345678, string? gameVersion = null, EndPoint? ep = null)
        {
            var info = new LobbyGameInfo(
                "YAML Host Room", "HostPlayer", 1, 4, "domination", null,
                new List<(string Key, int Value)>(), gameVersion ?? Versions.MPGameVersion, rulesHash,
                new HashSet<ModData>(mods), false, false, null, null, null, false);
            if (ep != null) info.EndPoint = ep;
            return info;
        }

        // 1. YAML-only Workshop host vs YAML+ModDeck client (LoadedGameplayMods = empty)
        var workshopHostInfo = MakeInfo([workshopYamlData]);
        var item = new GameListBox.GameItem(workshopHostInfo);
        Check(item.IsJoinable && item.IsCompatible && !item.HasIncompatibleMods,
            "R2R GameItem.Update marks Workshop YAML-only host joinable and compatible");
        var infoBox = new ScrollBox();
        item.PopulateGameInfo(infoBox);
        string[] labels = infoBox.Children.OfType<Label>().Select(l => l.Text ?? "").ToArray();
        Check(!labels.Any(t => t.Contains("Yet Another Mod Loader", StringComparison.OrdinalIgnoreCase) || t.Contains("不兼容")),
            "R2R GameItem.PopulateGameInfo reports no missing YAML for Workshop YAML-only host");

        // 2. Local / different-version YAML-only host vs Workshop YAML+ModDeck client
        var localHostInfo = MakeInfo([localYamlData]);
        item.Update(localHostInfo);
        Check(item.IsJoinable && item.IsCompatible && !item.HasIncompatibleMods,
            "R2R GameItem.Update marks local/other-version YAML-only host joinable and compatible");

        // 3. Host has {YAML, extraMod}, client has YAML+ModDeck only (missing extraMod)
        var missingOtherInfo = MakeInfo([workshopYamlData, extraData]);
        item.Update(missingOtherInfo);
        Check(!item.IsJoinable && !item.IsCompatible && item.HasIncompatibleMods,
            "R2R GameItem.Update still marks room incompatible when another gameplay mod is missing");
        infoBox.Children.Clear();
        item.PopulateGameInfo(infoBox);
        string[] mismatchLabels = infoBox.Children.OfType<Label>().Select(l => l.Text ?? "").ToArray();
        Check(mismatchLabels.Any(t => t.Contains(extraData.Name, StringComparison.Ordinal)) &&
            !mismatchLabels.Any(t => t.Contains(workshopYamlData.Name, StringComparison.Ordinal)),
            "R2R GameItem.PopulateGameInfo lists the real missing mod and omits already-loaded YAML");

        // 4. Host has YAML-only, but RulesHash differs -> must report DataIncompatible, NOT ModsIncompatible
        var rulesMismatchInfo = MakeInfo([workshopYamlData], rulesHash: 0x0BADF00D);
        var reasons = ((IEnumerable<GameJoinDenyReason>)typeof(GameListBox.GameItem)
            .GetMethod("GetIncompatibleReasons", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [rulesMismatchInfo])!).ToArray();
        Check(reasons.Length == 1 && reasons[0] == GameJoinDenyReason.DataIncompatible,
            "R2R GetIncompatibleReasons falls through to DataIncompatible when only RulesHash differs");

        // 5. ModsSyncDialog in SyncWithHost mode filters out YAML while keeping the real missing mod
        var syncDialog = new ModsSyncDialog([workshopYamlData, extraData], ModsSyncDialog.ModsSyncMode.SyncWithHost, allowSkip: false);
        var syncItems = syncDialog._mods.Children.Select(c => c.Mod.ID).ToArray();
        Check(syncItems.Length == 1 && syncItems[0] == extraData.ID,
            "ModsSyncDialog SyncWithHost omits loaded YAML and keeps real missing mods");

        // 6. LobbyScreen.JoinGame + PrepareJoin/CleanupJoin AsyncLocal lifecycle (no UI thread leak!)
        var yamlEndPoint = new IPEndPoint(IPAddress.Loopback, 35862);
        var plainEndPoint = new IPEndPoint(IPAddress.Loopback, 35863);
        var directEndPoint = new IPEndPoint(IPAddress.Loopback, 35864);
        var provider = new StubLobbyProvider(
        [
            MakeInfo([localYamlData], ep: yamlEndPoint),
            MakeInfo([], ep: plainEndPoint)
        ]);
        var lobby = (LobbyScreen)RuntimeHelpers.GetUninitializedObject(typeof(LanLobbyScreen));
        typeof(LobbyScreen).GetField("_lobbyProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(lobby, provider);

        var prepare = typeof(Entry).GetMethod("PrepareJoin", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cleanup = typeof(Entry).GetMethod("CleanupJoin", BindingFlags.Static | BindingFlags.NonPublic)!;

        // 6a. Join YAML room (including async password continuation) injects host's exact YAML ModData once,
        // and CleanupJoin immediately clears the caller thread so subsequent requests never leak.
        object?[] args = [lobby, yamlEndPoint, null];
        prepare.Invoke(null, args);
        object? savedState = args[2];
        async Task<GameJoinRequestMessage> SimulateAsyncPasswordJoin()
        {
            await Task.Yield();
            return new GameJoinRequestMessage("ClientPlayer", "secret");
        }
        var asyncJoinTask = SimulateAsyncPasswordJoin();
        cleanup.Invoke(null, [null, savedState]);
        var directAfterCleanup = new GameJoinRequestMessage("ClientPlayer", "");
        Check(!directAfterCleanup.Mods.Any(m => m.ID == Entry.Yaml),
            "CleanupJoin prevents AsyncLocal YAML leak onto the caller thread while password prompt awaits");
        var asyncRequest = asyncJoinTask.GetAwaiter().GetResult();
        Check(asyncRequest.Mods.Count == 1 && asyncRequest.Mods.Single().ID == Entry.Yaml &&
            asyncRequest.Mods.Single().Version == localYamlData.Version,
            "async JoinGame continuation retains its captured JoinContext and injects the host's exact YAML ModData");

        // 6b. Plain (non-YAML) lobby room and direct connect omit YAML
        foreach (var ep in new EndPoint[] { plainEndPoint, directEndPoint })
        {
            object?[] nonYamlArgs = [lobby, ep, null];
            prepare.Invoke(null, nonYamlArgs);
            try
            {
                var req = new GameJoinRequestMessage("ClientPlayer", "");
                Check(!req.Mods.Any(m => m.ID == Entry.Yaml), "non-YAML or direct-connect join request omits YAML");
            }
            finally { cleanup.Invoke(null, [null, nonYamlArgs[2]]); }
        }
    }

    private sealed class StubLobbyProvider(IEnumerable<LobbyGameInfo> games) : ILobbyProvider
    {
        public bool IsConnected => true;
        public bool IsEnabled => true;
        public IDataSource<LobbyGameInfo> Games { get; } = new ListDataSource<LobbyGameInfo>(games);
        public IDataSource<LobbyPlayerInfo>? Players => null;
        public IChatProvider? Chat => null;
        public string? LobbyName => "TestLobby";
        public LobbyType? LobbyType => null;
        public string? LocalUniquePlayerKey => null;
#pragma warning disable CS0067
        public event EventHandler<EventArgs> Disconnected = delegate { };
#pragma warning restore CS0067
        public void Enable(LobbySubscriptions subscriptions = LobbySubscriptions.None, LobbyPlayerInfo? localPlayerInfo = null, LobbyGameInfo? localGameInfo = null) { }
        public void DisableAndClear(bool clearEventSubscribers) { }
        public void Update() { }
        public void SetSubscriptions(LobbySubscriptions subscriptions) { }
        public void SetLocalLobbyGameInfo(LobbyGameInfo? gameInfo) { }
        public void SetLocalLobbyPlayerInfo(LobbyPlayerInfo? playerInfo) { }
    }

    private sealed class MockWorkshopSyncClient : IWorkshopSyncClient
    {
        public bool IsAvailable { get; set; } = true;
        public Dictionary<ulong, string> Titles { get; } = new();
        public HashSet<ulong> Installed { get; } = new();
        public HashSet<ulong> FailSubscribe { get; } = new();
        public List<ulong> SubscribedCalls { get; } = [];
        public List<ulong> DownloadCalls { get; } = [];
        public Action<ulong, MockWorkshopSyncClient>? OnStartDownload { get; set; }
        private readonly List<Action<ulong>> callbacks = [];

        public Task<Dictionary<ulong, string>> QueryTitlesAsync(IReadOnlyList<ulong> workshopIds, CancellationToken token) =>
            Task.FromResult(workshopIds.Where(Titles.ContainsKey).Distinct().ToDictionary(id => id, id => Titles[id]));

        public Task<bool> SubscribeAsync(ulong workshopId, CancellationToken token)
        {
            SubscribedCalls.Add(workshopId);
            return Task.FromResult(!FailSubscribe.Contains(workshopId));
        }

        public bool IsInstalled(ulong workshopId) => Installed.Contains(workshopId);

        public bool StartDownload(ulong workshopId)
        {
            DownloadCalls.Add(workshopId);
            OnStartDownload?.Invoke(workshopId, this);
            return true;
        }

        public IDisposable OnItemInstalled(Action<ulong> callback)
        {
            callbacks.Add(callback);
            return new CallbackHandle(callbacks, callback);
        }

        public void CompleteInstall(ulong workshopId)
        {
            Installed.Add(workshopId);
            foreach (var cb in callbacks.ToArray()) cb(workshopId);
        }

        private sealed class CallbackHandle(List<Action<ulong>> list, Action<ulong> cb) : IDisposable
        {
            public void Dispose() => list.Remove(cb);
        }
    }

    private static async Task CheckPresetSync(string project, string scratch)
    {
        L10n.SetLanguage("zh-cn");
        string area = Directory.CreateDirectory(Path.Combine(scratch, "preset-sync-" + Guid.NewGuid().ToString("N"))).FullName;
        string root = Path.Combine(area, "ModDeck");

        Mod MakeMod(string folder, string id, bool on, string? workshop = null, bool withOption = false)
        {
            string dir = Directory.CreateDirectory(Path.Combine(area, workshop == null ? "Local" : "Workshop", folder)).FullName;
            string manifest = Path.Combine(dir, "mod.rules");
            if (id == Entry.Id)
            {
                File.Copy(Path.Combine(project, "mod.rules"), manifest);
                File.Copy(Path.Combine(project, "examples", "moddeck.json"), Path.Combine(dir, "moddeck.json"));
            }
            else
            {
                File.WriteAllText(manifest, $"ID = {id}\nName = \"同步测试 {folder}\"\nVersion = \"1.0\"\n");
                if (withOption)
                    File.WriteAllText(Path.Combine(dir, "moddeck.json"), """{"options":[{"key":"mode","kind":"choice","choices":["a","b"],"default":"a"}]}""");
            }
            var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(manifest));
            var info = new ModInfo(new AbsolutePath(dir), workshop == null ? ModInstallSource.User : ModInstallSource.Workshop, workshop, reader, false);
            return new Mod(info, root, on, true);
        }

        var manager = MakeMod("manager", Entry.Id, true);
        var wsA = MakeMod("wsA", "test.sync.wsa", true, workshop: "3000000001", withOption: true);
        var localOnly = MakeMod("localOnly", "test.sync.local", false);
        var localAltForWsA = MakeMod("localA", "test.sync.wsa", false, withOption: true);

        // 1. Snapshot records Workshop IDs automatically while keeping Sources strictly for duplicate IDs
        var authorDeck = new Deck(root, [manager, wsA, localOnly], [manager.Folder, wsA.Folder]);
        wsA.Set(wsA.Specs.Single(), "b");
        var saved = authorDeck.Snapshot("工坊样板");
        Check(saved.Sources == null && saved.Workshop != null && saved.Workshop[wsA.Id] == "3000000001" &&
            !saved.Workshop.ContainsKey(manager.Id),
            "Snapshot automatically records Steam Workshop IDs without polluting Sources");
        authorDeck.Store.Save(saved, false);

        // 2. Friend who already has a local copy of test.sync.wsa can apply the preset directly without false rejection
        var localFriendDeck = new Deck(root, [manager, localAltForWsA], [manager.Folder]);
        var localFriendPlan = PresetSync.Analyze(localFriendDeck, saved);
        Check(!localFriendPlan.HasMissing, "a player with an existing local copy matches a Workshop-hinted preset cleanly");
        localFriendDeck.Select(saved);
        Check(localAltForWsA.On && localAltForWsA.Values["mode"] == "b", "preset options still apply to the installed copy");

        // 3. Friend missing wsA completely -> Analyze identifies MissingWorkshop
        var missingDeck = new Deck(root, [manager, localOnly], [manager.Folder]);
        var plan = PresetSync.Analyze(missingDeck, saved);
        Check(plan.MissingWorkshop.Count == 1 && plan.MissingWorkshop[0] == new WorkshopTarget(wsA.Id, 3000000001UL) &&
            plan.MissingOther.Count == 0, "PresetSync.Analyze identifies missing Workshop mod via workshop map");

        // Legacy preset with workshop/<id> in Sources only -> Analyze falls back to Sources
        var legacySourcePreset = new Profile("旧来源样板", [manager.Id, wsA.Id], new(),
            Sources: new() { [wsA.Id] = "workshop/3000000001" });
        var legacyPlan = PresetSync.Analyze(missingDeck, legacySourcePreset);
        Check(legacyPlan.MissingWorkshop.Count == 1 && legacyPlan.MissingWorkshop[0].WorkshopId == 3000000001UL,
            "PresetSync.Analyze also resolves workshop/<id> from legacy Sources");

        // Mixed preset (Workshop + missing local mod)
        var mixedPreset = new Profile("混合样板", [manager.Id, wsA.Id, "test.sync.unlinked"], new(),
            Workshop: new() { [wsA.Id] = "3000000001" });
        var mixedPlan = PresetSync.Analyze(missingDeck, mixedPreset);
        Check(mixedPlan.MissingWorkshop.Count == 1 && mixedPlan.MissingOther.SequenceEqual(["test.sync.unlinked"]),
            "PresetSync.Analyze separates subscribable Workshop mods from unlinked/local mods");

        // 4. End-to-end DeckDialog.SelectProfileCore UI tests
        var dialog = new DeckDialog(missingDeck);
        _ = App.Director.PushState(dialog);
        try
        {
            var client = new MockWorkshopSyncClient { Titles = { [3000000001UL] = "超酷工坊模组" } };

            // 4a. Cancel confirmation -> subscribes to nothing, draft untouched
            var cancelTask = dialog.SelectProfileCore(saved, true, client, _ => throw new Exception("should not scan"), pollIntervalMs: 10);
            var confirm = (TwoButtonDialog)App.Director.PeekState()!;
            Check(confirm.MessageLabel.Text.Contains("超酷工坊模组") && confirm.MessageLabel.Text.Contains("3000000001") &&
                confirm.Option1Button.Text == "订阅并同步",
                "preset sync confirmation shows Steam Workshop title, ID and subscribe button");
            confirm.Option2Button.ClickController.InvokeClicked();
            await cancelTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(client.SubscribedCalls.Count == 0 && App.Director.PeekState() == dialog,
                "canceling preset sync subscribes to nothing and keeps window clean");

            // 4b. Confirm subscribe & download -> ItemInstalled_t completes -> reloads catalog & auto-applies preset + options!
            client.OnStartDownload = (id, mock) => _ = Task.Run(async () =>
            {
                await Task.Delay(25);
                mock.CompleteInstall(id);
            });
            var downloadedWsA = MakeMod("wsA-downloaded", "test.sync.wsa", false, workshop: "3000000001", withOption: true);
            Deck BuildRefreshedDeck() => new(root,
                [new Mod(manager, true), new Mod(localOnly, false), new Mod(downloadedWsA, false)],
                [manager.Folder]);

            var syncTask = dialog.SelectProfileCore(saved, true, client, _ => Task.FromResult(BuildRefreshedDeck()), pollIntervalMs: 10);
            confirm = (TwoButtonDialog)App.Director.PeekState()!;
            confirm.Option1Button.ClickController.InvokeClicked();
            // Wait until completion OneButtonDialog replaces progress dialog
            OneButtonDialog? doneDialog = null;
            for (int i = 0; i < 100; i++)
            {
                if (App.Director.PeekState() is OneButtonDialog dlg && dlg.MessageLabel.Text.Contains("已同步"))
                {
                    doneDialog = dlg;
                    break;
                }
                await Task.Delay(20);
            }
            Check(doneDialog != null, "preset sync completes after ItemInstalled callback and displays completion dialog");
            doneDialog!.Button.ClickController.InvokeClicked();
            await syncTask.WaitAsync(TimeSpan.FromSeconds(3));

            var currentDeck = (Deck)typeof(DeckDialog).GetField("deck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            var syncedMod = currentDeck.All.Single(m => m.Id == wsA.Id);
            Check(client.SubscribedCalls.SequenceEqual([3000000001UL]) && client.DownloadCalls.SequenceEqual([3000000001UL]) &&
                currentDeck.Active == saved.Name && syncedMod.On && syncedMod.Values["mode"] == "b",
                "preset sync subscribes, downloads, refreshes catalog and auto-applies both mods and options");

            // 4c. Background continuation: slow download + user clicks "后台继续" -> returns cleanly with summary
            var slowDeck = new Deck(root, [new Mod(manager, true), new Mod(localOnly, false)], [manager.Folder]);
            typeof(DeckDialog).GetField("deck", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, slowDeck);
            var slowClient = new MockWorkshopSyncClient { Titles = { [3000000002UL] = "慢速模组" } };
            var slowPreset = new Profile("慢速样板", [manager.Id, "test.sync.slow"], new(),
                Workshop: new() { ["test.sync.slow"] = "3000000002" });
            var bgTask = dialog.SelectProfileCore(slowPreset, true, slowClient, _ => throw new Exception("should not scan when pending"), pollIntervalMs: 20);
            ((TwoButtonDialog)App.Director.PeekState()!).Option1Button.ClickController.InvokeClicked();
            OneButtonDialog? progressDialog = null;
            for (int i = 0; i < 50; i++)
            {
                if (App.Director.PeekState() is OneButtonDialog dlg && dlg.Button.Text == "后台继续")
                {
                    progressDialog = dlg;
                    break;
                }
                await Task.Delay(10);
            }
            Check(progressDialog != null, "in-progress download exposes Continue in background button");
            progressDialog!.Button.ClickController.InvokeClicked();
            OneButtonDialog? bgSummary = null;
            for (int i = 0; i < 50; i++)
            {
                if (App.Director.PeekState() is OneButtonDialog dlg && dlg.MessageLabel.Text.Contains("下载中 1 个"))
                {
                    bgSummary = dlg;
                    break;
                }
                await Task.Delay(10);
            }
            Check(bgSummary != null, "continuing in background exits wait cleanly and shows pending summary");
            bgSummary!.Button.ClickController.InvokeClicked();
            await bgTask.WaitAsync(TimeSpan.FromSeconds(3));

            // 4d. Partial sync (Workshop installed + missing local mod) refreshes catalog with preserveDraft = true
            slowDeck.Toggle(slowDeck.All.Single(m => m.Id == localOnly.Id), true);
            var partialClient = new MockWorkshopSyncClient { Installed = { 3000000001UL } };
            var partialTask = dialog.SelectProfileCore(mixedPreset, true, partialClient, _ => Task.FromResult(BuildRefreshedDeck()), pollIntervalMs: 10);
            var partialConfirm = (TwoButtonDialog)App.Director.PeekState()!;
            Check(partialConfirm.MessageLabel.Text.Contains("test.sync.unlinked"), "partial sync prompt warns about unlinked local mods");
            partialConfirm.Option1Button.ClickController.InvokeClicked();
            OneButtonDialog? partialSummary = null;
            for (int i = 0; i < 50; i++)
            {
                if (App.Director.PeekState() is OneButtonDialog dlg && dlg.MessageLabel.Text.Contains("test.sync.unlinked"))
                {
                    partialSummary = dlg;
                    break;
                }
                await Task.Delay(15);
            }
            Check(partialSummary != null, "partial sync finishes Workshop install and reminds user about manual local mods");
            partialSummary!.Button.ClickController.InvokeClicked();
            await partialTask.WaitAsync(TimeSpan.FromSeconds(3));
            var afterPartial = (Deck)typeof(DeckDialog).GetField("deck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            Check(afterPartial.All.Any(m => m.Id == wsA.Id) && afterPartial.All.Single(m => m.Id == localOnly.Id).On,
                "partial sync reloads newly installed Workshop mods while preserving existing user draft edits");

            // 4e. Steam unavailable -> throws descriptive InvalidOperationException
            var offlineClient = new MockWorkshopSyncClient { IsAvailable = false };
            try
            {
                await dialog.SelectProfileCore(slowPreset, true, offlineClient, _ => throw new Exception("should not scan"));
                throw new Exception("Expected InvalidOperationException when Steam is unavailable");
            }
            catch (InvalidOperationException ex)
            {
                Check(ex.Message.Contains("Steam") && ex.Message.Contains("test.sync.slow"),
                    "unavailable Steam reports missing mods cleanly without subscribing");
            }
        }
        finally
        {
            App.Director.PopState(dialog);
        }
    }
}
