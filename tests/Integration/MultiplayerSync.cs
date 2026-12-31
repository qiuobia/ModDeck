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
using Halfling.Network;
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
        Check(Entry.MultiplayerPatchWarnings.Count == 0,
            $"all isolated multiplayer Harmony patch groups attach with zero degraded warnings under R2R Cosmoteer.dll (warnings: {string.Join(" | ", Entry.MultiplayerPatchWarnings)})");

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

        // 7. M1: Direct Connect YAML fallback retry on ModsIncompatible + client/host MDDK option frame exchange
        var prevRuntime = MultiplayerOptions.RuntimeProviderForTests;
        try
        {
            string optModDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(extraMod.Folder.ToString())!, "mp-opt-mod")).FullName;
            File.WriteAllText(Path.Combine(optModDir, "mod.rules"), "ID = test.mp.opts\nName = \"MP Option Mod\"\nVersion = \"1.0\"\n");
            File.WriteAllText(Path.Combine(optModDir, "moddeck.json"), """
                {
                  "restartRequired": false,
                  "options": [
                    { "key": "difficulty", "label": "Difficulty", "kind": "choice", "choices": ["normal", "hard", "brutal"], "default": "normal" },
                    { "key": "localHud", "label": "Local HUD", "kind": "bool", "default": true, "sync": false },
                    { "key": "ruleFlag", "label": "Rule Flag", "kind": "bool", "default": false, "ruleOverride": { "in": "<x.rules>", "key": "Flag" } }
                  ]
                }
                """);
            var optManifest = Options.ReadManifest(optModDir);
            var localRuntimeMod = new LoadedModRuntime("test.mp.opts", "MP Option Mod", optModDir, true, optManifest,
                new Dictionary<string, string> { ["difficulty"] = "normal", ["localHud"] = "false", ["ruleFlag"] = "false" });
            MultiplayerOptions.RuntimeProviderForTests = () => [localRuntimeMod];

            // M4 wire protocol round-trip: delta-only, Steam Base64, trailing binary frame, corrupt/oversize guards
            var hostRuntimeMod = localRuntimeMod with
            {
                EffectiveValues = new Dictionary<string, string> { ["difficulty"] = "brutal", ["localHud"] = "true", ["ruleFlag"] = "false" }
            };
            var hostSnapshot = MultiplayerOptions.BuildSnapshot([hostRuntimeMod]);
            var localSnapshot = MultiplayerOptions.BuildSnapshot([localRuntimeMod]);
            Check(hostSnapshot.Mods.Count == 1 && hostSnapshot.Mods["test.mp.opts"].Count == 1 &&
                hostSnapshot.Mods["test.mp.opts"]["difficulty"] == "brutal" &&
                !hostSnapshot.Mods["test.mp.opts"].ContainsKey("localHud") &&
                localSnapshot.Mods.Count == 1 && localSnapshot.Mods["test.mp.opts"].Count == 0 &&
                hostSnapshot.Digest != localSnapshot.Digest,
                "MultiplayerOptions delta-encodes only non-default syncable options and excludes sync=false options");

            byte[] frame = MultiplayerOptions.EncodeFrame(hostSnapshot);
            Check(MultiplayerOptions.TryDecodeFrame(frame, out var decodedFrame) && decodedFrame != null &&
                decodedFrame.Digest == hostSnapshot.Digest && decodedFrame.Mods["test.mp.opts"]["difficulty"] == "brutal",
                "MultiplayerOptions binary MDDK frame encodes and decodes losslessly");
            string steamEncoded = MultiplayerOptions.EncodeSteamMemberData(hostSnapshot);
            Check(MultiplayerOptions.DecodeSteamMemberData(steamEncoded) is { } decodedSteam &&
                decodedSteam.Digest == hostSnapshot.Digest && decodedSteam.Mods["test.mp.opts"]["difficulty"] == "brutal",
                "MultiplayerOptions Steam Lobby member-data Base64 round-trips cleanly");
            Check(!MultiplayerOptions.TryDecodeFrame([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], out _) &&
                MultiplayerOptions.DecodeSteamMemberData("not-valid-base64!!!") == null,
                "MultiplayerOptions rejects malformed binary frames and Steam payloads safely");

            // ComputeDiff catches host non-default, client non-default vs host default, skips sync=false, rejects invalid remote values
            var diffReport = MultiplayerOptions.ComputeDiff(hostSnapshot, [localRuntimeMod]);
            Check(diffReport.Diffs.Count == 1 && diffReport.Diffs[0].Spec.Key == "difficulty" &&
                diffReport.Diffs[0].LocalValue == "normal" && diffReport.Diffs[0].HostValue == "brutal" &&
                !diffReport.RequiresRestart,
                "ComputeDiff detects host non-default syncable option and computes live restart policy");
            var hostDefaultClientEdited = MultiplayerOptions.ComputeDiff(localSnapshot, [hostRuntimeMod]);
            Check(hostDefaultClientEdited.Diffs.Count == 1 && hostDefaultClientEdited.Diffs[0].LocalValue == "brutal" &&
                hostDefaultClientEdited.Diffs[0].HostValue == "normal",
                "ComputeDiff detects client non-default when host uses default value");
            var badRemoteSnapshot = new HostOptionSnapshot("bad", new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["test.mp.opts"] = new Dictionary<string, string> { ["difficulty"] = "injected_invalid_choice" }
            });
            var badReport = MultiplayerOptions.ComputeDiff(badRemoteSnapshot, [localRuntimeMod]);
            Check(badReport.Diffs.Count == 0 && badReport.InvalidEntries.Count == 1,
                "ComputeDiff safely ignores invalid remote option values outside local schema bounds");

            // M4 Lobby UI: GameItem marks option mismatch as DataIncompatible + HasIncompatibleMods=true + renders diff lines
            var optLobbyInfo = MakeInfo([workshopYamlData]);
            MultiplayerOptions.AttachHostOptions(optLobbyInfo, hostSnapshot);
            item.Update(optLobbyInfo);
            Check(!item.IsJoinable && !item.IsCompatible && item.HasIncompatibleMods,
                "R2R GameItem marks room incompatible and enables Sync Mods when syncable ModDeck options differ");
            infoBox.Children.Clear();
            item.PopulateGameInfo(infoBox);
            string[] optLabels = infoBox.Children.OfType<Label>().Select(l => l.Text ?? "").ToArray();
            Check(optLabels.Any(t => t.Contains("Difficulty") && t.Contains("normal") && t.Contains("brutal")),
                "R2R PopulateGameInfo renders human-readable Local -> Host ModDeck option diff lines");

            // M5 fallback: DataIncompatible without HostOptionSnapshot hints locally modified declarative-rule mod
            var modifiedRuleRuntime = localRuntimeMod with
            {
                EffectiveValues = new Dictionary<string, string> { ["difficulty"] = "normal", ["localHud"] = "false", ["ruleFlag"] = "true" }
            };
            MultiplayerOptions.RuntimeProviderForTests = () => [modifiedRuleRuntime];
            var hashMismatchInfo = MakeInfo([workshopYamlData], rulesHash: 0x0BADF00D);
            item.Update(hashMismatchInfo);
            infoBox.Children.Clear();
            item.PopulateGameInfo(infoBox);
            string[] fallbackLabels = infoBox.Children.OfType<Label>().Select(l => l.Text ?? "").ToArray();
            Check(fallbackLabels.Any(t => t.Contains("MP Option Mod")),
                "R2R PopulateGameInfo shows declarative-rules hash hint when DataIncompatible occurs without host snapshot");
            MultiplayerOptions.RuntimeProviderForTests = () => [localRuntimeMod];

            // M1: ConnectToCoreAsync Direct Connect YAML retry + trailing deny frame extraction
            if (App.BinarySerializer == null) App.Setters.BinarySerializer = new Halfling.Serialization.Binary.BinarySerializer();
            var binSer = App.BinarySerializer!;
            using var joinReqData = MessageData.Alloc();
            binSer.Write(joinReqData.GetWriter(), new GameJoinRequestMessage("DirectClient", ""));
            int attempts = 0;
            bool attempt1HadYaml = true, attempt2HadYaml = false, attempt1HadFrame = false;
            var dcRes = Entry.ConnectToCoreAsync((ep, payload) =>
            {
                attempts++;
                var rdr = payload!.GetReader(resetPosition: true);
                var reqMsg = binSer.Read<GameJoinRequestMessage>(rdr);
                bool hasFrame = MultiplayerOptions.TryReadTrailingFrame(rdr, out _);
                if (attempts == 1)
                {
                    attempt1HadYaml = reqMsg.Mods.Any(m => m.ID == Entry.Yaml);
                    attempt1HadFrame = hasFrame;
                    var denyData = MessageData.Alloc();
                    var denyWriter = denyData.GetWriter();
                    binSer.Write(denyWriter, GameJoinDenyReason.ModsIncompatible);
                    denyWriter.Write(Versions.MPGameVersion);
                    byte[] hFrame = MultiplayerOptions.EncodeFrame(hostSnapshot);
                    var ds = denyData.GetStream(resetPosition: false);
                    ds.Seek(0, SeekOrigin.End);
                    ds.Write(hFrame, 0, hFrame.Length);
                    ds.Position = 0;
                    var denyMsg = Message.Alloc(denyData, null, ep, null, TransmitMode.Reliable, 0);
                    denyData.Release();
                    return Task.FromResult(ConnectionResult.CreateDenied(denyMsg));
                }
                attempt2HadYaml = reqMsg.Mods.Any(m => m.ID == Entry.Yaml);
                return Task.FromResult(ConnectionResult.CreateAccepted(null!, Message.Alloc()));
            }, directEndPoint, joinReqData, new Entry.JoinContext(null, fromLobby: false)).GetAwaiter().GetResult();
            Check(attempts == 2 && !attempt1HadYaml && attempt1HadFrame && attempt2HadYaml &&
                dcRes.Response == ConnectionResponse.Accepted &&
                MultiplayerOptions.TryTakeRecentDeniedHostOptions(directEndPoint) is { } capturedDenied &&
                capturedDenied.Digest == hostSnapshot.Digest,
                "M1 Direct Connect retries once with local YAML on ModsIncompatible and extracts host MDDK frame from deny");
            dcRes.Message?.Release();

            // M1 guard: Lobby join or WrongPassword must NOT retry
            int nonRetryCalls = 0;
            using var wrongPassData = MessageData.Alloc();
            binSer.Write(wrongPassData.GetWriter(), new GameJoinRequestMessage("DirectClient", ""));
            var wrongPassRes = Entry.ConnectToCoreAsync((ep, _) =>
            {
                nonRetryCalls++;
                var denyData = MessageData.Alloc();
                var denyWriter = denyData.GetWriter();
                binSer.Write(denyWriter, GameJoinDenyReason.IncorrectPassword);
                denyWriter.Write(Versions.MPGameVersion);
                var denyMsg = Message.Alloc(denyData, null, ep, null, TransmitMode.Reliable, 0);
                denyData.Release();
                return Task.FromResult(ConnectionResult.CreateDenied(denyMsg));
            }, directEndPoint, wrongPassData, new Entry.JoinContext(null, fromLobby: false)).GetAwaiter().GetResult();
            Check(nonRetryCalls == 1 && wrongPassRes.Response == ConnectionResponse.Denied,
                "M1 Direct Connect does not retry on non-ModsIncompatible denial");
            wrongPassRes.Message?.Release();

            // M2: AdjustHostLobbyMods includes YAML when hosting another gameplay DLL mod, omits when none
            var loadedModsField = typeof(Assets).GetField("<LoadedMods>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var prevLoadedMods = loadedModsField.GetValue(assets);
            string dllModDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(extraMod.Folder.ToString())!, "host-dll-mod")).FullName;
            File.WriteAllText(Path.Combine(dllModDir, "mod.rules"), "ID = test.host.dll\nName = \"Host DLL Mod\"\nVersion = \"1.0\"\n");
            File.Copy(typeof(Test).Assembly.Location, Path.Combine(dllModDir, "host_plugin.dll"));
            var dllModInfo = new ModInfo(new AbsolutePath(dllModDir), ModInstallSource.User, null,
                new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(Path.Combine(dllModDir, "mod.rules"))), false);
            var dllModData = new ModData(dllModInfo);
            try
            {
                var emptyHostInfo = MakeInfo([]);
                gameplayMods.Clear();
                loadedModsField.SetValue(assets, new Dictionary<ModData, AbsolutePath>());
                Entry.AdjustHostLobbyMods(ref emptyHostInfo);
                Check(!emptyHostInfo.Mods.Any(m => m.ID == Entry.Yaml),
                    "M2 host with no other gameplay DLL mods keeps YAML omitted from broadcast");

                var dllHostInfo = MakeInfo([dllModData]);
                gameplayMods.Add(dllModData);
                loadedModsField.SetValue(assets, new Dictionary<ModData, AbsolutePath> { [dllModData] = dllModInfo.Folder });
                Entry.AdjustHostLobbyMods(ref dllHostInfo);
                Check(dllHostInfo.Mods.Any(m => m.ID == Entry.Yaml),
                    "M2 host running another gameplay DLL mod includes YAML in broadcast for vanilla teammates");
            }
            finally
            {
                gameplayMods.Clear();
                loadedModsField.SetValue(assets, prevLoadedMods);
            }

            // 8. P0#1: Direct Connect does NOT double-release deny Message, and CancelAllConnectionRequests aborts Attempt 2
            using (var relReqData = MessageData.Alloc())
            {
                binSer.Write(relReqData.GetWriter(), new GameJoinRequestMessage("DirectClient", ""));
                int relAttempts = 0;
                Message? attempt1DenyMsg = null;
                bool denyAliveBeforeRetry = false;
                var relRes = Entry.ConnectToCoreAsync((ep, payload) =>
                {
                    relAttempts++;
                    if (relAttempts == 1)
                    {
                        var denyData = MessageData.Alloc();
                        var denyWriter = denyData.GetWriter();
                        binSer.Write(denyWriter, GameJoinDenyReason.ModsIncompatible);
                        denyWriter.Write(Versions.MPGameVersion);
                        var denyMsg = Message.Alloc(denyData, null, ep, null, TransmitMode.Reliable, 0);
                        denyData.Release();
                        attempt1DenyMsg = denyMsg;
                        return Task.FromResult(ConnectionResult.CreateDenied(denyMsg));
                    }
                    // Simulate NetworkMessenger.ProcessConnectionDenyMessage releasing denyMsg once after TCS SetResult
                    denyAliveBeforeRetry = attempt1DenyMsg?.Data != null;
                    attempt1DenyMsg?.Release();
                    return Task.FromResult(ConnectionResult.CreateAccepted(null!, Message.Alloc()));
                }, directEndPoint, relReqData, new Entry.JoinContext(null, fromLobby: false)).GetAwaiter().GetResult();
                Check(relAttempts == 2 && denyAliveBeforeRetry && attempt1DenyMsg?.Data == null &&
                    relRes.Response == ConnectionResponse.Accepted,
                    "P0#1 Direct Connect retry avoids double-releasing deny Message owned by NetworkMessenger");
                relRes.Message?.Release();
            }

            using (var cancelReqData = MessageData.Alloc())
            {
                binSer.Write(cancelReqData.GetWriter(), new GameJoinRequestMessage("DirectClient", ""));
                int cancelAttempts = 0;
                Message? cancelDenyMsg = null;
                var cancelRes = Entry.ConnectToCoreAsync((ep, _) =>
                {
                    cancelAttempts++;
                    var denyData = MessageData.Alloc();
                    var denyWriter = denyData.GetWriter();
                    binSer.Write(denyWriter, GameJoinDenyReason.ModsIncompatible);
                    denyWriter.Write(Versions.MPGameVersion);
                    cancelDenyMsg = Message.Alloc(denyData, null, ep, null, TransmitMode.Reliable, 0);
                    denyData.Release();
                    Entry.RecordJoinCancelEpoch();
                    return Task.FromResult(ConnectionResult.CreateDenied(cancelDenyMsg));
                }, directEndPoint, cancelReqData, new Entry.JoinContext(null, fromLobby: false)).GetAwaiter().GetResult();
                cancelDenyMsg?.Release();
                Check(cancelAttempts == 1 && cancelRes.Response == ConnectionResponse.Canceled,
                    "P0#1 CancelAllConnectionRequests during Direct Connect Attempt 1 aborts Attempt 2 cleanly");
            }

            // 9. P0#2: Boot-frozen restartRequired values ignore unapplied disk edits ("Save Later"),
            //    while ModDeckApi.NotifyChanged updates ONLY live (restartRequired: false) options.
            string freezeRoot = Path.Combine(Path.GetDirectoryName(extraMod.Folder.ToString())!, "mp-freeze-root");
            string freezeModDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(extraMod.Folder.ToString())!, "mp-freeze-mod")).FullName;
            string freezeRules = Path.Combine(freezeModDir, "mod.rules");
            File.WriteAllText(freezeRules, "ID = test.mp.freeze\nName = \"Freeze Mod\"\nVersion = \"1.0\"\nModifiesGameplay = true\n");
            File.WriteAllText(Path.Combine(freezeModDir, "moddeck.json"), """
                {
                  "options": [
                    { "key": "bootRule", "kind": "bool", "default": false, "restartRequired": true },
                    { "key": "liveSetting", "kind": "choice", "choices": ["a", "b"], "default": "a", "restartRequired": false }
                  ]
                }
                """);
            var freezeModInfo = new ModInfo(new AbsolutePath(freezeModDir), ModInstallSource.User, null,
                new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(freezeRules)), false);
            var freezeModData = new ModData(freezeModInfo);
            var prevApiRoot = ModDeckApi.ConfiguredRoot;
            var prevLoadedModsFreeze = loadedModsField.GetValue(assets);
            try
            {
                ModDeckApi.ConfigureForTests(freezeRoot, locked: false);
                MultiplayerOptions.RuntimeProviderForTests = null;
                MultiplayerOptions.ResetRuntimeStateForTests();
                gameplayMods.Clear();
                gameplayMods.Add(freezeModData);
                loadedModsField.SetValue(assets, new Dictionary<ModData, AbsolutePath> { [freezeModData] = freezeModInfo.Folder });
                Options.Write(freezeRoot, "test.mp.freeze", new() { ["bootRule"] = "false", ["liveSetting"] = "a" });
                MultiplayerOptions.RecordBootModValues("test.mp.freeze", new Dictionary<string, string>
                {
                    ["bootRule"] = "false",
                    ["liveSetting"] = "a"
                });
                var snapBoot = MultiplayerOptions.CaptureLocalSnapshot();
                Check(snapBoot.Mods.ContainsKey("test.mp.freeze") && snapBoot.Mods["test.mp.freeze"].Count == 0,
                    "P0#2 initial boot snapshot captures running gameplay mod defaults");

                // Simulate "Save & Restart Later" writing new disk values without restarting
                Options.Write(freezeRoot, "test.mp.freeze", new() { ["bootRule"] = "true", ["liveSetting"] = "b" });
                var snapAfterDiskEdit = MultiplayerOptions.CaptureLocalSnapshot();
                Check(snapAfterDiskEdit.Mods["test.mp.freeze"].Count == 0 && snapAfterDiskEdit.Digest == snapBoot.Digest,
                    "P0#2 unapplied disk edits do not leak into running multiplayer option snapshot");

                // Simulate ModDeckApi.Changed live apply: updates only restartRequired=false option
                ModDeckApi.NotifyChanged("test.mp.freeze", new Dictionary<string, string>
                {
                    ["bootRule"] = "true",
                    ["liveSetting"] = "b"
                });
                var snapAfterLive = MultiplayerOptions.CaptureLocalSnapshot();
                Check(snapAfterLive.Mods["test.mp.freeze"].Count == 1 &&
                    snapAfterLive.Mods["test.mp.freeze"]["liveSetting"] == "b" &&
                    !snapAfterLive.Mods["test.mp.freeze"].ContainsKey("bootRule"),
                    "P0#2 ModDeckApi.Changed updates live option while keeping restartRequired option frozen at boot value");
            }
            finally
            {
                gameplayMods.Clear();
                loadedModsField.SetValue(assets, prevLoadedModsFreeze);
                ModDeckApi.ConfigureForTests(prevApiRoot, locked: false);
                MultiplayerOptions.ResetRuntimeStateForTests();
                MultiplayerOptions.RuntimeProviderForTests = () => [localRuntimeMod];
            }

            // 10. P0#3: ModifiesGameplay=false isolation + HostOptionsDigestMatches real peer check + transitive inactive when exclusion
            var clientOnlyMod = localRuntimeMod with { Id = "test.client.only", Name = "Client Only", ModifiesGameplay = false };
            var clientOnlySnap = MultiplayerOptions.BuildSnapshot([clientOnlyMod]);
            Check(clientOnlySnap.Mods.Count == 0 && clientOnlySnap.Digest == "",
                "P0#3 ModifiesGameplay=false mod (even with rule actions) is excluded from multiplayer snapshots");

            MultiplayerOptions.RuntimeProviderForTests = () => [hostRuntimeMod];
            Check(MultiplayerOptions.HostOptionsDigestMatches(hostSnapshot) &&
                !MultiplayerOptions.HostOptionsDigestMatches(localSnapshot) &&
                !MultiplayerOptions.HostOptionsDigestMatches(new HostOptionSnapshot("", new Dictionary<string, IReadOnlyDictionary<string, string>>())) &&
                MultiplayerOptions.HostOptionsDigestMatches(new HostOptionSnapshot("other", new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    ["test.mp.opts"] = new Dictionary<string, string> { ["difficulty"] = "brutal" },
                    ["client.extra.ui"] = new Dictionary<string, string> { ["theme"] = "dark" }
                })),
                "P0#3 HostOptionsDigestMatches validates client gameplay options while ignoring extra client-only mods");

            MultiplayerOptions.RuntimeProviderForTests = () => [clientOnlyMod];
            Check(MultiplayerOptions.HostOptionsDigestMatches(hostSnapshot),
                "P0#3 HostOptionsDigestMatches allows peers when host has zero syncable gameplay mods");

            string whenModDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(extraMod.Folder.ToString())!, "mp-when-mod")).FullName;
            File.WriteAllText(Path.Combine(whenModDir, "moddeck.json"), """
                {
                  "restartRequired": false,
                  "options": [
                    { "key": "linearMode", "kind": "choice", "choices": ["zero", "linear"], "default": "zero" },
                    { "key": "linearDragPercent", "kind": "number", "min": 5, "max": 100, "step": 5, "default": 40, "when": { "linearMode": "linear" } },
                    { "key": "dragBoost", "kind": "bool", "default": false, "when": { "linearDragPercent": 20 } }
                  ]
                }
                """);
            var whenManifest = Options.ReadManifest(whenModDir);
            var hostWhenOff = new LoadedModRuntime("test.mp.when", "When Mod", whenModDir, true, whenManifest,
                new Dictionary<string, string> { ["linearMode"] = "zero", ["linearDragPercent"] = "20", ["dragBoost"] = "true" });
            var clientWhenOff = hostWhenOff with
            {
                EffectiveValues = new Dictionary<string, string> { ["linearMode"] = "zero", ["linearDragPercent"] = "60", ["dragBoost"] = "false" }
            };
            var hostWhenOffSnap = MultiplayerOptions.BuildSnapshot([hostWhenOff]);
            var clientWhenOffSnap = MultiplayerOptions.BuildSnapshot([clientWhenOff]);
            MultiplayerOptions.RuntimeProviderForTests = () => [hostWhenOff];
            Check(hostWhenOffSnap.Digest == clientWhenOffSnap.Digest &&
                hostWhenOffSnap.Mods["test.mp.when"].Count == 0 &&
                !MultiplayerOptions.ComputeDiff(hostWhenOffSnap, [clientWhenOff]).HasDiffs &&
                MultiplayerOptions.HostOptionsDigestMatches(clientWhenOffSnap),
                "P0#3 transitively inactive when-gated options are excluded from digest, diff, and host join check");

            var hostWhenOn = hostWhenOff with
            {
                EffectiveValues = new Dictionary<string, string> { ["linearMode"] = "linear", ["linearDragPercent"] = "20", ["dragBoost"] = "true" }
            };
            var clientWhenOn = hostWhenOff with
            {
                EffectiveValues = new Dictionary<string, string> { ["linearMode"] = "linear", ["linearDragPercent"] = "20", ["dragBoost"] = "false" }
            };
            var hostWhenOnSnap = MultiplayerOptions.BuildSnapshot([hostWhenOn]);
            var clientWhenOnSnap = MultiplayerOptions.BuildSnapshot([clientWhenOn]);
            var whenOnDiff = MultiplayerOptions.ComputeDiff(hostWhenOnSnap, [clientWhenOn]);
            MultiplayerOptions.RuntimeProviderForTests = () => [hostWhenOn];
            Check(whenOnDiff.Diffs.Count == 1 && whenOnDiff.Diffs[0].Spec.Key == "dragBoost" &&
                !MultiplayerOptions.HostOptionsDigestMatches(clientWhenOnSnap),
                "P0#3 transitively active when-chain option diffs and fails host digest match when values differ");
            MultiplayerOptions.RuntimeProviderForTests = () => [localRuntimeMod];

            // 11. P0#4 + P1#4: Real R2R GameListBox outer event flow (Select, Update, Sync button, DoubleClick) + RefreshSyncButton + Replay non-hijack
            if (App.Preferences == null) App.Setters.Preferences = new Halfling.Application.AppPreferences();
            var dummySprite = new Sprite(rules.Menus.SettingsIcon, Color.White, Halfling.Geometry.Vector2.Zero, Halfling.Geometry.Rect.Zero);
            rules.Menus.SearchIcon ??= rules.Menus.SettingsIcon;
            rules.Menus.Spinner ??= dummySprite;
            rules.Menus.LatencyLevels ??=
            [
                new LatencyLevel
                {
                    MaxLatency = Time.PositiveInfinity,
                    Sprite = dummySprite
                }
            ];
            var glRoomInfo = MakeInfo([workshopYamlData], ep: new IPEndPoint(IPAddress.Loopback, 35870));
            MultiplayerOptions.AttachHostOptions(glRoomInfo, hostSnapshot);
            var glProvider = new StubLobbyProvider([glRoomInfo]);
            var gameListBox = new GameListBox(glProvider);
            var glItem = gameListBox._gamesBox.Children.Single();
            glItem.IsSelected = true;
            Check(!glItem.IsJoinable && gameListBox._syncBtn.SelfActive && !gameListBox._joinBtn.SelfActive,
                "P0#4 R2R GameListBox.OnGameSelected enables Sync Mods button for ModDeck option mismatch");
            ((ListDataSource<LobbyGameInfo>)glProvider.Games).TriggerUpdate(0);
            Check(gameListBox._syncBtn.SelfActive && !gameListBox._joinBtn.SelfActive,
                "P0#4 R2R GameListBox.OnGamesUpdated preserves Sync Mods button for ModDeck option mismatch");

            ModsSyncDialog? pushedByBtn = null;
            try
            {
                gameListBox._syncBtn.ClickController.InvokeClicked();
                pushedByBtn = App.Director.PeekState() as ModsSyncDialog;
                bool hasBtnCtx = pushedByBtn != null &&
                    Entry.SyncDialogContexts.TryGetValue(pushedByBtn, out var btnCtx) &&
                    btnCtx.HostOptions?.Digest == hostSnapshot.Digest;
                pushedByBtn?.RefreshSyncButton();
                Check(hasBtnCtx && pushedByBtn!._syncBtn != null && pushedByBtn._syncBtn.SelfInputActive,
                    "P0#4 OnSyncModsClicked attaches HostSyncContext and RefreshSyncButton keeps Sync enabled for option-only diffs");
            }
            finally
            {
                if (pushedByBtn != null && App.Director.PeekState() == pushedByBtn)
                    App.Director.PopState(pushedByBtn);
            }

            ModsSyncDialog? pushedByDbl = null;
            try
            {
                glItem.ClickController.InvokeDoubleClicked();
                pushedByDbl = App.Director.PeekState() as ModsSyncDialog;
                bool hasDblCtx = pushedByDbl != null &&
                    Entry.SyncDialogContexts.TryGetValue(pushedByDbl, out var dblCtx) &&
                    dblCtx.HostOptions?.Digest == hostSnapshot.Digest;
                Check(hasDblCtx,
                    "P0#4 GameItem DoubleClicked opens ModsSyncDialog with HostSyncContext under R2R");
            }
            finally
            {
                if (pushedByDbl != null && App.Director.PeekState() == pushedByDbl)
                    App.Director.PopState(pushedByDbl);
            }

            var replaySyncDialog = new ModsSyncDialog([extraData], ModsSyncDialog.ModsSyncMode.SyncWithHost, allowSkip: true);
            Check(!Entry.SyncDialogContexts.TryGetValue(replaySyncDialog, out _),
                "P1#4 direct Replay ModsSyncDialog without lobby context is not hijacked into ModDeck host sync");

            // 12. P0#5: LAN 1165B MTU enforcement + BroadcastLobbyProvider.OnGameUpdateReceived Prefix zero-flicker
            var lanChannel = new StubLanChannel();
            using (var smallLanData = MessageData.Alloc())
            {
                smallLanData.GetWriter().Write(new byte[100]);
                Entry.SendLanGameUpdateWithOptions(lanChannel, smallLanData, TransmitMode.UnreliableUnordered, 0, null);
                Check(lanChannel.LastSentBytes != null &&
                    lanChannel.LastSentBytes.Length > 100 &&
                    lanChannel.LastSentBytes.Length <= MultiplayerOptions.MaxLanBroadcastPayloadBytes,
                    "P0#5 LAN broadcast appends MDDK option frame when within 1165B UDP MTU budget");
            }
            using (var tightLanData = MessageData.Alloc())
            {
                tightLanData.GetWriter().Write(new byte[1145]);
                Entry.SendLanGameUpdateWithOptions(lanChannel, tightLanData, TransmitMode.UnreliableUnordered, 0, null);
                Check(lanChannel.LastSentBytes != null &&
                    lanChannel.LastSentBytes.Length == 1145 &&
                    lanChannel.LastSentBytes.Length <= MultiplayerOptions.MaxLanBroadcastPayloadBytes,
                    "P0#5 LAN broadcast omits oversize compressed MDDK frame to stay within 1165B UDP MTU");
            }
            using (var hugeLanData = MessageData.Alloc())
            {
                hugeLanData.GetWriter().Write(new byte[1160]);
                Entry.SendLanGameUpdateWithOptions(lanChannel, hugeLanData, TransmitMode.UnreliableUnordered, 0, null);
                Check(lanChannel.LastSentBytes != null &&
                    lanChannel.LastSentBytes.Length == 1160 &&
                    lanChannel.LastSentBytes.Length <= MultiplayerOptions.MaxLanBroadcastPayloadBytes,
                    "P0#5 LAN broadcast skips frame when remaining MTU budget is smaller than frame header");
            }

            var lanEp = new IPEndPoint(IPAddress.Loopback, 35875);
            var lanProvider = (BroadcastLobbyProvider)RuntimeHelpers.GetUninitializedObject(typeof(BroadcastLobbyProvider));
            typeof(BroadcastLobbyProvider).GetField("_subscriptions", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(lanProvider, LobbySubscriptions.Games);
            var lanGames = new ListDataSource<LobbyGameInfo>();
            typeof(BroadcastLobbyProvider).GetField("_games", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(lanProvider, lanGames);
            typeof(BroadcastLobbyProvider).GetField("_lastRemoteGameUpdateTimes", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(lanProvider, new Dictionary<EndPoint, Time>());
            int lanAdded = 0, lanUpdated = 0;
            bool seenOnAdd = false, seenOnUpdate = false;
            lanGames.DataRangeAdded += (_, _) =>
            {
                lanAdded++;
                seenOnAdd = MultiplayerOptions.TryGetHostOptions(lanGames[0], out var s) && s?.Digest == hostSnapshot.Digest;
            };
            lanGames.DataRangeUpdated += (_, _) =>
            {
                lanUpdated++;
                seenOnUpdate = MultiplayerOptions.TryGetHostOptions(lanGames[0], out var s) && s?.Digest == hostSnapshot.Digest;
            };
            var onLanRecv = AccessTools.DeclaredMethod(typeof(BroadcastLobbyProvider), "OnGameUpdateReceived")!;
            var lanRoomInfo = MakeInfo([workshopYamlData]);
            for (int pkt = 0; pkt < 2; pkt++)
            {
                using var realPktData = MessageData.Alloc();
                var rpw = realPktData.GetWriter();
                rpw.Write(true);
                binSer.Write(rpw, lanRoomInfo);
                var rs = realPktData.GetStream(resetPosition: false);
                rs.Seek(0, SeekOrigin.End);
                rs.Write(frame, 0, frame.Length);
                rs.Position = 0;
                var lanMsg = Message.Alloc(realPktData, null, lanEp, null, TransmitMode.UnreliableUnordered, 0);
                try { onLanRecv.Invoke(lanProvider, [null, new MessageReceivedEventArgs(lanMsg, false)]); }
                finally { lanMsg.Release(); }
            }
            Check(lanAdded == 1 && lanUpdated == 1 && seenOnAdd && seenOnUpdate,
                "P0#5 LAN OnGameUpdateReceived Prefix registers host options before DataRangeAdded/Updated with zero flicker");
            MultiplayerOptions.ClearLanEndpointOptions();

            // 13. P1#1 Ban priority + P1#3 InvalidEntries top display, wire DoS caps, SanitizeDisplayValue, and TryTake removal
            var bannedEp = new IPEndPoint(IPAddress.Parse("127.0.0.42"), 35880);
            string bannedKey = bannedEp.GetUniquePlayerKey();
            var dummyConnType = typeof(NetworkMessenger).GetNestedType("InternalRemoteConnection", BindingFlags.NonPublic)!;
            var dummyConn = (RemoteConnection)RuntimeHelpers.GetUninitializedObject(dummyConnType);
            var endHostJoinCheck = typeof(Entry).GetMethod("EndHostJoinCheck", BindingFlags.Static | BindingFlags.NonPublic)!;
            MultiplayerOptions.RuntimeProviderForTests = () => [hostRuntimeMod];
            try
            {
                Settings.BannedPlayers.Add(bannedKey);
                using var banReqData = MessageData.Alloc();
                binSer.Write(banReqData.GetWriter(), new GameJoinRequestMessage("BannedPeer", ""));
                byte[] clientFrame = MultiplayerOptions.EncodeFrame(localSnapshot);
                var bs = banReqData.GetStream(resetPosition: false);
                bs.Seek(0, SeekOrigin.End);
                bs.Write(clientFrame, 0, clientFrame.Length);
                bs.Position = 0;
                var banReqMsg = Message.Alloc(banReqData, null, bannedEp, null, TransmitMode.Reliable, 0);
                try
                {
                    bool banDenied = false;
                    var banArgs = new ConnectionRequestedEventArgs(dummyConn, banReqMsg, _ => { }, _ => banDenied = true);
                    bool allowStockForBanned = Entry.BeginHostJoinCheck(banArgs, out bool prevBanState);
                    endHostJoinCheck.Invoke(null, [null, prevBanState]);
                    Check(allowStockForBanned && !banDenied,
                        "P1#1 BeginHostJoinCheck yields to stock Ban check before option check (banned peers get Banned and no snapshot)");

                    Settings.BannedPlayers.Remove(bannedKey);
                    bool unbannedDenied = false;
                    GameJoinDenyReason? unbannedReason = null;
                    bool unbannedHasHostFrame = false;
                    var unbannedArgs = new ConnectionRequestedEventArgs(dummyConn, banReqMsg, _ => { }, denyMsgData =>
                    {
                        unbannedDenied = true;
                        if (denyMsgData != null)
                        {
                            var dr = denyMsgData.GetReader(resetPosition: true);
                            unbannedReason = binSer.Read<GameJoinDenyReason>(dr);
                            _ = dr.ReadString();
                            unbannedHasHostFrame = MultiplayerOptions.TryReadTrailingFrame(dr, out var snap) &&
                                snap?.Digest == hostSnapshot.Digest;
                        }
                    });
                    bool allowStockForUnbanned = Entry.BeginHostJoinCheck(unbannedArgs, out bool prevUnbanState);
                    endHostJoinCheck.Invoke(null, [null, prevUnbanState]);
                    Check(!allowStockForUnbanned && unbannedDenied &&
                        unbannedReason == GameJoinDenyReason.DataIncompatible && unbannedHasHostFrame,
                        "P1#1 unbanned peer with mismatched ModDeck options is denied with DataIncompatible and host snapshot");
                }
                finally { banReqMsg.Release(); }
            }
            finally
            {
                Settings.BannedPlayers.Remove(bannedKey);
                MultiplayerOptions.RuntimeProviderForTests = () => [localRuntimeMod];
            }

            // P1#3 InvalidEntries surfaces in HasSyncableOptionDiff and top of PopulateGameInfo
            var badLobbyInfo = MakeInfo([workshopYamlData]);
            MultiplayerOptions.AttachHostOptions(badLobbyInfo, badRemoteSnapshot);
            Check(MultiplayerOptions.HasSyncableOptionDiff(badLobbyInfo),
                "P1#3 HasSyncableOptionDiff returns true when remote snapshot contains schema-invalid option entries");
            item.Update(badLobbyInfo);
            infoBox.Children.Clear();
            item.PopulateGameInfo(infoBox);
            string[] badLabels = infoBox.Children.OfType<Label>().Select(l => l.Text ?? "").ToArray();
            int invalidHeaderIdx = Array.FindIndex(badLabels, t => t == L10n.T("ui.mp.optionInvalidHeader"));
            int hostLabelIdx = Array.FindIndex(badLabels, t => t.Contains("HostPlayer", StringComparison.Ordinal));
            Check(invalidHeaderIdx >= 0 && hostLabelIdx > invalidHeaderIdx &&
                badLabels.Any(t => t.Contains("MP Option Mod.difficulty", StringComparison.Ordinal)),
                "P1#3 PopulateGameInfo renders invalid host option entries near the top above regular room metadata");

            string sanitized = MultiplayerOptions.SanitizeDisplayValue("a\nb\rc\t" + new string('x', 80), 32);
            Check(sanitized.Length == 33 && sanitized.EndsWith('…') &&
                !sanitized.Contains('\n') && !sanitized.Contains('\r') && !sanitized.Contains('\t'),
                "P1#3 SanitizeDisplayValue strips control chars/newlines and truncates long text safely");

            static byte[] BuildRawWireFrame(string json)
            {
                byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(json);
                using var ms = new MemoryStream();
                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    gz.Write(utf8, 0, utf8.Length);
                byte[] gzBytes = ms.ToArray();
                byte[] raw = new byte[9 + gzBytes.Length];
                raw[0] = (byte)'M'; raw[1] = (byte)'D'; raw[2] = (byte)'D'; raw[3] = (byte)'K'; raw[4] = 1;
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(5, 4), gzBytes.Length);
                Buffer.BlockCopy(gzBytes, 0, raw, 9, gzBytes.Length);
                return raw;
            }
            Check(!MultiplayerOptions.TryDecodeFrame(BuildRawWireFrame("{\"v\":1,\"h\":\"zzzz\",\"o\":{}}"), out _) &&
                !MultiplayerOptions.TryDecodeFrame(BuildRawWireFrame("{\"v\":1,\"h\":\"" + new string('a', 40) + "\",\"o\":{}}"), out _) &&
                !MultiplayerOptions.TryDecodeFrame(BuildRawWireFrame("{\"v\":1,\"h\":\"abcd\",\"o\":{\"m\":{\"k\":\"" + new string('x', 1500) + "\"}}}"), out _),
                "P1#3 TryDecodeFrame rejects non-hex/oversize digest and oversize option value (>1024 chars)");

            MultiplayerOptions.RecordDeniedHostOptions(directEndPoint, hostSnapshot);
            Check(MultiplayerOptions.TryTakeRecentDeniedHostOptions(directEndPoint)?.Digest == hostSnapshot.Digest &&
                MultiplayerOptions.TryTakeRecentDeniedHostOptions(directEndPoint) == null,
                "TryTakeRecentDeniedHostOptions consumes and removes the entry on first take");
        }
        finally
        {
            MultiplayerOptions.RuntimeProviderForTests = prevRuntime;
        }
    }

    private sealed class StubLanChannel : IChannel
    {
        public byte[]? LastSentBytes { get; private set; }
        public int QueuedMessageCount => 0;
        public bool IsOpen => true;
        public IEnumerable<Connection> Connections => [];
#pragma warning disable CS0067
        public event EventHandler<MessageReceivedEventArgs> MessageReceived = delegate { };
        public event EventHandler<EventArgs> MessageEnqueued = delegate { };
        public event EventHandler<EventArgs> MessageDequeued = delegate { };
        public event EventHandler<EventArgs> Closed = delegate { };
#pragma warning restore CS0067
        public void Close() { }
        public void Dispose() { }
        public void SendMessage(MessageData data, TransmitMode mode = TransmitMode.Reliable, byte streamIndex = 0, Predicate<MessengerID>? connectionFilter = null) =>
            LastSentBytes = data.ToBytes();
        public void SendMessageTo(MessageData data, Connection connection, TransmitMode mode = TransmitMode.Reliable, byte streamIndex = 0) =>
            LastSentBytes = data.ToBytes();
        public Message DequeueMessage() => throw new NotSupportedException();
        public int GetIdealMessageLength(TransmitMode mode) => MultiplayerOptions.MaxLanBroadcastPayloadBytes;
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
        public Task<Time?> EstimatePing(EndPoint endPoint) => Task.FromResult<Time?>(null);
    }

    private sealed class MockWorkshopSyncClient : IWorkshopSyncClient
    {
        private readonly object gate = new();
        public bool IsAvailable { get; set; } = true;
        public Dictionary<ulong, string> Titles { get; } = new();
        public HashSet<ulong> Installed { get; } = new();
        public HashSet<ulong> FailSubscribe { get; } = new();
        public List<ulong> SubscribedCalls { get; } = [];
        public List<ulong> DownloadCalls { get; } = [];
        public int SubscribeDelayMs { get; set; }
        public Action<ulong, MockWorkshopSyncClient>? OnStartDownload { get; set; }
        public Func<ulong, bool>? IsDownloadingOrPendingHook { get; set; }
        private readonly List<Action<ulong>> callbacks = [];
        private readonly List<Action<ulong, string>> failCallbacks = [];

        public Task<Dictionary<ulong, string>> QueryTitlesAsync(IReadOnlyList<ulong> workshopIds, CancellationToken token) =>
            Task.FromResult(workshopIds.Where(Titles.ContainsKey).Distinct().ToDictionary(id => id, id => Titles[id]));

        public async Task<bool> SubscribeAsync(ulong workshopId, CancellationToken token)
        {
            lock (gate) SubscribedCalls.Add(workshopId);
            if (SubscribeDelayMs > 0) await Task.Delay(SubscribeDelayMs, token);
            lock (gate) return !FailSubscribe.Contains(workshopId);
        }

        public bool IsInstalled(ulong workshopId) { lock (gate) return Installed.Contains(workshopId); }

        public bool IsDownloadingOrPending(ulong workshopId) => IsDownloadingOrPendingHook?.Invoke(workshopId) ?? true;

        public bool StartDownload(ulong workshopId)
        {
            lock (gate) DownloadCalls.Add(workshopId);
            OnStartDownload?.Invoke(workshopId, this);
            return true;
        }

        public IDisposable OnItemInstalled(Action<ulong> callback)
        {
            lock (gate) callbacks.Add(callback);
            return new CallbackHandle<Action<ulong>>(gate, callbacks, callback);
        }

        public IDisposable OnDownloadFailed(Action<ulong, string> callback)
        {
            lock (gate) failCallbacks.Add(callback);
            return new CallbackHandle<Action<ulong, string>>(gate, failCallbacks, callback);
        }

        public void CompleteInstall(ulong workshopId)
        {
            Action<ulong>[] snapshot;
            lock (gate)
            {
                Installed.Add(workshopId);
                snapshot = callbacks.ToArray();
            }
            foreach (var cb in snapshot) cb(workshopId);
        }

        public void FailDownload(ulong workshopId, string reason)
        {
            Action<ulong, string>[] snapshot;
            lock (gate) snapshot = failCallbacks.ToArray();
            foreach (var cb in snapshot) cb(workshopId, reason);
        }

        private sealed class CallbackHandle<T>(object gate, List<T> list, T cb) : IDisposable
        {
            public void Dispose() { lock (gate) list.Remove(cb); }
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

            // 4b. Confirm subscribe & download -> ItemInstalled_t completes -> reloads catalog & auto-applies preset + non-blocking banner!
            T DField<T>(string name) => (T)typeof(DeckDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            var bannerDock = DField<SimpleBox>("bannerDock");
            var bannerLabel = DField<Label>("bannerLabel");
            var bannerAction = DField<Button>("bannerActionButton");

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
            await syncTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive && bannerLabel.Text.Contains("已同步"),
                "preset sync completes after ItemInstalled callback and displays non-blocking completion banner without modal");

            var currentDeck = DField<Deck>("deck");
            var syncedMod = currentDeck.All.Single(m => m.Id == wsA.Id);
            Check(client.SubscribedCalls.SequenceEqual([3000000001UL]) && client.DownloadCalls.SequenceEqual([3000000001UL]) &&
                currentDeck.Active == saved.Name && syncedMod.On && syncedMod.Values["mode"] == "b",
                "preset sync subscribes, downloads, refreshes catalog and auto-applies both mods and options");

            // 4c. Background continuation: slow download + user clicks "后台继续" -> returns cleanly with non-blocking banner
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
            await bgTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive && bannerLabel.Text.Contains("下载中 1 个"),
                "continuing in background exits wait cleanly and shows non-blocking pending banner without modal");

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

            // 5. M3: Subscribe timeout and waitToken cancellation during slow SubscribeAsync + pre-flight validation
            var hangClient = new MockWorkshopSyncClient { SubscribeDelayMs = 5_000 };
            using var cancelWait = new CancellationTokenSource(40);
            var cancelledSub = await PresetSync.SyncAsync([new("test.hang", 3000000099UL)], hangClient, null,
                cancelWait.Token, CancellationToken.None, pollIntervalMs: 10, subscribeTimeoutMs: 10_000);
            Check(cancelledSub.Pending == 1 && cancelledSub.Failed == 0,
                "M3 waitToken cancels hanging SubscribeAsync cleanly as Pending");

            var timeoutRes = await PresetSync.SyncAsync([new("test.timeout", 3000000098UL)], hangClient, null,
                CancellationToken.None, CancellationToken.None, pollIntervalMs: 10, subscribeTimeoutMs: 40);
            Check(timeoutRes.Failed == 1, "M3 subscribeTimeoutMs fails hung SubscribeAsync promptly");

            var dupCopy1 = MakeMod("dup1", "test.dup.mod", false);
            var dupCopy2 = MakeMod("dup2", "test.dup.mod", false, workshop: "3000000077");
            var dupDeck = new Deck(root, [new Mod(manager, true), dupCopy1, dupCopy2], [manager.Folder]);
            var dupPreset = new Profile("冲突样板", [manager.Id, "test.dup.mod", "test.missing.ws"], new(),
                Workshop: new() { ["test.missing.ws"] = "3000000088" });
            Expect<InvalidDataException>(() => dupDeck.ValidateInstalledPresetEntries(dupPreset),
                "M3 ValidateInstalledPresetEntries rejects ambiguous duplicate copy before starting Workshop downloads");

            // 6. M6: SyncWithHostCoreAsync stages host mods + applies confirmed host options + shows non-blocking summary banner
            string hostOptDir = Directory.CreateDirectory(Path.Combine(area, "Local", "host-opt")).FullName;
            File.WriteAllText(Path.Combine(hostOptDir, "mod.rules"), "ID = test.host.opt\nName = \"Host Opt Mod\"\nVersion = \"1.0\"\n");
            File.WriteAllText(Path.Combine(hostOptDir, "moddeck.json"), """{"options":[{"key":"rate","label":"Rate","kind":"number","min":1,"max":10,"step":1,"default":1}]}""");
            var hostOptInfo = new ModInfo(new AbsolutePath(hostOptDir), ModInstallSource.User, null,
                new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(Path.Combine(hostOptDir, "mod.rules"))), false);
            var hostOptMod = new Mod(hostOptInfo, root, true, true);
            var hostSyncDeck = new Deck(root, [new Mod(manager, true), hostOptMod, new Mod(localOnly, true)],
                [manager.Folder, hostOptMod.Folder, localOnly.Folder]);
            typeof(DeckDialog).GetField("deck", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, hostSyncDeck);
            var hostSnap = new HostOptionSnapshot("h1", new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["test.host.opt"] = new Dictionary<string, string> { ["rate"] = "8" }
            });
            var hostCtx = new HostSyncContext([new ModData(hostOptInfo)], null, hostSnap);
            var hostSyncTask = dialog.SyncWithHostCoreAsync(hostCtx, [], [new ModData(localOnly.Info)],
                new MockWorkshopSyncClient(), _ => Task.FromResult(hostSyncDeck), pollIntervalMs: 10);
            var optConfirm = (TwoButtonDialog)App.Director.PeekState()!;
            Check(optConfirm.MessageLabel.Text.Contains("Rate") && optConfirm.MessageLabel.Text.Contains("8"),
                "M6 host sync asks user to confirm differing ModDeck host options");
            optConfirm.Option1Button.ClickController.InvokeClicked();
            await hostSyncTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive && bannerLabel.Text.Contains("房主同步方案"),
                "M6 host sync presents non-blocking staged summary banner without follow-up modal");
            Check(!hostSyncDeck.All.Single(m => m.Id == localOnly.Id).On &&
                hostSyncDeck.All.Single(m => m.Id == "test.host.opt").Values["rate"] == "8" &&
                hostSyncDeck.All.Single(m => m.Id == Entry.Id).On,
                "M6 host sync disables extra mod, stages host option value, and keeps pinned ModDeck enabled");

            // 7a. Wave 4 P0: Progress dialog repaints via progress.RootWidget.BeforeFrameInput even while DeckDialog.Input() is suspended
            var twoWsTargets = new WorkshopTarget[] { new("test.prog.a", 3000000201UL), new("test.prog.b", 3000000202UL) };
            var progClient = new MockWorkshopSyncClient();
            var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            progClient.OnStartDownload = (id, mock) =>
            {
                if (id == 3000000201UL) _ = Task.Run(async () => { await firstRelease.Task; mock.CompleteInstall(id); });
                else _ = Task.Run(async () => { await secondRelease.Task; mock.CompleteInstall(id); });
            };
            var runSyncDlgMethod = typeof(DeckDialog).GetMethod("RunWorkshopSyncDialogAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var progTask = (Task<PresetSyncResult>)runSyncDlgMethod.Invoke(dialog, [twoWsTargets, progClient, 10, 5_000, 30_000])!;
            OneButtonDialog? progModal = null;
            for (int i = 0; i < 40 && progModal == null; i++)
            {
                progModal = App.Director.PeekState() as OneButtonDialog;
                if (progModal == null) await Task.Delay(10);
            }
            Check(progModal != null && progModal.MessageLabel.Text.Contains("0/2"),
                "Wave 4 progress modal starts at (0/2)");
            firstRelease.TrySetResult();
            bool sawOneOfTwo = false;
            for (int i = 0; i < 80; i++)
            {
                // Drive ONLY progress modal input (NEVER dialog.Input()) to match real top-of-stack Halfling Director behavior!
                progModal!.Input();
                if (progModal.MessageLabel.Text.Contains("1/2"))
                {
                    sawOneOfTwo = true;
                    break;
                }
                await Task.Delay(10);
            }
            secondRelease.TrySetResult();
            var progRes = await progTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(sawOneOfTwo && progRes.Installed == 2 && App.Director.PeekState() == dialog,
                "Wave 4 progress dialog updates (0/2) -> (1/2) on its own frame input and pops cleanly on completion");

            // 7b. Wave 4 P0: >6 Workshop items continue subscribing & downloading in background after waitToken cancellation
            var eightTargets = Enumerable.Range(1, 8)
                .Select(i => new WorkshopTarget($"test.bg.{i}", 3000000300UL + (ulong)i))
                .ToArray();
            var eightClient = new MockWorkshopSyncClient { SubscribeDelayMs = 40 };
            using var eightWait = new CancellationTokenSource(25);
            var eightRes = await PresetSync.SyncAsync(eightTargets, eightClient, null,
                eightWait.Token, CancellationToken.None, pollIntervalMs: 10, subscribeTimeoutMs: 5_000);
            Check(eightRes.Backgrounded && eightRes.EffectivePendingIds.Count == 8,
                "Wave 4 >6 Workshop sync exits foreground promptly on Continue in background with accurate PendingIds");
            for (int i = 0; i < 80 && eightClient.DownloadCalls.Count < 8; i++)
                await Task.Delay(20);
            Check(eightClient.SubscribedCalls.Distinct().Count() == 8 && eightClient.DownloadCalls.Distinct().Count() == 8,
                "Wave 4 background subscribe pump still subscribes and starts downloads for all 8 (>6) items");

            // 7c. Wave 4 P0: TrackBackgroundDownloads tracks ONLY EffectivePendingIds + notifies via non-blocking bg-sync-ready banner
            var pendingField = typeof(DeckDialog).GetField("pendingBackgroundDownloads", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pendingSet = (HashSet<ulong>)pendingField.GetValue(dialog)!;
            pendingSet.Clear();
            dialog.DismissBanner(invokeCallback: false);
            var trackMethod = typeof(DeckDialog).GetMethod("TrackBackgroundDownloads", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var onBgInstalled = typeof(DeckDialog).GetMethod("OnBackgroundWorkshopModInstalled", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var onBgFailed = typeof(DeckDialog).GetMethod("OnBackgroundWorkshopModFailed", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var trackClient = new MockWorkshopSyncClient { Installed = { 3000000401UL } };
            // 3 targets: 401 installed, 402 failed, 403 pending -> only 403 is in EffectivePendingIds
            trackMethod.Invoke(dialog, [new PresetSyncResult(2, 1, 1, 1, true, [3000000403UL]), trackClient]);
            Check(pendingSet.Count == 1 && pendingSet.Contains(3000000403UL),
                "Wave 4 TrackBackgroundDownloads tracks only EffectivePendingIds (excluding installed/failed items)");
            onBgInstalled.Invoke(dialog, [3000000403UL]);
            dialog.Input();
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive &&
                DField<string?>("bannerKey") == "bg-sync-ready" &&
                bannerAction.SelfActive && bannerAction.Text == L10n.T("ui.lists.menu.reloadMods"),
                "Wave 4 background completion shows sticky non-blocking banner with Refresh action instead of modal");
            dialog.DismissBanner(invokeCallback: false);

            // Late failure alone cleans pending set without falsely showing ready banner
            trackMethod.Invoke(dialog, [new PresetSyncResult(1, 0, 1, 0, true, [3000000404UL]), trackClient]);
            onBgFailed.Invoke(dialog, [3000000404UL]);
            dialog.Input();
            Check(pendingSet.Count == 0 && !bannerDock.SelfActive,
                "Wave 4 OnBackgroundWorkshopModFailed removes failed item without false download-complete notification");

            // 7d. Wave 4 P1: OnDownloadFailed marks failed immediately; stallTimeoutMs retries StartDownload once then fails
            var failDlClient = new MockWorkshopSyncClient();
            failDlClient.OnStartDownload = (id, mock) => _ = Task.Run(async () =>
            {
                await Task.Delay(15);
                mock.FailDownload(id, "k_EResultIOFailure");
            });
            var failDlRes = await PresetSync.SyncAsync([new("test.dl.fail", 3000000501UL)], failDlClient, null,
                CancellationToken.None, CancellationToken.None, pollIntervalMs: 10, subscribeTimeoutMs: 5_000, stallTimeoutMs: 5_000);
            Check(failDlRes.Failed == 1 && failDlRes.Pending == 0,
                "Wave 4 OnDownloadFailed terminates failed Workshop download immediately instead of hanging");

            var stallClient = new MockWorkshopSyncClient { IsDownloadingOrPendingHook = _ => false };
            var stallRes = await PresetSync.SyncAsync([new("test.dl.stall", 3000000502UL)], stallClient, null,
                CancellationToken.None, CancellationToken.None, pollIntervalMs: 10, subscribeTimeoutMs: 5_000, stallTimeoutMs: 60);
            Check(stallRes.Failed == 1 && stallClient.DownloadCalls.Count == 2,
                "Wave 4 stallTimeoutMs retries DownloadItem once then fails stalled download cleanly");

            // 7e. Wave 4 P1: Host sync versionMismatch detection + live fast-path (apply & close with zero second modal) + SanitizeDisplayValue
            string liveHostDir = Directory.CreateDirectory(Path.Combine(area, "Local", "host-live-opt")).FullName;
            File.WriteAllText(Path.Combine(liveHostDir, "mod.rules"), "ID = test.host.live\nName = \"Live Host Mod\"\nVersion = \"1.0\"\n");
            File.WriteAllText(Path.Combine(liveHostDir, "moddeck.json"), """{"restartRequired":false,"options":[{"key":"tag","label":"Tag","kind":"text","default":"clean"}]}""");
            var liveHostInfo = new ModInfo(new AbsolutePath(liveHostDir), ModInstallSource.User, null,
                new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(Path.Combine(liveHostDir, "mod.rules"))), false);

            // Version mismatch check: local has v1.0, host asks for v2.0 (no SteamID) -> banner reports versionMismatch (not missing)
            string liveHostV2Dir = Directory.CreateDirectory(Path.Combine(area, "Local", "host-live-opt-v2")).FullName;
            File.WriteAllText(Path.Combine(liveHostV2Dir, "mod.rules"), "ID = test.host.live\nName = \"Live Host Mod\"\nVersion = \"2.0\"\n");
            var liveHostInfoV2 = new ModInfo(new AbsolutePath(liveHostV2Dir), ModInstallSource.User, null,
                new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(Path.Combine(liveHostV2Dir, "mod.rules"))), false);
            var mismatchDeck = new Deck(root, [new Mod(manager, true), new Mod(liveHostInfo, root, false, true)], [manager.Folder]);
            typeof(DeckDialog).GetField("deck", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, mismatchDeck);
            var hostV2Data = new ModData(liveHostInfoV2);
            dialog.DismissBanner(invokeCallback: false);
            await dialog.SyncWithHostCoreAsync(new HostSyncContext([hostV2Data], null, null), [hostV2Data], [],
                new MockWorkshopSyncClient(), _ => Task.FromResult(mismatchDeck), pollIntervalMs: 10);
            Check(App.Director.PeekState() == dialog && bannerDock.SelfActive &&
                bannerLabel.Text.Contains("版本与房主不一致") && bannerLabel.Text.Contains("Live Host Mod"),
                "Wave 4 host sync surfaces local-vs-host versionMismatch clearly in non-blocking banner");

            // Live fast-path + SanitizeDisplayValue + suppressOnboarding on fresh dialog
            var liveFastDeck = new Deck(root, [new Mod(manager, true), new Mod(liveHostInfo, root, true, true)],
                [manager.Folder, liveHostInfo.Folder]);
            var liveDlg = new DeckDialog(liveFastDeck);
            _ = App.Director.PushState(liveDlg);
            try
            {
                string dirtyHostValue = "line1\nline2\t" + new string('Z', 100);
                var liveSnap = new HostOptionSnapshot("h-live", new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    ["test.host.live"] = new Dictionary<string, string> { ["tag"] = dirtyHostValue }
                });
                int applyCalls = 0;
                bool applyRestartArg = true;
                var liveSyncTask = liveDlg.SyncWithHostCoreAsync(
                    new HostSyncContext([new ModData(liveHostInfo)], null, liveSnap),
                    [], [],
                    new MockWorkshopSyncClient(),
                    _ => Task.FromResult(liveFastDeck),
                    pollIntervalMs: 10,
                    applyGame: (_, _, restart) => { applyCalls++; applyRestartArg = restart; });
                var liveAsk = App.Director.PeekState() as TwoButtonDialog;
                Check(liveAsk != null &&
                    liveAsk.Option1Button.Text == L10n.T("ui.mp.syncOptionsApplyAndReturn") &&
                    !liveAsk.MessageLabel.Text.Contains("line1\nline2") &&
                    liveAsk.MessageLabel.Text.Contains("line1 line2"),
                    "Wave 4 live-only host sync uses Apply & return button and sanitizes multiline/long host option values");
                liveAsk!.Option1Button.ClickController.InvokeClicked();
                await liveSyncTask.WaitAsync(TimeSpan.FromSeconds(3));
                Check(applyCalls == 1 && !applyRestartArg && !App.Director.ContainsState(liveDlg) && App.Director.PeekState() == dialog,
                    "Wave 4 live-only host sync applies live, pops DeckDialog, and shows zero follow-up modal");
            }
            finally
            {
                App.Director.TryPopState(liveDlg);
            }

            // suppressOnboarding prevents first-open banner during host sync auto-open
            string onboardRoot = Path.Combine(area, "suppress-onboard-root");
            var onboardDlg = new DeckDialog(new Deck(onboardRoot), loading: true);
            _ = App.Director.PushState(onboardDlg);
            try
            {
                var onboardBanner = (SimpleBox)typeof(DeckDialog).GetField("bannerDock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(onboardDlg)!;
                onboardDlg.LoadCatalog(_ => Task.FromResult(new Deck(onboardRoot, [new Mod(manager, true)], [manager.Folder]))).GetAwaiter().GetResult();
                Check(!onboardBanner.SelfActive && !File.Exists(Path.Combine(onboardRoot, "original-ui-hint.seen")),
                    "LoadCatalog without ShowFirstOpenHint does not show onboarding banner or consume first-open marker");
            }
            finally
            {
                App.Director.TryPopState(onboardDlg);
            }
        }
        finally
        {
            App.Director.PopState(dialog);
        }
    }
}
