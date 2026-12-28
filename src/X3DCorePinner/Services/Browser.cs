// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;
using System.IO;
using System.Windows;
using X3DCorePinner.Core;

namespace X3DCorePinner.Services
{
    /// <summary>
    /// Opens one of the app's fixed web pages (ExternalLinks) in the user's default browser.
    /// The app runs elevated, so the address is handed to the running desktop shell (DesktopShell),
    /// which opens it with the signed-in user's normal rights (unless the desktop itself runs
    /// elevated, e.g. UAC off). If that is not possible, the address is copied to the clipboard and
    /// the user is told - the app never starts the browser itself, so it can't inherit admin rights.
    /// Anything not on the allowlist is refused and logged.
    /// </summary>
    public static class Browser
    {
        /// <summary>Absolute path - never resolve explorer.exe from the app folder or PATH (folder buttons).</summary>
        public static string ExplorerPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        /// <summary>
        /// The Windows folder can come back empty (documented contract); then the path would be a bare
        /// "explorer.exe" resolved by search order. Refuse instead (review D-02).
        /// </summary>
        public static bool ExplorerPathIsSafe(string path) =>
            Path.IsPathFullyQualified(path) &&
            string.Equals(Path.GetFileName(path), "explorer.exe", StringComparison.OrdinalIgnoreCase);

        public static bool Open(string url)
        {
            if (!ExternalLinks.IsAllowed(url))
            {
                Log.Warn($"Refused to open a link that is not one of the app's own pages: {url}");
                return false;
            }
            if (DesktopShell.ShellExecuteAsDesktopUser(url)) return true;

            // Fallback: never launch the address from this elevated process. Copy it instead.
            bool copied = false;
            try { Clipboard.SetText(url); copied = true; }
            catch (Exception ex) { Log.Warn($"Could not copy the link to the clipboard: {ex.Message}"); }
            Log.Info($"Link not opened (no desktop shell available); {(copied ? "copied to the clipboard" : "shown to the user")}: {url}");
            try
            {
                MessageBox.Show(Ui.L(copied ? "Msg_Link_Copied" : "Msg_Link_Not_Opened", url),
                    AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch { }
            return false;
        }

        public static void OpenDonatePage()
        {
            Log.Info("Opening the Buy Me a Coffee page in the browser.");
            Open(AppInfo.DonateUrl);
        }
    }
}
