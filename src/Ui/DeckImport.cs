using Cosmoteer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.Gui.Dialogs;
using Forms = System.Windows.Forms;

namespace ModDeck;

internal sealed partial class DeckDialog
{
    private Task ImportLocal() => ImportCatalog(ImportArchive, token => CatalogCache.LoadGame(token, refresh: true));

    internal async Task ImportCatalog(Func<Task<bool>> import, Func<CancellationToken, Task<Deck>> scan)
    {
        SetPanesEnabled(false);
        try
        {
            if (!await import()) return;
            if (!App.Director.ContainsState(this)) return;
            try { await LoadCatalog(scan, preserveDraft: true); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new IOException(L10n.T("ui.action.import.refreshFailed", e.Message), e);
            }
        }
        finally
        {
            if (!loading && App.Director.ContainsState(this)) SetPanesEnabled(true);
        }
    }

    // Run WinForms OpenFileDialog on a dedicated STA thread so the game render/Steam/multiplayer loop never freezes.
    private static Task<string?> PickZipFileAsync(string title, string filter, string initialDirectory)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var picker = new Forms.OpenFileDialog
                {
                    Title = title,
                    Filter = filter,
                    RestoreDirectory = true,
                    Multiselect = false,
                    CheckFileExists = true,
                    InitialDirectory = initialDirectory
                };
                tcs.TrySetResult(picker.ShowDialog() == Forms.DialogResult.OK ? picker.FileName : null);
            }
            catch (Exception e) { tcs.TrySetException(e); }
        })
        { IsBackground = true, Name = "ModDeck-FilePicker" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static async Task<bool> ImportArchive()
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string initialDir = Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string? fileName = await PickZipFileAsync(L10n.T("ui.action.import.title"), BuildZipFilter(L10n.T("ui.action.import.filter")), initialDir);
        if (string.IsNullOrEmpty(fileName)) return false;

        string root = Paths.UserModsFolder.ToString();
        string destination = LocalImport.Destination(fileName, root);
        bool overwrite = Directory.Exists(destination);
        if (overwrite && !await Ask(L10n.T("ui.action.import.overwritePrompt", destination), L10n.T("ui.action.overwrite"))) return false;
        var progress = new ZeroButtonDialog(StringTools.EscapeForXml(L10n.T("ui.action.import.progress")));
        _ = App.Director.PushState(progress);
        try
        {
            await LocalImport.InstallAsync(fileName, root, overwrite, folder =>
            {
                var errors = new List<(string ModID, string Error)>();
                if (ModInfo.TryLoadMod(folder, ModInstallSource.User, null, false, out _, errors)) return;
                string error = errors.Count == 0 ? L10n.T("ui.action.import.missingRules") :
                    string.Join("\n", errors.Select(item => $"{item.ModID}  {item.Error}"));
                throw new InvalidDataException(L10n.T("ui.action.import.invalidArchive", error));
            });
            return true;
        }
        finally
        {
            if (App.Director.ContainsState(progress)) App.Director.PopState(progress);
        }
    }

    internal static string BuildZipFilter(string raw)
    {
        if (raw.Contains("|*.zip", StringComparison.OrdinalIgnoreCase)) return raw;
        string clean = raw.Replace('|', ' ').Trim();
        if (clean.Length == 0) clean = "ZIP";
        return $"{clean} (*.zip)|*.zip";
    }
}
