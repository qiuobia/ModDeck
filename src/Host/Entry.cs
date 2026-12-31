using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer;
using Cosmoteer.Data;
using Cosmoteer.Gui;
using Cosmoteer.Gui.Multiplayer;
using Cosmoteer.Multiplayer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.Graphics.Text;
using Halfling.Gui;
using Halfling.Logging;
using Halfling.Network;
using Halfling.ObjectText;
using HarmonyLib;
using Steamworks;

namespace ModDeck;

internal sealed record HostSyncContext(
    IReadOnlyCollection<ModData> HostMods,
    LobbyGameInfo? LobbyInfo,
    HostOptionSnapshot? HostOptions);

internal static class Entry
{
    internal const string Id = "moddeck.manager";
    internal const string Yaml = "radistmorse.modloader";
    internal const string YamlWorkshopId = "3577650065";
    internal static string? ClientLoaderFolder { get; private set; }
    internal static string? ClientLoaderVersion { get; private set; }
    internal static ModData? ClientLoaderModData { get; private set; }
    internal static string Root => Path.Combine(Paths.RootSavePath.ToString(), "ModDeck");
    internal static IReadOnlyList<string> MultiplayerPatchWarnings => multiplayerWarnings;

    private static bool installed;
    private static readonly List<string> multiplayerWarnings = [];
    private static readonly FieldInfo? LobbyProviderField = AccessTools.Field(typeof(LobbyScreen), "_lobbyProvider");
    private static readonly FieldInfo? SteamLobbyConnField = AccessTools.Field(typeof(SteamLobbyProvider), "_connection");
    private static readonly FieldInfo? SteamGamesByIdField = AccessTools.Field(typeof(SteamLobbyProvider), "_gamesByID");
    private static readonly FieldInfo? SteamGamesListField = AccessTools.Field(typeof(SteamLobbyProvider), "_games");
    private static readonly PropertyInfo? SteamConnLobbyIdProp = AccessTools.Property(
        typeof(SteamLobbyProvider).Assembly.GetType("Cosmoteer.Steamworks.SteamLobbyConnection"), "LobbyID");
    private static FieldInfo? doubleClickItemField;

    private static int cancelAllEpoch;
    private static readonly AsyncLocal<JoinContext?> pendingJoin = new();
    private static readonly AsyncLocal<bool> inHostJoinCheck = new();
    private static readonly AsyncLocal<LobbyGameInfo?> syncingLobbyInfo = new();
    internal static readonly ConditionalWeakTable<ModsSyncDialog, HostSyncContext> SyncDialogContexts = new();

    internal sealed class JoinContext(ModData? loader, bool fromLobby)
    {
        public ModData? Loader = loader;
        public bool FromLobby = fromLobby;
        public bool LoaderInjected;
    }

    // Called by Yet Another Mod Loader, once the library has been trusted by the player.
    public static void AssemblyLoadInitializer()
    {
        if (installed) return;
        try
        {
            ModDeckApi.ConfigureHost(Root);
            InstallMenus();
        }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.entry.initFailed", e)); }
    }

    internal static void InstallMenus()
    {
        if (installed) return;
        GameLanguage.Initialize();
        MultiplayerOptions.InitializeLiveTracking();
        var harmony = new Harmony(Id);
        var prefix = new HarmonyMethod(typeof(Entry), nameof(Open));
        foreach (var type in new[] { typeof(TitleScreen), typeof(LobbyScreen) })
        {
            var click = AccessTools.DeclaredMethod(type, "OnModsClicked", [typeof(object), typeof(EventArgs)]);
            if (click != null) harmony.Patch(click, prefix: prefix);
            else Logger.Log("[ModDeck] " + L10n.T("log.entry.missingMenuEntry", type.Name));
        }
        installed = true;
        try
        {
            var ready = AccessTools.DeclaredMethod(typeof(TitleScreen), "Pushed")
                ?? throw new MissingMethodException(typeof(TitleScreen).FullName, "Pushed");
            harmony.Patch(ready, postfix: new HarmonyMethod(typeof(CatalogCache), nameof(CatalogCache.PreloadGame)));
        }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.entry.preloadHookFailed", e)); }
        try
        {
            var load = AccessTools.DeclaredMethod(typeof(ModInfo), nameof(ModInfo.ApplyPreLoadMods))
                ?? throw new MissingMethodException(typeof(ModInfo).FullName, nameof(ModInfo.ApplyPreLoadMods));
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(Entry), nameof(ApplyDeclarativeRules)));
        }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.entry.rulesHookFailed", e)); }

        InstallMultiplayerCompatibility(harmony);
    }

    // Assets registers gameplay metadata immediately after ApplyPreLoadMods returns.
    // At this point the loader has already added any custom rule actions.
    internal static void ClassifyLoader(ModInfo __instance)
    {
        if (__instance.ID != Yaml) return;
        ClientLoaderFolder = null;
        ClientLoaderVersion = null;
        ClientLoaderModData = null;
        if (__instance.Actions is { Count: > 0 }) return;
        __instance.ModifiesGameplay = false;
        ClientLoaderFolder = __instance.Folder.ToString();
        ClientLoaderVersion = __instance.Version ?? "";
        ClientLoaderModData = new ModData(__instance);
    }

    // Single combined ApplyPreLoadMods postfix (keeps method name for integration contract):
    // classifies YAML as client-only first, then applies declarative rules and freezes boot options.
    internal static void ApplyDeclarativeRules(ModInfo __instance, OTFile rulesFile)
    {
        try { ClassifyLoader(__instance); }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.entry.keepYamlMetadata", e)); }
        DeclarativeRules.Apply(__instance, rulesFile, ModDeckApi.ConfiguredRoot ?? Root);
    }

    private static void PatchGroup(string groupName, Action install)
    {
        try { install(); }
        catch (Exception e)
        {
            string detail = e.InnerException?.Message ?? e.Message;
            string msg = $"{groupName}: {detail}";
            multiplayerWarnings.Add(msg);
            Logger.Log($"[ModDeck] Multiplayer patch group '{groupName}' degraded: {e}");
        }
    }

    private static void InstallMultiplayerCompatibility(Harmony harmony)
    {
        multiplayerWarnings.Clear();

        // 1. Client join request + Direct Connect automatic YAML-only fallback + deny option-frame capture + cancel guard
        PatchGroup("Join", () =>
        {
            var join = AccessTools.Method(typeof(LobbyScreen), "JoinGame",
                [typeof(EndPoint), typeof(bool), typeof(bool)]);
            if (join == null) throw new MissingMethodException(typeof(LobbyScreen).FullName, "JoinGame");
            harmony.Patch(join,
                prefix: new HarmonyMethod(typeof(Entry), nameof(PrepareJoin)),
                finalizer: new HarmonyMethod(typeof(Entry), nameof(CleanupJoin)));

            var request = AccessTools.Constructor(typeof(GameJoinRequestMessage), [typeof(string), typeof(string)]);
            if (request == null) throw new MissingMethodException(typeof(GameJoinRequestMessage).FullName, ".ctor");
            harmony.Patch(request, postfix: new HarmonyMethod(typeof(Entry), nameof(AddLoaderToJoinRequest)));

            var joinMoveNext = AccessTools.AsyncMoveNext(join);
            if (joinMoveNext != null)
                harmony.Patch(joinMoveNext, transpiler: new HarmonyMethod(typeof(Entry), nameof(PatchJoinGameConnect)));

            var cancelAll = AccessTools.Method(typeof(NetworkMessenger), nameof(NetworkMessenger.CancelAllConnectionRequests), Type.EmptyTypes);
            if (cancelAll != null)
                harmony.Patch(cancelAll, prefix: new HarmonyMethod(typeof(Entry), nameof(RecordJoinCancelEpoch)));
        });

        // 2. Host join verification + ban priority + option digest check + deny frame attachment + smart host broadcast
        PatchGroup("Host", () =>
        {
            var hostJoin = AccessTools.DeclaredMethod(typeof(GameSetupScreen), "OnJoinRequested");
            if (hostJoin == null) throw new MissingMethodException(typeof(GameSetupScreen).FullName, "OnJoinRequested");
            harmony.Patch(hostJoin,
                prefix: new HarmonyMethod(typeof(Entry), nameof(BeginHostJoinCheck)),
                finalizer: new HarmonyMethod(typeof(Entry), nameof(EndHostJoinCheck)),
                transpiler: new HarmonyMethod(typeof(Entry), nameof(UseRestrictedLoaderCompatibility)));

            var deny = AccessTools.Method(typeof(ConnectionRequestedEventArgs), nameof(ConnectionRequestedEventArgs.Deny),
                [typeof(MessageData)]);
            if (deny != null)
                harmony.Patch(deny, prefix: new HarmonyMethod(typeof(Entry), nameof(AttachHostOptionsToDeny)));

            var createInfo = AccessTools.DeclaredMethod(typeof(GameSetupScreen), nameof(GameSetupScreen.CreateLobbyGameInfo));
            if (createInfo != null)
                harmony.Patch(createInfo, postfix: new HarmonyMethod(typeof(Entry), nameof(AdjustHostLobbyMods)));
        });

        // 3. Lobby browser display, incompatible reasons, RulesHash+options check, and R2R-safe Sync button enablement
        PatchGroup("LobbyDisplay", () =>
        {
            var item = typeof(GameListBox).GetNestedType("GameItem", BindingFlags.NonPublic)
                ?? throw new MissingMemberException(typeof(GameListBox).FullName, "GameItem");
            var reasons = AccessTools.Method(item, "GetIncompatibleReasons", [typeof(LobbyGameInfo)]);
            var reasonsMoveNext = reasons == null ? null : AccessTools.EnumeratorMoveNext(reasons);
            if (reasonsMoveNext == null) throw new MissingMemberException(item.FullName, "GetIncompatibleReasons.MoveNext");
            harmony.Patch(reasonsMoveNext, transpiler: new HarmonyMethod(typeof(Entry), nameof(PatchIncompatibleReasonsMoveNext)));

            var reasonsText = AccessTools.Method(item, "GetIncompatibleReasonsText", Type.EmptyTypes);
            var reasonsTextMoveNext = reasonsText == null ? null : AccessTools.EnumeratorMoveNext(reasonsText);
            if (reasonsTextMoveNext == null) throw new MissingMemberException(item.FullName, "GetIncompatibleReasonsText.MoveNext");
            harmony.Patch(reasonsTextMoveNext, transpiler: new HarmonyMethod(typeof(Entry), nameof(UseCompatibleModContains)));

            var hasIncompatible = AccessTools.PropertyGetter(item, "HasIncompatibleMods");
            if (hasIncompatible == null) throw new MissingMemberException(item.FullName, "HasIncompatibleMods");
            harmony.Patch(hasIncompatible,
                postfix: new HarmonyMethod(typeof(Entry), nameof(IncludeOptionMismatchInSyncCheck)),
                transpiler: new HarmonyMethod(typeof(Entry), nameof(UseRestrictedLoaderCompatibility)));

            var populate = AccessTools.Method(item, "PopulateGameInfo", [typeof(ScrollBox)]);
            if (populate != null)
                harmony.Patch(populate, postfix: new HarmonyMethod(typeof(Entry), nameof(AppendLobbyOptionDiagnostics)));

            // Patch non-inlined outer GameListBox event handlers so Crossgen2 R2R inlining of
            // GameItem.get_HasIncompatibleMods or SynchronizeModsWith can never bypass option sync UI.
            var refreshSyncBtn = new HarmonyMethod(typeof(Entry), nameof(RefreshGameListSyncButtons));
            var onSelected = AccessTools.DeclaredMethod(typeof(GameListBox), "OnGameSelected");
            if (onSelected != null) harmony.Patch(onSelected, postfix: refreshSyncBtn);
            var onUpdated = AccessTools.DeclaredMethod(typeof(GameListBox), "OnGamesUpdated");
            if (onUpdated != null) harmony.Patch(onUpdated, postfix: refreshSyncBtn);

            var doubleClickHandler = FindGameItemDoubleClickHandler(item, out var itemField);
            if (doubleClickHandler == null || itemField == null)
                throw new MissingMethodException(typeof(GameListBox).FullName, "OnGamesAdded.DoubleClicked");
            doubleClickItemField = itemField;
            harmony.Patch(doubleClickHandler, prefix: new HarmonyMethod(typeof(Entry), nameof(InterceptGameItemDoubleClick)));
        });

        // 4. Option transport sidechannels (Steam Lobby member data + LAN UDP MTU-bounded trailing frame)
        PatchGroup("OptionTransport", () =>
        {
            var steamSet = AccessTools.DeclaredMethod(typeof(SteamLobbyProvider), nameof(SteamLobbyProvider.SetLocalLobbyGameInfo));
            if (steamSet != null)
                harmony.Patch(steamSet, postfix: new HarmonyMethod(typeof(Entry), nameof(PublishSteamModDeckOptions)));
            var steamUpdate = AccessTools.DeclaredMethod(typeof(SteamLobbyProvider), "OnPlayerGameInfoUpdate", [typeof(CSteamID)]);
            if (steamUpdate != null)
                harmony.Patch(steamUpdate, postfix: new HarmonyMethod(typeof(Entry), nameof(ReceiveSteamModDeckOptions)));

            var lanSend = AccessTools.DeclaredMethod(typeof(BroadcastLobbyProvider), "SendGameUpdate", [typeof(LobbyGameInfo)]);
            if (lanSend != null)
                harmony.Patch(lanSend, transpiler: new HarmonyMethod(typeof(Entry), nameof(PatchLanSendGameUpdate)));
            var lanRecv = AccessTools.DeclaredMethod(typeof(BroadcastLobbyProvider), "OnGameUpdateReceived");
            if (lanRecv != null)
                harmony.Patch(lanRecv, prefix: new HarmonyMethod(typeof(Entry), nameof(PreReceiveLanModDeckOptions)));
            var lanDisable = AccessTools.DeclaredMethod(typeof(BroadcastLobbyProvider), nameof(BroadcastLobbyProvider.DisableAndClear));
            if (lanDisable != null)
                harmony.Patch(lanDisable, postfix: new HarmonyMethod(typeof(Entry), nameof(ClearLanModDeckOptions)));
        });

        // 5. ModsSyncDialog YAML filtering + ModDeck unified sync flow (mods + options + DLL trust + auto-backup)
        PatchGroup("SyncDialog", () =>
        {
            var syncWith = AccessTools.DeclaredMethod(typeof(GameListBox), "SynchronizeModsWith", [typeof(LobbyGameInfo)]);
            if (syncWith != null)
                harmony.Patch(syncWith,
                    prefix: new HarmonyMethod(typeof(Entry), nameof(BeginSyncModsWith)),
                    finalizer: new HarmonyMethod(typeof(Entry), nameof(EndSyncModsWith)));

            var onSyncModsClicked = AccessTools.DeclaredMethod(typeof(GameListBox), "OnSyncModsClicked");
            if (onSyncModsClicked != null)
                harmony.Patch(onSyncModsClicked,
                    prefix: new HarmonyMethod(typeof(Entry), nameof(BeginSyncModsFromSelected)),
                    finalizer: new HarmonyMethod(typeof(Entry), nameof(EndSyncModsWith)));

            var syncDialog = AccessTools.Constructor(typeof(ModsSyncDialog),
                [typeof(IReadOnlyCollection<ModData>), typeof(ModsSyncDialog.ModsSyncMode), typeof(bool)]);
            if (syncDialog == null) throw new MissingMethodException(typeof(ModsSyncDialog).FullName, ".ctor");
            harmony.Patch(syncDialog,
                prefix: new HarmonyMethod(typeof(Entry), nameof(FilterLoaderFromSyncDialog)),
                postfix: new HarmonyMethod(typeof(Entry), nameof(AttachSyncDialogContext)));

            var refreshSyncButton = AccessTools.DeclaredMethod(typeof(ModsSyncDialog), "RefreshSyncButton");
            if (refreshSyncButton != null)
                harmony.Patch(refreshSyncButton, postfix: new HarmonyMethod(typeof(Entry), nameof(KeepSyncButtonEnabledForOptions)));

            var onSync = AccessTools.DeclaredMethod(typeof(ModsSyncDialog), "OnSyncClicked");
            if (onSync != null)
                harmony.Patch(onSync, prefix: new HarmonyMethod(typeof(Entry), nameof(RedirectSyncToModDeck)));
        });

        // 6. Replay loading YAML compatibility
        PatchGroup("Replay", () =>
        {
            var loadReplay = AccessTools.DeclaredMethod(typeof(GameSetupScreen), "OnLoadReplayClicked");
            var loadReplayMoveNext = loadReplay == null ? null : AccessTools.AsyncMoveNext(loadReplay);
            if (loadReplayMoveNext == null) throw new MissingMethodException(typeof(GameSetupScreen).FullName, "OnLoadReplayClicked.MoveNext");
            harmony.Patch(loadReplayMoveNext, transpiler: new HarmonyMethod(typeof(Entry), nameof(UseRestrictedLoaderCompatibility)));
        });
    }

    private static MethodInfo? FindGameItemDoubleClickHandler(Type gameItemType, out FieldInfo? itemField)
    {
        itemField = null;
        var onGamesAdded = AccessTools.DeclaredMethod(typeof(GameListBox), "OnGamesAdded");
        if (onGamesAdded == null) return null;
        foreach (var ins in PatchProcessor.GetOriginalInstructions(onGamesAdded))
        {
            if (ins.opcode != OpCodes.Ldftn || ins.operand is not MethodInfo method) continue;
            var ps = method.GetParameters();
            if (ps.Length != 2 || ps[0].ParameterType != typeof(object) || ps[1].ParameterType != typeof(EventArgs))
                continue;
            var field = method.DeclaringType?.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(f => f.FieldType == gameItemType);
            if (field != null)
            {
                itemField = field;
                return method;
            }
        }
        return null;
    }

    internal static void RecordJoinCancelEpoch() => Interlocked.Increment(ref cancelAllEpoch);

    // Use the current lobby entry when available; direct connect has FromLobby == false so
    // ConnectToWithCompatibility can safely perform one YAML-only fallback retry if denied with ModsIncompatible.
    private static void PrepareJoin(LobbyScreen __instance, EndPoint endPoint, out JoinContext? __state)
    {
        __state = pendingJoin.Value;
        LobbyGameInfo? info = FindLobbyInfo(__instance, endPoint);
        ModData? loader = null;
        if (ClientLoaderVersion != null && info != null)
            loader = info.Mods.FirstOrDefault(IsLoaderMod);
        pendingJoin.Value = new JoinContext(loader, fromLobby: info != null);
    }

    private static Exception? CleanupJoin(Exception? __exception, JoinContext? __state)
    {
        pendingJoin.Value = __state;
        return __exception;
    }

    private static void AddLoaderToJoinRequest(GameJoinRequestMessage __instance)
    {
        if (pendingJoin.Value is not { Loader: { } loader } context) return;
        context.Loader = null;
        if (ClientLoaderVersion == null) return;
        if (!__instance.Mods.Any(IsLoaderMod))
        {
            __instance.Mods.Add(loader);
            context.LoaderInjected = true;
        }
    }

    internal static Task<ConnectionResult> ConnectToWithCompatibility(NetworkMessenger messenger, EndPoint endPoint, MessageData? data) =>
        ConnectToCoreAsync(
            (ep, payload) => messenger.ConnectTo(ep, payload),
            endPoint,
            data,
            pendingJoin.Value);

    internal static async Task<ConnectionResult> ConnectToCoreAsync(
        Func<EndPoint, MessageData?, Task<ConnectionResult>> send,
        EndPoint endPoint,
        MessageData? data,
        JoinContext? context)
    {
        int startCancelEpoch = Volatile.Read(ref cancelAllEpoch);
        byte[]? originalBytes = null;
        if (data != null)
        {
            originalBytes = data.ToBytes();
            AppendLocalOptionsFrame(data);
        }

        var result = await send(endPoint, data);
        if (result.Response != ConnectionResponse.Denied) return result;

        var (reason, hostOptions) = InspectDenyMessage(result.Message?.Data);
        if (hostOptions != null) MultiplayerOptions.RecordDeniedHostOptions(endPoint, hostOptions);

        // M1: On Direct Connect (no lobby broadcast), if denied with ModsIncompatible and we have a client-only
        // YAML loader that was not sent on attempt 1, retry once with local YAML ModData attached.
        bool canRetryWithYaml = reason == GameJoinDenyReason.ModsIncompatible &&
            context is { FromLobby: false, LoaderInjected: false } &&
            ClientLoaderModData != null &&
            originalBytes is { Length: > 0 };
        if (!canRetryWithYaml) return result;
        if (Volatile.Read(ref cancelAllEpoch) != startCancelEpoch) return ConnectionResult.CreateCanceled();

        using var retryData = MessageData.Alloc();
        try
        {
            using var readStream = new MemoryStream(originalBytes!, writable: false);
            using var reader = new BinaryReader(readStream);
            var msg = App.BinarySerializer.Read<GameJoinRequestMessage>(reader);
            if (msg.Mods.Any(IsLoaderMod)) return result;
            msg.Mods.Add(ClientLoaderModData!);
            App.BinarySerializer.Write(retryData.GetWriter(), msg);
            AppendLocalOptionsFrame(retryData);
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] Direct connect YAML fallback skipped: " + e.Message);
            return result;
        }

        if (Volatile.Read(ref cancelAllEpoch) != startCancelEpoch) return ConnectionResult.CreateCanceled();
        // Do NOT call result.Message?.Release(): NetworkMessenger.ProcessConnectionDenyMessage
        // already releases the deny Message right after completing the pending connection TCS.
        var retryResult = await send(endPoint, retryData);
        if (retryResult.Response == ConnectionResponse.Denied)
        {
            var (_, retryHostOpts) = InspectDenyMessage(retryResult.Message?.Data);
            if (retryHostOpts != null) MultiplayerOptions.RecordDeniedHostOptions(endPoint, retryHostOpts);
        }
        return retryResult;
    }

    private static (GameJoinDenyReason? Reason, HostOptionSnapshot? HostOptions) InspectDenyMessage(MessageData? data)
    {
        if (data == null || data.Length <= 0) return (null, null);
        try
        {
            var reader = data.GetReader(resetPosition: true);
            var reason = App.BinarySerializer.Read<GameJoinDenyReason>(reader);
            if (reader.BaseStream.Length - reader.BaseStream.Position > 0) _ = reader.ReadString();
            MultiplayerOptions.TryReadTrailingFrame(reader, out var hostOpts);
            data.GetStream(resetPosition: true);
            return (reason, hostOpts);
        }
        catch
        {
            try { data.GetStream(resetPosition: true); } catch { }
            return (null, null);
        }
    }

    internal static void AppendLocalOptionsFrame(MessageData data, int? maxFrameBytes = null)
    {
        try
        {
            byte[] frame;
            if (maxFrameBytes.HasValue)
            {
                int maxCompressed = maxFrameBytes.Value - MultiplayerOptions.FrameHeaderBytes;
                if (maxCompressed <= 0) return;
                frame = MultiplayerOptions.CaptureLocalWireFrame(maxCompressed);
            }
            else
            {
                frame = MultiplayerOptions.CaptureLocalWireFrame();
            }
            if (frame.Length == 0) return;
            var stream = data.GetStream(resetPosition: false);
            stream.Seek(0, SeekOrigin.End);
            stream.Write(frame, 0, frame.Length);
            stream.Position = 0;
        }
        catch { }
    }

    internal static void SendLanGameUpdateWithOptions(IChannel channel, MessageData data, TransmitMode mode, byte streamIndex, Predicate<MessengerID>? connectionFilter)
    {
        int budget = MultiplayerOptions.MaxLanBroadcastPayloadBytes - data.Length;
        if (budget > MultiplayerOptions.FrameHeaderBytes)
            AppendLocalOptionsFrame(data, maxFrameBytes: budget);
        else
            MultiplayerOptions.LogLanBudgetExceededOnce(data.Length, budget);
        channel.SendMessage(data, mode, streamIndex, connectionFilter);
    }

    internal static bool BeginHostJoinCheck(ConnectionRequestedEventArgs e, out bool __state)
    {
        __state = inHostJoinCheck.Value;
        inHostJoinCheck.Value = true;
        try
        {
            var data = e.Message?.Data;
            if (data == null || data.Length <= 0) return true;
            var reader = data.GetReader(resetPosition: true);
            GameJoinRequestMessage msg;
            try { msg = App.BinarySerializer.Read<GameJoinRequestMessage>(reader); }
            catch { data.GetStream(resetPosition: true); return true; }

            bool hasClientFrame = MultiplayerOptions.TryReadTrailingFrame(reader, out var clientSnapshot);
            data.GetStream(resetPosition: true);

            // Preserve stock ban priority before checking ModDeck options so banned peers receive
            // Banned instead of DataIncompatible and never receive a host option snapshot.
            string? uniquePlayerKey = e.Message?.SenderEP?.GetUniquePlayerKey();
            if (!string.IsNullOrEmpty(uniquePlayerKey) &&
                (Settings.BannedPlayers.Contains(uniquePlayerKey) || GlobalBanMuteListManager.IsPlayerBanned(uniquePlayerKey)))
            {
                return true;
            }

            if (hasClientFrame && clientSnapshot != null &&
                msg.GameVersion == Versions.MPGameVersion &&
                GameplaySetsCompatible(msg.Mods, GameApp.Assets.LoadedGameplayMods) &&
                msg.RulesHash == GameApp.Rules.RulesHash &&
                !MultiplayerOptions.HostOptionsDigestMatches(clientSnapshot))
            {
                using var denyMsg = MessageData.Alloc();
                var writer = denyMsg.GetWriter();
                App.BinarySerializer.Write(writer, GameJoinDenyReason.DataIncompatible);
                writer.Write(Versions.MPGameVersion);
                e.Deny(denyMsg);
                return false;
            }
        }
        catch (Exception ex)
        {
            Logger.Log("[ModDeck] Host option check skipped: " + ex.Message);
        }
        return true;
    }

    private static Exception? EndHostJoinCheck(Exception? __exception, bool __state)
    {
        inHostJoinCheck.Value = __state;
        return __exception;
    }

    private static void AttachHostOptionsToDeny(MessageData? returnMessage)
    {
        if (!inHostJoinCheck.Value || returnMessage == null || returnMessage.Length <= 0) return;
        try
        {
            var reader = returnMessage.GetReader(resetPosition: true);
            var reason = App.BinarySerializer.Read<GameJoinDenyReason>(reader);
            returnMessage.GetStream(resetPosition: true);
            if (reason is GameJoinDenyReason.ModsIncompatible or GameJoinDenyReason.DataIncompatible)
                AppendLocalOptionsFrame(returnMessage);
        }
        catch { }
    }

    // M2: When hosting with other gameplay YAML DLL mods, include host's YAML ModData in broadcast so
    // YAML-only teammates without ModDeck see the room as compatible instead of being told to disable YAML.
    internal static void AdjustHostLobbyMods(ref LobbyGameInfo __result)
    {
        if (__result == null || ClientLoaderModData == null) return;
        if (!MultiplayerOptions.HostHasOtherGameplayDllMods()) return;
        if (!__result.Mods.Any(m => m.ID == Yaml))
            __result.Mods.Add(ClientLoaderModData);
    }

    private static void PublishSteamModDeckOptions(SteamLobbyProvider __instance, LobbyGameInfo? gameInfo)
    {
        if (!__instance.IsConnected || SteamLobbyConnField == null || SteamConnLobbyIdProp == null) return;
        try
        {
            object? conn = SteamLobbyConnField.GetValue(__instance);
            if (conn == null || SteamConnLobbyIdProp.GetValue(conn) is not CSteamID lobbyId) return;
            string encoded = gameInfo != null
                ? MultiplayerOptions.CaptureLocalSteamMemberData()
                : "";
            SteamMatchmaking.SetLobbyMemberData(lobbyId, MultiplayerOptions.SteamMemberKey, encoded);
        }
        catch (Exception e) { Logger.Log("[ModDeck] PublishSteamModDeckOptions skipped: " + e.Message); }
    }

    private static void ReceiveSteamModDeckOptions(SteamLobbyProvider __instance, CSteamID playerID)
    {
        if (!__instance.IsConnected || SteamLobbyConnField == null || SteamConnLobbyIdProp == null ||
            SteamGamesByIdField == null || SteamGamesListField == null) return;
        try
        {
            object? conn = SteamLobbyConnField.GetValue(__instance);
            if (conn == null || SteamConnLobbyIdProp.GetValue(conn) is not CSteamID lobbyId) return;
            if (SteamGamesByIdField.GetValue(__instance) is not Dictionary<CSteamID, LobbyGameInfo> map ||
                !map.TryGetValue(playerID, out var info)) return;
            string raw = SteamMatchmaking.GetLobbyMemberData(lobbyId, playerID, MultiplayerOptions.SteamMemberKey);
            var snapshot = MultiplayerOptions.DecodeSteamMemberData(raw);
            bool changed = MultiplayerOptions.AttachHostOptions(info, snapshot);
            if (changed && SteamGamesListField.GetValue(__instance) is Halfling.Gui.Components.DataBinding.ListDataSource<LobbyGameInfo> games)
            {
                int idx = games.IndexOf(info);
                if (idx >= 0) games.TriggerUpdate(idx);
            }
        }
        catch (Exception e) { Logger.Log("[ModDeck] ReceiveSteamModDeckOptions skipped: " + e.Message); }
    }

    // Prefix on BroadcastLobbyProvider.OnGameUpdateReceived so the endpoint snapshot is already
    // registered before stock `_games[i] = newInfo` fires GameListBox.OnGamesUpdated (zero 1 Hz flicker).
    private static void PreReceiveLanModDeckOptions(BroadcastLobbyProvider __instance, MessageReceivedEventArgs e)
    {
        if ((__instance._subscriptions & LobbySubscriptions.Games) == 0) return;
        var data = e.Message?.Data;
        var hostEp = e.Message?.SenderEP;
        if (data == null || data.Length <= 0 || hostEp == null) return;
        try
        {
            var reader = data.GetReader(resetPosition: true);
            if (!reader.ReadBoolean())
            {
                MultiplayerOptions.RemoveLanEndpointOptions(hostEp);
                return;
            }
            _ = App.BinarySerializer.Read<LobbyGameInfo>(reader);
            if (MultiplayerOptions.TryReadTrailingFrame(reader, out var snapshot))
                MultiplayerOptions.AttachLanEndpointOptions(hostEp, snapshot);
            else
                MultiplayerOptions.RemoveLanEndpointOptions(hostEp);
        }
        catch { }
        finally
        {
            try { data.GetStream(resetPosition: true); } catch { }
        }
    }

    private static void ClearLanModDeckOptions() => MultiplayerOptions.ClearLanEndpointOptions();

    internal static int EffectiveLocalRulesHashForLobby(LobbyGameInfo info)
    {
        int localHash = GameApp.Rules.RulesHash;
        if (info != null && info.RulesHash == localHash && MultiplayerOptions.HasSyncableOptionDiff(info))
            return localHash ^ 1;
        return localHash;
    }

    internal static bool ItemHasIncompatibleModsOrOptions(GameListBox.GameItem? item)
    {
        if (item?.Info == null) return false;
        if (!GameplaySetsCompatible(item.Info.Mods, GameApp.Assets.LoadedGameplayMods)) return true;
        return item.Info.GameVersion == Versions.MPGameVersion && MultiplayerOptions.HasSyncableOptionDiff(item.Info);
    }

    private static void IncludeOptionMismatchInSyncCheck(GameListBox.GameItem __instance, ref bool __result)
    {
        if (__result || __instance?.Info == null) return;
        if (__instance.Info.GameVersion == Versions.MPGameVersion && MultiplayerOptions.HasSyncableOptionDiff(__instance.Info))
            __result = true;
    }

    private static void RefreshGameListSyncButtons(GameListBox __instance)
    {
        var item = __instance._gamesBox?.SelectedWidget;
        if (item == null) return;
        bool syncMods = !item.IsJoinable && ItemHasIncompatibleModsOrOptions(item);
        __instance._joinBtn.SelfActive = !syncMods;
        __instance._syncBtn.SelfActive = syncMods;
    }

    private static bool InterceptGameItemDoubleClick(object __instance)
    {
        if (doubleClickItemField?.GetValue(__instance) is not GameListBox.GameItem item) return true;
        if (item.IsJoinable) return true;
        if (!ItemHasIncompatibleModsOrOptions(item)) return false;
        var prev = syncingLobbyInfo.Value;
        syncingLobbyInfo.Value = item.Info;
        try { GameListBox.SynchronizeModsWith(item.Info); }
        finally { syncingLobbyInfo.Value = prev; }
        return false;
    }

    private static void AppendLobbyOptionDiagnostics(GameListBox.GameItem __instance, ScrollBox infoBox)
    {
        if (__instance?.Info == null || __instance.IsCompatible || __instance.Info.IsInProgress ||
            __instance.Info.GameVersion != Versions.MPGameVersion)
            return;
        try
        {
            int insertIndex = FindDiagnosticInsertIndex(infoBox);
            if (MultiplayerOptions.TryGetHostOptions(__instance.Info, out var hostOpts) && hostOpts != null)
            {
                var report = MultiplayerOptions.ComputeDiffAgainstRuntime(hostOpts);
                bool showedAny = false;
                if (report.HasDiffs)
                {
                    InsertLobbyDiagLabel(infoBox, ref insertIndex, L10n.T("ui.mp.optionDiffHeader"), WidgetRules.Instance.BadTextColor);
                    int shown = 0;
                    foreach (var d in report.Diffs)
                    {
                        if (shown++ >= 6) break;
                        string localText = MultiplayerOptions.SanitizeDisplayValue(DeckDialog.FormatOptionDisplayValue(d.Spec, d.LocalValue));
                        string hostText = MultiplayerOptions.SanitizeDisplayValue(DeckDialog.FormatOptionDisplayValue(d.Spec, d.HostValue));
                        string line = L10n.T("ui.mp.optionDiffLine",
                            MultiplayerOptions.SanitizeDisplayValue(d.ModName, 48),
                            MultiplayerOptions.SanitizeDisplayValue(d.Spec.Label, 48),
                            localText, hostText);
                        InsertLobbyDiagLabel(infoBox, ref insertIndex, line, WidgetRules.Instance.BadTextColor);
                    }
                    if (report.Diffs.Count > 6)
                        InsertLobbyDiagLabel(infoBox, ref insertIndex,
                            L10n.P("ui.mp.optionDiffMore", report.Diffs.Count - 6, report.Diffs.Count - 6),
                            WidgetRules.Instance.BadTextColor);
                    showedAny = true;
                }
                if (report.InvalidEntries.Count > 0)
                {
                    InsertLobbyDiagLabel(infoBox, ref insertIndex, L10n.T("ui.mp.optionInvalidHeader"), WidgetRules.Instance.BadTextColor);
                    int shownInvalid = 0;
                    foreach (var inv in report.InvalidEntries)
                    {
                        if (shownInvalid++ >= 4) break;
                        InsertLobbyDiagLabel(infoBox, ref insertIndex, "• " + MultiplayerOptions.SanitizeDisplayValue(inv, 72), WidgetRules.Instance.BadTextColor);
                    }
                    showedAny = true;
                }
                if (showedAny) return;
            }

            if (GameplaySetsCompatible(__instance.Info.Mods, GameApp.Assets.LoadedGameplayMods) &&
                __instance.Info.RulesHash != GameApp.Rules.RulesHash)
            {
                var modified = MultiplayerOptions.GetActiveModifiedDeclarativeModNames();
                if (modified.Count > 0)
                {
                    string sep = L10n.T("ui.action.compatibility.separator");
                    InsertLobbyDiagLabel(infoBox, ref insertIndex,
                        L10n.T("ui.mp.declarativeHashHint", string.Join(sep, modified)),
                        WidgetRules.Instance.BadTextColor);
                }
            }
        }
        catch (Exception e) { Logger.Log("[ModDeck] AppendLobbyOptionDiagnostics skipped: " + e.Message); }
    }

    private static int FindDiagnosticInsertIndex(ScrollBox infoBox)
    {
        // Stock PopulateGameInfo lays out: [0] Name, [1] Separator, [2] Big "Incompatible" (24pt),
        // [3..k] BadTextColor reason labels, followed by regular GameMode/Host/Players metadata.
        if (infoBox.Children.Count < 3) return infoBox.Children.Count;
        int idx = 2;
        if (infoBox.Children[idx] is Halfling.Gui.Label big && big.TextRenderer.FontSize >= 24)
            idx++;
        var badColor = WidgetRules.Instance.BadTextColor;
        while (idx < infoBox.Children.Count &&
               infoBox.Children[idx] is Halfling.Gui.Label lbl &&
               lbl.TextRenderer.Color == badColor)
        {
            idx++;
        }
        return idx;
    }

    private static void InsertLobbyDiagLabel(ScrollBox infoBox, ref int insertIndex, string text, Halfling.Graphics.Color color)
    {
        var lbl = new Halfling.Gui.Label();
        lbl.Text = text;
        lbl.AutoSize.AutoHeightMode = AutoSizeMode.Enable;
        lbl.TextRenderer.XmlFormatting = false;
        lbl.TextRenderer.FontSize = 14;
        lbl.TextRenderer.OversizeMode = OversizeMode.Wrap;
        lbl.TextRenderer.HAlignment = HAlignment.Left;
        lbl.TextRenderer.Color = color;
        if (insertIndex >= 0 && insertIndex < infoBox.Children.Count)
            infoBox.Children.Insert(insertIndex++, lbl);
        else
        {
            infoBox.AddChild(lbl);
            insertIndex = infoBox.Children.Count;
        }
    }

    private static void BeginSyncModsWith(LobbyGameInfo info, out LobbyGameInfo? __state)
    {
        __state = syncingLobbyInfo.Value;
        syncingLobbyInfo.Value = info;
    }

    private static void BeginSyncModsFromSelected(GameListBox __instance, out LobbyGameInfo? __state)
    {
        __state = syncingLobbyInfo.Value;
        syncingLobbyInfo.Value = __instance._gamesBox?.SelectedWidget?.Info;
    }

    private static Exception? EndSyncModsWith(Exception? __exception, LobbyGameInfo? __state)
    {
        syncingLobbyInfo.Value = __state;
        return __exception;
    }

    private static void AttachSyncDialogContext(ModsSyncDialog __instance, IReadOnlyCollection<ModData> theirMods, ModsSyncDialog.ModsSyncMode mode)
    {
        if (mode != ModsSyncDialog.ModsSyncMode.SyncWithHost) return;
        var lobbyInfo = syncingLobbyInfo.Value;
        // Only intercept lobby host syncs; leave replay loading (GameSetupScreen.OnLoadReplayClicked) untouched.
        if (lobbyInfo == null) return;
        MultiplayerOptions.TryGetHostOptions(lobbyInfo, out var hostOpts);
        hostOpts ??= MultiplayerOptions.TryTakeRecentDeniedHostOptions(lobbyInfo.EndPoint);
        var ctx = new HostSyncContext(theirMods.ToArray(), lobbyInfo, hostOpts);
        SyncDialogContexts.AddOrUpdate(__instance, ctx);

        if (hostOpts != null)
        {
            var report = MultiplayerOptions.ComputeDiffAgainstRuntime(hostOpts);
            if (report.HasDiffs && __instance._syncBtn != null)
                __instance._syncBtn.SelfInputActive = true;
        }
    }

    private static void KeepSyncButtonEnabledForOptions(ModsSyncDialog __instance)
    {
        if (__instance._syncBtn == null || __instance._syncBtn.SelfInputActive) return;
        if (SyncDialogContexts.TryGetValue(__instance, out var ctx) &&
            ctx.HostOptions != null &&
            MultiplayerOptions.ComputeDiffAgainstRuntime(ctx.HostOptions).HasDiffs)
        {
            __instance._syncBtn.SelfInputActive = true;
        }
    }

    private static bool RedirectSyncToModDeck(ModsSyncDialog __instance)
    {
        if (!SyncDialogContexts.TryGetValue(__instance, out var ctx)) return true;
        try
        {
            var enableList = __instance._mods.Children
                .Where(item => !item.IsOwnMod && item.IsSelected)
                .Select(item => item.Mod)
                .ToArray();
            var disableList = __instance._mods.Children
                .Where(item => item.IsOwnMod && !item.IsSelected)
                .Select(item => item.Mod)
                .ToArray();
            App.Director.PopState(__instance);
            DeckDialog.OpenForHostSync(ctx, enableList, disableList);
            return false;
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] RedirectSyncToModDeck failed, falling back to stock sync: " + e);
            return true;
        }
    }

    private static LobbyGameInfo? FindLobbyInfo(LobbyScreen screen, EndPoint endPoint)
    {
        var provider = LobbyProviderField?.GetValue(screen) as ILobbyProvider;
        if (provider?.Games == null) return null;
        string? targetText = endPoint.ToString();
        foreach (var info in provider.Games)
        {
            if (info.EndPoint != null && (Equals(info.EndPoint, endPoint) ||
                string.Equals(info.EndPoint.ToString(), targetText, StringComparison.Ordinal))) return info;
        }
        return null;
    }

    internal static bool IsLoaderMod(ModData data) =>
        ClientLoaderVersion != null && data.ID == Yaml;

    // The game compares gameplay mod sets by ID and version. Permit only YAML loader
    // differences when this client runs a non-gameplay YAML loader; all other entries remain exact.
    internal static bool GameplaySetsCompatible(IEnumerable<ModData> first, IEnumerable<ModData> second)
    {
        if (first is HashSet<ModData> firstSet)
        {
            if (firstSet.SetEquals(second)) return true;
            if (ClientLoaderVersion == null) return false;
            if (second is HashSet<ModData> secondSet && firstSet.Comparer.Equals(secondSet.Comparer))
                return NonLoaderSetsEqual(firstSet, secondSet);
            var rightFallback = second as HashSet<ModData> ?? second.ToHashSet();
            return NonLoaderSetsEqual(firstSet, rightFallback);
        }
        var left = first.ToHashSet();
        if (left.SetEquals(second)) return true;
        if (ClientLoaderVersion == null) return false;
        var right = second as HashSet<ModData> ?? second.ToHashSet();
        return NonLoaderSetsEqual(left, right);
    }

    private static bool NonLoaderSetsEqual(HashSet<ModData> left, HashSet<ModData> right)
    {
        int leftNonLoader = 0;
        foreach (var item in left)
        {
            if (IsLoaderMod(item)) continue;
            if (!right.Contains(item)) return false;
            leftNonLoader++;
        }
        int rightNonLoader = 0;
        foreach (var item in right)
        {
            if (IsLoaderMod(item)) continue;
            rightNonLoader++;
        }
        return leftNonLoader == rightNonLoader;
    }

    internal static bool GameplaySetContains(HashSet<ModData> set, ModData mod) =>
        set.Contains(mod) || IsLoaderMod(mod);

    private static void FilterLoaderFromSyncDialog(ref IReadOnlyCollection<ModData> theirMods, ModsSyncDialog.ModsSyncMode mode)
    {
        if (mode != ModsSyncDialog.ModsSyncMode.SyncWithHost || ClientLoaderVersion == null || theirMods == null) return;
        if (!theirMods.Any(IsLoaderMod)) return;
        theirMods = theirMods.Where(m => !IsLoaderMod(m)).ToList();
    }

    private static IEnumerable<CodeInstruction> PatchJoinGameConnect(IEnumerable<CodeInstruction> instructions)
    {
        var target = AccessTools.Method(typeof(NetworkMessenger), nameof(NetworkMessenger.ConnectTo),
            [typeof(EndPoint), typeof(MessageData)]);
        var replacement = AccessTools.Method(typeof(Entry), nameof(ConnectToWithCompatibility),
            [typeof(NetworkMessenger), typeof(EndPoint), typeof(MessageData)])!;
        var code = instructions.ToList();
        int count = 0;
        foreach (var ins in code)
        {
            if (target != null && ins.Calls(target))
            {
                ins.opcode = OpCodes.Call;
                ins.operand = replacement;
                count++;
            }
        }
        if (count != 1) throw new InvalidOperationException($"Expected one ConnectTo call in JoinGame, found {count}.");
        return code;
    }

    private static IEnumerable<CodeInstruction> PatchLanSendGameUpdate(IEnumerable<CodeInstruction> instructions)
    {
        var target = AccessTools.Method(typeof(IChannel), nameof(IChannel.SendMessage),
            [typeof(MessageData), typeof(TransmitMode), typeof(byte), typeof(Predicate<MessengerID>)]);
        var replacement = AccessTools.Method(typeof(Entry), nameof(SendLanGameUpdateWithOptions),
            [typeof(IChannel), typeof(MessageData), typeof(TransmitMode), typeof(byte), typeof(Predicate<MessengerID>)])!;
        var code = instructions.ToList();
        int count = 0;
        foreach (var ins in code)
        {
            if (target != null && ins.Calls(target))
            {
                ins.opcode = OpCodes.Call;
                ins.operand = replacement;
                count++;
            }
        }
        if (count != 1) throw new InvalidOperationException($"Expected one IChannel.SendMessage call in SendGameUpdate, found {count}.");
        return code;
    }

    private static IEnumerable<CodeInstruction> PatchIncompatibleReasonsMoveNext(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var setEquals = AccessTools.Method(typeof(HashSet<ModData>), nameof(HashSet<ModData>.SetEquals),
            [typeof(IEnumerable<ModData>)]);
        var setEqualsRepl = AccessTools.Method(typeof(Entry), nameof(GameplaySetsCompatible),
            [typeof(IEnumerable<ModData>), typeof(IEnumerable<ModData>)])!;
        var rulesHashGetter = AccessTools.PropertyGetter(typeof(Rules), nameof(Rules.RulesHash));
        var effectiveHash = AccessTools.Method(typeof(Entry), nameof(EffectiveLocalRulesHashForLobby),
            [typeof(LobbyGameInfo)])!;
        var infoField = original.DeclaringType?.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(f => f.FieldType == typeof(LobbyGameInfo) && !f.Name.StartsWith("<>3__", StringComparison.Ordinal));

        var code = instructions.ToList();
        int setEqualsCount = 0;
        int rulesHashCount = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (setEquals != null && code[i].Calls(setEquals))
            {
                code[i].opcode = OpCodes.Call;
                code[i].operand = setEqualsRepl;
                setEqualsCount++;
            }
            else if (rulesHashGetter != null && infoField != null && code[i].Calls(rulesHashGetter))
            {
                // Replace `GameApp.Rules.RulesHash` (pop Rules instance, load `this.info`, call EffectiveLocalRulesHashForLobby)
                code[i].opcode = OpCodes.Pop;
                code[i].operand = null;
                code.Insert(i + 1, new CodeInstruction(OpCodes.Ldarg_0));
                code.Insert(i + 2, new CodeInstruction(OpCodes.Ldfld, infoField));
                code.Insert(i + 3, new CodeInstruction(OpCodes.Call, effectiveHash));
                rulesHashCount++;
                i += 3;
            }
        }
        if (setEqualsCount != 1) throw new InvalidOperationException($"Expected one gameplay SetEquals call, found {setEqualsCount}.");
        if (rulesHashCount != 1) throw new InvalidOperationException($"Expected one RulesHash call, found {rulesHashCount}.");
        return code;
    }

    private static IEnumerable<CodeInstruction> UseRestrictedLoaderCompatibility(IEnumerable<CodeInstruction> instructions)
    {
        var target = AccessTools.Method(typeof(HashSet<ModData>), nameof(HashSet<ModData>.SetEquals),
            [typeof(IEnumerable<ModData>)]);
        var replacement = AccessTools.Method(typeof(Entry), nameof(GameplaySetsCompatible),
            [typeof(IEnumerable<ModData>), typeof(IEnumerable<ModData>)])!;
        var code = instructions.ToList();
        int count = 0;
        foreach (var instruction in code)
        {
            if (target != null && instruction.Calls(target))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
                count++;
            }
        }
        if (count != 1) throw new InvalidOperationException($"Expected one gameplay SetEquals call, found {count}.");
        return code;
    }

    private static IEnumerable<CodeInstruction> UseCompatibleModContains(IEnumerable<CodeInstruction> instructions)
    {
        var target = AccessTools.Method(typeof(HashSet<ModData>), nameof(HashSet<ModData>.Contains), [typeof(ModData)]);
        var replacement = AccessTools.Method(typeof(Entry), nameof(GameplaySetContains),
            [typeof(HashSet<ModData>), typeof(ModData)])!;
        var code = instructions.ToList();
        int count = 0;
        foreach (var instruction in code)
        {
            if (target != null && instruction.Calls(target))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
                count++;
            }
        }
        if (count != 2) throw new InvalidOperationException($"Expected two gameplay Contains calls, found {count}.");
        return code;
    }

    // Leave ModsDialog itself intact, including the multiplayer mod synchronization flow.
    private static bool Open()
    {
        if (GameApp.IsDemo || GameApp.IsNoModsMode) return true;
        if (App.Director.PeekState() is DeckDialog) return false;
        DeckDialog? dialog = null;
        try
        {
            // Grab a pre-warmed lightweight shell when available so the click frame takes <1 ms
            // and Cosmoteer's open animation starts immediately on the very next frame.
            var clickTimer = System.Diagnostics.Stopwatch.StartNew();
            dialog = DeckDialog.TakeStandbyOrCreate(out bool fromStandby);
            App.Director.PushState(dialog);
            _ = dialog.LoadInitial(clickTimer, fromStandby);
            return false;
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + L10n.T("log.entry.openFailed", e));
            if (dialog != null && App.Director.PeekState() == dialog) App.Director.PopState(dialog);
            return true;
        }
    }
}
