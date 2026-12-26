using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Cosmoteer;
using Cosmoteer.Gui;
using Cosmoteer.Gui.Multiplayer;
using Cosmoteer.Multiplayer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.Network;
using Halfling.Logging;
using Halfling.ObjectText;
using HarmonyLib;

namespace ModDeck;

internal static class Entry
{
    internal const string Id = "moddeck.manager";
    internal const string Yaml = "radistmorse.modloader";
    internal const string YamlWorkshopId = "3577650065";
    internal static string? ClientLoaderFolder { get; private set; }
    internal static string? ClientLoaderVersion { get; private set; }
    internal static string Root => Path.Combine(Paths.RootSavePath.ToString(), "ModDeck");
    private static bool installed;
    private static readonly FieldInfo? LobbyProviderField = AccessTools.Field(typeof(LobbyScreen), "_lobbyProvider");
    private static readonly AsyncLocal<JoinContext?> pendingJoin = new();

    private sealed class JoinContext(ModData? loader)
    {
        public ModData? Loader = loader;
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
            var load = AccessTools.DeclaredMethod(typeof(ModInfo), nameof(ModInfo.ApplyPreLoadMods));
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(Entry), nameof(ClassifyLoader)));
        }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.entry.keepYamlMetadata", e)); }
        try
        {
            var load = AccessTools.DeclaredMethod(typeof(ModInfo), nameof(ModInfo.ApplyPreLoadMods));
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(Entry), nameof(ApplyDeclarativeRules)));
        }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.entry.rulesHookFailed", e)); }
        try { InstallMultiplayerCompatibility(harmony); }
        catch (Exception e) { Logger.Log("[ModDeck] " + L10n.T("log.entry.keepStockMultiplayer", e)); }
    }

    // Assets registers gameplay metadata immediately after ApplyPreLoadMods returns.
    // At this point the loader has already added any custom rule actions.
    internal static void ClassifyLoader(ModInfo __instance)
    {
        if (__instance.ID != Yaml) return;
        ClientLoaderFolder = null;
        ClientLoaderVersion = null;
        if (__instance.Actions is { Count: > 0 }) return;
        __instance.ModifiesGameplay = false;
        ClientLoaderFolder = __instance.Folder.ToString();
        ClientLoaderVersion = __instance.Version ?? "";
    }

    internal static void ApplyDeclarativeRules(ModInfo __instance, OTFile rulesFile)
    {
        DeclarativeRules.Apply(__instance, rulesFile, ModDeckApi.ConfiguredRoot ?? Root);
    }

    private static void InstallMultiplayerCompatibility(Harmony harmony)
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

        var item = typeof(GameListBox).GetNestedType("GameItem", BindingFlags.NonPublic)
            ?? throw new MissingMemberException(typeof(GameListBox).FullName, "GameItem");
        var reasons = AccessTools.Method(item, "GetIncompatibleReasons", [typeof(LobbyGameInfo)]);
        var reasonsMoveNext = reasons == null ? null : AccessTools.EnumeratorMoveNext(reasons);
        if (reasonsMoveNext == null) throw new MissingMethodException(item.FullName, "GetIncompatibleReasons.MoveNext");
        harmony.Patch(reasonsMoveNext, transpiler: new HarmonyMethod(typeof(Entry), nameof(UseRestrictedLoaderCompatibility)));

        var reasonsText = AccessTools.Method(item, "GetIncompatibleReasonsText", Type.EmptyTypes);
        var reasonsTextMoveNext = reasonsText == null ? null : AccessTools.EnumeratorMoveNext(reasonsText);
        if (reasonsTextMoveNext == null) throw new MissingMethodException(item.FullName, "GetIncompatibleReasonsText.MoveNext");
        harmony.Patch(reasonsTextMoveNext, transpiler: new HarmonyMethod(typeof(Entry), nameof(UseCompatibleModContains)));

        var hasIncompatible = AccessTools.PropertyGetter(item, "HasIncompatibleMods");
        if (hasIncompatible == null) throw new MissingMethodException(item.FullName, "HasIncompatibleMods");
        harmony.Patch(hasIncompatible, transpiler: new HarmonyMethod(typeof(Entry), nameof(UseRestrictedLoaderCompatibility)));

        var syncDialog = AccessTools.Constructor(typeof(ModsSyncDialog),
            [typeof(IReadOnlyCollection<ModData>), typeof(ModsSyncDialog.ModsSyncMode), typeof(bool)]);
        if (syncDialog == null) throw new MissingMethodException(typeof(ModsSyncDialog).FullName, ".ctor");
        harmony.Patch(syncDialog, prefix: new HarmonyMethod(typeof(Entry), nameof(FilterLoaderFromSyncDialog)));

        var hostJoin = AccessTools.DeclaredMethod(typeof(GameSetupScreen), "OnJoinRequested");
        if (hostJoin == null) throw new MissingMethodException(typeof(GameSetupScreen).FullName, "OnJoinRequested");
        harmony.Patch(hostJoin, transpiler: new HarmonyMethod(typeof(Entry), nameof(UseRestrictedLoaderCompatibility)));

        var loadReplay = AccessTools.DeclaredMethod(typeof(GameSetupScreen), "OnLoadReplayClicked");
        var loadReplayMoveNext = loadReplay == null ? null : AccessTools.AsyncMoveNext(loadReplay);
        if (loadReplayMoveNext == null) throw new MissingMethodException(typeof(GameSetupScreen).FullName, "OnLoadReplayClicked.MoveNext");
        harmony.Patch(loadReplayMoveNext, transpiler: new HarmonyMethod(typeof(Entry), nameof(UseRestrictedLoaderCompatibility)));
    }

    // Use the current lobby entry only. Direct-connect has no trustworthy host metadata,
    // so it keeps the stock request and therefore the stock rejection behavior.
    private static void PrepareJoin(LobbyScreen __instance, EndPoint endPoint, out JoinContext? __state)
    {
        __state = pendingJoin.Value;
        ModData? loader = null;
        if (ClientLoaderVersion != null && FindLobbyInfo(__instance, endPoint) is { } info)
            loader = info.Mods.FirstOrDefault(IsLoaderMod);
        pendingJoin.Value = loader != null ? new JoinContext(loader) : null;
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
        if (!__instance.Mods.Any(IsLoaderMod)) __instance.Mods.Add(loader);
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
