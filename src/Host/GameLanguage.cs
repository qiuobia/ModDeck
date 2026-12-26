using Cosmoteer.Localization;

namespace ModDeck;

internal static class GameLanguage
{
    private static bool listening;
    private static string? lastSyncedId;

    internal static void Initialize()
    {
        if (!listening)
        {
            // Publicizer exposes the event's backing field with the same name.
            typeof(Strings).GetEvent("LanguageLoaded")!
                .AddEventHandler(null, new EventHandler<EventArgs>((_, _) => Sync()));
            listening = true;
        }
        Sync();
    }

    internal static void Sync()
    {
        if (!Strings.IsLoaded) return;
        string id = Strings.CurrentLanguage.ID;
        if (string.Equals(lastSyncedId, id, StringComparison.Ordinal) &&
            string.Equals(L10n.RawLanguage, L10n.NormalizeRaw(id), StringComparison.Ordinal))
            return;
        lastSyncedId = id;
        if (L10n.SetLanguage(id)) CatalogCache.Game.Invalidate();
    }
}
