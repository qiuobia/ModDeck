# ModDeck · Mod Manager 1.2.0

[![License: MITNC-1.0](https://img.shields.io/badge/License-MITNC--1.0-red.svg)](LICENSE)

English | [简体中文](README.md)

Click **Mods** in the *Cosmoteer* main menu or multiplayer lobby to open **Mod Manager**. Use the collapsible left presets sidebar to switch presets, the center pane to select mods, and the right pane to view rich descriptions, edit options, and review DLLs—with draggable pane splitters between columns. Click the settings gear at the top right and select the first item, **Return to stock UI**, to open the game's built-in mod manager window.

## First-Time Setup

Targets Windows x64 *Cosmoteer* 0.30.5a (Steam) and [Yet Another Mod Loader 1.4.4](https://steamcommunity.com/sharedfiles/filedetails/?id=3577650065) (referred to as YAML below). Install and enable the loader first by following its instructions.

1. If ModDeck already appears in the game's local mod list, skip straight to step 2. For manual installation, exit the game, create a `ModDeck` folder inside the current player's `Mods` directory, and extract the package directly into it. The typical path is `%USERPROFILE%\Saved Games\Cosmoteer\<SteamID>\Mods\ModDeck`. That folder should directly contain `mod.rules`, `ModDeck.dll`, and `moddeck.json`.
2. Launch the game, enable **ModDeck · Mod Manager / 模组管理器** in the stock mod manager window, verify the source, trust `ModDeck.dll` in YAML's libraries dialog, click OK, and restart the game. First-time approval is performed by the player.
3. Click **Mods** again to open the manager. On first open, a dialog explains how to return to the stock UI. After you click **Got it**, the manager writes an empty marker file `ModDeck/original-ui-hint.seen` in the current player's data directory. Switching presets or restarting the game will not repeat the hint. Press `F1` at any time to view usage instructions.

**Updating from an older version:** Exit the game first, then overwrite the three files in your existing `Mods/ModDeck` directory with the ones from the archive. You do not need to move presets or personal settings. If YAML notifies you that the library has been updated, verify the source and manually re-approve `ModDeck.dll`.

### YAML Client-Only Marker

Starting with 1.1.3, ModDeck marks the YAML loader itself (`radistmorse.modloader`, whether installed from Steam Workshop or locally) as client-only during preload. Once active, selecting YAML displays **YAML loader · Client only**. This marker applies only to the current run; the mod files remain untouched. If the loader contains actions that modify game rules, ModDeck preserves its original declaration.

### 1.1.4 Multiplayer Compatibility

ModDeck does not alter the game's global gameplay mod set, nor does it bypass rules hashes or runtime integrity hashes. When a client-only YAML loader is enabled and you select a lobby from the multiplayer browser, the manager sends a one-time join request matching the manifest broadcast by that lobby: the host's YAML entry is included for YAML lobbies and omitted for ModDeck or non-YAML lobbies. Direct connections without lobby broadcast metadata keep the stock request unchanged.

Both ModDeck hosts and ModDeck clients accept this single restricted difference: all other gameplay mod IDs and versions match identically on both sides, and only the YAML loader (`radistmorse.modloader`, regardless of Workshop or local install source) differs. Version mismatches, rules-hash differences, and other mod differences are still rejected just like the stock game. When other gameplay mods differ, the lobby incompatibility details and stock mod-sync dialog also omit the already-enabled YAML loader instead of reporting it as missing, and replay mod checks apply the same compatibility rule. Once in-game, stock simulation integrity hash checks still apply; if a YAML-hosted DLL modifies simulation logic, desyncs can still occur.

Lobby display depends on whether the viewer has ModDeck installed. A ModDeck client can display YAML-only lobbies as joinable; because a ModDeck host broadcasts a gameplay manifest without YAML, a YAML-only client without ModDeck may still see the stock mod-mismatch notice or sync button. This display difference does not affect sessions where both sides have ModDeck installed or where a ModDeck client initiates the join. Clients without ModDeck can directly join non-YAML ModDeck lobbies from the lobby list; to join a YAML-only lobby, use the lobby browser entry carrying room broadcast info rather than direct connect.

Gameplay declarations of all other mods remain unchanged. Having one side list YAML as a gameplay mod alongside any other manifest difference will still cause the game to report the corresponding mod mismatch.

## Interface Languages

The manager follows the game's active language and includes built-in support for all 8 official *Cosmoteer* languages plus Traditional Chinese (9 languages total):

- English (`en`)
- Simplified Chinese (`zh-cn`)
- Traditional Chinese (`zh-tw`)
- German (`de`)
- Spanish (`es`)
- French (`fr`)
- Japanese (`ja`)
- Brazilian Portuguese (`pt-br`)
- Russian (`ru`)

Other third-party translation mod languages fall back to English in the manager UI, while localized text provided by third-party mods in `moddeck.json` is still matched strictly against the game's raw language code. Switching languages in game settings does not require restarting for ModDeck; an open manager window updates text, singular/plural forms, sorting, search, and header layout live while preserving your current filter, sort order, selections, option drafts, and expanded technical details state. Mod author credits always remain in their original form; third-party mods without a localized `moddeck.json` keep their original names, descriptions, and option labels.

All localized strings are embedded as JSON resources inside the DLL, so the release package remains three files. Version, author, and source are always shown in every language, while IDs, folders, and diagnostic details are controlled by the technical details toggle.

## Finding Mods and Setting Nicknames

When the game launches and enters the main menu for the first time, the manager automatically preloads the mod catalog, options, presets, and DLL metadata. Within the same game session, opening the manager reuses that cache; if preloading has not finished yet, the window waits for the same load operation. Each window maintains independent draft selections, options, and pending trust approvals. Workshop subscriptions, unsubscriptions, and installed updates, as well as changes to local mods or manager data files, invalidate the cache so it reloads on the next open. To reload immediately, use **Settings → Refresh mod list**. Preload duration and failure reasons are written to the game log.

The **Load N mods** counter at the top counts all selected mods, including pinned mods that are always enabled. Searching and filtering do not change this number. Press `Ctrl+F` to focus the center search box, and click the funnel icon to choose a filter. **YAML mods** lists mods with managed DLLs, and **Untrusted DLLs** lists files that still require approval.

Settings, filter, sort, and option menus open from their corresponding buttons, while **Manage presets** and the change list at the bottom open upward. When paging through long menus, the popup stays aligned to its original button. Click the button again or click outside the menu to close it.

The folder-arrow button to the left of the **Mods** heading (next to the presets sidebar toggle) opens **Import local mod**. Choose a mod ZIP archive (both flat-root archives and archives wrapped in a single top-level mod folder are supported—starting with 1.2.0, a single wrapper directory containing `mod.rules` is unwrapped automatically); if a folder with the same name already exists, you will be asked whether to overwrite it. The new archive is extracted into an isolated temporary directory and validated by the game's stock loader before replacing the installation folder; if validation fails, the existing mod is kept intact. Canceling file selection or overwrite leaves the list unchanged. A successful import refreshes the list while preserving your current window's selections, options, search, and expanded state; any DLL whose contents changed must be reviewed and approved again. After importing, you can select the mod, review its DLLs, and apply changes when closing the manager.

Clicking a mod's name always shows its version, author, and source in the right pane, preserving the author credit and current version. Mod ID, Workshop ID, installation folder, and diagnostic details start collapsed by default. The checkbox on the left independently controls whether the mod is enabled. An icon appears to the left of a mod's name in the list only when the author declares a valid icon, leaving no blank placeholder otherwise; a source icon always appears at the far right of each row, with a tooltip showing Workshop, Local, or Built-in.

The Steam icon item in the gear menu adapts to the currently selected mod: **Upload to Workshop** for local mods (opening the stock upload window for player confirmation), **Open in Workshop** for Workshop mods (opening the item's Workshop page), and **Workshop** for built-in mods or when no mod is selected (opening the game's mod Workshop home page).

Expanding **Show technical details** in the right pane reveals the Mod ID, Workshop ID, installation folder, and diagnostic details. Each time the manager opens, these technical fields start collapsed and expand in a compact layout; version, author, and source remain visible at all times. Library files, trust status, and trust actions are shown directly without expanding; descriptions, options, and required diagnostic notices are always accessible. Metadata fields are read-only text: drag to select and press `Ctrl+C` to copy, or double-click to select an entire value, with no separate copy buttons needed.

Click **Nickname** (or **Rename**) in the right pane to enter a single-line local name up to 64 characters; clear it to restore the original name. Nicknames are saved immediately to the current player's `ModDeck/aliases.json`, and local and Workshop copies with the same ID can be nicknamed independently. Search matches original names, nicknames, authors, IDs, Workshop IDs, sources, YAML status, and DLL file names. Separating multiple terms with spaces requires all terms to match.

## Searching, Sorting, and Switching Presets

- **Create a preset:** **Select shown** and **Deselect shown** operate only on the currently visible search and filter results. Longer lists update after you pause typing; batch buttons stay unavailable until updating finishes. Once selected, click **Save preset** to the right of the **Presets** heading and enter a name.
- **Find presets:** The left search box matches preset names only and supports multiple space-separated terms. Click the sort icon beside it to choose **Recently modified**, **Name A–Z**, **Name Z–A**, **Most mods first**, or **Fewest mods first**. Recently modified presets appear first by default. The count below each name (such as `3 Mods`, using language-appropriate singular/plural forms) includes pinned mods.
- **Switch presets:** Click a preset name in the left pane to replace your current selections and regular options with that preset. Click the change list at the bottom left and select an item to jump to that mod or option. You can also filter by **Changed** to review additions and removals, or use **Settings → Check config and libraries** to inspect issues.
- **Edit or delete:** Select a preset, adjust your setup, and click **Overwrite**. Clicking **Delete** moves the preset to `Presets/Trash` while leaving your current selections unchanged. To recover a deleted preset, move its `.yaml` file back into `Presets` and click **Manage presets → Reload presets**.
- **Save on close:** Clicking **Done**, the top-right `×`, or pressing `Esc` summarizes all load-affecting changes once. Choose **Save and restart**, **Save; restart later**, or **Keep editing**. Approving DLLs alone also triggers this prompt. You can load the new setup later in the same session via **Settings → Restart game**. When returning to the stock UI, the second option becomes **Save and open stock UI**. If you only changed manager options and have no pending DLL approvals, closing saves immediately without requiring a restart.
- **Undo drafts:** **Revert** undoes unsaved selections, option edits, and pending trust approvals from the current session. **Discard & close** exits editing immediately while keeping saved presets and nicknames. **Settings → Refresh mod list** asks whether to discard drafts and updates the list once reloading finishes. A loading indicator appears while reading options, presets, and libraries. If the initial load fails, you can close the window or return to the stock UI from the gear menu.

Enabled copies of ModDeck and YAML remain checked inside the manager and can be disabled via **Settings → Return to stock UI**. If a local copy and a Workshop copy share the same ID, selecting one deselects the other, and saving records the specific source for that ID. Saving a preset also automatically records Steam Workshop IDs for all selected Workshop mods. **Select shown** keeps already-selected copies and skips IDs that still have multiple selectable copies in the visible results. When you click a preset that is missing mods with recorded Workshop IDs, ModDeck prompts for confirmation to **Subscribe & sync** them through Steam Workshop, then refreshes and applies the preset and its options once downloads finish (or lets you continue downloading in the background). If local or unlinked mods are missing, an older preset matches multiple installed copies, or an option is no longer valid, your current draft is kept and the reason is displayed.

## Approving New DLLs

Double confirmation is required by default. After selecting mods, you can confirm multiple files in sequence, then save everything together when closing the manager and choose when to restart.

- **Trust a single file:** In the library list displayed directly in the right pane, click **Trust this file** next to a DLL, verify the mod, source, and file path, then click **Trust this DLL**. Click **To apply · Undo** to withdraw that pending confirmation.
- **Batch-trust across mods:** **Trust all** at the bottom lists all remaining unapproved DLLs across all selected mods, including those hidden by filters. Up to 4 files appear per page, with a single confirmation on the final page. Canceling partway through keeps any files you already confirmed individually.
- **Pre-save verification:** Deselecting a mod withdraws its pending trust approvals. Switching presets or clicking **Revert** clears manual approval drafts. When saving, ModDeck re-verifies the file list and SHA-256 digests before recording each library through YAML. If files have changed, refresh and confirm again. For duplicate assemblies or multiple DLLs with the same name inside one mod, review them via **Settings → Return to stock UI**.

### Trust All Mods by Default (Off by Default)

Enabling **Trust all mods by default** under **Settings → Manager options** requires reading a red risk warning and disclaimer and explicitly clicking the red **I accept the risk; enable** button. Choose **Keep off** to cancel.

When enabled, every time you close ModDeck and save, all managed DLLs awaiting approval in selected mods are trusted automatically—including files installed or updated later and items hidden by filters. The manager summarizes the total count on close. Unselected mods are not affected. ModDeck never grants trust in the background and never marks an entire directory as trusted. Turning this option off does not revoke existing trust.

**Risk and disclaimer:** DLLs may contain malicious code that runs on your computer with the game's permissions and can steal data, corrupt saves, or delete files. ModDeck does not review third-party code and does not guarantee mod safety. Verify sources yourself and assume all risks of running third-party code. To the extent permitted by law, the ModDeck author is not liable for losses caused by third-party code.

Presets and history do not carry nicknames, the auto-trust toggle, or DLL trust approvals. Switching presets preserves your local toggle state. Existing trust, directory-wide trust, and trust migration across version updates are managed by YAML. If connecting to YAML fails, click **Stock trust**. To revoke already-committed trust, go to **Settings → Return to stock UI**.

## Sharing and Manually Editing Presets

Click **Manage presets → Open preset folder** to open the current player's `ModDeck/Presets` directory. Share any single `.yaml` file from there. After receiving a preset, place the file in this directory and click **Manage presets → Reload presets**; clicking the preset prompts you to subscribe and sync any missing Steam Workshop mods with one click, while local mods still need to be installed manually or imported as a ZIP. Preset files include saved regular options, so check the file contents before sharing.

Files use a fixed YAML subset. The example below can be saved as `Minimal.yaml` to keep only the loader and manager enabled with compact layout turned on.

```yaml
name: "Minimal"
mods:
  - "radistmorse.modloader"
  - "moddeck.manager"
workshop:
  "radistmorse.modloader": "3577650065"
options:
  "moddeck.manager":
    "compact": "true"
```

Use UTF-8 encoding, two spaces per indentation level, and a maximum file size of 4 MiB. The file name without its extension must match `name`. Write fields in order: `name`, `mods`, optional `sources`, optional `workshop`, and `options`. Use JSON double quotes for strings, option keys, and option values; write empty lists as `mods: []` and empty option maps as `options: {}`. Comments must appear on their own lines. Mod IDs are case-sensitive. When multiple copies of a mod are installed, let the UI generate `sources`; entries such as `local/<folder>` or `workshop/<id>` match only installed copies. `workshop` maps mod IDs to numeric Steam Workshop IDs and is used only to subscribe and sync missing mods.

## Custom Mod Options

Filter by **Configurable** and click a mod's name to view its options on the right. Once checked, you can edit toggles, choices, numbers, or text fields. Mods with both a description and options switch smoothly between **About this mod** and **Mod settings** via the floating frosted-glass dock at the bottom of the right pane while preserving unsaved edits; configurable mods open on **Mod settings** by default, while description-only mods display their overview directly. Grouped options appear inside collapsible frosted cards—click a group header to fold or expand it.

Toggles use a native checkbox on the right; 2–4 choices render as a segmented button bar, and 5+ choices open a paginated dropdown menu; numbers support a stepped slider (click the track, drag the handle, or use Left/Right arrow keys while focused) paired with an inline numeric input box (or a modal dialog when configured). The floating **Restore defaults** dock resets only the current mod. Only regular options of selected mods are saved and applied with presets. Different sources sharing the same mod ID share committed options, while different presets can store different values.

The mod list stays single-line per name; you can turn on **Compact layout** under **Settings → Manager options**. Legacy preset preferences for displaying IDs in the list no longer take effect, while other options load normally. The expanded/collapsed state of technical details is not written to presets or player settings.

Mod authors place a `moddeck.json` file in the mod root—supporting plain strings or language-code maps, conditional UI controls (`when` / `whenMode` live dimming or hiding), minimum manager version notices (`minModDeckVersion`), and live no-restart declarations (`restartRequired: false`). C# mods can read saved values with `ModDeck.ModDeckApi` (`Get` / `TryGet` / `GetAll`) and subscribe to the `Changed` event (even via reflection with no compile-time reference); starting with 1.2.0, pure `.rules` mods can also declaratively bind options via `rules` and `ruleOverride` in `moddeck.json` so ModDeck applies standard game rule actions automatically during preload without requiring a DLL, while keeping full standalone compatibility in stock *Cosmoteer*. See the [Authoring Guide](AUTHORING.en.md) ([中文版](作者接入.md)) and [examples/moddeck.json](examples/moddeck.json).

Two ready-to-use pure `.rules` (zero-DLL) example mods are included in `examples/`:
- **[ModDeckShowcase (All-Controls Showcase)](examples/ModDeckShowcase/):** A safe, no-gameplay-impact test bench and full manifest template exercising every 1.2.0 UI control, live `when`/`whenMode` dependency, restart policy, and declarative rule syntax.
- **[NoShipDrag (Zero Ship Drag)](examples/NoShipDrag/):** A real-world standalone `.rules` gameplay mod that removes Terran ship drag in vanilla *Cosmoteer* and exposes 5 declarative ModDeck 1.2.0+ options (linear drag mode, linear damping coefficient, angular drag toggle, hard speed cap, and asteroid drag toggle).

## Recovery and Uninstalling

The manager's data directory is the `ModDeck` folder next to the current player's `settings.rules`, kept separate from the `Mods/ModDeck` installation folder.

- Before applying changes, ModDeck backs up the settings file, relevant existing option files, and history presets under `ModDeck/History/Backups/<timestamp>/`. After saving, it reads back the enabled list and newly submitted trust records and attempts a rollback if verification fails. If a notice warns that restoration was incomplete, exit the game, keep the current files first, and restore the corresponding files from the reported backup directory.
- When history is available, click **Manage presets → Restore previous setup** to preview the selections and options from before the last apply, then click **Done** to save and restore them. Already-granted trust remains unchanged. If multiple copies of the same mod ID were enabled simultaneously before an apply, only file backups are retained for that apply.
- To uninstall, click **Settings → Return to stock UI**, disable ModDeck and revoke its trust if desired, exit the game, and remove `Mods/ModDeck`. Keeping the separate data directory preserves your presets, options, and backups.

## Building from Source

Requires the .NET 10 SDK and Windows PowerShell 5.1 or PowerShell 7+, with YAML installed in the game's `Bin` directory and `0Harmony.dll` present in the YAML folder. If the repository sits under `Cosmoteer/MOD/ModDeck` in your Steam library, run:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\build.ps1
```

When cloned to any other directory, pass `-GameBin` / `-LoaderDir` (or set `COSMOTEER_BIN` / `COSMOTEER_LOADER_DIR`):

```powershell
.\tools\build.ps1 -GameBin "<SteamLibrary>\steamapps\common\Cosmoteer\Bin" -LoaderDir "<SteamLibrary>\steamapps\workshop\content\799600\3577650065"
```

The script builds the Release configuration, runs three test suites (presets, options, and isolated integration tests), generates `ModDeck.zip`, a versioned copy, and an author-named copy in `dist`, and verifies the SHA-256 hash of every archived file and package copy. Integration tests use the game and loader assemblies with test data placed in `obj/tests`. Headless tests verify startup preload hooking, cache reuse and update invalidation, per-window draft isolation, bundled Harmony detection, YAML preloading, declarative rule execution, single-folder ZIP import unwrapping, menu alignment and pagination, UI scaling, risk prompts, preset search and sorting, option controls, and returning to the stock UI. Restart request timing and counts are verified via callbacks. Visual rendering, mouse dragging, and actual process restarts still require in-game verification. Re-verify compatibility after game or loader updates.

## License

This project is released under the [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE) (`LicenseRef-MITNC-1.0`). Permissive MIT-style terms apply to everyone except Excluded Parties (Anthropic, PBC, its affiliates, crawlers, models, and training/evaluation pipelines) as specified in Section 2 of the license.
