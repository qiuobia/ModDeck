using System.Text.Json;
using Halfling.Logging;

namespace ModDeck;

internal sealed record UiStateData(
    bool? SidebarOpen = null,
    float? SidebarSplit = null,
    float? DetailsSplit = null,
    string? ProfileOrder = null,
    string? ModFilter = null,
    float? WindowWidth = null,
    float? WindowHeight = null,
    float? WindowX = null,
    float? WindowY = null,
    string? SelectedModFolder = null,
    string? SelectedTab = null,
    bool? DetailsExpanded = null,
    float? ListScroll = null,
    float? PresetsScroll = null)
{
    internal static bool LayoutEquivalent(UiStateData a, UiStateData b) =>
        a.SidebarOpen == b.SidebarOpen &&
        string.Equals(a.ProfileOrder, b.ProfileOrder, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.ModFilter, b.ModFilter, StringComparison.OrdinalIgnoreCase) &&
        Near(a.SidebarSplit, b.SidebarSplit, 0.001f) &&
        Near(a.DetailsSplit, b.DetailsSplit, 0.001f) &&
        Near(a.WindowWidth, b.WindowWidth, 1f) &&
        Near(a.WindowHeight, b.WindowHeight, 1f) &&
        Near(a.WindowX, b.WindowX, 1f) &&
        Near(a.WindowY, b.WindowY, 1f);

    internal static bool Equivalent(UiStateData a, UiStateData b) =>
        LayoutEquivalent(a, b) &&
        string.Equals(a.SelectedModFolder, b.SelectedModFolder, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.SelectedTab, b.SelectedTab, StringComparison.OrdinalIgnoreCase) &&
        a.DetailsExpanded == b.DetailsExpanded &&
        Near(a.ListScroll, b.ListScroll, 2f) &&
        Near(a.PresetsScroll, b.PresetsScroll, 2f);

    private static bool Near(float? x, float? y, float eps) =>
        x == null && y == null || x is { } a && y is { } b && Math.Abs(a - b) < eps;
}

internal static class UiState
{
    internal const string FileName = "ui-state.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object DebounceGate = new();
    private static readonly SemaphoreSlim WriteLock = new(1, 1);
    private static readonly Dictionary<string, (CancellationTokenSource Cts, UiStateData State)> PendingSaves = new(StringComparer.OrdinalIgnoreCase);

    private static string PathFor(string root) => Path.Combine(Path.GetFullPath(root), FileName);

    private static float? ValidFinite(float? v, float min, float max) =>
        v is { } x && float.IsFinite(x) && x >= min && x <= max ? x : null;

    internal static UiStateData Load(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return new();
        try
        {
            string file = PathFor(root);
            if (!File.Exists(file)) return new();
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize<UiStateData>(stream, JsonOptions);
            if (parsed == null) return new();
            string? tab = parsed.SelectedTab is "intro" or "config" ? parsed.SelectedTab : null;
            return new(
                SidebarOpen: parsed.SidebarOpen,
                SidebarSplit: ValidFinite(parsed.SidebarSplit, 0.12f, 0.45f),
                DetailsSplit: ValidFinite(parsed.DetailsSplit, 0.35f, 0.85f),
                ProfileOrder: parsed.ProfileOrder,
                ModFilter: parsed.ModFilter,
                WindowWidth: ValidFinite(parsed.WindowWidth, 400f, 16384f),
                WindowHeight: ValidFinite(parsed.WindowHeight, 300f, 16384f),
                WindowX: ValidFinite(parsed.WindowX, -16384f, 16384f),
                WindowY: ValidFinite(parsed.WindowY, -16384f, 16384f),
                SelectedModFolder: string.IsNullOrWhiteSpace(parsed.SelectedModFolder) ? null : parsed.SelectedModFolder,
                SelectedTab: tab,
                DetailsExpanded: parsed.DetailsExpanded,
                ListScroll: ValidFinite(parsed.ListScroll, 0f, 1_000_000f),
                PresetsScroll: ValidFinite(parsed.PresetsScroll, 0f, 1_000_000f));
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] ui-state load fallback: " + e.Message);
            return new();
        }
    }

    internal static void Save(string root, UiStateData state, bool flushToDisk = true)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        try
        {
            string dest = PathFor(root);
            AtomicFile.WriteStream(dest, s => JsonSerializer.Serialize(s, state, JsonOptions), flushToDisk: flushToDisk, overwrite: true);
        }
        catch (Exception e) { Logger.Log("[ModDeck] ui-state save skipped: " + e.Message); }
    }

    internal static void SaveDebounced(string root, UiStateData state, int delayMs = 350)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        string key = Path.GetFullPath(root);
        CancellationTokenSource cts;
        CancellationToken token;
        lock (DebounceGate)
        {
            if (PendingSaves.Remove(key, out var previous))
            {
                previous.Cts.Cancel();
                previous.Cts.Dispose();
            }
            cts = new CancellationTokenSource();
            token = cts.Token;
            PendingSaves[key] = (cts, state);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs, token);
                await WriteLock.WaitAsync(token);
                try
                {
                    UiStateData? toWrite = null;
                    lock (DebounceGate)
                    {
                        if (token.IsCancellationRequested) return;
                        if (PendingSaves.TryGetValue(key, out var current) && ReferenceEquals(current.Cts, cts))
                        {
                            PendingSaves.Remove(key);
                            toWrite = current.State;
                            cts.Dispose();
                        }
                    }
                    if (toWrite != null) Save(key, toWrite, flushToDisk: false);
                }
                finally { WriteLock.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Logger.Log("[ModDeck] ui-state debounced save skipped: " + e.Message); }
        });
    }

    internal static void FlushPending(string root, UiStateData? latest = null)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        string key = Path.GetFullPath(root);
        UiStateData? toWrite = latest;
        lock (DebounceGate)
        {
            if (PendingSaves.Remove(key, out var existing))
            {
                existing.Cts.Cancel();
                existing.Cts.Dispose();
                toWrite ??= existing.State;
            }
        }
        WriteLock.Wait();
        try
        {
            if (toWrite != null) Save(key, toWrite, flushToDisk: true);
        }
        finally { WriteLock.Release(); }
    }
}
