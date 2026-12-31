using System.Runtime.InteropServices;
using Cosmoteer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Graphics.Text;
using Halfling.Gui;
using Halfling.Gui.Components.Graphics;
using Halfling.Gui.Components.Input;
using Halfling.Gui.Components.Rects;
using Halfling.Gui.Components.Toggles;
using Halfling.Logging;
using Drawing = System.Drawing;

namespace ModDeck;

// Process-shared chrome/squircle/source textures plus dual-pool ref-counted LRU caches
// for small mod icons vs large detail logos, automatically reset if App.Graphics changes.
internal sealed class DeckImages : IDisposable
{
    private const int MaxSmallIcons = 256;
    private const int MaxLargeLogos = 16;

    private sealed class SharedCache
    {
        public readonly GraphicsManager Graphics;
        public readonly Dictionary<string, Texture?> Chrome = new(StringComparer.OrdinalIgnoreCase);
        public readonly Texture?[] Sources = new Texture?[3];
        public readonly bool[] SourcesLoaded = new bool[3];
        public readonly Dictionary<string, LinkedListNode<ModImageEntry>> SmallIcons = new(StringComparer.OrdinalIgnoreCase);
        public readonly LinkedList<ModImageEntry> SmallLru = new();
        public readonly Dictionary<string, LinkedListNode<ModImageEntry>> LargeLogos = new(StringComparer.OrdinalIgnoreCase);
        public readonly LinkedList<ModImageEntry> LargeLru = new();
        public readonly Dictionary<string, int> RefCounts = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<Texture> DeferredDispose = new();
        public int ActiveLargeRefCount;

        public SharedCache(GraphicsManager graphics) => Graphics = graphics;

        public void DisposeAll()
        {
            foreach (var tex in Chrome.Values) tex?.Dispose();
            Chrome.Clear();
            for (int i = 0; i < Sources.Length; i++) { Sources[i]?.Dispose(); Sources[i] = null; SourcesLoaded[i] = false; }
            foreach (var entry in SmallLru) entry.Texture?.Dispose();
            SmallLru.Clear();
            SmallIcons.Clear();
            foreach (var entry in LargeLru) entry.Texture?.Dispose();
            LargeLru.Clear();
            LargeLogos.Clear();
            foreach (var tex in DeferredDispose) tex.Dispose();
            DeferredDispose.Clear();
            RefCounts.Clear();
            ActiveLargeRefCount = 0;
        }
    }

    private sealed record ModImageEntry(string Key, long Ticks, long Length, Texture? Texture);

    private static SharedCache? shared;

    private SharedCache? boundStore;
    private readonly HashSet<string> heldSmallKeys = new(StringComparer.OrdinalIgnoreCase);
    private string? heldLargeKey;

    internal static int CachedSmallIconCount => shared?.SmallLru.Count ?? 0;
    internal static int CachedLargeLogoCount => shared?.LargeLru.Count ?? 0;
    internal static int ActiveReferenceCount => shared?.RefCounts.Count ?? 0;
    internal static int DeferredDisposeCount => shared?.DeferredDispose.Count ?? 0;

    private static SharedCache Store()
    {
        var gfx = App.Graphics;
        if (shared != null && ReferenceEquals(shared.Graphics, gfx)) return shared;
        shared?.DisposeAll();
        return shared = new SharedCache(gfx);
    }

    internal static ISprite Steam => GameApp.Rules.Menus.SteamIcon;

    private static Texture? CachedChrome(string key, Func<Texture> load)
    {
        var s = Store();
        if (s.Chrome.TryGetValue(key, out var cached)) return cached;
        try { return s.Chrome[key] = load(); }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + L10n.T("log.images.skipImage", Path.GetFileName(key), e.Message));
            return s.Chrome[key] = null;
        }
    }

    private static Texture FromBitmap(Drawing.Bitmap bitmap, int mipLevels = 1)
    {
        using var stream = new MemoryStream(4096);
        bitmap.Save(stream, Drawing.Imaging.ImageFormat.Png);
        stream.Position = 0;
        return App.Graphics.Textures.Load(stream, mipLevels: mipLevels, compression: CompressionFormat.None, sampleMode: TextureSampleMode.Linear);
    }

    internal static Drawing.Bitmap BuiltInBitmap(string path)
    {
        using var icon = new Drawing.Icon(path, 48, 48);
        var image = icon.ToBitmap();
        var rect = new Drawing.Rectangle(0, 0, image.Width, image.Height);
        var data = image.LockBits(rect, Drawing.Imaging.ImageLockMode.ReadWrite, Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int len = data.Stride * image.Height;
            byte[] buf = new byte[len];
            Marshal.Copy(data.Scan0, buf, 0, len);
            for (int y = 0; y < image.Height; y++)
            {
                int row = y * data.Stride;
                for (int x = 0; x < image.Width; x++)
                {
                    int i = row + x * 4;
                    float light = (buf[i + 2] * .30f + buf[i + 1] * .55f + buf[i] * .15f) / 255f;
                    buf[i + 0] = (byte)(96 + 159 * light); // B
                    buf[i + 1] = (byte)(61 + 179 * light); // G
                    buf[i + 2] = (byte)(18 + 183 * light); // R
                }
            }
            Marshal.Copy(buf, 0, data.Scan0, len);
        }
        finally { image.UnlockBits(data); }
        return image;
    }

    internal static Drawing.Bitmap ComputerBitmap()
    {
        var image = new Drawing.Bitmap(64, 64);
        using var g = Drawing.Graphics.FromImage(image);
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var pen = new Drawing.Pen(Drawing.Color.FromArgb(150, 219, 252), 5);
        g.DrawRectangle(pen, 5, 9, 54, 35);
        g.DrawLine(pen, 32, 44, 32, 55);
        g.DrawLine(pen, 17, 55, 47, 55);
        return image;
    }

    // Match the visible silhouettes, ignoring the Steam glow and transparent ICO margins.
    internal static Drawing.Bitmap NormalizeSource(Drawing.Bitmap input)
    {
        int left = input.Width, top = input.Height, right = -1, bottom = -1;
        var rect = new Drawing.Rectangle(0, 0, input.Width, input.Height);
        var data = input.LockBits(rect, Drawing.Imaging.ImageLockMode.ReadOnly, Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int len = data.Stride * input.Height;
            byte[] buf = new byte[len];
            Marshal.Copy(data.Scan0, buf, 0, len);
            for (int y = 0; y < input.Height; y++)
            {
                int row = y * data.Stride;
                for (int x = 0; x < input.Width; x++)
                {
                    if (buf[row + x * 4 + 3] < 128) continue;
                    if (x < left) left = x;
                    if (y < top) top = y;
                    if (x > right) right = x;
                    if (y > bottom) bottom = y;
                }
            }
        }
        finally { input.UnlockBits(data); }
        if (right < left) throw new InvalidDataException(L10n.T("error.images.emptySourceIcon"));
        var output = new Drawing.Bitmap(64, 64);
        using var g = Drawing.Graphics.FromImage(output);
        g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;
        float scale = 58f / Math.Max(right - left + 1, bottom - top + 1);
        g.DrawImage(input, 32 - (left + right + 1) * scale / 2, 32 - (top + bottom + 1) * scale / 2,
            input.Width * scale, input.Height * scale);
        return output;
    }

    internal ISprite? Source(ModInstallSource source)
    {
        var s = Store();
        int idx = source switch
        {
            ModInstallSource.Workshop => 0,
            ModInstallSource.BuiltIn => 1,
            _ => 2
        };
        if (!s.SourcesLoaded[idx])
        {
            s.SourcesLoaded[idx] = true;
            try
            {
                using var image = idx switch
                {
                    0 => new Drawing.Bitmap((Paths.DataFolder / "gui" / "icon_steam.png").ToString()),
                    1 => BuiltInBitmap(Paths.IconFile.ToString()),
                    _ => ComputerBitmap()
                };
                using var scaled = NormalizeSource(image);
                s.Sources[idx] = FromBitmap(scaled, mipLevels: 1);
            }
            catch (Exception e)
            {
                Logger.Log("[ModDeck] " + L10n.T("log.images.skipImage", source.ToString(), e.Message));
                s.Sources[idx] = null;
            }
        }
        return s.Sources[idx] ?? (source == ModInstallSource.Workshop ? Steam : null);
    }

    private static InnerRectProvider Attach(Button button, ISprite icon, InnerRectMode side, float width)
    {
        var bounds = new InnerRectProvider(button)
        {
            InnerRectMode = side,
            InnerRectSize = new Vector2(width),
            BorderPadding = side == InnerRectMode.Center ? new Borders(0) : new Borders(7, 0, 7, 0)
        };
        WidgetSingleSprite.AttachNew(button, icon, SpriteScaleMode.FitMaintainAspect, rectProvider: bounds);
        return bounds;
    }

    internal void Settings(Button button)
    {
        if (GameApp.Rules.Menus.SettingsIcon is { } gear) Attach(button, gear, InnerRectMode.Center, 36);
        else button.Text = L10n.T("ui.action.settings");
    }

    internal void Workshop(Button button)
    {
        if (Steam is { } steam) Attach(button, steam, InnerRectMode.Center, 22);
        else button.Text = L10n.T("ui.lists.menu.workshop");
    }

    private static Texture? ToolIcon(bool filter) => CachedChrome(filter ? "tool/filter" : "tool/sort", () =>
    {
        using var image = new Drawing.Bitmap(64, 64);
        using (var g = Drawing.Graphics.FromImage(image))
        using (var pen = new Drawing.Pen(Drawing.Color.FromArgb(153, 221, 255), 5))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            pen.LineJoin = Drawing.Drawing2D.LineJoin.Round;
            pen.StartCap = pen.EndCap = Drawing.Drawing2D.LineCap.Round;
            if (filter)
                g.DrawPolygon(pen, new Drawing.Point[] { new(6, 10), new(58, 10), new(38, 34), new(38, 49), new(26, 56), new(26, 34) });
            else
            {
                g.DrawLine(pen, 8, 13, 35, 13);
                g.DrawLine(pen, 8, 30, 28, 30);
                g.DrawLine(pen, 8, 47, 21, 47);
                g.DrawLine(pen, 46, 10, 46, 54);
                g.DrawLines(pen, new Drawing.Point[] { new(34, 42), new(46, 54), new(58, 42) });
            }
        }
        return FromBitmap(image, mipLevels: 1);
    });

    internal Texture? Spinner() => CachedChrome("tool/spinner", () =>
    {
        using var image = new Drawing.Bitmap(64, 64, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(image))
        using (var trackPen = new Drawing.Pen(Drawing.Color.FromArgb(52, 118, 202, 255), 5f))
        using (var arcPen = new Drawing.Pen(Drawing.Color.FromArgb(232, 86, 208, 255), 5.2f))
        using (var tipPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 214, 246, 255), 5.2f))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            arcPen.StartCap = arcPen.EndCap = Drawing.Drawing2D.LineCap.Round;
            tipPen.StartCap = tipPen.EndCap = Drawing.Drawing2D.LineCap.Round;
            var bounds = new Drawing.RectangleF(9f, 9f, 46f, 46f);
            g.DrawEllipse(trackPen, bounds);
            g.DrawArc(arcPen, bounds, -90f, 255f);
            g.DrawArc(tipPen, bounds, 110f, 55f);
        }
        return FromBitmap(image, mipLevels: 1);
    });

    // Gradually pre-warm UI chrome and C2 squircle textures across idle title-screen frames
    // so even the very first ModDeck open spends ~0 ms on procedural texture generation.
    internal static async Task PrewarmAsync()
    {
        if (App.Graphics == null || App.Director == null) return;
        var warm = new DeckImages();
        var steps = new Action[]
        {
            () => { _ = warm.Spinner(); _ = ToolIcon(true); _ = ToolIcon(false); },
            () => { _ = SidebarTexture(); _ = ImportTexture(); },
            () => { _ = warm.Source(ModInstallSource.Workshop); _ = warm.Source(ModInstallSource.BuiltIn); _ = warm.Source(ModInstallSource.User); },
            () => { _ = SquircleTexture(DockFrostedSpec); _ = SquircleTexture(BtnNormalSpec); },
            () => { _ = SquircleTexture(BtnHoverSpec); _ = SquircleTexture(BtnPressSpec); _ = SquircleTexture(BtnDisabledSpec); },
            () => { _ = SquircleTexture(TabActiveSpec); _ = SquircleTexture(TabHoverActiveSpec); },
            () => { _ = SquircleTexture(TabHoverSpec); _ = SquircleTexture(TabPressSpec); }
        };
        for (int i = 0; i < steps.Length; i++)
        {
            await App.Director.UntilNewFrame(1);
            if (App.Graphics == null) return;
            steps[i]();
        }
    }

    private static Texture? ImportTexture() => CachedChrome("tool/import", () =>
    {
        using var stream = typeof(DeckImages).Assembly.GetManifestResourceStream("ModDeck.ImportLocal.png")
            ?? throw new FileNotFoundException(L10n.T("error.images.missingImportIcon"));
        using var image = new Drawing.Bitmap(stream);
        var rect = new Drawing.Rectangle(0, 0, image.Width, image.Height);
        var data = image.LockBits(rect, Drawing.Imaging.ImageLockMode.ReadWrite, Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int len = data.Stride * image.Height;
            byte[] buf = new byte[len];
            Marshal.Copy(data.Scan0, buf, 0, len);
            for (int y = 0; y < image.Height; y++)
            {
                int row = y * data.Stride;
                for (int x = 0; x < image.Width; x++)
                {
                    int i = row + x * 4;
                    buf[i + 0] = 255;
                    buf[i + 1] = 255;
                    buf[i + 2] = 255;
                }
            }
            Marshal.Copy(buf, 0, data.Scan0, len);
        }
        finally { image.UnlockBits(data); }
        return FromBitmap(image, mipLevels: 1);
    });

    internal void Import(Button button)
    {
        var icon = ImportTexture();
        if (icon == null) { button.Text = L10n.T("ui.dialog.importFallback"); return; }
        AttachTintedStates(button, icon, 22);
    }

    private static Texture? SidebarTexture() => CachedChrome("tool/sidebar", () =>
    {
        using var image = new Drawing.Bitmap(64, 64);
        using (var g = Drawing.Graphics.FromImage(image))
        using (var pen = new Drawing.Pen(Drawing.Color.White, 4.5f))
        using (var bar = new Drawing.Pen(Drawing.Color.White, 3.8f))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            pen.LineJoin = Drawing.Drawing2D.LineJoin.Round;
            bar.StartCap = bar.EndCap = Drawing.Drawing2D.LineCap.Round;
            g.DrawRectangle(pen, 8, 12, 48, 40);
            g.DrawLine(pen, 26, 12, 26, 52);
            g.DrawLine(bar, 14, 23, 20, 23);
            g.DrawLine(bar, 14, 32, 20, 32);
            g.DrawLine(bar, 14, 41, 20, 41);
        }
        return FromBitmap(image, mipLevels: 1);
    });

    internal void Sidebar(Button button)
    {
        var icon = SidebarTexture();
        if (icon == null) { button.Text = "≡"; return; }
        AttachTintedStates(button, icon, 22);
    }

    private static void AttachTintedStates(Button button, Texture icon, float size)
    {
        var bounds = new InnerRectProvider(button) { InnerRectMode = InnerRectMode.Center, InnerRectSize = new Vector2(size) };
        void AddState(InputState state, Color color)
        {
            var sprite = WidgetSingleSprite.AttachNew(button, icon, SpriteScaleMode.FitMaintainAspect, rectProvider: bounds);
            sprite.VertexColor = color;
            button.ComponentToggles[sprite] = new InputStateToggle(button.InputStateController, state);
        }
        AddState(InputState.Normal | InputState.Inactive, new Color(.6f, .867f, 1));
        AddState(InputState.Highlighted, new Color(.92f, .985f, 1));
        AddState(InputState.Pressed | InputState.HotkeyPressed, new Color(.5f, .8f, .98f));
        AddState(InputState.Disabled | InputState.InactiveDisabled, new Color(.6f, .75f, .85f, .37f));
    }

    internal void Sort(Button button)
    {
        if (ToolIcon(false) is { } icon) Attach(button, icon, InnerRectMode.Center, 22);
        else button.Text = L10n.T("ui.dialog.sortFallback");
    }

    internal void Filter(Button button)
    {
        if (ToolIcon(true) is not { } icon) return;
        Attach(button, icon, InnerRectMode.Left, 18);
        var pad = new Borders(28, 0, 6, 0);
        button.StateNormalTextRenderer.Padding = pad;
        button.StateHighlightedTextRenderer.Padding = pad;
        button.StatePressedTextRenderer.Padding = pad;
        button.StateDisabledTextRenderer.Padding = pad;
    }

    internal (float Width, InnerRectProvider? Bounds) SourceBadge(Button button, Mod mod, float height)
    {
        float size = Math.Min(height - 8, 24);
        if (Source(mod.Info.InstallSource) is { } icon)
            return (size + 16, Attach(button, icon, InnerRectMode.Right, size));
        var label = new WidgetTextRenderer(button);
        label.CopySettingsFrom(button.StateNormalTextRenderer);
        label.Text = mod.Source;
        label.SelfActive = true;
        label.FontSize = 14;
        label.HAlignment = HAlignment.Right;
        label.Padding = new Borders(0, 0, 8, 0);
        button.Components.Add(label);
        return (Math.Max(46f, MathF.Ceiling(DeckDialog.EstimateTextWidth(mod.Source, 14)) + 16), null);
    }

    internal (float Width, InnerRectProvider? Bounds) Decorate(Button button, Mod mod, float height)
    {
        if (mod.IconPath is not { } path || LoadImage(path, mipLevels: 1) is not { } author) return (8, null);
        float size = Math.Min(height - 6, 30);
        return (size + 13, Attach(button, author, InnerRectMode.Left, size));
    }

    private static void DecrementRef(SharedCache s, string key)
    {
        if (!s.RefCounts.TryGetValue(key, out int count)) return;
        if (count <= 1) s.RefCounts.Remove(key);
        else s.RefCounts[key] = count - 1;
    }

    private void AcquireRef(SharedCache s, string key, bool isLarge)
    {
        if (!ReferenceEquals(boundStore, s))
        {
            heldSmallKeys.Clear();
            heldLargeKey = null;
            boundStore = s;
        }
        if (!isLarge)
        {
            if (heldSmallKeys.Add(key))
                s.RefCounts[key] = s.RefCounts.GetValueOrDefault(key) + 1;
            return;
        }
        if (string.Equals(heldLargeKey, key, StringComparison.OrdinalIgnoreCase)) return;
        ReleaseLargeLogo();
        heldLargeKey = key;
        s.RefCounts[key] = s.RefCounts.GetValueOrDefault(key) + 1;
        s.ActiveLargeRefCount++;
    }

    internal void ReleaseLargeLogo()
    {
        if (heldLargeKey is not { } oldKey) return;
        heldLargeKey = null;
        if (boundStore is not { } s || !ReferenceEquals(s, shared)) return;
        DecrementRef(s, oldKey);
        s.ActiveLargeRefCount = Math.Max(0, s.ActiveLargeRefCount - 1);
        EvictPool(s.LargeLru, s.LargeLogos, MaxLargeLogos, s.RefCounts);
        DrainDeferredIfSafe(s);
    }

    private static void EvictPool(
        LinkedList<ModImageEntry> lru,
        Dictionary<string, LinkedListNode<ModImageEntry>> map,
        int limit,
        Dictionary<string, int> refCounts)
    {
        if (lru.Count <= limit) return;
        var node = lru.Last;
        while (node != null && lru.Count > limit)
        {
            var prev = node.Previous;
            if (refCounts.GetValueOrDefault(node.Value.Key) <= 0)
            {
                lru.Remove(node);
                map.Remove(node.Value.Key);
                node.Value.Texture?.Dispose();
            }
            node = prev;
        }
    }

    private static void DrainDeferredIfSafe(SharedCache s)
    {
        if (s.RefCounts.Count != 0 || s.DeferredDispose.Count == 0) return;
        for (int i = 0; i < s.DeferredDispose.Count; i++)
            s.DeferredDispose[i].Dispose();
        s.DeferredDispose.Clear();
    }

    internal Texture? LoadImage(string path, int mipLevels = 2)
    {
        var s = Store();
        bool isLarge = mipLevels >= 2;
        var map = isLarge ? s.LargeLogos : s.SmallIcons;
        var lru = isLarge ? s.LargeLru : s.SmallLru;
        int limit = isLarge ? MaxLargeLogos : MaxSmallIcons;

        string key = $"{mipLevels}|{path}";
        long ticks = 0, length = -1;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            ticks = info.LastWriteTimeUtc.Ticks;
            length = info.Length;
        }
        catch { return null; }

        if (map.TryGetValue(key, out var node))
        {
            if (node.Value.Ticks == ticks && node.Value.Length == length)
            {
                if (lru.First != node) { lru.Remove(node); lru.AddFirst(node); }
                AcquireRef(s, key, isLarge);
                return node.Value.Texture;
            }
            if (node.Value.Texture is { } oldTex)
            {
                if (s.RefCounts.GetValueOrDefault(key) > 0) s.DeferredDispose.Add(oldTex);
                else oldTex.Dispose();
            }
            lru.Remove(node);
            map.Remove(key);
        }

        Texture? loaded;
        try
        {
            loaded = App.Graphics.Textures.Load(path, mipLevels: mipLevels, compression: CompressionFormat.None,
                sampleMode: TextureSampleMode.Linear, useExisting: false, hotReload: false);
        }
        catch (Exception e)
        {
            Logger.Log("[ModDeck] " + L10n.T("log.images.skipImage", Path.GetFileName(path), e.Message));
            loaded = null;
        }

        var entry = new ModImageEntry(key, ticks, length, loaded);
        var fresh = lru.AddFirst(entry);
        map[key] = fresh;
        AcquireRef(s, key, isLarge);
        EvictPool(lru, map, limit, s.RefCounts);
        return loaded;
    }

    // Procedural C2-continuous squircle (superellipse p = 4.5, zero curvature jump from straight edges)
    // 9-slice textures using horizontal symmetry, interior fast-path, and algebraic x^4.5 powers.
    private sealed record SquircleSpec(
        string Key,
        int CornerPx,
        float BorderPx,
        (byte R, byte G, byte B, byte A) FillTop,
        (byte R, byte G, byte B, byte A) FillBot,
        (byte R, byte G, byte B, byte A) BorderTop,
        (byte R, byte G, byte B, byte A) BorderBot,
        float TopSheenAlpha = 0f,
        bool Recessed = false);

    private static readonly SquircleSpec DockFrostedSpec = new("squircle/dock/frosted", 22, 2.2f,
        (9, 24, 42, 184), (6, 16, 30, 198), (106, 196, 250, 232), (44, 102, 152, 212), 0.16f);
    private static readonly SquircleSpec BtnNormalSpec = new("squircle/btn/normal", 16, 2.3f,
        (28, 66, 104, 238), (14, 36, 60, 246), (102, 190, 248, 245), (44, 100, 152, 235), 0.34f);
    private static readonly SquircleSpec BtnHoverSpec = new("squircle/btn/hover", 16, 2.4f,
        (40, 96, 148, 248), (20, 54, 88, 250), (148, 224, 255, 255), (74, 158, 224, 245), 0.48f);
    private static readonly SquircleSpec BtnPressSpec = new("squircle/btn/press", 16, 2.3f,
        (22, 50, 80, 248), (11, 28, 48, 250), (86, 178, 242, 250), (52, 118, 178, 240), 0f, Recessed: true);
    private static readonly SquircleSpec BtnDisabledSpec = new("squircle/btn/disabled", 16, 2.1f,
        (18, 36, 56, 212), (11, 23, 37, 222), (62, 104, 142, 220), (38, 68, 98, 210), 0.08f);
    private static readonly SquircleSpec TabActiveSpec = new("squircle/pill/tabActive", 16, 2.2f,
        (30, 92, 148, 228), (18, 60, 102, 236), (120, 210, 255, 250), (56, 146, 214, 235), 0.32f);
    private static readonly SquircleSpec TabHoverActiveSpec = new("squircle/pill/tabHoverActive", 16, 2.0f,
        (42, 114, 178, 96), (26, 78, 128, 108), (132, 218, 255, 215), (76, 166, 232, 185), 0.22f);
    private static readonly SquircleSpec TabHoverSpec = new("squircle/pill/tabHover", 16, 2.0f,
        (26, 64, 102, 152), (16, 44, 74, 164), (78, 152, 214, 185), (46, 102, 152, 165), 0.14f);
    private static readonly SquircleSpec TabPressSpec = new("squircle/pill/tabPress", 16, 2.1f,
        (18, 52, 86, 180), (12, 36, 62, 190), (88, 184, 248, 225), (52, 124, 186, 205), 0f, Recessed: true);
    private static readonly SquircleSpec CalloutSurfaceSpec = new("squircle/pill/calloutSurface", 16, 2.3f,
        (22, 74, 122, 214), (13, 48, 84, 226), (116, 218, 255, 250), (58, 158, 228, 240), 0.30f);
    private static readonly SquircleSpec CalloutHoverSpec = new("squircle/pill/calloutHover", 16, 2.4f,
        (32, 102, 164, 232), (20, 68, 114, 240), (158, 234, 255, 255), (86, 188, 248, 250), 0.42f);

    private static Drawing.Bitmap RenderSquircleBitmap(SquircleSpec spec)
    {
        const int Size = 64;
        const int Half = Size / 2;
        const float Pad = 1.5f;
        const double InvP = 1.0 / 4.5;
        float L = spec.CornerPx;
        float invL = 1f / L;
        float bEdge = -spec.BorderPx;
        float topSpan = Math.Max(4f, L * 0.65f);
        float innerMargin = Pad + spec.BorderPx + 3.5f;
        float cornerBound = Pad + L + 1.2f;

        var bmp = new Drawing.Bitmap(Size, Size, Drawing.Imaging.PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Drawing.Rectangle(0, 0, Size, Size), Drawing.Imaging.ImageLockMode.WriteOnly, Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            byte[] buf = new byte[data.Stride * Size];
            float spanY = Size - 2f * Pad;
            for (int y = 0; y < Size; y++)
            {
                int row = y * data.Stride;
                float cy = y + 0.5f;
                bool yInterior = cy > innerMargin && cy < Size - innerMargin && (cy > Pad + topSpan);
                bool yOutsideCorner = cy > cornerBound && cy < Size - cornerBound;
                float nyMid = Math.Clamp((cy - Pad) / spanY, 0f, 1f);
                float gtMid = spec.Recessed ? 1f - nyMid : nyMid;
                byte fillR = (byte)Math.Clamp(spec.FillTop.R + (spec.FillBot.R - spec.FillTop.R) * gtMid, 0f, 255f);
                byte fillG = (byte)Math.Clamp(spec.FillTop.G + (spec.FillBot.G - spec.FillTop.G) * gtMid, 0f, 255f);
                byte fillB = (byte)Math.Clamp(spec.FillTop.B + (spec.FillBot.B - spec.FillTop.B) * gtMid, 0f, 255f);
                byte fillA = (byte)Math.Clamp(spec.FillTop.A + (spec.FillBot.A - spec.FillTop.A) * gtMid, 0f, 255f);

                // Symmetric horizontally: compute x in 0..31 and mirror directly to 63 - x.
                for (int x = 0; x < Half; x++)
                {
                    int idxL = row + x * 4;
                    int idxR = row + (Size - 1 - x) * 4;
                    float cx = x + 0.5f;

                    // Fast-path interior solid pixels away from border, sheen, and corners.
                    if (yInterior && (cx > cornerBound || (yOutsideCorner && cx > innerMargin)))
                    {
                        buf[idxL + 0] = buf[idxR + 0] = fillB;
                        buf[idxL + 1] = buf[idxR + 1] = fillG;
                        buf[idxL + 2] = buf[idxR + 2] = fillR;
                        buf[idxL + 3] = buf[idxR + 3] = fillA;
                        continue;
                    }

                    float accR = 0, accG = 0, accB = 0, accA = 0;
                    for (int sy = 0; sy < 4; sy++)
                    {
                        float py = y + (sy + 0.5f) * 0.25f;
                        float v = Math.Min(py - Pad, Size - Pad - py);
                        float ny = Math.Clamp((py - Pad) / spanY, 0f, 1f);
                        float topDist = py - Pad;
                        for (int sx = 0; sx < 4; sx++)
                        {
                            float px = x + (sx + 0.5f) * 0.25f;
                            float u = px - Pad; // Since x < Half, px - Pad <= Size - Pad - px
                            float sdf;
                            if (u < L && v < L)
                            {
                                float dx = L - u;
                                float dy = L - v;
                                if (dx <= 0f && dy <= 0f)
                                {
                                    sdf = -Math.Min(u, v);
                                }
                                else
                                {
                                    // Exact p = 4.5 algebraic powers: x^4.5 = x^4 * sqrt(x), x^3.5 = x^3 * sqrt(x)
                                    double ax = dx > 0f ? dx * invL : 0.0;
                                    double ay = dy > 0f ? dy * invL : 0.0;
                                    double sqx = ax > 0.0 ? Math.Sqrt(ax) : 0.0;
                                    double sqy = ay > 0.0 ? Math.Sqrt(ay) : 0.0;
                                    double ax2 = ax * ax, ay2 = ay * ay;
                                    double gx = ax2 * ax * sqx; // ax^3.5
                                    double gy = ay2 * ay * sqy; // ay^3.5
                                    double ap = gx * ax + gy * ay; // ax^4.5 + ay^4.5
                                    double f = Math.Pow(ap, InvP);
                                    double fSafe = f > 1e-8 ? f : 1e-8;
                                    double f35 = fSafe * fSafe * fSafe * Math.Sqrt(fSafe);
                                    double grad = Math.Max(1e-4, Math.Sqrt(gx * gx + gy * gy) / f35);
                                    sdf = (float)((f - 1.0) * L / grad);
                                }
                            }
                            else
                            {
                                sdf = -Math.Min(u, v);
                            }

                            if (sdf > 0.5f) continue;
                            float cov = sdf <= -0.5f ? 1f : 0.5f - sdf;

                            float sr, sg, sb, sa;
                            if (sdf >= bEdge)
                            {
                                float bt = ny;
                                sr = spec.BorderTop.R + (spec.BorderBot.R - spec.BorderTop.R) * bt;
                                sg = spec.BorderTop.G + (spec.BorderBot.G - spec.BorderTop.G) * bt;
                                sb = spec.BorderTop.B + (spec.BorderBot.B - spec.BorderTop.B) * bt;
                                sa = spec.BorderTop.A + (spec.BorderBot.A - spec.BorderTop.A) * bt;
                            }
                            else
                            {
                                float gt = spec.Recessed ? 1f - ny : ny;
                                sr = spec.FillTop.R + (spec.FillBot.R - spec.FillTop.R) * gt;
                                sg = spec.FillTop.G + (spec.FillBot.G - spec.FillTop.G) * gt;
                                sb = spec.FillTop.B + (spec.FillBot.B - spec.FillTop.B) * gt;
                                sa = spec.FillTop.A + (spec.FillBot.A - spec.FillTop.A) * gt;

                                if (spec.TopSheenAlpha > 0f && !spec.Recessed && sdf >= bEdge - 2.6f && topDist < topSpan)
                                {
                                    float fadeY = 1f - topDist / topSpan;
                                    float fadeD = 1f - (bEdge - sdf) / 2.6f;
                                    float sheen = spec.TopSheenAlpha * fadeY * fadeD;
                                    sr += (225f - sr) * sheen;
                                    sg += (246f - sg) * sheen;
                                    sb += (255f - sb) * sheen;
                                    sa = Math.Min(255f, sa + 40f * sheen);
                                }
                            }

                            float a = (sa / 255f) * cov;
                            accR += sr * a;
                            accG += sg * a;
                            accB += sb * a;
                            accA += a;
                        }
                    }

                    float outA = accA / 16f;
                    if (outA > 1e-4f)
                    {
                        byte b = (byte)Math.Clamp(accB / accA, 0f, 255f);
                        byte g = (byte)Math.Clamp(accG / accA, 0f, 255f);
                        byte r = (byte)Math.Clamp(accR / accA, 0f, 255f);
                        byte a = (byte)Math.Clamp(outA * 255f, 0f, 255f);
                        buf[idxL + 0] = buf[idxR + 0] = b;
                        buf[idxL + 1] = buf[idxR + 1] = g;
                        buf[idxL + 2] = buf[idxR + 2] = r;
                        buf[idxL + 3] = buf[idxR + 3] = a;
                    }
                }
            }
            Marshal.Copy(buf, 0, data.Scan0, buf.Length);
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    private static Texture? SquircleTexture(SquircleSpec spec)
    {
        var s = Store();
        if (s.Chrome.TryGetValue(spec.Key, out var cached)) return cached;
        return CachedChrome(spec.Key, () =>
        {
            using var bmp = RenderSquircleBitmap(spec);
            return FromBitmap(bmp, mipLevels: 1);
        });
    }

    private static void ApplySquircleSlice(WidgetNineSlice ns, Texture tex, int cornerTexels, float uiBorder)
    {
        const float Size = 64f;
        float c = cornerTexels;
        float m = Size - 2f * c;
        void Set(GuiSprite sp, float x, float y, float w, float h)
        {
            sp.CopyFrom(new Sprite(tex, Color.White, Vector2.Zero, new Rect(x / Size, y / Size, w / Size, h / Size)));
            sp.Bleed = Borders.Zero;
        }
        Set(ns.TopLeftSprite, 0, 0, c, c);
        Set(ns.TopSprite, c, 0, m, c);
        Set(ns.TopRightSprite, Size - c, 0, c, c);
        Set(ns.LeftSprite, 0, c, c, m);
        Set(ns.CenterSprite, c, c, m, m);
        Set(ns.RightSprite, Size - c, c, c, m);
        Set(ns.BottomLeftSprite, 0, Size - c, c, c);
        Set(ns.BottomSprite, c, Size - c, m, c);
        Set(ns.BottomRightSprite, Size - c, Size - c, c, c);
        ns.Borders = new Borders(uiBorder);
        ns.Bleed = Borders.Zero;
        ns.ProvidedRectPadding = new Borders(-uiBorder);
        ns.Flags = NineSliceFlags.All;
    }

    private static void StyleButtonTexts(Button b, int fontSize, HAlignment align, OversizeMode oversize, Borders padding)
    {
        void Apply(WidgetTextRenderer r)
        {
            r.XmlFormatting = false;
            r.FontSize = fontSize;
            r.HAlignment = align;
            r.OversizeMode = oversize;
            r.Padding = padding;
        }
        Apply(b.StateNormalTextRenderer);
        Apply(b.StateHighlightedTextRenderer);
        Apply(b.StatePressedTextRenderer);
        Apply(b.StateDisabledTextRenderer);
    }

    // Outer frosted glass floating dock container (C2 squircle R_outer = 14px, alpha > 0.70 inside for GPU blur mask)
    internal void ApplyFrostedDockSurface(WidgetNineSlice ns)
    {
        if (SquircleTexture(DockFrostedSpec) is { } tex) ApplySquircleSlice(ns, tex, 24, 14f);
    }

    // Tactile independent action button (C2 squircle R_inner = 9px, concentric with outer R = 14px - 5px padding).
    internal void ApplyTactileButton(Button b, bool left = false, int fontSize = 15, bool skipNormalDisabled = false)
    {
        if (!skipNormalDisabled)
        {
            if (SquircleTexture(BtnNormalSpec) is { } normal) ApplySquircleSlice(b.StateNormalNineSlice, normal, 18, 9f);
            if (SquircleTexture(BtnDisabledSpec) is { } disabled) ApplySquircleSlice(b.StateDisabledNineSlice, disabled, 18, 9f);
        }
        else
        {
            b.StateNormalNineSlice.Flags = NineSliceFlags.None;
            b.StateDisabledNineSlice.Flags = NineSliceFlags.None;
        }
        if (SquircleTexture(BtnHoverSpec) is { } hover) ApplySquircleSlice(b.StateHighlightedNineSlice, hover, 18, 9f);
        if (SquircleTexture(BtnPressSpec) is { } press) ApplySquircleSlice(b.StatePressedNineSlice, press, 18, 9f);

        StyleButtonTexts(b, fontSize, left ? HAlignment.Left : HAlignment.Center,
            left ? OversizeMode.Ellipses : OversizeMode.Shrink,
            left ? new Borders(10, 0, 10, 0) : new Borders(8, 0, 8, 0));
        b.StateNormalTextRenderer.Color = new Color(224 / 255f, 242 / 255f, 255 / 255f);
        b.StateHighlightedTextRenderer.Color = Color.White;
        b.StatePressedTextRenderer.Color = new Color(210 / 255f, 236 / 255f, 255 / 255f);
        b.StateDisabledTextRenderer.Color = new Color(116 / 255f, 146 / 255f, 174 / 255f);
    }

    // Concentric C2 squircle active sliding indicator inside the Intro/Config tab dock (R_inner = 9px)
    internal void ApplySquircleTabIndicator(WidgetNineSlice ns)
    {
        if (SquircleTexture(TabActiveSpec) is { } tex) ApplySquircleSlice(ns, tex, 18, 9f);
    }

    // Concentric C2 squircle tab button (one-time setup)
    internal void ApplySquircleTabButton(Button b, bool active)
    {
        b.StateNormalNineSlice.Flags = NineSliceFlags.None;
        b.StateDisabledNineSlice.Flags = NineSliceFlags.None;
        if (SquircleTexture(TabPressSpec) is { } press) ApplySquircleSlice(b.StatePressedNineSlice, press, 18, 9f);
        StyleButtonTexts(b, 15, HAlignment.Center, OversizeMode.Shrink, new Borders(6, 0, 6, 0));
        b.StateHighlightedTextRenderer.Color = Color.White;
        b.StatePressedTextRenderer.Color = new Color(238 / 255f, 249 / 255f, 255 / 255f);
        b.StateDisabledTextRenderer.Color = new Color(96 / 255f, 122 / 255f, 148 / 255f);
        SetSquircleTabActive(b, active);
    }

    // Fast active-state toggle without touching press/text layout properties
    internal void SetSquircleTabActive(Button b, bool active)
    {
        if (SquircleTexture(active ? TabHoverActiveSpec : TabHoverSpec) is { } hover)
            ApplySquircleSlice(b.StateHighlightedNineSlice, hover, 18, 9f);
        b.StateNormalTextRenderer.Color = active
            ? new Color(240 / 255f, 250 / 255f, 255 / 255f)
            : new Color(156 / 255f, 192 / 255f, 224 / 255f);
    }

    // Single-layer C2 squircle frosted callout surface for the one-time sidebar upgrade hint
    internal void ApplySquircleCalloutSurface(WidgetNineSlice ns)
    {
        if (SquircleTexture(CalloutSurfaceSpec) is { } tex) ApplySquircleSlice(ns, tex, 18, 11f);
    }

    internal void ApplySquircleCalloutButton(Button b)
    {
        b.StateNormalNineSlice.Flags = NineSliceFlags.None;
        b.StateDisabledNineSlice.Flags = NineSliceFlags.None;
        if (SquircleTexture(CalloutHoverSpec) is { } hover)
        {
            ApplySquircleSlice(b.StateHighlightedNineSlice, hover, 18, 11f);
            ApplySquircleSlice(b.StatePressedNineSlice, hover, 18, 11f);
        }
        StyleButtonTexts(b, 14, HAlignment.Center, OversizeMode.Shrink, new Borders(12, 0, 12, 0));
        var normalColor = new Color(230 / 255f, 247 / 255f, 255 / 255f);
        b.StateNormalTextRenderer.Color = normalColor;
        b.StateHighlightedTextRenderer.Color = Color.White;
        b.StatePressedTextRenderer.Color = normalColor;
        b.StateDisabledTextRenderer.Color = normalColor;
    }

    // Release this dialog's texture references; free large detail logos and excess icons
    // once no open dialog holds them, while keeping lightweight shared chrome/squircle textures.
    public void Dispose()
    {
        var s = boundStore;
        bool activeStore = s != null && ReferenceEquals(s, shared);
        if (heldLargeKey is { } largeKey)
        {
            heldLargeKey = null;
            if (activeStore)
            {
                DecrementRef(s!, largeKey);
                s!.ActiveLargeRefCount = Math.Max(0, s.ActiveLargeRefCount - 1);
            }
        }
        if (heldSmallKeys.Count > 0)
        {
            if (activeStore)
            {
                foreach (var key in heldSmallKeys)
                    DecrementRef(s!, key);
            }
            heldSmallKeys.Clear();
        }
        boundStore = null;
        if (!activeStore) return;

        if (s!.ActiveLargeRefCount == 0 && s.LargeLru.Count > 0)
            EvictPool(s.LargeLru, s.LargeLogos, 0, s.RefCounts);
        else
            EvictPool(s.LargeLru, s.LargeLogos, MaxLargeLogos, s.RefCounts);

        EvictPool(s.SmallLru, s.SmallIcons, MaxSmallIcons, s.RefCounts);
        DrainDeferredIfSafe(s);
    }
}
