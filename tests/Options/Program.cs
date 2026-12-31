using System.Globalization;
using System.Text.Json;
using ModDeck;

L10n.SetLanguage("zh-cn");
int passed = 0;
void Check(bool success, string label)
{
    if (!success) throw new Exception(label);
    passed++;
}

void Invalid(Action action, string label)
{
    try { action(); }
    catch (InvalidDataException e) when (e.Message.Any(c => c is >= '一' and <= '龥'))
    {
        passed++;
        return;
    }
    throw new Exception($"应报告中文错误 {label}");
}

var culture = CultureInfo.CurrentCulture;
string bin = AppContext.BaseDirectory;
string work = Directory.CreateDirectory(Path.Combine(bin, $"sandbox-{Guid.NewGuid():N}")).FullName;
string schema = Path.Combine(work, "moddeck.json");
string root = Path.Combine(work, "ModDeck");
const string id = "sample.ui";
try
{
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
    Check(ModDeckApi.Get(id, "x", "unconfigured") == "unconfigured", "初始化前回退");
    Check(Options.Read(root, id).Count == 0 && !Directory.Exists(root), "无存档时只读");
    Check(Options.Schema(work).Length == 0, "未声明");
    foreach (string empty in new[] { "", " \t\n", "{}", "{\"options\":[]}" })
    {
        File.WriteAllText(schema, empty);
        Check(Options.Schema(work).Length == 0, "空声明");
    }
    var example = Options.Schema(bin).ToDictionary(s => s.Key);
    Check(example["compact"] is { Kind: "bool", Default: "false" }, "管理器紧凑布局");
    Check(example["compact"].Label == "紧凑布局" && example["compact"].Group == "界面", "示例 moddeck.json 在简体中文下解析本地化字段");
    Check(example["barStyle"] is { Kind: "choice", Default: "docked" } &&
        example["barStyle"].Choices.SequenceEqual(new[] { "docked", "detailsFloating", "floating" }) &&
        example["barStyle"].ChoiceLabel("docked") == "固定底栏" &&
        example["barStyle"].ChoiceLabel("floating") == "全部悬浮", "底部工具栏样式默认固定底栏并支持三档切换");
    Check(example["cloudPresets"] is { Kind: "bool", Default: "true" } &&
        example["cloudPresets"].Label == "同步样板到 Steam 云存档" &&
        example["cloudPresets"].Group == "样板", "Steam 云存档样板同步默认开启并解析中文标签");
    L10n.SetLanguage("en");
    Check(example["compact"].Label == "Compact layout" && example["compact"].Group == "Interface", "示例 moddeck.json 在英语下解析本地化字段");
    Check(example["barStyle"].Label == "Bottom bar style" && example["barStyle"].ChoiceLabel("docked") == "Docked", "底部工具栏样式英文解析");
    Check(example["cloudPresets"].Label == "Sync presets to Steam Cloud" &&
        example["cloudPresets"].Group == "Presets", "Steam 云存档样板同步英文解析");
    try { Options.Validate(example["compact"], "not-a-bool"); throw new Exception("应抛出英文校验错误"); }
    catch (InvalidDataException e) { Check(e.Message.Contains("Compact layout") && !e.Message.Contains("紧凑布局"), "英文校验错误使用本地化选项名"); }
    L10n.SetLanguage("zh-cn");
    Check(!example.ContainsKey("showIds"), "详细信息由窗口控制，移除列表 ID 开关");
    Check(example["autoTrustAll"] is { Kind: "bool", Default: "false" }, "批量自动信任必须默认关闭");

    File.WriteAllText(schema, """
        {"options":[
          {"key":"visible","kind":"BOOL","default":true},
          {"key":"mode","label":"风格","description":"图标样式","kind":"choice","choices":["low","High"],"default":"low"},
          {"key":"ratio","kind":"number","min":-0.75,"max":1.25,"step":0.5,"default":0.2500,"group":"  比例  ","unit":"×"},
          {"key":"title","kind":"text","default":"  标题  "},
          {"key":"size","kind":"number","default":"1.0"}
        ]}
        """);
    var specs = Options.Schema(work);
    Check(specs[0] is { Kind: "bool", Label: "visible", Description: "", Default: "true" }, "规范化 kind 和默认标签");
    Check(Options.Validate(specs[0], " FALSE ") == "false", "标准布尔");
    Invalid(() => Options.Validate(specs[0], "1"), "布尔类型");
    Check(specs[1].Description == "图标样式" && Options.Validate(specs[1], "High") == "High", "选择项");
    Invalid(() => Options.Validate(specs[1], "high"), "选择项大小写");
    Check(specs[2].Default == "0.25" && Options.Validate(specs[2], "+1.250") == "1.25", "跨区域小数");
    Check(Options.Validate(specs[2], "-0.75") == "-0.75", "负数下限");
    Check(Options.Validate(specs[2], "-0.25") == "-0.25", "负数步长");
    foreach (var val in new[] { "0,25", "-1.25", "1.75", "0.5", "NaN", "", "Infinity" })
        Invalid(() => Options.Validate(specs[2], val), val);
    Check(specs[3].Default == "  标题  " && Options.Validate(specs[3], "") == "", "保留文本");
    Check(specs[4] is { Min: 0, Max: 100, Step: 1, Default: "1" }, "数字缺省值");
    var wide = specs[4] with { Min = decimal.MinValue, Max = decimal.MaxValue };
    Check(Options.Validate(wide, "79228162514264337593543950335") == "79228162514264337593543950335", "超长区间");
    Check(specs[2] is { Group: "比例", Unit: "×" } && specs[0] is { Group: "", Unit: "" }, "分组与单位向后兼容");
    Check(OptionScale.Create(specs[0]) == null && OptionScale.Create(specs[3]) == null, "开关和文本不使用滑条");
    Check(OptionScale.Create(wide) == null, "超大十进制范围使用直接输入");
    Check(OptionScale.Create(specs[4] with { Max = 16777217 }) == null &&
        OptionScale.Create(specs[4] with { Max = 16777216 })?.Last == 16777216, "浮点整数边界");
    var ratio = OptionScale.Create(specs[2])!;
    Check(ratio.Last == 4 && ratio.Index("0.2500") == 2 && ratio.ValueAt(3) == "0.75", "小数索引与手输一致");
    Check(ratio.ValueAt(-1) == "-0.75" && ratio.ValueAt(5) == "1.25", "边界夹取");
    Check(Enumerable.Range(0, 5).All(i => ratio.Index(ratio.ValueAt(i)) == i), "跨零刻度全部可逆");
    Invalid(() => ratio.Index("0.125"), "不允许半档");
    var offGrid = OptionScale.Create(specs[4] with { Min = -1, Max = 1, Step = .3m })!;
    Check(offGrid.Last == 6 && offGrid.ValueAt(6) == "0.8", "不对齐上限取最后可达值");
    Check(OptionScale.Create(specs[4] with { Min = 3, Max = 3 }) is { Last: 0 } single && single.ValueAt(0) == "3", "单一数值不绘制滑条");
    foreach (int count in new[] { 1, 2, 4, 7, 113 })
    {
        var choices = Enumerable.Range(1, count).Select(i => $"第 {i} 档").ToArray();
        var scale = OptionScale.Create(specs[1] with { Choices = choices, Default = choices[0] })!;
        Check(scale.Last == count - 1 && choices.Select((s, i) => scale.ValueAt(i) == s && scale.Index(s) == i).All(x => x), $"{count} 档双向映射");
    }
    Check(OptionScale.Position(0, 232, 32, 6) == 0 && OptionScale.Position(232, 232, 32, 6) == 6, "轨道两端点击");
    Check(OptionScale.Position(116, 232, 32, 3) == 2 && OptionScale.Position(116, 232, 32, 112) == 56, "轨道按滑块中心吸附");
    Check(OptionScale.Position(10, 32, 32, 7) == 0 && OptionScale.Position(5, 90, 20, 0) == 0, "零宽轨道与单档");

    var icons = Directory.CreateDirectory(Path.Combine(work, "ui")).FullName;
    var iconFile = Path.Combine(icons, "a.png");
    byte[] tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    File.WriteAllBytes(iconFile, tinyPng);
    File.WriteAllText(schema, """{"icon":"ui/a.png"}""");
    Check(Options.Schema(work, out string? icon).Length == 0 && icon == iconFile, "仅声明图标");
    Check(Options.IconFile(work, @"ui\a.png") == iconFile, "允许本地子目录");
    foreach (string invalid in new[] { "", "ui/../ui/a.png", "../a.png", "http://host/a.png", "\\\\host\\a.png", iconFile, "ui/no.png", "ui/a.jpg", "ui/a.png:other.png" })
    {
        File.WriteAllText(schema, JsonSerializer.Serialize(new { icon = invalid, options = new[] { new { key = "x", kind = "bool", @default = true } } }));
        Check(Options.Schema(work, out var rejected).Length == 1 && rejected == null, "无效图标不影响选项 " + invalid);
    }
    File.WriteAllText(schema, """{"icon":42,"options":[]}""");
    Check(Options.Schema(work, out var notAString).Length == 0 && notAString == null, "非字符串图标回退");
    File.WriteAllBytes(iconFile, [1, 2, 3]);
    Check(Options.IconFile(work, "ui/a.png") == null, "截断的图标");
    File.WriteAllBytes(iconFile, new byte[80]);
    Check(Options.IconFile(work, "ui/a.png") == null, "无效签名");
    tinyPng[18] = 2;
    File.WriteAllBytes(iconFile, tinyPng);
    Check(Options.IconFile(work, "ui/a.png") == null, "宽度超过 512");
    tinyPng[18] = 0;
    File.WriteAllBytes(iconFile, tinyPng);
    using (var image = File.OpenWrite(iconFile)) image.SetLength(1024 * 1024 + 1);
    Check(Options.IconFile(work, "ui/a.png") == null, "超过 1 MiB");

    File.WriteAllText(schema, """
        {
          "name": {"en": "Sample UI", "zh-cn": "示例界面", "pl": "Przykładowy interfejs"},
          "description": {"en": "English intro", "zh-cn": "中文简介", "de": "Deutsche Beschreibung"},
          "options": [
            {
              "key": "mode",
              "group": {"en": "Display", "zh-cn": "显示", "ja": "表示"},
              "label": {"en": "Mode", "zh-cn": "模式", "pl": "Tryb"},
              "description": {"en": "Choose mode", "zh-cn": "选择模式"},
              "kind": "choice",
              "choices": ["brief", "full"],
              "choiceLabels": {
                "brief": {"en": "Brief", "zh-cn": "精简", "pl": "Krótki"},
                "full": "Full"
              },
              "default": "brief"
            },
            {
              "key": "scale",
              "label": {"ja": "倍率"},
              "kind": "number",
              "min": 1,
              "max": 4,
              "step": 1,
              "unit": {"en": "x", "zh-cn": "倍"},
              "default": 2
            }
          ]
        }
        """);
    var localizedManifest = Options.ReadManifest(work);
    Check(localizedManifest.Name?.Resolve() == "示例界面" && localizedManifest.Description?.Resolve() == "中文简介", "顶层 name 与 description 支持多语言");
    Check(localizedManifest.Options[0].Label == "模式" && localizedManifest.Options[0].Group == "显示" &&
        localizedManifest.Options[0].ChoiceLabel("brief") == "精简" && localizedManifest.Options[0].ChoiceLabel("full") == "Full" &&
        localizedManifest.Options[1].Unit == "倍" && localizedManifest.Options[1].Label == "倍率", "选项字段与 choiceLabels 中文解析");
    L10n.SetLanguage("pl-PL");
    Check(L10n.Language == "en" && L10n.RawLanguage == "pl-pl" &&
        localizedManifest.Name?.Resolve() == "Przykładowy interfejs" &&
        localizedManifest.Options[0].Label == "Tryb" &&
        localizedManifest.Options[0].ChoiceLabel("brief") == "Krótki" &&
        localizedManifest.Options[0].Group == "Display", "社区语言按原始语言代码精确或前缀匹配并回退英语");
    L10n.SetLanguage("de-AT");
    Check(L10n.Language == "de" && localizedManifest.Description?.Resolve() == "Deutsche Beschreibung" &&
        localizedManifest.Options[0].Label == "Mode" && localizedManifest.Options[1].Unit == "x", "区域代码回退主语言及英语");
    Check(Options.Validate(localizedManifest.Options[0], "brief") == "brief", "choiceLabels 不改变存储值校验");
    L10n.SetLanguage("zh-cn");

    foreach (string badLocalized in new[]
    {
        """{"name":123}""",
        """{"name":{}}""",
        """{"description":{"en":42}}""",
        """{"name":{" ":"x"}}""",
        """{"name":{"zh-cn":"a","zh_CN":"b"}}""",
        """{"options":[{"key":"x","label":123,"kind":"text","default":""}]}""",
        """{"options":[{"key":"x","label":{},"kind":"text","default":""}]}""",
        """{"options":[{"key":"x","kind":"choice","choices":["a"],"choiceLabels":"bad","default":"a"}]}""",
        """{"options":[{"key":"x","kind":"choice","choices":["a"],"choiceLabels":{"b":"B"},"default":"a"}]}"""
    })
    {
        File.WriteAllText(schema, badLocalized);
        Invalid(() => Options.ReadManifest(work), "非法多语言声明 " + badLocalized);
    }

    foreach (string item in new[]
    {
        "null", "{", "{}",
        """{"key":"  ","kind":"text","default":""}""",
        """{"key":"a","key":"b","kind":"text","default":""}""",
        """{"key":"x","kind":"text","default":"a"},{"key":"x","kind":"text","default":"b"}""",
        """{"key":"x","kind":"other","default":"x"}""",
        """{"key":"x","kind":"text","default":false}""",
        """{"key":"x","kind":"bool","default":"yes"}""",
        """{"key":"x","kind":"choice","choices":[],"default":"a"}""",
        """{"key":"x","kind":"choice","choices":["a","a"],"default":"a"}""",
        """{"key":"x","kind":"choice","choices":["a"],"default":"b"}""",
        """{"key":"x","kind":"number","step":0,"default":0}""",
        """{"key":"x","kind":"number","min":20,"max":2,"default":2}""",
        """{"key":"x","kind":"number","step":2,"default":3}"""
    })
    {
        File.WriteAllText(schema, "{\"options\":[" + item + "]}");
        Invalid(() => Options.Schema(work), item);
    }

    ModDeckApi.Configure(root);
    var initial = specs.ToDictionary(x => x.Key, x => x.Default);
    Options.Write(root, id, initial);
    string file = Options.FileFor(root, id);
    using (var json = JsonDocument.Parse(File.ReadAllText(file)))
        Check(json.RootElement.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.String), "所有落盘值均为字符串");
    Check(Options.Read(root, id)["title"] == "  标题  ", "中文读写");
    Check(ModDeckApi.Get(id, "ratio", "none") == "0.25", "作者直接读取");
    Check(ModDeckApi.Get(id, "missing", "fallback") == "fallback", "缺少键回退");
    Check(ModDeckApi.Get("Sample.ui", "visible", "fallback") == "fallback", "不同 ID 隔离");
    var read = typeof(ModDeckApi).GetMethod("Get", [typeof(string), typeof(string), typeof(string)])!;
    Check((string?)read.Invoke(null, [id, "mode", "none"]) == "low", "作者可选反射接入");
    using (var previous = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
    {
        Options.Write(root, id, new() { ["title"] = "新版" });
        Check(JsonSerializer.Deserialize<Dictionary<string, string>>(previous)!["title"] == "  标题  ", "旧句柄保留完整快照");
    }
    Check(ModDeckApi.Get(id, "title", "none") == "新版" && Options.Read(root, id).Count == 1, "原子替换后可重读");
    if (OperatingSystem.IsWindows())
    {
        using var locked = File.OpenRead(file);
        bool failed = false;
        try { Options.Write(root, id, initial); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
        Check(failed && Options.Read(root, id)["title"] == "新版", "替换失败保留原件");
    }
    Check(!Directory.EnumerateFiles(root, "*.tmp").Any(), "清理临时文件");
    foreach (string unusual in new[] { "../outside", @"..\settings.rules", "CON", @"C:\text", "a:b", "../外部/📦" })
    {
        Check(Path.GetDirectoryName(Options.FileFor(root, unusual)) == root, "ID 不作路径");
        Options.Write(root, unusual, new() { ["value"] = unusual });
        Check(ModDeckApi.Get(unusual, "value", "") == unusual, "特殊 ID 读取");
    }
    foreach (string bad in new[] { "null", "{", "{\"a\":false}", "{\"a\":null}", "{\"a\":\"1\",\"a\":\"2\"}" })
    {
        File.WriteAllText(file, bad);
        Invalid(() => Options.Read(root, id), bad);
        Check(ModDeckApi.Get(id, "a", "fallback") == "fallback", "损坏存档回退");
        Check(File.ReadAllText(file) == bad, "读取不重写");
    }

    // Declarative rules & ruleOverride schema tests
    string ruleDir = Directory.CreateDirectory(Path.Combine(work, "rules")).FullName;
    string rZero = Path.Combine(ruleDir, "zero.rules");
    string rLinear = Path.Combine(ruleDir, "linear.rules");
    File.WriteAllText(rZero, "Actions []\n");
    File.WriteAllText(rLinear, "Actions []\n");
    File.WriteAllText(schema, """
        {
          "options": [
            {
              "key": "mode",
              "kind": "choice",
              "choices": ["zero", "linear", "vanilla"],
              "default": "zero",
              "rules": {
                "zero": "rules/zero.rules",
                "linear": "rules/linear.rules",
                "vanilla": ""
              }
            },
            {
              "key": "dragPct",
              "kind": "number",
              "min": 5,
              "max": 100,
              "step": 5,
              "default": 40,
              "ruleOverride": {
                "in": "<ships/terran/terran.rules>/Terran/LinearDrag",
                "key": "Coefficient",
                "suffix": "%",
                "when": { "mode": "linear" }
              }
            },
            {
              "key": "maxSpeed",
              "kind": "number",
              "min": 0,
              "max": 500,
              "step": 25,
              "default": 0,
              "ruleOverride": [
                {
                  "in": "<ships/terran/terran.rules>/Terran",
                  "key": "MaxAbsLinearVelocity",
                  "map": { "0": "Infinity" },
                  "ignoreIfNotExisting": true
                }
              ]
            },
            {
              "key": "tag",
              "kind": "text",
              "default": "hello \"world\"",
              "ruleOverride": {
                "in": "<test.rules>/Root",
                "key": "Label",
                "when": { "mode": ["zero", "linear"] }
              }
            }
          ]
        }
        """);
    var ruleSpecs = Options.Schema(work);
    Check(ruleSpecs[0].HasRuleActions && ruleSpecs[0].RuleFiles!["zero"] == rZero &&
        ruleSpecs[0].RuleFiles!["linear"] == rLinear && !ruleSpecs[0].RuleFiles!.ContainsKey("vanilla"),
        "声明式 rules 文件解析与空串跳过");
    Check(ruleSpecs[1].HasRuleActions && ruleSpecs[1].RuleOverrides!.Length == 1 &&
        Options.FormatRuleOverrideValue(ruleSpecs[1], ruleSpecs[1].RuleOverrides![0], "25") == "25%",
        "数值 ruleOverride 拼接后缀");
    Check(Options.FormatRuleOverrideValue(ruleSpecs[2], ruleSpecs[2].RuleOverrides![0], "0") == "Infinity" &&
        Options.FormatRuleOverrideValue(ruleSpecs[2], ruleSpecs[2].RuleOverrides![0], "250") == "250",
        "数值 ruleOverride map 映射与直出");
    Check(Options.FormatRuleOverrideValue(ruleSpecs[3], ruleSpecs[3].RuleOverrides![0], "a\"b\\c") == "\"a\\\"b\\\\c\"",
        "文本 ruleOverride 自动安全转义加引号");
    var resolvedDefault = Options.ResolveValues(ruleSpecs, null);
    Check(!Options.MatchesWhen(ruleSpecs[1].RuleOverrides![0].When, resolvedDefault) &&
        Options.MatchesWhen(ruleSpecs[3].RuleOverrides![0].When, resolvedDefault),
        "when 单值与数组条件按当前解析值匹配");
    var resolvedLinear = Options.ResolveValues(ruleSpecs, new Dictionary<string, string> { ["mode"] = "linear", ["dragPct"] = "999" });
    Check(resolvedLinear["mode"] == "linear" && resolvedLinear["dragPct"] == "40" &&
        Options.MatchesWhen(ruleSpecs[1].RuleOverrides![0].When, resolvedLinear),
        "ResolveValues 保留有效值并回退越界值");
    Check(Options.RuleFile(work, "rules/zero.rules") == rZero &&
        Options.RuleFile(work, "../zero.rules") == null &&
        Options.RuleFile(work, "rules/zero.txt") == null &&
        Options.RuleFile(work, "rules/missing.rules") == null,
        "RuleFile 严格校验相对路径与扩展名");

    foreach (string badRule in new[]
    {
        """{"options":[{"key":"x","kind":"number","default":1,"rules":{"1":"rules/zero.rules"}}]}""",
        """{"options":[{"key":"x","kind":"bool","default":true,"rules":{"yes":"rules/zero.rules"}}]}""",
        """{"options":[{"key":"x","kind":"choice","choices":["a"],"default":"a","rules":{"b":"rules/zero.rules"}}]}""",
        """{"options":[{"key":"x","kind":"bool","default":true,"rules":{"true":"../escape.rules"}}]}""",
        """{"options":[{"key":"x","kind":"bool","default":true,"rules":{"true":"rules/missing.rules"}}]}""",
        """{"options":[{"key":"x","kind":"number","default":1,"ruleOverride":[]}]}""",
        """{"options":[{"key":"x","kind":"number","default":1,"ruleOverride":{"in":"<a.rules>","key":"bad key"}}]}""",
        """{"options":[{"key":"x","kind":"number","default":1,"ruleOverride":{"in":"<a.rules>","key":"A","map":{"1":"{bad}"}}}]}""",
        """{"options":[{"key":"x","kind":"number","default":1,"ruleOverride":{"in":"<a.rules>","key":"A","suffix":";bad"}}]}""",
        """{"options":[{"key":"x","kind":"number","default":1,"ruleOverride":{"in":"<a.rules>","key":"A","when":{"missing":"1"}}}]}""",
        """{"options":[{"key":"m","kind":"choice","choices":["a"],"default":"a"},{"key":"x","kind":"number","default":1,"ruleOverride":{"in":"<a.rules>","key":"A","when":{"m":"b"}}}]}""",
        """{"minModDeckVersion":"1","options":[]}""",
        """{"minModDeckVersion":"abc","options":[]}""",
        """{"minModDeckVersion":" 1.2.0","options":[]}""",
        """{"restartRequired":"false","options":[]}""",
        """{"sync":"true","options":[]}""",
        """{"options":[{"key":"x","kind":"bool","default":false,"sync":"yes"}]}""",
        """{"options":[{"key":"x","kind":"bool","default":false,"restartRequired":"no"}]}""",
        """{"options":[{"key":"x","kind":"bool","default":false,"whenMode":"collapse"}]}""",
        """{"options":[{"key":"x","kind":"text","default":"","inputMode":"popup"}]}""",
        """{"options":[{"key":"x","kind":"bool","default":false,"when":{"x":true}}]}""",
        """{"options":[{"key":"x","kind":"bool","default":false,"when":{"missing":true}}]}""",
        """{"options":[{"key":"m","kind":"choice","choices":["a"],"default":"a"},{"key":"x","kind":"bool","default":false,"when":{"m":"b"}}]}"""
    })
    {
        File.WriteAllText(schema, badRule);
        Invalid(() => Options.Schema(work), "非法声明式规则 " + badRule);
    }

    // 1.2.0 third-party API, minModDeckVersion, restartRequired, option-level when/whenMode, and ConfigureHost lock
    File.WriteAllText(schema, """
        {
          "minModDeckVersion": "1.2.0",
          "restartRequired": false,
          "options": [
            { "key": "mode", "kind": "choice", "choices": ["off", "basic", "pro"], "default": "off" },
            { "key": "intensity", "kind": "number", "min": 10, "max": 100, "step": 10, "default": 50, "when": { "mode": ["basic", "pro"] }, "whenMode": "disable" },
            { "key": "secret", "kind": "text", "default": "", "when": { "mode": "pro" }, "whenMode": "hide" },
            { "key": "inlineTag", "kind": "text", "default": "tag", "inputMode": "inline" },
            { "key": "dialogNum", "kind": "number", "min": 1, "max": 10, "step": 1, "default": 5, "inputMode": "dialog" },
            { "key": "bootOnly", "kind": "bool", "default": false, "restartRequired": true },
            { "key": "ruleOpt", "kind": "bool", "default": false, "restartRequired": false, "rules": { "true": "rules/zero.rules" } }
          ]
        }
        """);
    var v2Manifest = Options.ReadManifest(work);
    Check(v2Manifest.MinModDeckVersion == "1.2.0" && !Options.RequiresNewerModDeck(v2Manifest.MinModDeckVersion) &&
        Options.RequiresNewerModDeck("9.0.0") && !v2Manifest.RestartRequired,
        "minModDeckVersion 与顶层 restartRequired 解析及版本比较");
    Check(!v2Manifest.Options[0].EffectiveRestartRequired && !v2Manifest.Options[1].EffectiveRestartRequired &&
        v2Manifest.Options[5].EffectiveRestartRequired && v2Manifest.Options[6].EffectiveRestartRequired,
        "选项级 restartRequired 继承、覆写以及声明式规则强制重启");
    Check(!v2Manifest.Options[1].UsesDialogInput && v2Manifest.Options[2].UsesDialogInput &&
        !v2Manifest.Options[3].UsesDialogInput && v2Manifest.Options[4].UsesDialogInput,
        "inputMode 默认策略（number 内联 / text 弹窗）与显式 inline / dialog 强制覆写");
    Check(v2Manifest.Options[1].WhenMode == "disable" && v2Manifest.Options[2].WhenMode == "hide" &&
        !Options.IsOptionActive(v2Manifest.Options[1], new Dictionary<string, string> { ["mode"] = "off" }) &&
        Options.IsOptionActive(v2Manifest.Options[1], new Dictionary<string, string> { ["mode"] = "basic" }) &&
        !Options.IsOptionActive(v2Manifest.Options[2], new Dictionary<string, string> { ["mode"] = "basic" }) &&
        Options.IsOptionActive(v2Manifest.Options[2], new Dictionary<string, string> { ["mode"] = "pro" }),
        "选项级 when 与 whenMode 激活判定");

    Check(ModDeckApi.ApiVersion >= 2 && Options.TryParseVersion(ModDeckApi.Version, out _),
        "ModDeckApi 暴露 ApiVersion 与合法 Version");
    string apiRoot1 = Path.Combine(work, "api-root-1");
    string apiRoot2 = Path.Combine(work, "api-root-2");
    Options.Write(apiRoot1, "third.api.mod", new() { ["mode"] = "pro", ["empty"] = "" });
    ModDeckApi.ConfigureHost(apiRoot1);
    ModDeckApi.Configure(apiRoot2);
    Check(ModDeckApi.ConfiguredRoot == Path.GetFullPath(apiRoot1),
        "ConfigureHost 锁定后忽略外部 Configure 改写");
    Check(ModDeckApi.TryGet("third.api.mod", "mode", out var gotMode) && gotMode == "pro" &&
        ModDeckApi.TryGet("third.api.mod", "empty", out var gotEmpty) && gotEmpty == "" &&
        !ModDeckApi.TryGet("third.api.mod", "missing", out _),
        "ModDeckApi.TryGet 区分空串与缺失键");
    var gotAll = ModDeckApi.GetAll("third.api.mod");
    Check(gotAll.Count == 2 && gotAll["mode"] == "pro" && ModDeckApi.GetAll("missing.mod").Count == 0,
        "ModDeckApi.GetAll 批量读取与缺失回退");

    var seenEvents = new List<string>();
    int listenerErrors = 0;
    Action<string, IReadOnlyDictionary<string, string>> badHandler = (_, _) => throw new InvalidOperationException("boom");
    Action<string, IReadOnlyDictionary<string, string>> goodHandler = (id, vals) => seenEvents.Add($"{id}:{vals["mode"]}");
    ModDeckApi.Changed += badHandler;
    ModDeckApi.Changed += goodHandler;
    try
    {
        ModDeckApi.NotifyChanged("third.api.mod", new Dictionary<string, string> { ["mode"] = "basic" }, _ => listenerErrors++);
    }
    finally
    {
        ModDeckApi.Changed -= badHandler;
        ModDeckApi.Changed -= goodHandler;
        ModDeckApi.ConfigureForTests(null, locked: false);
    }
    Check(listenerErrors == 1 && seenEvents.SequenceEqual(["third.api.mod:basic"]),
        "ModDeckApi.Changed 单监听器异常隔离并继续派发");

    // 1.3.0: sync manifest field (top-level default, option override, forced on declarative rules) & TryParseOptionNumber
    File.WriteAllText(schema, """
        {
          "sync": false,
          "options": [
            { "key": "hudOpt", "kind": "bool", "default": false },
            { "key": "forceSync", "kind": "bool", "default": false, "sync": true },
            { "key": "ruleSync", "kind": "bool", "default": false, "sync": false, "rules": { "true": "rules/zero.rules" } },
            { "key": "speed", "kind": "number", "min": 0, "max": 100, "step": 5, "unit": "%", "default": 50 }
          ]
        }
        """);
    var syncManifest = Options.ReadManifest(work);
    Check(syncManifest.Sync == false &&
        !syncManifest.Options[0].EffectiveSync(modifiesGameplay: true) &&
        !syncManifest.Options[0].EffectiveSync(modifiesGameplay: false) &&
        syncManifest.Options[1].EffectiveSync(modifiesGameplay: true) &&
        !syncManifest.Options[1].EffectiveSync(modifiesGameplay: false) &&
        syncManifest.Options[2].EffectiveSync(modifiesGameplay: true) &&
        !syncManifest.Options[2].EffectiveSync(modifiesGameplay: false),
        "sync 字段支持顶层默认、单项覆写，声明式规则仅在玩法模组强制同步，非玩法模组永不同步");
    File.WriteAllText(schema, """{"options":[{"key":"plain","kind":"bool","default":false}]}""");
    var inheritSync = Options.ReadManifest(work);
    Check(inheritSync.Sync == null &&
        inheritSync.Options[0].EffectiveSync(modifiesGameplay: true) &&
        !inheritSync.Options[0].EffectiveSync(modifiesGameplay: false),
        "省略 sync 时按模组 ModifiesGameplay 自动继承");
    var speedSpec = syncManifest.Options[3];
    Check(Options.TryParseOptionNumber(speedSpec, "75%", snapToBounds: false, out var pctNorm) && pctNorm == "75" &&
        Options.TryParseOptionNumber(speedSpec, " 40 % ", snapToBounds: false, out var pctSpace) && pctSpace == "40" &&
        !Options.TryParseOptionNumber(speedSpec, "73%", snapToBounds: false, out _) &&
        !Options.TryParseOptionNumber(speedSpec, "150%", snapToBounds: false, out _) &&
        Options.TryParseOptionNumber(speedSpec, "73%", snapToBounds: true, out var snapped) && snapped == "75" &&
        Options.TryParseOptionNumber(speedSpec, "150%", snapToBounds: true, out var clamped) && clamped == "100",
        "TryParseOptionNumber 支持单位后缀剥离，区分严格校验与步长吸附");

    // Wave 1-A regressions: overflow-free snapping, OptionScale NaN & trailing-zero scale,
    // when indirect cycles + transitive activity, OTTokenizer lexical guards, 4 MiB manifest cap,
    // missing-icon dependency invalidation, BoundedFileCache batch LRU + version guard, ReadOnly NotifyChanged, L10n SafeFormat.
    Check(Options.TryParseOptionNumber(wide, "42.7", snapToBounds: true, out var wideSnapped) && wideSnapped == "43",
        "TryParseOptionNumber 超宽 decimal 区间吸附不抛 OverflowException");
    var hugeStep = specs[4] with { Min = 0m, Max = 1_000_000_000_000_000_000_000_000_000m, Step = 0.0001m };
    Check(Options.TryParseOptionNumber(hugeStep, "12345.67891", snapToBounds: true, out var hugeSnapped) && hugeSnapped == "12345.6789",
        "TryParseOptionNumber 大跨度小步长无溢出吸附");
    Check(OptionScale.Create(specs[4] with { Min = 0m, Max = 100m, Step = 1.000000000000000000000000000m }) is { Last: 100 },
        "OptionScale.Create 对 JSON 尾随零不无谓溢出");
    Check(OptionScale.Position(float.NaN, 200f, 20f, 10) == 0 &&
        OptionScale.Position(float.PositiveInfinity, 200f, 20f, 10) == 0 &&
        OptionScale.Position(10f, float.NaN, 20f, 10) == 0,
        "OptionScale.Position 遇到 NaN/Infinity 安全返回 0");

    // Indirect when cycles (2-node and 3-node) rejected at manifest read time
    foreach (string cyclic in new[]
    {
        """{"options":[{"key":"a","kind":"bool","default":false,"when":{"b":true}},{"key":"b","kind":"bool","default":false,"when":{"a":true}}]}""",
        """{"options":[{"key":"a","kind":"bool","default":false,"when":{"b":true}},{"key":"b","kind":"bool","default":false,"when":{"c":true}},{"key":"c","kind":"bool","default":false,"when":{"a":true}}]}""",
        """{"options":[{"key":"a","kind":"bool","default":false,"when":{"b":true}},{"key":"b","kind":"bool","default":false,"ruleOverride":{"in":"<x.rules>","key":"B","when":{"a":true}}}]}"""
    })
    {
        File.WriteAllText(schema, cyclic);
        Invalid(() => Options.ReadManifest(work), "when 间接循环依赖 " + cyclic);
    }

    // Transitive when chain C -> B -> A and combined option.when + ruleOverride.when
    File.WriteAllText(schema, """
        {
          "options": [
            { "key": "c", "kind": "bool", "default": false },
            { "key": "b", "kind": "bool", "default": false, "when": { "c": true } },
            { "key": "a", "kind": "number", "min": 0, "max": 100, "step": 10, "default": 50, "when": { "b": true } },
            {
              "key": "combo",
              "kind": "number",
              "min": 0,
              "max": 100,
              "step": 10,
              "default": 20,
              "when": { "c": true },
              "ruleOverride": { "in": "<x.rules>", "key": "Combo", "when": { "b": true } }
            }
          ]
        }
        """);
    var chainManifest = Options.ReadManifest(work);
    var chainOffVals = new Dictionary<string, string> { ["c"] = "false", ["b"] = "true", ["a"] = "50", ["combo"] = "20" };
    Check(!Options.IsOptionEffectivelyActive(chainManifest.Options[1], chainManifest.Options, chainOffVals) &&
        !Options.IsOptionEffectivelyActive(chainManifest.Options[2], chainManifest.Options, chainOffVals) &&
        !Options.GetActiveOptionKeys(chainManifest.Options, chainOffVals).Contains("a"),
        "传递 when 链 C=false 时 B 和 A 均失活");
    var chainHalfVals = new Dictionary<string, string> { ["c"] = "true", ["b"] = "false", ["a"] = "50", ["combo"] = "20" };
    Check(!Options.IsOptionActive(chainManifest.Options[3], chainHalfVals) &&
        !Options.IsOptionEffectivelyActive(chainManifest.Options[3], chainManifest.Options, chainHalfVals) &&
        Options.EffectiveUiWhenSets(chainManifest.Options[3]).Length == 1 &&
        Options.EffectiveUiWhenSets(chainManifest.Options[3])[0].ContainsKey("c") &&
        Options.EffectiveUiWhenSets(chainManifest.Options[3])[0].ContainsKey("b"),
        "option.when 与 ruleOverride.when 同时存在时要求共同满足且 UI 条件合并");
    var chainOnVals = new Dictionary<string, string> { ["c"] = "true", ["b"] = "true", ["a"] = "50", ["combo"] = "20" };
    Check(Options.IsOptionEffectivelyActive(chainManifest.Options[2], chainManifest.Options, chainOnVals) &&
        Options.IsOptionEffectivelyActive(chainManifest.Options[3], chainManifest.Options, chainOnVals) &&
        Options.GetActiveOptionKeys(chainManifest.Options, chainOnVals).SetEquals(["c", "b", "a", "combo"]),
        "传递 when 链全满足时全链激活");

    // OTTokenizer lexical guards
    Check(Options.IsValidOverrideKey("Valid_Key.1") && !Options.IsValidOverrideKey("bad-key") &&
        !Options.IsValidOverrideKey("12345") && !Options.IsValidOverrideKey(".."),
        "IsValidOverrideKey 对齐 OTTokenizer 禁止连字符、纯数字与纯点");
    Check(Options.IsSafeScalarLiteral("25%") && Options.IsSafeScalarLiteral("Infinity") &&
        !Options.IsSafeScalarLiteral("&<a.rules>/Node") && !Options.IsSafeScalarLiteral("a=b") &&
        !Options.IsSafeScalarLiteral("a:b") && !Options.IsSafeScalarLiteral("a,b") && !Options.IsSafeScalarLiteral("a?b"),
        "IsSafeScalarLiteral 拦截 & ? : , = 注入字符");
    Invalid(() => Options.QuoteObjectText("abc\0def"), "QuoteObjectText 拒绝 NUL 等控制字符");

    // Missing icon dependency later added invalidates ManifestCache
    string lateIconDir = Directory.CreateDirectory(Path.Combine(work, "late-icon-mod")).FullName;
    string lateIconPath = Path.Combine(lateIconDir, "late.png");
    File.WriteAllText(Path.Combine(lateIconDir, "moddeck.json"), """{"icon":"late.png","options":[]}""");
    Check(Options.Schema(lateIconDir, out var lateIconBefore).Length == 0 && lateIconBefore == null,
        "缺失图标初次读取返回 null");
    File.WriteAllBytes(lateIconPath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
    Check(Options.Schema(lateIconDir, out var lateIconAfter).Length == 0 && lateIconAfter == lateIconPath,
        "事后补放图标立即失效 ManifestCache 并返回有效路径");

    // Manifest > 4 MiB rejected
    string hugeManifestDir = Directory.CreateDirectory(Path.Combine(work, "huge-manifest")).FullName;
    using (var hugeFs = File.Create(Path.Combine(hugeManifestDir, "moddeck.json")))
        hugeFs.SetLength(4 * 1024 * 1024 + 16);
    Invalid(() => Options.ReadManifest(hugeManifestDir), "超过 4 MiB 的 moddeck.json 被拒绝");

    // BoundedFileCache batch LRU eviction + version guard against stale writeback
    var testCache = new BoundedFileCache<string>(8);
    var dummyStamp = new FileStamp(100, 10);
    for (int i = 0; i < 8; i++) testCache.Set($"k{i}", dummyStamp, $"v{i}");
    // Touch k0 so it is hot (most recently used)
    Check(testCache.TryGet("k0", dummyStamp, out var hotVal) && hotVal == "v0", "BoundedFileCache 命中并刷新热条目");
    testCache.Set("k8", dummyStamp, "v8");
    Check(testCache.Count >= 6 && testCache.TryGet("k0", dummyStamp, out _) && testCache.TryGet("k8", dummyStamp, out _),
        "BoundedFileCache 满额仅按批淘汰最旧 25%，保留热条目且不全清空");
    long staleVer = testCache.Version;
    testCache.Remove("k8");
    testCache.Set("k8", dummyStamp, "stale", expectedVersion: staleVer);
    Check(!testCache.TryGet("k8", dummyStamp, out _), "BoundedFileCache 版本号拦截并发陈旧写回");

    // ModDeckApi.NotifyChanged passes ReadOnlyDictionary & L10n SafeFormat never throws FormatException
    bool notifyIsReadOnly = false;
    Action<string, IReadOnlyDictionary<string, string>> roHandler = (_, vals) => notifyIsReadOnly = vals is not Dictionary<string, string>;
    ModDeckApi.Changed += roHandler;
    try { ModDeckApi.NotifyChanged("ro.test", new Dictionary<string, string> { ["k"] = "v" }); }
    finally { ModDeckApi.Changed -= roHandler; }
    Check(notifyIsReadOnly, "ModDeckApi.NotifyChanged 传入只读字典视图");
    Check(L10n.T("broken.missing.{0}.{2}", 1).Contains("broken.missing"), "L10n.T 占位符失配安全降级不抛 FormatException");

    Console.WriteLine($"ModDeck Options PASS ({passed} checks)");
}
finally
{
    CultureInfo.CurrentCulture = culture;
    if (Path.GetDirectoryName(work) == Path.TrimEndingDirectorySeparator(bin)
        && Path.GetFileName(work).StartsWith("sandbox-", StringComparison.Ordinal))
        Directory.Delete(work, recursive: true);
}
