using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ModDeck;

internal sealed record Profile(string Name, string[] Mods, Dictionary<string, Dictionary<string, string>> Options,
    Dictionary<string, string>? Sources = null, Dictionary<string, string>? Workshop = null)
{
    // Only the file timestamp is used for sorting. It is never written to the preset.
    internal DateTime ModifiedUtc { get; init; }
}

internal sealed class ProfileStore(string root)
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions Strings = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly SearchValues<char> InvalidNameChars = SearchValues.Create("<>:\"/\\|?*");
    private static readonly SearchValues<char> ReservedSuffixDigits = SearchValues.Create("123456789¹²³");
    private sealed record CachedProfileFile(long Ticks, long Length, Profile Profile);
    private static readonly ConcurrentDictionary<string, CachedProfileFile> ParseCache = new(StringComparer.OrdinalIgnoreCase);

    private static bool HasControl(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (char.IsControl(s[i])) return true;
        return false;
    }

    private static Profile CloneProfile(Profile p) => p with
    {
        Mods = p.Mods.ToArray(),
        Options = p.Options.ToDictionary(kv => kv.Key, kv => new Dictionary<string, string>(kv.Value, StringComparer.Ordinal), StringComparer.Ordinal),
        Sources = p.Sources == null ? null : new(p.Sources, StringComparer.Ordinal),
        Workshop = p.Workshop == null ? null : new(p.Workshop, StringComparer.Ordinal)
    };

    public string Folder { get; } = Path.Combine(Path.GetFullPath(root), "Presets");

    public List<Profile> List(out List<string> errors)
    {
        errors = [];
        List<Profile> profiles = [];
        HashSet<string> names = new(Names);
        try
        {
            if (!Directory.Exists(Folder)) return profiles;
            CheckLink(Folder);
            foreach (string path in Directory.EnumerateFiles(Folder, "*.yaml").Order(Names))
            {
                try
                {
                    CheckLink(path);
                    var info = new FileInfo(path);
                    if (info.Length > MaxBytes) throw new InvalidDataException(L10n.T("error.profile.size-limit"));
                    long ticks = info.LastWriteTimeUtc.Ticks;
                    long length = info.Length;
                    Profile profile;
                    if (ParseCache.TryGetValue(path, out var cached) && cached.Ticks == ticks && cached.Length == length)
                    {
                        profile = CloneProfile(cached.Profile);
                    }
                    else
                    {
                        using var file = File.OpenRead(path);
                        if (file.Length > MaxBytes) throw new InvalidDataException(L10n.T("error.profile.size-limit"));
                        byte[] bytes = new byte[file.Length];
                        file.ReadExactly(bytes);
                        string yaml = Utf8.GetString(bytes);
                        profile = Parse(yaml.StartsWith('\uFEFF') ? yaml[1..] : yaml) with
                        {
                            ModifiedUtc = File.GetLastWriteTimeUtc(file.SafeFileHandle)
                        };
                        Validate(profile, verifyUtf8: false);
                        if (!Names.Equals(profile.Name, Path.GetFileNameWithoutExtension(path)))
                            throw new InvalidDataException(L10n.T("error.profile.name-file-mismatch"));
                        ParseCache[path] = new CachedProfileFile(profile.ModifiedUtc.Ticks, bytes.Length, CloneProfile(profile));
                    }
                    if (!names.Add(profile.Name)) throw new InvalidDataException(L10n.T("error.profile.duplicate-name"));
                    profiles.Add(profile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    ParseCache.TryRemove(path, out _);
                    errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            errors.Add(L10n.T("error.profile.folder-error", ex.Message));
        }
        return profiles;
    }

    public void Save(Profile profile, bool overwrite)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Validate(profile);
        byte[] data = Utf8.GetBytes(Format(profile));
        if (data.Length > MaxBytes) throw new InvalidDataException(L10n.T("error.profile.size-limit"));

        Directory.CreateDirectory(Folder);
        CheckLink(Folder);
        string path = Path.Combine(Folder, profile.Name + ".yaml");
        if (File.Exists(path))
        {
            if (!overwrite) throw new IOException(L10n.T("error.profile.already-exists"));
            CheckLink(path);
        }

        // Publish only complete documents, even if another save races this one.
        string temp = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bool moved = false;
        try
        {
            using (file) file.Write(data);
            File.Move(temp, path, overwrite);
            moved = true;
            ParseCache.TryRemove(path, out _);
        }
        finally { if (!moved) File.Delete(temp); }
    }

    public void Delete(string name)
    {
        ValidateName(name);
        CheckLink(Folder);
        string path = Path.Combine(Folder, name + ".yaml");
        CheckLink(path);
        string trash = Path.Combine(Folder, "Trash");
        Directory.CreateDirectory(trash);
        CheckLink(trash);
        string archive = Path.Combine(trash, $"{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(archive);
        File.Move(path, Path.Combine(archive, Path.GetFileName(path)));
        ParseCache.TryRemove(path, out _);
    }

    private static void CheckLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException(L10n.T("error.profile.links-forbidden"));
    }

    private static void ValidateName(string name, bool verifyUtf8 = true)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name != name.Trim() || name.EndsWith('.') ||
            name.AsSpan().IndexOfAny(InvalidNameChars) >= 0 || HasControl(name))
            throw new InvalidDataException(L10n.T("error.profile.invalid-name"));

        int dot = name.IndexOf('.');
        ReadOnlySpan<char> stemSpan = (dot >= 0 ? name.AsSpan(0, dot) : name.AsSpan()).TrimEnd();
        if (stemSpan.Length is >= 3 and <= 6)
        {
            if (stemSpan.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                stemSpan.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stemSpan.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stemSpan.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                stemSpan.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
                stemSpan.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                (stemSpan.Length == 4 &&
                 (stemSpan[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stemSpan[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)) &&
                 ReservedSuffixDigits.Contains(stemSpan[3])))
                throw new InvalidDataException(L10n.T("error.profile.reserved-name"));
        }
        if (verifyUtf8) Utf8.GetByteCount(name);
    }

    private static void Validate(Profile profile, bool verifyUtf8 = true)
    {
        ValidateName(profile.Name, verifyUtf8);
        if (profile.Mods is null || profile.Options is null) throw new InvalidDataException(L10n.T("error.profile.missing-fields"));
        HashSet<string> ids = new(profile.Mods.Length, StringComparer.Ordinal);
        foreach (string id in profile.Mods)
        {
            if (string.IsNullOrWhiteSpace(id) || id != id.Trim() || HasControl(id) || !ids.Add(id))
                throw new InvalidDataException(L10n.T("error.profile.invalid-mod-id"));
            if (verifyUtf8) Utf8.GetByteCount(id);
        }
        if (profile.Sources != null)
            foreach (var (id, source) in profile.Sources)
                if (!ids.Contains(id) || string.IsNullOrWhiteSpace(source) || HasControl(source))
                    throw new InvalidDataException(L10n.T("error.profile.invalid-source"));
        if (profile.Workshop != null)
            foreach (var (id, workshopId) in profile.Workshop)
                if (!ids.Contains(id) || !ulong.TryParse(workshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) || parsed == 0)
                    throw new InvalidDataException(L10n.T("error.profile.invalid-workshop"));
        foreach (var (id, options) in profile.Options)
        {
            if (!ids.Remove(id) || options is null) throw new InvalidDataException(L10n.T("error.profile.invalid-options-owner"));
            foreach (var (key, value) in options)
            {
                if (string.IsNullOrWhiteSpace(key) || HasControl(key) || value is null)
                    throw new InvalidDataException(L10n.T("error.profile.invalid-option-pair"));
                if (verifyUtf8)
                {
                    Utf8.GetByteCount(key);
                    Utf8.GetByteCount(value);
                }
            }
        }
    }

    // Fixed-order YAML subset. Only scalar strings use JSON quoting and escapes.
    private static void AppendQuoted(StringBuilder sb, string value)
    {
        bool simple = true;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 || c >= 0x7F || c is '"' or '\\')
            {
                simple = false;
                break;
            }
        }
        if (simple) sb.Append('"').Append(value).Append('"');
        else sb.Append(JsonSerializer.Serialize(value, Strings));
    }

    private static string Format(Profile profile)
    {
        var text = new StringBuilder(256 + profile.Mods.Length * 32);
        text.Append("name: "); AppendQuoted(text, profile.Name); text.AppendLine();
        text.AppendLine(profile.Mods.Length == 0 ? "mods: []" : "mods:");
        foreach (string id in profile.Mods) { text.Append("  - "); AppendQuoted(text, id); text.AppendLine(); }
        if (profile.Sources is { Count: > 0 })
        {
            text.AppendLine("sources:");
            foreach (var (id, source) in profile.Sources)
            {
                text.Append("  "); AppendQuoted(text, id); text.Append(": "); AppendQuoted(text, source); text.AppendLine();
            }
        }
        if (profile.Workshop is { Count: > 0 })
        {
            text.AppendLine("workshop:");
            foreach (var (id, workshopId) in profile.Workshop)
            {
                text.Append("  "); AppendQuoted(text, id); text.Append(": "); AppendQuoted(text, workshopId); text.AppendLine();
            }
        }
        text.AppendLine(profile.Options.Count == 0 ? "options: {}" : "options:");
        foreach (var (id, options) in profile.Options)
        {
            text.Append("  "); AppendQuoted(text, id); text.AppendLine(options.Count == 0 ? ": {}" : ":");
            foreach (var (key, value) in options)
            {
                text.Append("    "); AppendQuoted(text, key); text.Append(": "); AppendQuoted(text, value); text.AppendLine();
            }
        }
        return text.ToString();
    }

    private static Profile Parse(string yaml)
    {
        using var reader = new StringReader(yaml);
        int line = 0;
        string current = Next();
        string name = Scalar(After("name: "));
        current = Next();
        List<string> mods = [];
        if (current != "mods: []")
        {
            Require("mods:");
            current = Next();
            do
            {
                mods.Add(Scalar(After("  - ")));
                current = Next();
            } while (current.StartsWith("  - ", StringComparison.Ordinal));
        }
        else current = Next();

        Dictionary<string, string>? sources = null;
        if (current == "sources:")
        {
            sources = new(StringComparer.Ordinal);
            current = Next();
            do
            {
                var (id, source) = Entry("  ");
                if (!sources.TryAdd(id, Scalar(source))) throw Error("error.profile.parse-duplicate-source-id");
                current = Next();
            } while (current.StartsWith("  ", StringComparison.Ordinal));
        }
        Dictionary<string, string>? workshop = null;
        if (current == "workshop:")
        {
            workshop = new(StringComparer.Ordinal);
            current = Next();
            do
            {
                var (id, steamId) = Entry("  ");
                if (!workshop.TryAdd(id, Scalar(steamId))) throw Error("error.profile.parse-duplicate-workshop-id");
                current = Next();
            } while (current.StartsWith("  ", StringComparison.Ordinal));
        }
        Dictionary<string, Dictionary<string, string>> options = new(StringComparer.Ordinal);
        if (current == "options: {}") current = Next();
        else
        {
            Require("options:");
            current = Next();
            do
            {
                var (id, suffix) = Entry("  ");
                Dictionary<string, string> values = new(StringComparer.Ordinal);
                if (!options.TryAdd(id, values)) throw Error("error.profile.parse-duplicate-options-id");
                if (suffix is not ("" or "{}")) throw Error("error.profile.parse-options-map-required");
                current = Next();
                if (suffix == "{}") continue;
                do
                {
                    var (key, value) = Entry("    ");
                    if (!values.TryAdd(key, Scalar(value))) throw Error("error.profile.parse-duplicate-option-key");
                    current = Next();
                } while (current.StartsWith("    ", StringComparison.Ordinal));
            } while (current != "");
        }
        if (current != "") throw Error("error.profile.parse-extra-content");
        return new(name, [.. mods], options, sources, workshop);

        string Next()
        {
            while (reader.ReadLine() is { } text)
            {
                line++;
                int end = text.Length;
                while (end > 0 && text[end - 1] == ' ') end--;
                if (end == 0) continue;
                int start = 0;
                while (start < end && text[start] == ' ') start++;
                if (start < end && text[start] == '#') continue;
                return end == text.Length ? text : text[..end];
            }
            return "";
        }

        InvalidDataException Error(string key, params object?[] args) => new(L10n.T(key, [line, .. args]));
        void Require(string expected)
        {
            if (current != expected) throw Error("error.profile.parse-expected", expected);
        }
        string After(string prefix) => current.StartsWith(prefix, StringComparison.Ordinal)
            ? current[prefix.Length..] : throw Error("error.profile.parse-expected", prefix);

        string Scalar(string raw)
        {
            if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"') throw Error("error.profile.parse-quoted-string-required");
            bool simple = true;
            for (int i = 1; i < raw.Length - 1; i++)
            {
                char c = raw[i];
                if (c < 0x20 || c is '\\' or '"') { simple = false; break; }
            }
            if (simple) return raw[1..^1];
            try { return JsonSerializer.Deserialize<string>(raw)!; }
            catch (JsonException) { throw Error("error.profile.parse-invalid-string"); }
        }

        (string Key, string Value) Entry(string indent)
        {
            string text = After(indent);
            if (!text.StartsWith('"')) throw Error("error.profile.parse-quoted-key-required");
            for (int i = 1; i < text.Length; i++)
            {
                if (text[i] == '\\') { i++; continue; }
                if (text[i] != '"') continue;
                if (i + 1 >= text.Length || text[i + 1] != ':' || (i + 2 < text.Length && text[i + 2] != ' ')) break;
                return (Scalar(text[..(i + 1)]), text[(i + 2)..].TrimStart(' '));
            }
            throw Error("error.profile.parse-invalid-entry");
        }
    }
}
