// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;
using System.Diagnostics;
using System.IO;
using X3DCorePinner.Core;

namespace X3DCorePinner.Services
{
    /// <summary>
    /// Opens one of the app's fixed web pages (ExternalLinks) in the user's default browser.
    /// The app runs elevated, so the address goes through explorer.exe (absolute path): Explorer
    /// hands it to the already-running desktop shell, and the browser starts un-elevated in the
    /// user's session. Anything not on the allowlist is refused and logged.
    /// </summary>
    public static class Browser
    {
        /// <summary>Absolute path - never resolve explorer.exe from the app folder or PATH.</summary>
        public static string ExplorerPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        public static bool Open(string url)
        {
            if (!ExternalLinks.IsAllowed(url))
            {
                Log.Warn($"Refused to open a link that is not one of the app's own pages: {url}");
                return false;
            }
            try
            {
                Process.Start(new ProcessStartInfo(ExplorerPath, url) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not open link: {ex.Message}");
                return false;
            }
        }

        public static void OpenDonatePage()
        {
            Log.Info("Opening the Buy Me a Coffee page in the browser.");
            Open(AppInfo.DonateUrl);
        }
    }
}
