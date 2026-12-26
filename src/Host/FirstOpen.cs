namespace ModDeck;

// The hint belongs to the player's own UI, not to an applied mod set or a specific release.
internal sealed class FirstOpen
{
    internal static string ReturnItem => L10n.T("ui.action.firstOpen.returnItem");
    internal static string Message => L10n.T("ui.action.firstOpen.message", ReturnItem);
    private readonly HashSet<string> acknowledged = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> showing = new(StringComparer.OrdinalIgnoreCase);

    internal async Task ShowOnce(string root, Func<string, Task> show)
    {
        string file = Path.Combine(Path.GetFullPath(root), "original-ui-hint.seen");
        if (acknowledged.Contains(file)) return;
        if (File.Exists(file))
        {
            acknowledged.Add(file);
            return;
        }
        if (!showing.Add(file)) return;
        try
        {
            await show(Message);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var marker = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            acknowledged.Add(file);
        }
        finally { showing.Remove(file); }
    }
}
