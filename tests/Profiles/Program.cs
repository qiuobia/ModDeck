using System.Text;
using ModDeck;

// Keep every fixture in the standalone project's output directory.
string root = Path.Combine(AppContext.BaseDirectory, $"profiles-test-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
int checks = 0;
try
{
    var store = new ProfileStore(root);
    Check(store.Folder == Path.Combine(root, "Presets"));
    Check(store.List(out var errors).Count == 0 && errors.Count == 0 && !Directory.Exists(store.Folder));

    const string name = "远航 舰队 #1";
    const string mod = "舰船: # \"特殊\"\\示例";
    const string key = "选项\\\": # {} []";
    const string value = " \"中文\"\n换行\r\n制表\t\\ / : # [] {} 𠮷🚀 ";
    var profile = new Profile(name, [mod, "A", "a", "no-options"], new()
    {
        [mod] = new() { [key] = value, ["空"] = "", ["数字"] = "00123" },
        ["A"] = [], ["a"] = new() { ["flag"] = "false", ["Flag"] = "true" }
    });
    store.Save(profile, false);
    string path = Path.Combine(store.Folder, name + ".yaml");
    Check(File.ReadAllText(path).Contains("远航 舰队"));
    var loaded = store.List(out errors).Single();
    Check(errors.Count == 0 && loaded.Name == name && loaded.Mods.SequenceEqual(profile.Mods));
    Check(loaded.Options[mod][key] == value && loaded.Options[mod]["空"] == "" && loaded.Options[mod]["数字"] == "00123");
    Check(loaded.Options.Count == 3 && loaded.Options["A"].Count == 0 && loaded.Options["a"].Count == 2);

    var empty = new Profile(name, [], []);
    Throws<IOException>(() => store.Save(empty, false));
    Check(store.List(out errors).Single().Options[mod][key] == value);
    store.Save(empty, true);
    Check(store.List(out errors).Single() is { Mods.Length: 0, Options.Count: 0 } && errors.Count == 0);
    Check(!Directory.EnumerateFiles(store.Folder, "*.tmp").Any());

    foreach (string badName in new[] { "", "..", "../escape", "..\\escape", "C:\\escape", "a:b", "CON.txt", "aux", "LPT1", "a.", "b ", "\n" })
    {
        Throws<InvalidDataException>(() => store.Save(empty with { Name = badName }, true));
        Throws<InvalidDataException>(() => store.Delete(badName));
    }
    Throws<InvalidDataException>(() => store.Save(profile with { Mods = [mod, mod] }, true));
    Throws<InvalidDataException>(() => store.Save(empty with { Mods = [" "] }, true));
    Throws<InvalidDataException>(() => store.Save(new(name, ["a"], new() { ["A"] = [] }), true));
    Throws<InvalidDataException>(() => store.Save(new(name, ["a"], new() { ["a"] = new() { [""] = "" } }), true));
    Check(!File.Exists(Path.Combine(root, "escape.yaml")));

    byte[] before = File.ReadAllBytes(path);
    store.Delete(name);
    Check(!File.Exists(path) && store.List(out errors).Count == 0 && errors.Count == 0);
    string trash = Path.Combine(store.Folder, "Trash");
    string deleted = Directory.GetFiles(trash, "*.yaml", SearchOption.AllDirectories).Single();
    Check(Path.GetFileName(deleted) == Path.GetFileName(path) && File.ReadAllBytes(deleted).SequenceEqual(before));
    store.Save(empty, false);
    store.Delete(name);
    Check(Directory.GetFiles(trash, "*.yaml", SearchOption.AllDirectories).Length == 2);

    const string manual = """
        # 仅手工编辑的注释
        name: "旅行"
        mods:
          - "model.example"
        workshop:
          "model.example": "2987654321"

        options:
          "model.example":
            "title": "\u65C5\u884C"
            "text": "# 不是注释"
        """;
    File.WriteAllText(Path.Combine(store.Folder, "旅行.yaml"), manual, new UTF8Encoding(true));
    loaded = store.List(out errors).Single();
    Check(loaded.Options["model.example"]["title"] == "旅行" && loaded.Options["model.example"]["text"] == "# 不是注释");
    Check(loaded.Workshop != null && loaded.Workshop["model.example"] == "2987654321");
    Check(errors.Count == 0);

    var withBoth = new Profile("工坊组合", ["a", "b"], new(),
        new() { ["a"] = "workshop/123456" },
        new() { ["a"] = "123456", ["b"] = "987654321" });
    store.Save(withBoth, false);
    var bothLoaded = store.List(out errors).Single(p => p.Name == "工坊组合");
    Check(errors.Count == 0 && bothLoaded.Sources!["a"] == "workshop/123456" &&
        bothLoaded.Workshop!["a"] == "123456" && bothLoaded.Workshop["b"] == "987654321");
    store.Delete("工坊组合");

    Throws<InvalidDataException>(() => store.Save(new(name, ["a"], new(), Workshop: new() { ["missing"] = "123" }), true));
    Throws<InvalidDataException>(() => store.Save(new(name, ["a"], new(), Workshop: new() { ["a"] = "0" }), true));
    Throws<InvalidDataException>(() => store.Save(new(name, ["a"], new(), Workshop: new() { ["a"] = "not-a-number" }), true));
    Throws<InvalidDataException>(() => store.Save(new(name, ["a"], new(), Workshop: new() { ["a"] = "workshop/123" }), true));

    const string header = "name: \"bad\"\nmods:\n  - \"abc\"\n";
    const string opts = header + "options:\n  \"abc\":\n";
    string bad = Path.Combine(store.Folder, "bad.yaml");
    foreach (string broken in new[]
    {
        "", "name: \"bad\"", "name: \"../escape\"\nmods: []\noptions: {}",
        "name: \"mismatch\"\nmods: []\noptions: {}", header + "  - \"abc\"\noptions: {}",
        header + "options:\n  \"abc\": {}\n  \"abc\": {}", header + "options:\n  \"xyz\": {}",
        opts + "    \"x\": \"1\"\n    \"x\": \"2\"", opts + "    \"x\": true", opts + "    \"x\": \"\\uD800\"",
        opts + "    \"x\": \"\\q\"", opts + "    \"x\": \"unterminated", opts + "  \"x\": \"y\"",
        header + "options: {}\ntrusted: true", header + "options: {}\npath: \"../escape\"",
        header + "options: {}\n---", header + "options: !include ../escape", header + "options: *alias",
        "name: \"bad\"\nmods:\noptions: {}", header + "options:", opts, header + "options: {}\noptions: {}",
        header + "workshop:\n  \"abc\": \"123\"\n  \"abc\": \"456\"\noptions: {}",
        header + "workshop:\n  \"xyz\": \"123\"\noptions: {}",
        header + "workshop:\n  \"abc\": \"0\"\noptions: {}",
        header + "workshop:\noptions: {}",
        header + "workshop:\n  \"abc\": \"123\"\nsources:\n  \"abc\": \"workshop/123\"\noptions: {}"
    })
    {
        File.WriteAllText(bad, broken);
        Check(store.List(out errors).Single().Name == "旅行" && errors.Count == 1 && errors[0].Contains("bad.yaml"));
    }
    File.WriteAllBytes(bad, [0xff, 0xfe, 0xc3, 0x28]);
    Check(store.List(out errors).Count == 1 && errors.Count == 1);
    File.WriteAllBytes(bad, new byte[4 * 1024 * 1024 + 1]);
    Check(store.List(out errors).Count == 1 && errors.Count == 1);
    L10n.SetLanguage("en");
    Check(store.List(out errors).Count == 1 && errors[0].Contains("4 MiB") && errors[0].Contains("exceeds"));
    L10n.SetLanguage("zh-cn");
    Check(store.List(out errors).Count == 1 && errors[0].Contains("4 MiB") && errors[0].Contains("超过"));

    // 1.3.0: Clipboard text format / parse round-trip
    var clipProfile = new Profile("剪贴板联机样板", ["mod.a", "mod.b"],
        new() { ["mod.a"] = new() { ["speed"] = "75", ["note"] = "hello\nworld" } },
        Sources: new() { ["mod.a"] = "workshop/111222" },
        Workshop: new() { ["mod.a"] = "111222", ["mod.b"] = "333444" });
    string formatted = ProfileStore.FormatText(clipProfile);
    var parsedClip = ProfileStore.ParseText("\uFEFF" + formatted);
    Check(parsedClip.Name == clipProfile.Name &&
        parsedClip.Mods.SequenceEqual(clipProfile.Mods) &&
        parsedClip.Options["mod.a"]["speed"] == "75" &&
        parsedClip.Options["mod.a"]["note"] == "hello\nworld" &&
        parsedClip.Sources!["mod.a"] == "workshop/111222" &&
        parsedClip.Workshop!["mod.b"] == "333444");
    Throws<InvalidDataException>(() => ProfileStore.ParseText("not valid yaml at all"));
    Throws<InvalidDataException>(() => ProfileStore.ParseText(new string('a', 4 * 1024 * 1024 + 10)));

    // Wave 1-A regressions: tab whitespace, empty inline sources/workshop, lone surrogate error, Trash pruning
    const string tabbedYaml = "name: \"制表符样板\"\t\n\t\nmods:\t\n  - \"mod.a\"\t\nsources: {}\t\nworkshop: {}\t\noptions: {}\t\n";
    var parsedTabbed = ProfileStore.ParseText(tabbedYaml);
    Check(parsedTabbed.Name == "制表符样板" && parsedTabbed.Mods.SequenceEqual(["mod.a"]) &&
        parsedTabbed.Sources == null && parsedTabbed.Workshop == null && parsedTabbed.Options.Count == 0);
    Throws<InvalidDataException>(() => ProfileStore.ParseText("name: \"bad\"\nmods: []\noptions: {}\n" + "\uD800"));

    string pruneRoot = Path.Combine(root, "prune-trash-test");
    var pruneStore = new ProfileStore(pruneRoot);
    for (int i = 0; i < 35; i++)
    {
        pruneStore.Save(new Profile("temp-prune", [], new()), overwrite: true);
        pruneStore.Delete("temp-prune");
    }
    Check(Directory.GetDirectories(Path.Combine(pruneStore.Folder, "Trash")).Length <= 30);

    Console.WriteLine($"PASS: {checks} profile checks");
}
finally
{
    if (Path.GetDirectoryName(Path.GetFullPath(root)) == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
        && Path.GetFileName(root).StartsWith("profiles-test-", StringComparison.Ordinal))
        Directory.Delete(root, recursive: true);
}

void Check(bool passed)
{
    if (!passed) throw new Exception($"Check {checks + 1} failed.");
    checks++;
}

void Throws<T>(Action run) where T : Exception
{
    try { run(); }
    catch (T) { checks++; return; }
    throw new Exception($"Check {checks + 1} expected {typeof(T).Name}.");
}
