using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ModDeck;

internal sealed class LocalizedText
{
    private readonly string fallback;
    private readonly IReadOnlyDictionary<string, string>? translations;

    internal LocalizedText(string value) => fallback = value;

    internal LocalizedText(IReadOnlyDictionary<string, string> translations, string fallback) =>
        (this.translations, this.fallback) = (translations, fallback);

    internal string Resolve() => L10n.Resolve(translations, fallback);

    internal IEnumerable<string> AllValues() => translations == null
        ? [fallback]
        : translations.Values.Append(fallback).Distinct(StringComparer.Ordinal);
}

internal sealed record ModManifest(
    OptionSpec[] Options,
    string? Icon,
    LocalizedText? Name = null,
    LocalizedText? Description = null,
    string? MinModDeckVersion = null,
    bool RestartRequired = true);

internal sealed record RuleOverrideSpec(
    string TargetPath,
    string Key,
    IReadOnlyDictionary<string, string>? ValueMap = null,
    string Prefix = "",
    string Suffix = "",
    bool? Quote = null,
    IReadOnlyDictionary<string, string[]>? When = null,
    bool CreateIfNotExisting = false,
    bool IgnoreIfNotExisting = false);

internal sealed record OptionSpec(string Key, string LabelValue, string DescriptionValue, string Kind,
    string Default, string[] Choices, decimal Min, decimal Max, decimal Step, string GroupValue = "", string UnitValue = "",
    LocalizedText? LocalizedLabel = null, LocalizedText? LocalizedDescription = null,
    LocalizedText? LocalizedGroup = null, LocalizedText? LocalizedUnit = null,
    IReadOnlyDictionary<string, LocalizedText>? ChoiceLabels = null,
    IReadOnlyDictionary<string, string>? RuleFiles = null,
    RuleOverrideSpec[]? RuleOverrides = null,
    bool RestartRequired = true,
    IReadOnlyDictionary<string, string[]>? When = null,
    string WhenMode = "disable",
    string InputMode = "auto")
{
    public string Label => LocalizedLabel?.Resolve() ?? LabelValue;
    public string Description => LocalizedDescription?.Resolve() ?? DescriptionValue;
    public string Group => LocalizedGroup != null ? LocalizedGroup.Resolve().Trim() : GroupValue;
    public string Unit => LocalizedUnit?.Resolve() ?? UnitValue;
    public string ChoiceLabel(string value) => ChoiceLabels != null && ChoiceLabels.TryGetValue(value, out var label)
        ? label.Resolve() : value;
    internal bool HasRuleActions => (RuleFiles != null && RuleFiles.Count > 0) || (RuleOverrides != null && RuleOverrides.Length > 0);
    internal bool EffectiveRestartRequired => HasRuleActions || RestartRequired;
    internal bool UsesDialogInput => InputMode == "dialog" || (InputMode == "auto" && Kind == "text");
}

internal static class Options
{
    private static readonly JsonSerializerOptions Storage = new()
    {
        AllowDuplicateProperties = false,
        WriteIndented = true
    };
    private static readonly ModManifest EmptyManifest = new([], null);
    private static readonly Version ZeroVersion = new(0, 0, 0);
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());
    private static ReadOnlySpan<byte> PngHeader => [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];

    private sealed record CachedManifest(long Ticks, long Length, ModManifest Manifest, (string Path, long Ticks, long Length)[] Dependencies);
    private static readonly ConcurrentDictionary<string, CachedManifest> ManifestCache = new(StringComparer.OrdinalIgnoreCase);

    private static bool DependenciesMatch((string Path, long Ticks, long Length)[] deps)
    {
        for (int i = 0; i < deps.Length; i++)
        {
            var dep = deps[i];
            var info = new FileInfo(dep.Path);
            if (!info.Exists || info.LastWriteTimeUtc.Ticks != dep.Ticks || info.Length != dep.Length) return false;
        }
        return true;
    }

    private static (string Path, long Ticks, long Length)[] CollectDependencies(ModManifest manifest)
    {
        List<(string Path, long Ticks, long Length)>? list = null;
        void Add(string? p)
        {
            if (string.IsNullOrEmpty(p)) return;
            var info = new FileInfo(p);
            if (!info.Exists) return;
            list ??= [];
            list.Add((p, info.LastWriteTimeUtc.Ticks, info.Length));
        }
        Add(manifest.Icon);
        for (int i = 0; i < manifest.Options.Length; i++)
        {
            var rf = manifest.Options[i].RuleFiles;
            if (rf == null) continue;
            foreach (var p in rf.Values) Add(p);
        }
        return list == null ? [] : list.ToArray();
    }

    private static bool IsAllAsciiWhitespace(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n') return false;
        }
        return true;
    }

    public static OptionSpec[] Schema(string modFolder) => ReadManifest(modFolder).Options;

    internal static OptionSpec[] Schema(string modFolder, out string? icon)
    {
        var manifest = ReadManifest(modFolder);
        icon = manifest.Icon;
        return manifest.Options;
    }

    internal static ModManifest ReadManifest(string modFolder)
    {
        string? icon = null;
        LocalizedText? modName = null;
        LocalizedText? modDescription = null;
        string path = Path.Combine(modFolder, "moddeck.json");
        try
        {
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists) return EmptyManifest;
            long ticks = fileInfo.LastWriteTimeUtc.Ticks;
            long length = fileInfo.Length;
            if (length == 0) return EmptyManifest;
            string cacheKey = fileInfo.FullName;
            if (ManifestCache.TryGetValue(cacheKey, out var cached) &&
                cached.Ticks == ticks && cached.Length == length && DependenciesMatch(cached.Dependencies))
                return cached.Manifest;

            byte[] bytes = File.ReadAllBytes(path);
            ReadOnlySpan<byte> span = bytes;
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span[3..];
            if (IsAllAsciiWhitespace(span)) return EmptyManifest;
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(L10n.T("error.options.schema-object"));
            string? minModDeckVersion = null;
            bool manifestRestartRequired = true;
            if (root.TryGetProperty("icon", out var image) && image.ValueKind == JsonValueKind.String)
                icon = IconFile(modFolder, image.GetString());
            if (root.TryGetProperty("name", out var nameElement))
                modName = ParseLocalizedText(nameElement, "name", trim: true).Localized;
            if (root.TryGetProperty("description", out var descElement))
                modDescription = ParseLocalizedText(descElement, "description").Localized;
            if (root.TryGetProperty("minModDeckVersion", out var minVerElement))
                minModDeckVersion = ParseMinVersion(minVerElement);
            if (root.TryGetProperty("restartRequired", out var restartElement))
                manifestRestartRequired = ParseRestartRequired(restartElement);
            if (!root.TryGetProperty("options", out var items))
            {
                var emptyOptionsManifest = new ModManifest([], icon, modName, modDescription, minModDeckVersion, manifestRestartRequired);
                ManifestCache[cacheKey] = new CachedManifest(ticks, length, emptyOptionsManifest, CollectDependencies(emptyOptionsManifest));
                return emptyOptionsManifest;
            }
            if (items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException(L10n.T("error.options.schema-array"));

            var specs = new List<OptionSpec>();
            var pendingOptionWhen = new List<(int SpecIndex, Dictionary<string, string[]> RawWhen)>();
            var pendingWhen = new List<(int SpecIndex, int OverrideIndex, Dictionary<string, string[]> RawWhen)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray())
            {
                try
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException(L10n.T("error.options.item-object"));
                    string key = Field(item, "key");
                    if (string.IsNullOrWhiteSpace(key) || key != key.Trim())
                        throw new InvalidDataException(L10n.T("error.options.invalid-key"));
                    if (!seen.Add(key)) throw new InvalidDataException(L10n.T("error.options.duplicate-key", key));
                    string kind = Field(item, "kind").ToLowerInvariant();
                    if (kind is not ("bool" or "choice" or "number" or "text"))
                        throw new InvalidDataException(L10n.T("error.options.unknown-kind", kind));

                    string[] choices = [];
                    Dictionary<string, LocalizedText>? choiceLabels = null;
                    decimal min = 0, max = 100, step = 1;
                    if (kind == "choice")
                    {
                        if (!item.TryGetProperty("choices", out var list) || list.ValueKind != JsonValueKind.Array)
                            throw new InvalidDataException(L10n.T("error.options.choices-array"));
                        choices = list.EnumerateArray().Select(x => StringValue(x, "choices")).ToArray();
                        if (choices.Length == 0 || choices.Any(string.IsNullOrWhiteSpace) ||
                            choices.Distinct(StringComparer.Ordinal).Count() != choices.Length)
                            throw new InvalidDataException(L10n.T("error.options.invalid-choices"));
                        if (item.TryGetProperty("choiceLabels", out var labelsElement))
                            choiceLabels = ParseChoiceLabels(labelsElement, choices);
                    }
                    if (kind == "number")
                    {
                        min = Bound(item, "min", min);
                        max = Bound(item, "max", max);
                        step = Bound(item, "step", step);
                        if (min > max || step <= 0)
                            throw new InvalidDataException(L10n.T("error.options.invalid-bounds"));
                    }
                    if (!item.TryGetProperty("default", out var value))
                        throw new InvalidDataException(L10n.T("error.options.missing-field", "default"));
                    string initial = value.ValueKind switch
                    {
                        JsonValueKind.True or JsonValueKind.False when kind == "bool" => value.GetRawText(),
                        JsonValueKind.Number when kind == "number" => value.GetRawText(),
                        _ => StringValue(value, "default")
                    };
                    var (labelValue, localizedLabel) = LocalizedField(item, "label", key);
                    var (descValue, localizedDesc) = LocalizedField(item, "description", "");
                    var (groupValue, localizedGroup) = LocalizedField(item, "group", "", trim: true);
                    var (unitValue, localizedUnit) = kind == "number"
                        ? LocalizedField(item, "unit", "")
                        : ("", (LocalizedText?)null);
                    bool optionRestart = item.TryGetProperty("restartRequired", out var optRestartEl)
                        ? ParseRestartRequired(optRestartEl)
                        : manifestRestartRequired;
                    string whenMode = "disable";
                    if (item.TryGetProperty("whenMode", out var whenModeEl))
                    {
                        string rawMode = StringValue(whenModeEl, "whenMode").Trim().ToLowerInvariant();
                        if (rawMode is not ("disable" or "hide"))
                            throw new InvalidDataException(L10n.T("error.options.invalid-when-mode"));
                        whenMode = rawMode;
                    }
                    string inputMode = "auto";
                    if (item.TryGetProperty("inputMode", out var inputModeEl))
                    {
                        string rawInputMode = StringValue(inputModeEl, "inputMode").Trim().ToLowerInvariant();
                        if (rawInputMode is not ("auto" or "inline" or "dialog"))
                            throw new InvalidDataException(L10n.T("error.options.invalid-input-mode"));
                        inputMode = rawInputMode;
                    }
                    if (item.TryGetProperty("when", out var optionWhenEl))
                        pendingOptionWhen.Add((specs.Count, ParseRawWhen(optionWhenEl)));

                    var spec = new OptionSpec(key, labelValue, descValue, kind, initial, choices, min, max, step,
                        groupValue, unitValue, localizedLabel, localizedDesc, localizedGroup, localizedUnit, choiceLabels,
                        RestartRequired: optionRestart, WhenMode: whenMode, InputMode: inputMode);
                    spec = spec with { Default = Validate(spec, initial) };

                    Dictionary<string, string>? ruleFiles = null;
                    if (item.TryGetProperty("rules", out var rulesElement))
                        ruleFiles = ParseRuleFiles(rulesElement, spec, modFolder);

                    RuleOverrideSpec[]? ruleOverrides = null;
                    if (item.TryGetProperty("ruleOverride", out var overrideElement))
                        ruleOverrides = ParseRuleOverrides(overrideElement, spec, specs.Count, pendingWhen);

                    specs.Add(spec with { RuleFiles = ruleFiles, RuleOverrides = ruleOverrides });
                }
                catch (InvalidDataException e)
                {
                    throw new InvalidDataException(L10n.T("error.options.invalid-item", specs.Count + 1, e.Message), e);
                }
            }
            if (pendingOptionWhen.Count > 0 || pendingWhen.Count > 0)
            {
                var byKey = specs.ToDictionary(s => s.Key, StringComparer.Ordinal);
                foreach (var (specIndex, rawWhen) in pendingOptionWhen)
                {
                    try
                    {
                        var normalizedWhen = ValidateWhenMap(specs[specIndex].Key, rawWhen, byKey);
                        specs[specIndex] = specs[specIndex] with { When = normalizedWhen };
                    }
                    catch (InvalidDataException e)
                    {
                        throw new InvalidDataException(L10n.T("error.options.invalid-item", specIndex + 1, e.Message), e);
                    }
                }
                foreach (var (specIndex, overrideIndex, rawWhen) in pendingWhen)
                {
                    try
                    {
                        var normalizedWhen = ValidateWhenMap(specs[specIndex].Key, rawWhen, byKey);
                        specs[specIndex].RuleOverrides![overrideIndex] = specs[specIndex].RuleOverrides![overrideIndex] with { When = normalizedWhen };
                    }
                    catch (InvalidDataException e)
                    {
                        throw new InvalidDataException(L10n.T("error.options.invalid-item", specIndex + 1, e.Message), e);
                    }
                }
            }
            var manifest = new ModManifest(specs.ToArray(), icon, modName, modDescription, minModDeckVersion, manifestRestartRequired);
            ManifestCache[cacheKey] = new CachedManifest(ticks, length, manifest, CollectDependencies(manifest));
            return manifest;
        }
        catch (FileNotFoundException) { return EmptyManifest; }
        catch (DirectoryNotFoundException) { return EmptyManifest; }
        catch (JsonException e) { throw new InvalidDataException(L10n.T("error.options.invalid-schema-json", e.LineNumber + 1), e); }
        catch (InvalidOperationException e) { throw new InvalidDataException(L10n.T("error.options.invalid-schema-text"), e); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException(L10n.T("error.options.read-manifest", path), e);
        }
    }

    private static (string Value, LocalizedText? Localized) LocalizedField(JsonElement item, string name, string fallback, bool trim = false)
    {
        if (!item.TryGetProperty(name, out var element)) return (fallback, null);
        if (element.ValueKind == JsonValueKind.String)
        {
            string raw = element.GetString()!;
            if (trim) raw = raw.Trim();
            return (raw, null);
        }
        return ParseLocalizedText(element, name, trim);
    }

    private static (string Value, LocalizedText Localized) ParseLocalizedText(JsonElement element, string name, bool trim = false)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            string raw = element.GetString()!;
            if (trim) raw = raw.Trim();
            return (raw, new LocalizedText(raw));
        }
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(L10n.T("error.options.localized-text-required", name));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? first = null;
        foreach (var property in element.EnumerateObject())
        {
            string lang = property.Name;
            if (string.IsNullOrWhiteSpace(lang) || lang != lang.Trim() || lang.Any(char.IsControl))
                throw new InvalidDataException(L10n.T("error.options.invalid-language-code", lang, name));
            string normalized = L10n.NormalizeRaw(lang);
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException(L10n.T("error.options.localized-value-string", lang, name));
            string text = property.Value.GetString()!;
            if (trim) text = text.Trim();
            if (!map.TryAdd(normalized, text))
                throw new InvalidDataException(L10n.T("error.options.duplicate-language", lang, name));
            first ??= text;
        }
        if (map.Count == 0)
            throw new InvalidDataException(L10n.T("error.options.localized-map-empty", name));
        string fallback = map.GetValueOrDefault("en") ?? first!;
        return (fallback, new LocalizedText(map, fallback));
    }

    private static Dictionary<string, LocalizedText> ParseChoiceLabels(JsonElement element, string[] choices)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(L10n.T("error.options.choice-labels-object"));
        var allowed = new HashSet<string>(choices, StringComparer.Ordinal);
        var labels = new Dictionary<string, LocalizedText>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
                throw new InvalidDataException(L10n.T("error.options.unknown-choice-label", property.Name));
            labels[property.Name] = ParseLocalizedText(property.Value, $"choiceLabels.{property.Name}").Localized;
        }
        return labels;
    }

    // A list icon is opt-in and independent of the stock description's Logo. Reject
    // non-local paths and links before opening anything. A bad icon never hides options.
    internal static string? IconFile(string folder, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || !relative.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            string? path = ResolveLocalFile(folder, relative);
            if (path == null) return null;
            using var input = File.OpenRead(path);
            if (input.Length is < 33 or > 1024 * 1024) return null;
            Span<byte> header = stackalloc byte[24];
            input.ReadExactly(header);
            if (!header[..16].SequenceEqual(PngHeader)) return null;
            static bool Size(ReadOnlySpan<byte> b) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b) is > 0 and <= 512;
            return Size(header[16..]) && Size(header[20..]) ? path : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static string? RuleFile(string folder, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || !relative.EndsWith(".rules", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            string? path = ResolveLocalFile(folder, relative);
            if (path == null) return null;
            var info = new FileInfo(path);
            return info.Exists && info.Length <= 4L * 1024 * 1024 ? path : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static string? ResolveLocalFile(string folder, string relative)
    {
        string path = Path.GetFullPath(folder);
        FileAttributes attrs = 0;
        foreach (var part in relative.Split('/', '\\'))
        {
            if (part is "" or "." or ".." || part.EndsWith('.') || part != part.Trim() ||
                part.Contains(':') || part.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0) return null;
            path = Path.Combine(path, part);
            attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return null;
        }
        return (attrs & FileAttributes.Directory) == 0 ? path : null;
    }

    private static Dictionary<string, string> ParseRuleFiles(JsonElement element, OptionSpec spec, string modFolder)
    {
        if (spec.Kind is not ("bool" or "choice"))
            throw new InvalidDataException(L10n.T("error.options.rules-unsupported-kind"));
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(L10n.T("error.options.rules-object"));
        var allowed = spec.Kind == "bool"
            ? new HashSet<string>(["true", "false"], StringComparer.Ordinal)
            : new HashSet<string>(spec.Choices, StringComparer.Ordinal);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
                throw new InvalidDataException(L10n.T("error.options.unknown-rule-value", property.Name));
            string rel = StringValue(property.Value, $"rules.{property.Name}");
            if (rel.Length == 0) continue;
            string? full = RuleFile(modFolder, rel);
            if (full == null)
                throw new InvalidDataException(L10n.T("error.options.invalid-rule-file", rel));
            files[property.Name] = full;
        }
        return files;
    }

    private static RuleOverrideSpec[] ParseRuleOverrides(JsonElement element, OptionSpec spec, int specIndex,
        List<(int SpecIndex, int OverrideIndex, Dictionary<string, string[]> RawWhen)> pendingWhen)
    {
        if (element.ValueKind == JsonValueKind.Object)
            return [ParseRuleOverrideItem(element, spec, specIndex, 0, pendingWhen)];
        if (element.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException(L10n.T("error.options.override-object"));
        var list = new List<RuleOverrideSpec>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(L10n.T("error.options.override-object"));
            list.Add(ParseRuleOverrideItem(item, spec, specIndex, list.Count, pendingWhen));
        }
        if (list.Count == 0)
            throw new InvalidDataException(L10n.T("error.options.override-object"));
        return list.ToArray();
    }

    private static RuleOverrideSpec ParseRuleOverrideItem(JsonElement item, OptionSpec spec, int specIndex, int overrideIndex,
        List<(int SpecIndex, int OverrideIndex, Dictionary<string, string[]> RawWhen)> pendingWhen)
    {
        string targetPath = Field(item, "in");
        if (string.IsNullOrWhiteSpace(targetPath) || targetPath.Any(c => char.IsControl(c)))
            throw new InvalidDataException(L10n.T("error.options.invalid-override-value", "in"));
        string key = Field(item, "key");
        if (!IsValidOverrideKey(key))
            throw new InvalidDataException(L10n.T("error.options.invalid-override-key", key));

        bool? quote = OptionalBool(item, "quote");
        bool createIfNotExisting = OptionalBool(item, "createIfNotExisting") ?? false;
        bool ignoreIfNotExisting = OptionalBool(item, "ignoreIfNotExisting") ?? false;
        string prefix = Field(item, "prefix", "");
        string suffix = Field(item, "suffix", "");
        bool willQuote = quote ?? (spec.Kind == "text");
        if (!willQuote && (!IsSafeFragment(prefix) || !IsSafeFragment(suffix)))
            throw new InvalidDataException(L10n.T("error.options.invalid-override-value", "prefix/suffix"));

        Dictionary<string, string>? map = null;
        if (item.TryGetProperty("map", out var mapElement))
        {
            if (mapElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(L10n.T("error.options.invalid-override-value", "map"));
            map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in mapElement.EnumerateObject())
            {
                string canonicalKey;
                try { canonicalKey = Validate(spec, property.Name); }
                catch (InvalidDataException)
                {
                    throw new InvalidDataException(L10n.T("error.options.invalid-override-value", $"map.{property.Name}"));
                }
                string mapped = StringValue(property.Value, $"map.{property.Name}");
                if (!IsSafeScalarLiteral(mapped))
                    throw new InvalidDataException(L10n.T("error.options.invalid-override-value", $"map.{property.Name}"));
                map[canonicalKey] = mapped;
            }
        }

        if (item.TryGetProperty("when", out var whenElement))
            pendingWhen.Add((specIndex, overrideIndex, ParseRawWhen(whenElement)));

        var result = new RuleOverrideSpec(targetPath, key, map, prefix, suffix, quote, null, createIfNotExisting, ignoreIfNotExisting);
        // Validate that the option's own default value (and all choices/bool values) produce safe ObjectText scalars.
        _ = FormatRuleOverrideValue(spec, result, spec.Default);
        if (spec.Kind == "choice")
            foreach (var c in spec.Choices) _ = FormatRuleOverrideValue(spec, result, c);
        else if (spec.Kind == "bool")
        {
            _ = FormatRuleOverrideValue(spec, result, "true");
            _ = FormatRuleOverrideValue(spec, result, "false");
        }
        return result;
    }

    private static string ParseMinVersion(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException(L10n.T("error.options.invalid-min-version"));
        string raw = element.GetString()!;
        if (!TryParseVersion(raw, out _))
            throw new InvalidDataException(L10n.T("error.options.invalid-min-version"));
        return raw;
    }

    private static bool ParseRestartRequired(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new InvalidDataException(L10n.T("error.options.invalid-restart-required"))
    };

    private static bool TryParseVersionParts(string? text, out int major, out int minor, out int patch)
    {
        major = minor = patch = 0;
        if (string.IsNullOrEmpty(text)) return false;
        ReadOnlySpan<char> span = text.AsSpan();
        if (char.IsWhiteSpace(span[0]) || char.IsWhiteSpace(span[^1])) return false;
        int dot1 = span.IndexOf('.');
        if (dot1 <= 0) return false;
        var rest = span[(dot1 + 1)..];
        int dot2 = rest.IndexOf('.');
        ReadOnlySpan<char> p0 = span[..dot1];
        ReadOnlySpan<char> p1;
        ReadOnlySpan<char> p2;
        if (dot2 < 0)
        {
            p1 = rest;
            p2 = default;
        }
        else
        {
            p1 = rest[..dot2];
            p2 = rest[(dot2 + 1)..];
            if (p2.Length == 0 || p2.IndexOf('.') >= 0) return false;
        }
        if (!ParseDigits(p0, out major) || !ParseDigits(p1, out minor)) return false;
        if (dot2 >= 0 && !ParseDigits(p2, out patch)) return false;
        return true;

        static bool ParseDigits(ReadOnlySpan<char> s, out int num)
        {
            num = 0;
            if (s.Length == 0) return false;
            for (int i = 0; i < s.Length; i++)
                if (!char.IsAsciiDigit(s[i])) return false;
            return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out num);
        }
    }

    internal static bool TryParseVersion(string? text, out Version version)
    {
        if (!TryParseVersionParts(text, out int major, out int minor, out int patch))
        {
            version = ZeroVersion;
            return false;
        }
        version = new Version(major, minor, patch);
        return true;
    }

    internal static bool RequiresNewerModDeck(string? minVersion, Version? current = null)
    {
        if (string.IsNullOrEmpty(minVersion) || !TryParseVersionParts(minVersion, out int major, out int minor, out int patch))
            return false;
        var cur = current ?? ModDeckApi.ParsedVersion;
        if (major != cur.Major) return major > cur.Major;
        if (minor != cur.Minor) return minor > cur.Minor;
        return patch > Math.Max(0, cur.Build);
    }

    private static Dictionary<string, string[]> ParseRawWhen(JsonElement whenElement)
    {
        if (whenElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(L10n.T("error.options.invalid-when"));
        var rawWhen = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var property in whenElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                var expected = property.Value.EnumerateArray().Select(ScalarConditionValue).ToArray();
                if (expected.Length == 0)
                    throw new InvalidDataException(L10n.T("error.options.invalid-when"));
                rawWhen[property.Name] = expected;
            }
            else
            {
                rawWhen[property.Name] = [ScalarConditionValue(property.Value)];
            }
        }
        if (rawWhen.Count == 0)
            throw new InvalidDataException(L10n.T("error.options.invalid-when"));
        return rawWhen;
    }

    private static Dictionary<string, string[]> ValidateWhenMap(string ownerKey, Dictionary<string, string[]> rawWhen,
        Dictionary<string, OptionSpec> byKey)
    {
        var normalized = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (condKey, condValues) in rawWhen)
        {
            if (condKey == ownerKey)
                throw new InvalidDataException(L10n.T("error.options.when-self-reference", ownerKey));
            if (!byKey.TryGetValue(condKey, out var targetSpec))
                throw new InvalidDataException(L10n.T("error.options.unknown-when-key", condKey));
            var validated = new string[condValues.Length];
            for (int i = 0; i < condValues.Length; i++)
            {
                try { validated[i] = Validate(targetSpec, condValues[i]); }
                catch (InvalidDataException)
                {
                    throw new InvalidDataException(L10n.T("error.options.invalid-when-value", condKey, condValues[i]));
                }
            }
            normalized[condKey] = validated;
        }
        return normalized;
    }

    private static bool? OptionalBool(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException(L10n.T("error.options.invalid-override-value", name))
        };
    }

    private static string ScalarConditionValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        JsonValueKind.Number => value.GetRawText(),
        _ => throw new InvalidDataException(L10n.T("error.options.invalid-when"))
    };

    private static bool IsValidOverrideKey(string key) =>
        key.Length > 0 && key.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.');

    private static bool IsSafeFragment(string text) =>
        !text.Any(c => char.IsControl(c) || c is '{' or '}' or '[' or ']' or ';' or '"') &&
        !text.Contains("//", StringComparison.Ordinal) &&
        !text.Contains("/*", StringComparison.Ordinal);

    private static bool IsSafeScalarLiteral(string text) =>
        !string.IsNullOrWhiteSpace(text) &&
        !text.Any(c => char.IsControl(c) || c is '{' or '}' or '[' or ']' or ';') &&
        !text.Contains("//", StringComparison.Ordinal) &&
        !text.Contains("/*", StringComparison.Ordinal);

    internal static Dictionary<string, string> ResolveValues(OptionSpec[] specs, IReadOnlyDictionary<string, string>? saved)
    {
        var values = new Dictionary<string, string>(specs.Length, StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            string resolved = spec.Default;
            if (saved != null && saved.TryGetValue(spec.Key, out var raw))
            {
                try { resolved = Validate(spec, raw); }
                catch (InvalidDataException) { resolved = spec.Default; }
            }
            values[spec.Key] = resolved;
        }
        return values;
    }

    internal static bool MatchesWhen(IReadOnlyDictionary<string, string[]>? when, IReadOnlyDictionary<string, string> values)
    {
        if (when == null || when.Count == 0) return true;
        if (when is Dictionary<string, string[]> dict)
        {
            foreach (var pair in dict)
                if (!values.TryGetValue(pair.Key, out string? actual) || Array.IndexOf(pair.Value, actual) < 0)
                    return false;
            return true;
        }
        foreach (var (key, allowed) in when)
            if (!values.TryGetValue(key, out string? actual) || Array.IndexOf(allowed, actual) < 0)
                return false;
        return true;
    }

    internal static IReadOnlyDictionary<string, string[]>[] EffectiveUiWhenSets(OptionSpec spec)
    {
        if (spec.When is { Count: > 0 }) return [spec.When];
        if ((spec.RuleFiles == null || spec.RuleFiles.Count == 0) && spec.RuleOverrides is { Length: > 0 } ovs)
        {
            for (int i = 0; i < ovs.Length; i++)
                if (ovs[i].When is not { Count: > 0 }) return [];
            var sets = new IReadOnlyDictionary<string, string[]>[ovs.Length];
            for (int i = 0; i < ovs.Length; i++) sets[i] = ovs[i].When!;
            return sets;
        }
        return [];
    }

    internal static bool IsOptionActive(OptionSpec spec, IReadOnlyDictionary<string, string> values)
    {
        if (spec.When is { Count: > 0 }) return MatchesWhen(spec.When, values);
        if ((spec.RuleFiles == null || spec.RuleFiles.Count == 0) && spec.RuleOverrides is { Length: > 0 } ovs)
        {
            bool anyMatch = false;
            for (int i = 0; i < ovs.Length; i++)
            {
                var w = ovs[i].When;
                if (w is not { Count: > 0 }) return true;
                if (!anyMatch && MatchesWhen(w, values)) anyMatch = true;
            }
            return anyMatch;
        }
        return true;
    }

    internal static string QuoteObjectText(string text)
    {
        var sb = new StringBuilder(text.Length + 2);
        sb.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append(@"\r"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\t': sb.Append(@"\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    internal static string FormatRuleOverrideValue(OptionSpec spec, RuleOverrideSpec ov, string value)
    {
        if (ov.ValueMap != null && ov.ValueMap.TryGetValue(value, out string? mapped)) return mapped;
        bool shouldQuote = ov.Quote ?? (spec.Kind == "text");
        string combined = ov.Prefix + value + ov.Suffix;
        if (shouldQuote) return QuoteObjectText(combined);
        if (!IsSafeScalarLiteral(combined))
            throw new InvalidDataException(L10n.T("error.options.invalid-override-value", ov.Key));
        return combined;
    }

    private static string StringValue(JsonElement value, string name) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new InvalidDataException(L10n.T("error.options.string-required", name));

    private static string Field(JsonElement item, string name, string? fallback = null) =>
        item.TryGetProperty(name, out var value) ? StringValue(value, name)
            : fallback ?? throw new InvalidDataException(L10n.T("error.options.missing-field", name));

    private static decimal Bound(JsonElement item, string name, decimal fallback) =>
        !item.TryGetProperty(name, out var value) ? fallback
            : value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number
            : throw new InvalidDataException(L10n.T("error.options.decimal-required", name));

    internal static string Format(decimal number) => number.ToString("0.############################", CultureInfo.InvariantCulture);

    internal static decimal ValidateNumber(OptionSpec spec, string value)
    {
        if (value is null) throw new InvalidDataException(L10n.T("error.options.missing-value", spec.Label));
        if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
            throw new InvalidDataException(L10n.T("error.options.number-required", spec.Label));
        if (number < spec.Min || number > spec.Max)
            throw new InvalidDataException(L10n.T("error.options.number-range", spec.Label, Format(spec.Min), Format(spec.Max)));
        if (spec.Step <= 0 || !OnStep(number, spec.Min, spec.Step))
            throw new InvalidDataException(L10n.T("error.options.number-step", spec.Label, Format(spec.Min), Format(spec.Step)));
        return number;
    }

    public static string Validate(OptionSpec spec, string value)
    {
        if (value is null) throw new InvalidDataException(L10n.T("error.options.missing-value", spec.Label));
        switch (spec.Kind)
        {
            case "bool":
                if (bool.TryParse(value, out bool flag)) return flag ? "true" : "false";
                throw new InvalidDataException(L10n.T("error.options.boolean-required", spec.Label));
            case "choice":
                if (Array.IndexOf(spec.Choices, value) >= 0) return value;
                throw new InvalidDataException(L10n.T("error.options.choice-required", spec.Label));
            case "number":
                return Format(ValidateNumber(spec, value));
            case "text":
                return value;
            default:
                throw new InvalidDataException(L10n.T("error.options.unknown-kind", spec.Kind));
        }
    }

    // Compare residues to avoid overflowing when min and value have opposite signs.
    private static bool OnStep(decimal value, decimal min, decimal step)
    {
        decimal a = value % step, b = min % step;
        return a == b || (a > 0 && b < 0 && a - step == b);
    }

    internal static string FileFor(string root, string modId)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(modId))
            throw new ArgumentException(L10n.T("error.options.storage-arguments"));
        Span<byte> digest = stackalloc byte[32];
        int maxBytes = Encoding.UTF8.GetMaxByteCount(modId.Length);
        if (maxBytes <= 256)
        {
            Span<byte> utf8 = stackalloc byte[maxBytes];
            int len = Encoding.UTF8.GetBytes(modId, utf8);
            SHA256.TryHashData(utf8[..len], digest, out _);
        }
        else
        {
            SHA256.TryHashData(Encoding.UTF8.GetBytes(modId), digest, out _);
        }
        string hash = Convert.ToHexStringLower(digest);
        return Path.Combine(Path.GetFullPath(root), $"options-{hash}.json");
    }

    public static Dictionary<string, string> Read(string root, string modId) => ReadMap(FileFor(root, modId), modId);

    internal static Dictionary<string, string> ReadMap(string file, string label)
    {
        if (!File.Exists(file)) return [];
        try
        {
            using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(input, Storage);
            if (values is null) throw new InvalidDataException(L10n.T("error.options.named-map-required", label));
            foreach (var v in values.Values)
                if (v is null) throw new InvalidDataException(L10n.T("error.options.named-map-required", label));
            return values;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException e) { throw new InvalidDataException(L10n.T("error.options.invalid-map-json", label), e); }
    }

    public static void Write(string root, string modId, Dictionary<string, string> values) => WriteMap(FileFor(root, modId), values);

    internal static void WriteMap(string dest, Dictionary<string, string> values)
    {
        if (values is null) throw new InvalidDataException(L10n.T("error.options.map-required"));
        foreach (var v in values.Values)
            if (v is null) throw new InvalidDataException(L10n.T("error.options.map-required"));
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string temp = $"{dest}.{Guid.NewGuid():N}.tmp";
        var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bool moved = false;
        try
        {
            using (output)
            {
                JsonSerializer.Serialize(output, values, Storage);
                output.Flush(flushToDisk: true);
            }
            if (File.Exists(dest)) File.Replace(temp, dest, null);
            else File.Move(temp, dest);
            moved = true;
            ModDeckApi.InvalidateCache(dest);
        }
        finally { if (!moved) File.Delete(temp); }
    }
}

/// <summary>Public API for third-party C# mods. Uses BCL types so mods can call or subscribe via reflection without referencing ModDeck.dll.</summary>
public static class ModDeckApi
{
    public const int ApiVersion = 2;
    public const string Version = "1.2.0";

    internal static readonly Version ParsedVersion = new(1, 2, 0);
    private static readonly IReadOnlyDictionary<string, string> EmptyMap = new Dictionary<string, string>(StringComparer.Ordinal);
    private sealed record CachedOptions(long Ticks, long Length, IReadOnlyDictionary<string, string> Map);
    private static readonly ConcurrentDictionary<string, CachedOptions> ReadCache = new(StringComparer.OrdinalIgnoreCase);
    private static volatile string? _root;
    private static volatile bool _hostLocked;

    internal static string? ConfiguredRoot => _root;

    /// <summary>Raised after ModDeck commits updated options for a mod. Arguments: (modId, committedValues).</summary>
    public static event Action<string, IReadOnlyDictionary<string, string>>? Changed;

    internal static void InvalidateCache(string filePath) => ReadCache.TryRemove(filePath, out _);

    internal static void ConfigureHost(string root)
    {
        _root = Path.GetFullPath(root);
        _hostLocked = true;
        ReadCache.Clear();
    }

    internal static void ConfigureForTests(string? root, bool locked = false)
    {
        _root = root == null ? null : Path.GetFullPath(root);
        _hostLocked = locked;
        ReadCache.Clear();
    }

    public static void Configure(string root)
    {
        if (_hostLocked) return;
        _root = Path.GetFullPath(root);
        ReadCache.Clear();
    }

    private static IReadOnlyDictionary<string, string> ReadCached(string root, string modId)
    {
        string file = Options.FileFor(root, modId);
        var info = new FileInfo(file);
        if (!info.Exists)
        {
            ReadCache.TryRemove(file, out _);
            return EmptyMap;
        }
        long ticks = info.LastWriteTimeUtc.Ticks;
        long len = info.Length;
        if (ReadCache.TryGetValue(file, out var cached) && cached.Ticks == ticks && cached.Length == len)
            return cached.Map;
        var map = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(Options.ReadMap(file, modId), StringComparer.Ordinal));
        ReadCache[file] = new CachedOptions(ticks, len, map);
        return map;
    }

    public static string Get(string modId, string key, string fallback) =>
        TryGet(modId, key, out string value) ? value : fallback;

    public static bool TryGet(string modId, string key, out string value)
    {
        value = "";
        string? root = _root;
        if (root is null || string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(key)) return false;
        try
        {
            var map = ReadCached(root, modId);
            if (map.TryGetValue(key, out string? found))
            {
                value = found;
                return true;
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    public static IReadOnlyDictionary<string, string> GetAll(string modId)
    {
        string? root = _root;
        if (root is null || string.IsNullOrWhiteSpace(modId)) return EmptyMap;
        try { return ReadCached(root, modId); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return EmptyMap;
        }
    }

    internal static void NotifyChanged(string modId, IReadOnlyDictionary<string, string> values, Action<Exception>? onError = null)
    {
        if (_root is { } root)
        {
            try { ReadCache.TryRemove(Options.FileFor(root, modId), out _); }
            catch (ArgumentException) { }
        }
        var handlers = Changed;
        if (handlers is null) return;
        var snapshot = new Dictionary<string, string>(values, StringComparer.Ordinal);
        foreach (var single in handlers.GetInvocationList())
        {
            try { ((Action<string, IReadOnlyDictionary<string, string>>)single)(modId, snapshot); }
            catch (Exception e) { onError?.Invoke(e); }
        }
    }
}
