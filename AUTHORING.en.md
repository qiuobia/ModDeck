# Declaring List Icons and Mod Options in ModDeck

English | [简体中文](作者接入.md)

Place a UTF-8 encoded `moddeck.json` file in your mod's root directory. ModDeck displays options in array order and saves each mod's values after the player applies changes. The manifest contains data only—ModDeck never executes arbitrary code from it. C# mods read saved values themselves, and starting with **1.2.0**, pure `.rules` mods can also bind options declaratively via `rules` and `ruleOverride` so ModDeck applies standard game rule actions automatically during preload without requiring a DLL.

## Top-Level Fields Reference

The root of `moddeck.json` is a JSON object. Every top-level field is optional—you may omit `options` to declare only an icon, localized metadata, or a minimum ModDeck version:

| Field | Type | Description |
| --- | --- | --- |
| `icon` | string | Mod-relative path to the list icon (PNG, ≤ 1 MiB, ≤ 512×512). |
| `name` | string or language map | Overrides the displayed mod name in ModDeck without altering stock `mod.rules` or player nicknames; all translations are indexed for search. |
| `description` | string or language map | Overrides the overview text in ModDeck; supports stock XML formatting fragments (automatically falls back to plain text if invalid). |
| `minModDeckVersion` | string | Minimum required ModDeck version (`Major.Minor` or `Major.Minor.Patch`, e.g. `"1.3.0"`). |
| `restartRequired` | boolean | Default restart policy for all options (defaults to `true`); overridable per option (options with declarative rules always require a restart). |
| `sync` | boolean | (1.3.0+) Default multiplayer sync policy for all options; applies only when the mod has `ModifiesGameplay = true` (client-only mods with `ModifiesGameplay = false` never participate in multiplayer option sync, even with declarative rules). Defaults to `true` for gameplay mods and is overridable per option (declarative-rule options in gameplay mods always sync; self-negotiating gameplay mods such as Graphene/StarFlow should set `false`). |
| `options` | array | Declared configurable options; omitting it or passing `[]` means no options. |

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

### Option Controls and Grouping (1.2.0+)

- **Collapsible Group Cards (`group`):** Consecutive options sharing the same `group` render inside a frosted-glass card with a silently collapsible header bar and a visible-option counter on the right. If every option inside a card is hidden by `whenMode: "hide"`, the entire card collapses automatically.
- **`bool`:** Right-aligned native checkbox.
- **`choice`:**
  - 1 choice: read-only button (not clickable);
  - 2–4 choices: **segmented button bar** following the order of `choices` (placed inline beside the label when space permits, or on its own full-width row below the description);
  - 5 or more choices: **dropdown menu button** (automatically paginated for long lists).
- **`number`:**
  - Up to `16,777,216` (`2^24`) steps: renders an **energy slider paired with an inline numeric input box** (click the track or drag the handle to adjust, or press Left/Right arrow keys while focused; the slider ends at the last valid step not exceeding `max`, e.g. `0` to `10` with step `3` ends at `9`);
  - Above the step limit: omits the slider and renders a direct inline numeric box that clamps to `[min, max]` and snaps to the nearest valid step. Set `inputMode: "dialog"` to force the modal input dialog instead.
  - `unit` is display-only (accepted if typed in the inline box) and is never included in the saved value.
- **`text`:** Opens the modal text-entry dialog by default (`inputMode: "auto"`), or edits directly inside the card when `inputMode: "inline"` is set.

An empty file, missing file, omitted `options`, or empty `options` array indicates no options. Use standard JSON without comments, duplicate properties, or trailing commas. If any option declaration or default value is invalid, the entire option declaration reports an error.

## Localization

All player-facing display text fields accept either a **plain string** (backward compatible) or a **language map object** (`{ "<language-code>": "<translation>" }`):

- Optional top-level fields: `name` (overrides the displayed mod name in ModDeck without altering stock `mod.rules` or player nicknames; all translations are indexed for search, and whitespace-only translations fall back to `Name` in `mod.rules`) and `description` (displays a localized overview in ModDeck; valid stock XML formatting fragments such as `<green>…</green>` or `<yellow>…</yellow>` are rendered with XML formatting, falling back to plain text on invalid XML).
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
2. ModDeck's normalized UI language code when non-English (`zh-cn`, `zh-tw`, `de`, `es`, `fr`, `ja`, `pt-br`, `ru`).
3. Primary prefix of the game's raw language code (for example, `es-419` falls back to `es`).
4. Primary prefix of ModDeck's normalized language code (for example, `zh-cn` falls back to `zh`, `pt-br` falls back to `pt`).
5. `en` (English).
6. The first entry in that language map.

## Declarative Rules for Pure `.rules` Mods (1.2.0+)

Pure data mods can provide configurable options in ModDeck without shipping a C# DLL, while still running their default `mod.rules` behavior standalone in stock *Cosmoteer* when ModDeck is not installed.

During preload, immediately after each enabled mod's own `mod.rules` `Actions` execute, ModDeck walks that mod's `options` in declared order and runs any active declarative rule bindings (for each option, `rules` runs before `ruleOverride` entries). If a mod's `moddeck.json` is invalid or a rule action fails, ModDeck logs the error without blocking game startup.

### 1. Value-Mapped `.rules` Action Files (`rules`)

Supported on `bool` and `choice` options. `rules` is a JSON object mapping canonical option values (`"true"` / `"false"` for `bool`, or exact entries from `choices`) to a mod-relative `.rules` file path. Omitting a value or mapping it to `""` applies no extra file for that value (`null` is not accepted).

Referenced files must end with `.rules` (case-insensitive), be at most `4 MiB`, and use the same standard `Actions [ ... ]` syntax as `mod.rules`, with relative `&<...>` references resolved from the file's real path. Paths must stay inside the mod root (no absolute paths, `..`, symlinks, or directory junctions). **Never name sub-rule files `mod.rules` or `mod_*.rules`**, because *Cosmoteer* recursively scans subdirectories for those filenames as mod manifests.

### 2. Direct Scalar Rule Overrides (`ruleOverride`)

Supported on all four option kinds (`bool`, `choice`, `number`, `text`). `ruleOverride` accepts either a single override object or an array of override objects, executed through the stock `Action = Overrides` pipeline:

| Field | Required | Description |
| --- | --- | --- |
| `in` | Yes | Target rules path expression, identical to stock `OverrideIn` (e.g. `"<ships/terran/terran.rules>/Terran/LinearDrag"`). Must not contain line breaks or control characters. |
| `key` | Yes | Target field identifier inside `in` (e.g. `"Coefficient"`, `"MaxAbsLinearVelocity"`). ASCII letters, digits, `_`, and `.` only, containing at least one ASCII letter or `_` (hyphens `-` are not permitted, matching stock `OTTokenizer` identifier rules). |
| `map` | No | Exact mapping from canonical option values to ObjectText scalar literals (e.g. `{ "0": "Infinity" }`). When matched, the mapped literal is emitted directly and bypasses `prefix`/`suffix`/`quote`. Mapped literals cannot contain `{}`, `[]`, `;`, `&`, `?`, `:`, `,`, `=`, `//`, `/*`, or control characters. |
| `prefix` / `suffix` | No | Strings prepended/appended to the raw option value (e.g. `"suffix": "%"` emits `40%` for numeric value `40`). When `quote` is `false`, `{}`, `[]`, `;`, `"`, `&`, `?`, `:`, `,`, `=`, `//`, `/*`, and control characters are rejected. |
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
  - `when`: `{ "<otherOptionKey>": <value> | [<v1>, <v2>] }` (cannot reference itself; values may be JSON strings, booleans, or numbers and are validated against the referenced option; **transitive chains** such as A → B → C evaluate recursively). When transitively unmet, the option is skipped by both declarative rule execution and multiplayer option sync (snapshot digests and diffs), and the UI updates **live** as toggles, segmented buttons, or sliders change.
  - `whenMode`: `"disable"` (default—keeps the row visible, dims/locks controls, and displays a localized amber `Requires: …` callout) or `"hide"` (hides the option row completely; if every option inside a `group` card is hidden, the entire card collapses automatically).
  - If an option omits option-level `when` and has no `rules`, but every `ruleOverride` entry defines `when`, the UI automatically applies disable-mode dimming and condition hints as well.
- **`restartRequired`** (boolean, defaults to `true`): May be declared at the top level (default for all options) and/or overridden per option. Unmodified restart-required options stay uncluttered; once modified, they display a compact red `! Restart required` pill inside the card. When a session edits only live options (with no enable/disable or DLL trust changes), closing ModDeck saves immediately and raises `ModDeckApi.Changed` **without prompting for a game restart**. Options with `rules` or `ruleOverride` (pre-load actions) always require a restart.
- **`sync`** (boolean, optional, 1.3.0+): Controls whether an option participates in ModDeck multiplayer option sync (Steam Lobby / LAN / Direct Connect diff preview, join digest validation, and one-click host sync). Set at top level as the mod-wide default and/or override per option:
  - **Gameplay mods only**: client-only mods with `ModifiesGameplay = false` in `mod.rules` **never** participate in multiplayer option broadcasts or join digest checks, even if they declare `rules` or `ruleOverride`.
  - Inside a gameplay mod (`ModifiesGameplay = true`), options with declarative `rules` or `ruleOverride` alter the game's rules hash and **always sync** (even if `"sync": false` is specified).
  - Other options in gameplay mods default to `true` when `sync` is omitted. Set `"sync": false` for personal HUD, audio, or cosmetic preferences—and for gameplay mods that already implement their own in-lobby parameter negotiation protocol (such as Graphene / StarFlow)—to avoid redundant checks or overwriting friends' local preferences.
  - Clients strictly validate remote values against their local `moddeck.json`, and only transitively active options (whose `when` chains are satisfied) are hashed or diffed; when all synced options declare `restartRequired: false`, clients apply them live without restarting and can join immediately.
- **Option-level `inputMode`** (string, defaults to `"auto"`): Controls whether `number` and `text` options edit inline or open a modal input dialog:
  - `"auto"` (default): Bounded `number` options (both slider value boxes and direct-input numbers) edit **inline** right inside the card with automatic range clamping and step snapping; arbitrary `text` options open the modal text-entry dialog.
  - `"inline"`: Forces direct inline editing inside the card (for either `text` or `number`).
  - `"dialog"`: Forces opening the modal text-entry dialog on click (for either `number` or `text`).

## Reading Options and Live Events from C#

ModDeck configures and locks its storage root once during host initialization, so accidental calls to `ModDeckApi.Configure` from third-party assemblies cannot overwrite the host path. Third-party C# mods use `ModDeck.ModDeckApi` (`ApiVersion == 2`, `Version == "1.3.0"`). Reads are backed by an internal timestamp-and-size validated memory cache so frequent calls avoid repeated disk deserialization, and the cache invalidates automatically on save:

- `Get(modId, key, fallback)`: Reads one saved string value; returns `fallback` when uninitialized, missing, or unreadable.
- `TryGet(modId, key, out value)`: Distinguishes missing keys (`false`) from saved empty strings (`true`).
- `GetAll(modId)`: Returns a read-only `IReadOnlyDictionary<string, string>` of all saved options for that mod (served from cache when the file on disk is unchanged).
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

## Complete Example Mods

The `examples/` directory (and GitHub Releases) ships two pure `.rules` (zero-DLL) example mods that you can use as copy-paste templates or import straight into ModDeck 1.2.0+:

| Example Mod | Mod ID | Purpose & What to Reference |
| --- | --- | --- |
| [ModDeckShowcase (All-Controls Showcase)](examples/ModDeckShowcase/) | `moddeck.showcase` | **Complete UI control & manifest test bench.** Makes zero gameplay or save edits (writes only to a custom `ModDeckShowcaseTest` node) while exercising every 1.2.0 control and feature: native `bool` checkbox, 2–4 item segmented choice bar, 16-item paged dropdown, single-choice read-only item, integer/signed-decimal/non-divisible sliders, direct-input-only huge number, `inputMode: "dialog"` and `"inline"`, list icon & intro Logo, XML formatting, live `whenMode: "disable"` / `"hide"` with empty card collapse, mixed `restartRequired`, `minModDeckVersion`, and declarative `rules` / `ruleOverride`. |
| [NoShipDrag (Zero Ship Drag)](examples/NoShipDrag/) | `moddeck.no_ship_drag` | **Real-world gameplay mod template.** Shows how to build a pure `.rules` mod that works standalone in stock *Cosmoteer* and automatically gains configurable options under ModDeck 1.2.0+: defaults to zero linear and angular drag for Terran ships in vanilla, and exposes 5 declarative `rules` / `ruleOverride` options in ModDeck (linear drag mode, linear damping coefficient, angular drag toggle, hard speed cap mapping `0` to `Infinity`, and optional asteroid drag removal). |

## Packaging and Local Import Guidelines

When distributing ZIP packages for ModDeck 1.2.0+ **Import local mod** or manual extraction:

- Archives may place `mod.rules` / `moddeck.json` either directly at the ZIP root or inside a single top-level wrapper folder (e.g. `MyMod/mod.rules`, `MyMod/moddeck.json`). ModDeck 1.2.0+ automatically unwraps a single wrapper folder so `mod.rules` and `moddeck.json` always sit at the installed mod root.
- Avoid absolute paths, `..`, and symlinks inside the archive; ModDeck extracts to an isolated temporary directory and runs the game's stock manifest validation before replacing an existing folder.
- Keep sub-rule files referenced by `rules` in a dedicated subfolder (such as `moddeck/`) and never name them `mod.rules` or `mod_*.rules`.
