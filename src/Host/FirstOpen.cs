using Halfling.Logging;

namespace ModDeck;

// The hint belongs to the player's own UI, not to an applied mod set or a specific release.
internal sealed class FirstOpen
{
    internal static string ReturnItem => L10n.T("ui.action.firstOpen.returnItem");
    internal static string Message => L10n.T("ui.action.firstOpen.message", ReturnItem);
    internal static string BannerMessage => L10n.T("ui.action.firstOpen.banner", ReturnItem);
    private readonly HashSet<string> acknowledged = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> showing = new(StringComparer.OrdinalIgnoreCase);

    private static string MarkerFile(string root) =>
        Path.Combine(Path.GetFullPath(root), "original-ui-hint.seen");

    internal bool ShouldShow(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        string file = MarkerFile(root);
        if (acknowledged.Contains(file)) return false;
        if (File.Exists(file))
        {
            acknowledged.Add(file);
            return false;
        }
        return true;
    }

    internal void MarkSeen(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        string file = MarkerFile(root);
        acknowledged.Add(file);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var marker = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + L10n.T("log.dialog.firstOpenFailed", e.Message));
        }
    }

    internal async Task ShowOnce(string root, Func<string, Task> show)
    {
        if (!ShouldShow(root)) return;
        string file = MarkerFile(root);
        if (!showing.Add(file)) return;
        try
        {
            await show(Message);
            MarkSeen(root);
        }
        finally { showing.Remove(file); }
    }
}
