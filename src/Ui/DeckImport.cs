using System.Diagnostics;
using System.Reflection;
using Cosmoteer;
using Cosmoteer.Mods;
using Halfling;
using Halfling.Gui.Dialogs;
using Forms = System.Windows.Forms;

namespace ModDeck;

internal sealed partial class DeckDialog
{
    private sealed class Win32WindowOwner(IntPtr handle) : Forms.IWin32Window
    {
        public IntPtr Handle => handle;
    }

    private Task ImportLocal() => ImportCatalog(ImportArchive, token => CatalogCache.LoadGame(token, refresh: true));

    internal async Task ImportCatalog(Func<Task<bool>> import, Func<CancellationToken, Task<Deck>> scan)
    {
        SetPanesEnabled(false);
        try
        {
            if (!await import()) return;
            if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return;
            try { await LoadCatalog(scan, preserveDraft: true); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new IOException(L10n.T("ui.action.import.refreshFailed", e.Message), e);
            }
        }
        finally
        {
            if (!loading && !lifetime.IsCancellationRequested && App.Director.ContainsState(this)) SetPanesEnabled(true);
        }
    }

    private static IntPtr TryGetGameWindowHandle()
    {
        try
        {
            var win = App.Window;
            var formProp = win?.GetType().GetProperty("Form", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (formProp?.GetValue(win) is Forms.Form form && !form.IsDisposed && form.IsHandleCreated)
                return form.Handle;
            return Process.GetCurrentProcess().MainWindowHandle;
        }
        catch { return IntPtr.Zero; }
    }

    // Run WinForms OpenFileDialog on a dedicated STA thread so the game render/Steam/multiplayer loop never freezes,
    // while passing the game HWND owner so the picker stays above borderless/windowed game surfaces.
    private static Task<string?> PickZipFileAsync(string title, string filter, string initialDirectory)
    {
        IntPtr ownerHwnd = TryGetGameWindowHandle();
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
                Forms.DialogResult res = ownerHwnd != IntPtr.Zero
                    ? picker.ShowDialog(new Win32WindowOwner(ownerHwnd))
                    : picker.ShowDialog();
                tcs.TrySetResult(res == Forms.DialogResult.OK ? picker.FileName : null);
            }
            catch (Exception e) { tcs.TrySetException(e); }
        })
        { IsBackground = true, Name = "ModDeck-FilePicker" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private async Task<bool> ImportArchive()
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string initialDir = Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string? fileName = await PickZipFileAsync(L10n.T("ui.action.import.title"), BuildZipFilter(L10n.T("ui.action.import.filter")), initialDir);
        if (string.IsNullOrEmpty(fileName) || lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return false;

        string root = Paths.UserModsFolder.ToString();
        string destination = LocalImport.Destination(fileName, root);
        bool overwrite = Directory.Exists(destination);
        if (overwrite)
        {
            if (!await Ask(L10n.T("ui.action.import.overwritePrompt", Path.GetFileName(destination)), L10n.T("ui.action.overwrite")))
                return false;
            if (lifetime.IsCancellationRequested || !App.Director.ContainsState(this)) return false;
        }

        using var importCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var progress = new OneButtonDialog(
            StringTools.EscapeForXml(L10n.T("ui.action.import.progress")),
            StringTools.EscapeForXml(L10n.T("ui.action.cancel")));
        progress.ButtonClicked += (_, _) => importCts.Cancel();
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
            }, importCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (importCts.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            App.Director.TryPopState(progress);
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
