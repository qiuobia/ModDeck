using Cosmoteer.Mods;
using Halfling;
using Halfling.Logging;
using Halfling.ObjectText;

namespace ModDeck;

internal static class DeclarativeRules
{
    private const int MaxDiagnostics = 128;
    private static readonly object DiagnosticsGate = new();
    private static readonly List<string> diagnostics = [];

    internal static IReadOnlyList<string> Diagnostics
    {
        get
        {
            lock (DiagnosticsGate) return diagnostics.ToArray();
        }
    }

    internal static void ClearDiagnosticsForTests()
    {
        lock (DiagnosticsGate) diagnostics.Clear();
    }

    private static void RecordDiagnostic(string message)
    {
        lock (DiagnosticsGate)
        {
            if (diagnostics.Count < MaxDiagnostics) diagnostics.Add(message);
        }
    }

    internal static bool Apply(ModInfo mod, OTFile rulesFile, string root, Action<string>? log = null)
    {
        if (mod.ID is Entry.Id or Entry.Yaml) return false;
        void Log(string message)
        {
            if (log != null) log(message);
            else Logger.Log("[ModDeck] " + message);
        }

        string folder = mod.Folder.ToString();
        if (!File.Exists(Path.Combine(folder, "moddeck.json"))) return false;

        ModManifest manifest;
        try { manifest = Options.ReadManifest(folder); }
        catch (Exception e)
        {
            string msg = L10n.T("log.rules.applyFailed", mod.ID, e.Message);
            Log(msg);
            RecordDiagnostic(msg);
            return false;
        }
        if (Options.RequiresNewerModDeck(manifest.MinModDeckVersion))
            Log(L10n.T("log.rules.newerModDeckRequired", mod.ID, manifest.MinModDeckVersion!, ModDeckApi.Version));
        if (manifest.Options.Length == 0) return false;

        Dictionary<string, string>? saved = null;
        try { saved = Options.Read(root, mod.ID); }
        catch (Exception e)
        {
            Log(L10n.T("log.rules.invalidSavedOptions", mod.ID, e.Message));
        }
        var values = Options.ResolveValues(manifest.Options, saved);
        // Freeze the boot-time effective values for every loaded mod with options so multiplayer
        // broadcasts and host checks always reflect the running process rather than unapplied disk edits.
        MultiplayerOptions.RecordBootModValues(mod.ID, values);

        bool hasRuleActions = false;
        for (int i = 0; i < manifest.Options.Length; i++)
        {
            if (manifest.Options[i].HasRuleActions) { hasRuleActions = true; break; }
        }
        if (!hasRuleActions) return false;

        var byKey = new Dictionary<string, OptionSpec>(manifest.Options.Length, StringComparer.Ordinal);
        for (int i = 0; i < manifest.Options.Length; i++) byKey[manifest.Options[i].Key] = manifest.Options[i];

        bool anyFailed = false;
        foreach (var spec in manifest.Options)
        {
            if (!Options.IsOptionEffectivelyActive(spec, byKey, values)) continue;
            string value = values[spec.Key];
            if (spec.RuleFiles != null &&
                spec.RuleFiles.TryGetValue(value, out string? ruleFile) &&
                !string.IsNullOrEmpty(ruleFile))
            {
                try
                {
                    ApplyActionsFile(ruleFile, rulesFile, mod.ID, Log);
                }
                catch (Exception e)
                {
                    anyFailed = true;
                    string msg = L10n.T("log.rules.applyFailed", mod.ID, $"{spec.Key} ({Path.GetFileName(ruleFile)}): {e.Message}");
                    Log(msg);
                    RecordDiagnostic(msg);
                }
            }
            if (spec.RuleOverrides != null)
            {
                foreach (var ov in spec.RuleOverrides)
                {
                    if (!Options.MatchesWhenTransitive(ov.When, byKey, values)) continue;
                    try
                    {
                        ApplyScalarOverride(spec, ov, value, rulesFile);
                    }
                    catch (Exception e)
                    {
                        anyFailed = true;
                        string msg = L10n.T("log.rules.applyFailed", mod.ID, $"{spec.Key} ({ov.TargetPath}/{ov.Key}): {e.Message}");
                        Log(msg);
                        RecordDiagnostic(msg);
                    }
                }
            }
        }
        return !anyFailed;
    }

    private static void ApplyActionsFile(string path, OTFile rulesFile, string modId, Action<string> log)
    {
        var file = new OTFile(path);
        var reader = App.ObjectTextSerializer.CreateGenericSerialReader(file);
        if (!reader.TryReadFromPath<List<ModAction>>("Actions", out var actions) || actions == null)
        {
            log(L10n.T("log.rules.missingActions", modId, Path.GetFileName(path)));
            return;
        }
        foreach (var action in actions)
            action.ApplyAction(rulesFile);
    }

    private static void ApplyScalarOverride(OptionSpec spec, RuleOverrideSpec ov, string value, OTFile rulesFile)
    {
        string formatted = Options.FormatRuleOverrideValue(spec, ov, value);
        string assignment = $"{ov.Key} = {formatted};";
        using (var probeReader = new StringReader(assignment))
        {
            var probe = new OTFile(probeReader);
            if (probe.LocalChildren.Count != 1 ||
                probe.LocalChildren[0].Name != ov.Key ||
                probe.LocalChildren[0] is not OTFieldNode)
                throw new InvalidDataException($"Rule override for '{spec.Key}' must evaluate to a single field '{ov.Key}'.");
        }

        IOTNode? target;
        if (ov.CreateIfNotExisting)
        {
            if (!rulesFile.TryFindAtPath(ov.TargetPath, out target))
            {
                target = rulesFile.MakeAtPath(ov.TargetPath);
                if (target is OTFile)
                    throw new InvalidOperationException("CreateIfNotExisting cannot be used if the path is a file root.");
                target = OTGroupNode.Replace(target, (string[]?)null, (string[]?)null);
            }
        }
        else if (ov.IgnoreIfNotExisting)
        {
            if (!rulesFile.TryFindAtPath(ov.TargetPath, out target))
                return;
        }
        else
        {
            target = rulesFile.FindAtPath(ov.TargetPath);
        }

        if (target is not OTGroupNode group)
            throw new InvalidOperationException($"The node at path '{target}' must be a {{}} \"group\" node or file to use a ruleOverride on it.");

        if (group.LocalChildren.TryGetNode(ov.Key, out IOTGroupedNode? existing))
            group.LocalChildren.Replace(existing, assignment);
        else
            group.LocalChildren.Add(assignment);
    }
}
