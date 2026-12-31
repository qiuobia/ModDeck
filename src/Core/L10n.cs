using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ModDeck;

internal static class L10n
{
    internal static readonly string[] SupportedLanguages =
        ["en", "zh-cn", "zh-tw", "de", "es", "fr", "ja", "pt-br", "ru"];

    private static readonly Dictionary<string, string> CultureNames = new(StringComparer.Ordinal)
    {
        ["en"] = "en-US",
        ["zh-cn"] = "zh-CN",
        ["zh-tw"] = "zh-TW",
        ["de"] = "de-DE",
        ["es"] = "es-ES",
        ["fr"] = "fr-FR",
        ["ja"] = "ja-JP",
        ["pt-br"] = "pt-BR",
        ["ru"] = "ru-RU"
    };

    private sealed class PluralForms
    {
        public string? One;
        public string? Few;
        public string? Many;
        public string? Other;
    }

    private sealed class LanguageTable
    {
        public readonly Dictionary<string, string> Entries;
        public readonly Dictionary<string, PluralForms> Plurals;

        public LanguageTable(Dictionary<string, string> entries, Dictionary<string, PluralForms> plurals) =>
            (Entries, Plurals) = (entries, plurals);
    }

    private sealed class LanguageState
    {
        public readonly string Language;
        public readonly string RawLanguage;
        public readonly string? RawBase;
        public readonly string? UiBase;
        public readonly bool IsCjk;
        public readonly LanguageTable Table;
        public readonly CultureInfo Culture;
        public readonly CompareInfo CompareInfo;
        public readonly StringComparer StringComparer;

        public LanguageState(string lang, string raw)
        {
            Language = lang;
            RawLanguage = raw;
            RawBase = BaseLanguage(raw);
            UiBase = lang == "en" ? null : BaseLanguage(lang);
            IsCjk = lang is "zh-cn" or "zh-tw" or "ja";
            Table = GetTable(lang);
            Culture = CultureInfo.GetCultureInfo(CultureNames[lang]);
            CompareInfo = Culture.CompareInfo;
            StringComparer = CompareInfo.GetStringComparer(CompareOptions.IgnoreCase);
        }
    }

    private static readonly string[] ResourceNames = typeof(L10n).Assembly.GetManifestResourceNames();
    private static readonly ConcurrentDictionary<string, LanguageTable> Tables = new(StringComparer.Ordinal);
    private static readonly LanguageTable EnglishTable = GetTable("en");
    private static volatile LanguageState current = new("en", "en");

    internal static string Language => current.Language;
    internal static string RawLanguage => current.RawLanguage;
    internal static CultureInfo Culture => current.Culture;
    internal static StringComparer StringComparer => current.StringComparer;

    internal static bool SetLanguage(string? id)
    {
        string raw = NormalizeRaw(id);
        string next = NormalizeFromRaw(raw);
        var prev = current;
        if (string.Equals(prev.RawLanguage, raw, StringComparison.Ordinal) &&
            string.Equals(prev.Language, next, StringComparison.Ordinal))
            return false;
        current = new LanguageState(next, raw);
        return true;
    }

    internal static string NormalizeRaw(string? id) =>
        string.IsNullOrWhiteSpace(id) ? "en" : id.Trim().Replace('_', '-').ToLowerInvariant();

    internal static string Normalize(string? id) => NormalizeFromRaw(NormalizeRaw(id));

    private static string NormalizeFromRaw(string code)
    {
        if (code is "zh" or "zh-cn" or "zh-sg" or "zh-hans" || code.StartsWith("zh-hans-", StringComparison.Ordinal))
            return "zh-cn";
        if (code is "zh-tw" or "zh-hk" or "zh-mo" or "zh-hant" || code.StartsWith("zh-hant-", StringComparison.Ordinal))
            return "zh-tw";
        if (code == "de" || code.StartsWith("de-", StringComparison.Ordinal)) return "de";
        if (code == "es" || code.StartsWith("es-", StringComparison.Ordinal)) return "es";
        if (code == "fr" || code.StartsWith("fr-", StringComparison.Ordinal)) return "fr";
        if (code == "ja" || code.StartsWith("ja-", StringComparison.Ordinal)) return "ja";
        if (code == "pt" || code.StartsWith("pt-", StringComparison.Ordinal)) return "pt-br";
        if (code == "ru" || code.StartsWith("ru-", StringComparison.Ordinal)) return "ru";
        return "en";
    }

    internal static string T(string key) => LookupText(current.Table, key);

    internal static string T(string key, object? arg0) =>
        SafeFormat(key, LookupText(current.Table, key), arg0);

    internal static string T(string key, object? arg0, object? arg1) =>
        SafeFormat(key, LookupText(current.Table, key), arg0, arg1);

    internal static string T(string key, params object?[] args)
    {
        string text = LookupText(current.Table, key);
        return args.Length == 0 ? text : SafeFormat(key, text, args);
    }

    internal static string P(string key, int count) => LookupPlural(current, key, count);

    internal static string P(string key, int count, object? arg0) =>
        SafeFormat(key, LookupPlural(current, key, count), arg0);

    internal static string P(string key, int count, object? arg0, object? arg1) =>
        SafeFormat(key, LookupPlural(current, key, count), arg0, arg1);

    internal static string P(string key, int count, params object?[] args)
    {
        string text = LookupPlural(current, key, count);
        return args.Length == 0 ? text : SafeFormat(key, text, args);
    }

    private static string SafeFormat(string key, string text, object? arg0)
    {
        try { return string.Format(CultureInfo.InvariantCulture, text, arg0); }
        catch (FormatException)
        {
            if (EnglishTable.Entries.TryGetValue(key, out var en) && !ReferenceEquals(en, text))
            {
                try { return string.Format(CultureInfo.InvariantCulture, en, arg0); }
                catch (FormatException) { }
            }
            return $"{text} [{arg0}]";
        }
    }

    private static string SafeFormat(string key, string text, object? arg0, object? arg1)
    {
        try { return string.Format(CultureInfo.InvariantCulture, text, arg0, arg1); }
        catch (FormatException)
        {
            if (EnglishTable.Entries.TryGetValue(key, out var en) && !ReferenceEquals(en, text))
            {
                try { return string.Format(CultureInfo.InvariantCulture, en, arg0, arg1); }
                catch (FormatException) { }
            }
            return $"{text} [{arg0}, {arg1}]";
        }
    }

    private static string SafeFormat(string key, string text, object?[] args)
    {
        try { return string.Format(CultureInfo.InvariantCulture, text, args); }
        catch (FormatException)
        {
            if (EnglishTable.Entries.TryGetValue(key, out var en) && !ReferenceEquals(en, text))
            {
                try { return string.Format(CultureInfo.InvariantCulture, en, args); }
                catch (FormatException) { }
            }
            return $"{text} [{string.Join(", ", args)}]";
        }
    }

    internal static string PluralForm(string lang, int count)
    {
        long n = Math.Abs((long)count);
        return lang switch
        {
            "zh-cn" or "zh-tw" or "ja" => "other",
            "fr" => n <= 1 ? "one" : "other",
            "ru" => n % 10 == 1 && n % 100 != 11 ? "one"
                : n % 10 is >= 2 and <= 4 && n % 100 is not (>= 12 and <= 14) ? "few"
                : "many",
            _ => n == 1 ? "one" : "other"
        };
    }

    internal static bool Contains(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return true;
        if (string.IsNullOrEmpty(haystack)) return false;
        if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        var state = current;
        if (state.IsCjk || (Ascii.IsValid(haystack) && Ascii.IsValid(needle))) return false;
        return state.CompareInfo.IndexOf(haystack, needle, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
    }

    internal static string[] SplitSearchWords(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    internal static string Resolve(IReadOnlyDictionary<string, string>? translations, string fallback)
    {
        if (translations == null || translations.Count == 0) return fallback;
        var state = current;
        if (translations.TryGetValue(state.RawLanguage, out var hit)) return hit;
        if (state.Language != "en" && translations.TryGetValue(state.Language, out hit)) return hit;
        if (state.RawBase != null && translations.TryGetValue(state.RawBase, out hit)) return hit;
        if (state.UiBase != null && translations.TryGetValue(state.UiBase, out hit)) return hit;
        if (translations.TryGetValue("en", out hit)) return hit;
        return fallback;
    }

    internal static IReadOnlyDictionary<string, string> Entries(string lang) =>
        GetTable(Normalize(lang)).Entries;

    private static string LookupText(LanguageTable table, string key)
    {
        if (table.Entries.TryGetValue(key, out var text)) return text;
        if (!ReferenceEquals(table, EnglishTable) && EnglishTable.Entries.TryGetValue(key, out text)) return text;
        return key;
    }

    private static string LookupPlural(LanguageState state, string key, int count)
    {
        string form = PluralForm(state.Language, count);
        var table = state.Table;
        if (form != "other" && table.Plurals.TryGetValue(key, out var forms))
        {
            string? exact = form switch { "one" => forms.One, "few" => forms.Few, "many" => forms.Many, _ => forms.Other };
            if (exact != null) return exact;
        }
        if (table.Entries.TryGetValue(key, out var text)) return text;
        if (!ReferenceEquals(table, EnglishTable))
        {
            if (Math.Abs((long)count) == 1 && EnglishTable.Plurals.TryGetValue(key, out var enForms) && enForms.One != null)
                return enForms.One;
            if (EnglishTable.Entries.TryGetValue(key, out text)) return text;
        }
        return key;
    }

    private static string? BaseLanguage(string code)
    {
        int dash = code.IndexOf('-');
        return dash > 0 ? code[..dash] : null;
    }

    private static LanguageTable GetTable(string id) => Tables.GetOrAdd(id, Load);

    private static LanguageTable Load(string id)
    {
        var entries = new Dictionary<string, string>(384, StringComparer.Ordinal);
        var plurals = new Dictionary<string, PluralForms>(32, StringComparer.Ordinal);
        var assembly = typeof(L10n).Assembly;
        string prefix = "ModDeck.Localization." + id + ".";
        foreach (string resource in ResourceNames)
        {
            if (!resource.StartsWith(prefix, StringComparison.Ordinal)) continue;
            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream == null) continue;
            using var doc = JsonDocument.Parse(stream);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                string key = prop.Name;
                string value = prop.Value.GetString()!;
                entries[key] = value;
                int dot = key.LastIndexOf('.');
                if (dot > 0)
                {
                    string suffix = key[(dot + 1)..];
                    if (suffix is "one" or "few" or "many" or "other")
                    {
                        string stem = key[..dot];
                        if (!plurals.TryGetValue(stem, out var forms))
                            plurals[stem] = forms = new PluralForms();
                        switch (suffix)
                        {
                            case "one": forms.One = value; break;
                            case "few": forms.Few = value; break;
                            case "many": forms.Many = value; break;
                            default: forms.Other = value; break;
                        }
                    }
                }
            }
        }
        return new LanguageTable(entries, plurals);
    }
}
