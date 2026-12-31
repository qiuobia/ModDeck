using Cosmoteer.Localization;

namespace ModDeck;

internal static class GameLanguage
{
    private static readonly object Gate = new();
    private static bool listening;
    private static string? lastSyncedId;
    private static string? lastNormalizedId;

    internal static void Initialize()
    {
        lock (Gate)
        {
            if (!listening)
            {
                // Publicizer exposes the event's backing field with the same name.
                typeof(Strings).GetEvent("LanguageLoaded")!
                    .AddEventHandler(null, new EventHandler<EventArgs>((_, _) => Sync()));
                listening = true;
            }
        }
        Sync();
    }

    internal static void Sync()
    {
        if (!Strings.IsLoaded) return;
        string? id = Strings.s_curLang;
        if (string.IsNullOrWhiteSpace(id))
        {
            try { id = Strings.CurrentLanguage.ID; }
            catch { return; }
        }
        bool changed;
        lock (Gate)
        {
            if (string.Equals(lastSyncedId, id, StringComparison.Ordinal) &&
                string.Equals(L10n.RawLanguage, lastNormalizedId, StringComparison.Ordinal))
                return;
            lastSyncedId = id;
            lastNormalizedId = L10n.NormalizeRaw(id);
            changed = L10n.SetLanguage(id);
        }
        if (changed) CatalogCache.Game.MarkUserDataDirty(UserDataDirtyFlags.Language);
    }
}
