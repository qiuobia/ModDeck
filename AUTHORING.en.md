# Declaring List Icons and Mod Options in ModDeck

English | [简体中文](作者接入.md)

Place a UTF-8 encoded `moddeck.json` file in your mod's root directory. ModDeck displays options in array order and saves each mod's values after the player applies changes. The manifest contains data only—ModDeck never executes arbitrary code from it. C# mods read saved values themselves, and starting with **1.2.0**, pure `.rules` mods can also bind options declaratively via `rules` and `ruleOverride` so ModDeck applies standard game rule actions automatically during preload without requiring a DLL.

## Providing Only a List Icon

Starting with 1.1.1, a `moddeck.json` alongside `mod.rules` can contain only the following. If you already declare options, place `icon` at the top level alongside `options`.

```json
{ "icon": "ui/icon.png" }
```

Paths are resolved relative to the mod root. The image must be a PNG, at most 1 MiB, and no larger than 512 pixels in width or height. Use a relative path inside the mod folder and avoid absolute paths, `..`, symbolic links, and directory junctions. If the icon is omitted, missing, or fails to load, no blank placeholder is left beside the mod name, and any valid options remain usable. The stock `Logo` is used only in the right-pane mod overview. By default, the manager displays version, author, and source in the right pane and provides icons for sources.

## A Complete Manifest

Assuming the mod ID is `sample.ui`, the example below declares all four option kinds: boolean toggle, choice, number, and text. For the manager's own options, see [examples/moddeck.json](examples/moddeck.json); for complete, ready-to-import pure `.rules` example mods, see [ModDeckShowcase (All-Controls Showcase)](examples/ModDeckShowcase/) and [NoShipDrag (Zero Ship Drag)](examples/NoShipDrag/). Note that `autoTrustAll` under `moddeck.manager` is a manager-only local toggle that defaults to off and requires player confirmation to enable; neither presets nor history carry this toggle.

```json
{
  "icon": "ui/icon.png",
  "options": [
    { "key": "visible", "group": "Interface", "label": "Show overlay", "kind": "bool", "default": true },
    { "key": "mode", "group": "Interface", "label": "Display mode", "kind": "choice", "choices": ["brief", "full"], "default": "brief" },
    { "key": "scale", "group": "Interface", "label": "Scale", "kind": "number", "min": 0.5, "max": 2, "step": 0.25, "unit": "×", "default": 1 },
    { "key": "title", "label": "Title", "kind": "text", "description": "Leave empty to use the default title.", "default": "" }
  ]
}
```

Every entry requires `key`, `kind`, and `default`. `key` must be non-empty, have no leading or trailing whitespace, and be unique within the mod. Both mod IDs and `key` values are case-sensitive—keep them stable after release. If `label` is omitted, the UI displays `key`; if `description` is omitted, the description is empty. `kind` is converted to lowercase, while field names must match the spelling in the example.

| Kind | Declaration & Validation | Saved String Example |
| --- | --- | --- |
| `bool` | Default may be a JSON boolean or a string representing a boolean | `true`, `false` |
| `choice` | `choices` must be a non-empty list of unique, non-whitespace strings. Default must match one item verbatim | `brief` |
| `number` | Inclusive range advancing from `min` by positive `step`. `min`, `max`, and `step` are JSON numbers, defaulting to `0`, `100`, and `1` when omitted. Default may be a number or numeric string | `1.25` |
| `text` | Default must be a string; empty strings and leading/trailing whitespace are preserved | `Fleet` |

An optional `group` displays a shared group heading above consecutive options with the same group name. For `number`, `unit` is display-only and is not included in the saved value. Choice sliders follow the order of `choices`. Numeric sliders stop at the last valid step not exceeding `max` (for example, `0` to `10` with a step of `3` ends at `9`). Single-step options are read-only, and numeric options with too many steps use direct input.

An empty file, missing file, omitted `options`, or empty `options` array indicates no options. Use standard JSON without comments, duplicate properties, or trailing commas. If any option declaration or default value is invalid, the entire option declaration reports an error.

## Localization

All player-facing display text fields accept either a **plain string** (backward compatible) or a **language map object** (`{ "<language-code>": "<translation>" }`):

- Optional top-level fields: `name` (overrides the displayed mod name in ModDeck without altering stock `mod.rules` or player nicknames) and `description` (displays a localized description in ModDeck's right-pane overview).
- Option-level fields: `label`, `description`, `group`, and `unit` (`number` kind only).
- Choice display names: `choiceLabels` (`choice` kind only, optional). Maps canonical values from `choices` to either a plain string or a language map object. **The value saved to option files and presets—and returned by `ModDeckApi.Get`—is always the raw value from `choices`**, so switching UI languages never breaks player saves or presets.

```json
{
  "icon": "ui/icon.png",
  "name": { "en": "Sample UI", "zh-cn": "示例界面", "ja": "サンプルUI" },
  "description": {
    "en": "Adds a customizable HUD overlay.",
    "zh-cn": "添加可自定义的 HUD 浮窗。"
  },
  "options": [
    {
      "key": "mode",
      "group": { "en": "Interface", "zh-cn": "界面" },
      "label": { "en": "Display mode", "zh-cn": "显示模式" },
      "description": { "en": "Choose how much detail to show.", "zh-cn": "选择浮窗的信息密度。" },
      "kind": "choice",
      "choices": ["brief", "full"],
      "choiceLabels": {
        "brief": { "en": "Brief", "zh-cn": "精简" },
        "full": { "en": "Full", "zh-cn": "完整" }
      },
      "default": "brief"
    }
  ]
}
```

Language codes are case-insensitive, and underscores are normalized to hyphens (for example, `zh_CN` and `zh-cn` are treated as the same key and cannot both appear in the same map). Language maps must not be empty, and every value must be a string. Every key in `choiceLabels` must exist in `choices`; any choice omitted from `choiceLabels` displays its raw value directly.

Fallback resolution order:
1. Exact match against the game's raw active language code (supports any language, including community translation mods such as `pl`, `ko`, or `es-419`).
2. ModDeck's normalized language code (`en`, `zh-cn`, `zh-tw`, `de`, `es`, `fr`, `ja`, `pt-br`, `ru`).
3. Primary language prefix (for example, `es-419` falls back to `es`).
4. `en` (English).
5. The first entry in that language map.

## Declarative Rules for Pure `.rules` Mods (1.2.0+)

Pure data mods can provide configurable options in ModDeck without shipping a C# DLL, while still running their default `mod.rules` behavior standalone in stock *Cosmoteer* when ModDeck is not installed.

During preload, immediately after each enabled mod's own `mod.rules` `Actions` execute, ModDeck walks that mod's `options` in declared order and runs any active declarative rule bindings (for each option, `rules` runs before `ruleOverride` entries). If a mod's `moddeck.json` is invalid or a rule action fails, ModDeck logs the error without blocking game startup.

### 1. Value-Mapped `.rules` Action Files (`rules`)

Supported on `bool` and `choice` options. `rules` is a JSON object mapping canonical option values (`"true"` / `"false"` for `bool`, or exact entries from `choices`) to a mod-relative `.rules` file path. Omitting a value or mapping it to `""` / `null` applies no extra file for that value.

Referenced files use the same standard `Actions [ ... ]` syntax as `mod.rules`, with relative `&<...>` references resolved from the file's real path. Paths must stay inside the mod root (no absolute paths, `..`, symlinks, or directory junctions). **Never name sub-rule files `mod.rules` or `mod_*.rules`**, because *Cosmoteer* recursively scans subdirectories for those filenames as mod manifests.

### 2. Direct Scalar Rule Overrides (`ruleOverride`)

Supported on all four option kinds (`bool`, `choice`, `number`, `text`). `ruleOverride` accepts either a single override object or an array of override objects, executed through the stock `Action = Overrides` pipeline:

| Field | Required | Description |
| --- | --- | --- |
| `in` | Yes | Target rules path expression, identical to stock `OverrideIn` (e.g. `"<ships/terran/terran.rules>/Terran/LinearDrag"`). Must not contain line breaks or control characters. |
| `key` | Yes | Target field identifier inside `in` (e.g. `"Coefficient"`, `"MaxAbsLinearVelocity"`). Must be a valid identifier. |
| `map` | No | Exact mapping from canonical option values to ObjectText literals (e.g. `{ "0": "Infinity" }`). When matched, the mapped literal is emitted directly and bypasses `prefix`/`suffix`/`quote`. |
| `prefix` / `suffix` | No | Strings prepended/appended to the raw option value (e.g. `"suffix": "%"` emits `40%` for numeric value `40`). |
| `quote` | No | Boolean; when `true`, emits an escaped double-quoted ObjectText string. Defaults to `true` for `text` options and `false` otherwise. |
| `when` | No | Condition object `{ "<otherOptionKey>": "<value>" \| ["<v1>", "<v2>"] }`. Runs this override only when all referenced options match. All keys and values are validated against the mod's declared options. |
| `createIfNotExisting` / `ignoreIfNotExisting` | No | Forwarded to stock `Overrides` as `CreateIfNotExisting` / `IgnoreIfNotExisting`. |

```json
{
  "minModDeckVersion": "1.2.0",
  "options": [
    {
      "key": "linearMode",
      "label": { "en": "Linear drag", "zh-cn": "线性阻力模式" },
      "kind": "choice",
      "choices": ["zero", "linear", "vanilla"],
      "default": "zero",
      "rules": {
        "linear": "moddeck/linear_viscous.rules",
        "vanilla": "moddeck/linear_vanilla.rules"
      }
    },
    {
      "key": "linearDragPercent",
      "label": { "en": "Linear drag coeff", "zh-cn": "线性阻力系数" },
      "kind": "number",
      "min": 5,
      "max": 100,
      "step": 5,
      "unit": "%",
      "default": 40,
      "when": { "linearMode": "linear" },
      "ruleOverride": {
        "in": "<ships/terran/terran.rules>/Terran/LinearDrag",
        "key": "Coefficient",
        "suffix": "%"
      }
    },
    {
      "key": "maxSpeed",
      "label": { "en": "Hard speed cap", "zh-cn": "硬速度上限" },
      "kind": "number",
      "min": 0,
      "max": 500,
      "step": 25,
      "unit": "m/s",
      "default": 0,
      "ruleOverride": {
        "in": "<ships/terran/terran.rules>/Terran",
        "key": "MaxAbsLinearVelocity",
        "map": { "0": "Infinity" }
      }
    }
  ]
}
```

## Conditional UI, Live Reload, and Minimum Version (1.2.0+)

The following optional manifest fields work for both pure `.rules` mods and C# mods, with built-in companion UI controls in ModDeck:

- **Top-level `minModDeckVersion`** (string, e.g. `"1.2.0"`): Declares the minimum ModDeck version (`Major.Minor` or `Major.Minor.Patch`). If the player's installed ModDeck is older, ModDeck highlights a warning banner in the details pane, config section, Issues filter, and diagnostics check without hiding the mod's description or options.
- **Option-level `when` and `whenMode`**:
  - `when`: `{ "<otherOptionKey>": "<value>" | ["<v1>", "<v2>"] }` (cannot reference itself). When unmet, declarative rules skip both `rules` and `ruleOverride` for that option, and the UI updates **live** as sliders or toggles change.
  - `whenMode`: `"disable"` (default—keeps the row visible, dims/locks controls, and displays a localized `Requires: …` line) or `"hide"` (collapses the option row completely; if every option in a `group` is hidden, the group heading collapses automatically).
  - If an option omits option-level `when` but only contains `ruleOverride` entries with `when`, the UI automatically applies disable-mode dimming and condition hints as well.
- **`restartRequired`** (boolean, defaults to `true`): May be declared at the top level (default for all options) and/or overridden per option. Modified restart-required options display a compact red `! Restart required` warning; when a session edits only live options (with no enable/disable or DLL trust changes), closing ModDeck saves immediately and raises `ModDeckApi.Changed` **without prompting for a game restart**. Options with `rules` or `ruleOverride` (pre-load actions) always require a restart.
- **Option-level `inputMode`** (string, defaults to `"auto"`): Controls whether `number` and `text` options edit inline or open a modal input dialog:
  - `"auto"` (default): Bounded `number` options (both slider value boxes and direct-input numbers) edit **inline** right inside the card with automatic range clamping and step snapping; arbitrary `text` options open the modal text-entry dialog.
  - `"inline"`: Forces direct inline editing inside the card (for either `text` or `number`).
  - `"dialog"`: Forces opening the modal text-entry dialog on click (for either `number` or `text`).

## Reading Options and Live Events from C#

ModDeck configures and locks its storage root once during host initialization, so accidental calls to `ModDeckApi.Configure` from third-party assemblies cannot overwrite the host path. Third-party C# mods use `ModDeck.ModDeckApi` (`ApiVersion == 2`, `Version == "1.2.0"`):

- `Get(modId, key, fallback)`: Reads one saved string value; returns `fallback` when uninitialized, missing, or unreadable.
- `TryGet(modId, key, out value)`: Distinguishes missing keys (`false`) from saved empty strings (`true`).
- `GetAll(modId)`: Reads disk once and returns a fresh `IReadOnlyDictionary<string, string>` snapshot of all saved options for that mod.
- `Changed` event (`Action<string, IReadOnlyDictionary<string, string>>`): Raised after ModDeck verifies and commits updated options for a mod, passing `(modId, committedValues)`. Listeners are isolated—an exception in one handler is logged without breaking saving or other listeners.

All public signatures use standard BCL types only, so C# mods can call and subscribe via reflection **without a compile-time reference to `ModDeck.dll`**.

### Optional Dependency (Reflection, Zero Compile-Time Reference)

If your mod must also run without ModDeck installed, query loaded assemblies via reflection. The example below demonstrates batch reading and live change subscription (replace `sample.ui` with your mod's ID):

```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

static Type? FindModDeckApi()
{
    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
    {
        var api = assembly.GetType("ModDeck.ModDeckApi", throwOnError: false);
        if (api != null) return api;
    }
    return null;
}

static IReadOnlyDictionary<string, string> ReadAllOptions()
{
    var getAll = FindModDeckApi()?.GetMethod("GetAll", BindingFlags.Public | BindingFlags.Static,
        null, new[] { typeof(string) }, null);
    if (getAll?.ReturnType != typeof(IReadOnlyDictionary<string, string>))
        return new Dictionary<string, string>();
    try
    {
        return getAll.Invoke(null, new object[] { "sample.ui" }) as IReadOnlyDictionary<string, string>
            ?? new Dictionary<string, string>();
    }
    catch (TargetInvocationException) { return new Dictionary<string, string>(); }
}

static void SubscribeChanges(Action<IReadOnlyDictionary<string, string>> onReload)
{
    var changed = FindModDeckApi()?.GetEvent("Changed", BindingFlags.Public | BindingFlags.Static);
    if (changed == null) return;
    Action<string, IReadOnlyDictionary<string, string>> handler = (modId, values) =>
    {
        if (modId == "sample.ui") onReload(values);
    };
    changed.AddEventHandler(null, handler);
}

var opts = ReadAllOptions();
string raw = opts.TryGetValue("scale", out var s) ? s : "1";
decimal scale = decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
    && n >= 0.5m && n <= 2m && (n - 0.5m) % 0.25m == 0 ? n : 1m;
```

### Direct Reference

If your project already references the running ModDeck assembly, call the public API directly. Use the same initialized assembly—avoid bundling a second copy of the manager with your mod.

```csharp
var all = ModDeck.ModDeckApi.GetAll("sample.ui");
string mode = all.TryGetValue("mode", out var m) ? m : "brief";
bool visible = ModDeck.ModDeckApi.Get("sample.ui", "visible", "true") == "true";
ModDeck.ModDeckApi.Changed += (modId, values) =>
{
    if (modId == "sample.ui") ApplyLiveOptions(values);
};
```

## Storage Format

The configuration root is the `ModDeck` subdirectory next to the current player's `settings.rules`. Each mod has its own `options-<digest>.json` file, where `<digest>` is the 64-character lowercase hexadecimal SHA-256 hash of the raw mod ID's UTF-8 bytes. Any path characters in the mod ID only contribute to computing the digest. The manager writes to a temporary file in the same directory and atomically replaces the target. Each file is a flat JSON map of string keys to string values.

```json
{ "visible": "true", "mode": "brief", "scale": "1.25", "title": "" }
```

External tools can locate a mod's file using the following .NET 10 expression, where `root` is the configuration root described above. Numbers are always formatted with `CultureInfo.InvariantCulture`.

```csharp
string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
    System.Text.Encoding.UTF8.GetBytes("sample.ui")));
string path = System.IO.Path.Combine(root, $"options-{hash}.json");
```
