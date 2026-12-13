// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

using static X3DCorePinner.Core.CoreText;

namespace X3DCorePinner.Core;

public enum AuditStatus { Ok, Info, Warn, Fail }

public sealed record AuditItem(string Name, AuditStatus Status, string Detail, string Fix = "");

/// <summary>
/// Checks everything that decides whether an X3D CPU and a borderless game perform well:
/// V-Cache driver, power plan, Game Mode, background capture, HAGS, MPO, windowed-game
/// optimizations and known overlay processes.
/// </summary>
public static class SystemAudit
{
    private static readonly string[] OverlayProcesses =
    {
        "RTSS", "RTSSHooksLoader64", "MSIAfterburner", "nexus-overlay", "gameoverlayui", "gameoverlayui64",
        "NVIDIA Overlay", "XboxGameBarWidgets", "Overwolf", "obs64", "Medal", "outplayed"
    };

    /// <param name="lastCapture">Most recent frame-analysis result, used to judge whether running overlays actually force DWM composition.</param>
    public static List<AuditItem> Run(CpuTopology topo, FrameResult? lastCapture = null)
    {
        var items = new List<AuditItem>();
        void Add(AuditItem i) => items.Add(i);

        // 1. Elevation
        bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        Add(admin
            ? new AuditItem(T("Audit_N_Admin", "Administrator rights"), AuditStatus.Ok, T("Audit_Admin_Ok", "Running elevated - can change background app affinity."))
            : new AuditItem(T("Audit_N_Admin", "Administrator rights"), AuditStatus.Fail, T("Audit_Admin_Fail", "Not elevated - pinning will fail for most apps."), T("Audit_Admin_Fix", "Restart the app (it requests admin rights).")));

        // 1b. App location (security): an elevated app should not run from a user-writable folder
        Add(SecureFolder.AppLocationIsProtected(out _, out string locWhy)
            ? new AuditItem(T("Audit_N_Location", "App location"), AuditStatus.Ok, T("Audit_Location_Ok", "Only administrators can modify the app folder."))
            : new AuditItem(T("Audit_N_Location", "App location"), AuditStatus.Warn, locWhy,
                T("Audit_Location_Fix", @"Move the X3DCorePinner folder to C:\Program Files\X3DCorePinner. Programs running without admin rights could otherwise replace files this elevated app loads. Start with Windows requires this.")));

        // 2. CPU
        if (topo.DetectionError != null)
            Add(new AuditItem(T("Audit_N_Cpu", "CPU topology"), AuditStatus.Fail, T("Audit_Cpu_Error", "Could not read cache topology: {0}", topo.DetectionError)));
        else if (topo.IsDualCcdX3D)
            Add(new AuditItem(T("Audit_N_Cpu", "CPU topology"), AuditStatus.Ok, topo.DisplaySummary));
        else if (topo.PinningNotNeeded)
            Add(new AuditItem(T("Audit_N_Cpu", "CPU topology"), AuditStatus.Info, topo.DisplaySummary));
        else
            Add(new AuditItem(T("Audit_N_Cpu", "CPU topology"), AuditStatus.Warn, topo.DisplaySummary, T("Audit_Cpu_Fix", "Pinning only helps dual-CCD X3D CPUs (7950X3D, 7900X3D, 9950X3D, 9900X3D). Diagnostics still work.")));

        // 3. V-Cache driver service
        var sc = ProcessRunner.Run(ProcessRunner.System32("sc.exe"), "query amd3dvcacheSvc");
        if (sc.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            Add(new AuditItem(T("Audit_N_VCacheSvc", "AMD 3D V-Cache driver"), AuditStatus.Ok, T("Audit_VCacheSvc_Ok", "amd3dvcacheSvc is running.")));
        else if (sc.ExitCode == 1060 || sc.Output.Contains("1060"))
            Add(new AuditItem(T("Audit_N_VCacheSvc", "AMD 3D V-Cache driver"), topo.IsDualCcdX3D ? AuditStatus.Fail : AuditStatus.Info,
                T("Audit_VCacheSvc_Missing", "amd3dvcacheSvc is not installed."),
                topo.IsDualCcdX3D ? T("Audit_VCacheSvc_Missing_Fix", "Install the latest AMD chipset driver (full install) so games are steered to the V-Cache CCD.") : ""));
        else
            Add(new AuditItem(T("Audit_N_VCacheSvc", "AMD 3D V-Cache driver"), AuditStatus.Warn, T("Audit_VCacheSvc_Stopped", "amd3dvcacheSvc is installed but not running."), T("Audit_VCacheSvc_Stopped_Fix", "Set the service to Automatic and start it, or reinstall the AMD chipset driver.")));

        // 3b. V-Cache optimizer driver and chipset package versions (#12)
        string? drvVer = VCacheDriverVersion();
        string? chipVer = ChipsetPackageVersion();
        if (drvVer != null || chipVer != null)
            Add(new AuditItem(T("Audit_N_DriverVersion", "AMD chipset / V-Cache driver version"), AuditStatus.Info,
                string.Join("; ", new[] { chipVer != null ? $"AMD Chipset Software {chipVer}" : null, drvVer != null ? $"amd3dvcache.sys {drvVer}" : null }.Where(x => x != null)),
                topo.IsDualCcdX3D ? T("Audit_DriverVersion_Fix", "Keep the chipset driver current (amd.com > Drivers > Chipsets); reinstall it after changing the CPU.") : ""));
        else if (topo.IsDualCcdX3D)
            Add(new AuditItem(T("Audit_N_DriverVersion", "AMD chipset / V-Cache driver version"), AuditStatus.Warn, T("Audit_DriverVersion_Missing", "Could not find the AMD chipset package or the V-Cache optimizer driver file."),
                T("Audit_DriverVersion_Missing_Fix", "Install the latest AMD chipset driver (full install).")));

        // 3c. Xbox Game Bar: AMD's driver relies on its game detection (known-games list) to park the frequency CCD (#12)
        string? gameBar = GameBarVersion();
        if (gameBar != null)
            Add(new AuditItem(T("Audit_N_GameBar", "Xbox Game Bar"), AuditStatus.Ok, T("Audit_GameBar_Ok", "Installed ({0}). AMD's V-Cache driver uses its game detection.", gameBar),
                topo.IsDualCcdX3D ? T("Audit_GameBar_Ok_Fix", "If a game is not steered to the V-Cache CCD, press Win+G in the game and tick 'Remember this is a game'. Keep Game Bar updated (Microsoft Store).") : ""));
        else
            Add(new AuditItem(T("Audit_N_GameBar", "Xbox Game Bar"), topo.IsDualCcdX3D ? AuditStatus.Warn : AuditStatus.Info, T("Audit_GameBar_Missing", "Not installed (or not found for this user)."),
                topo.IsDualCcdX3D ? T("Audit_GameBar_Missing_Fix", "Install Xbox Game Bar from the Microsoft Store. AMD's V-Cache driver uses Game Bar's game detection to park the frequency CCD; without it games are not steered to the V-Cache CCD.") : ""));

        // 4. V-Cache driver preference
        object? defType = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\amd3dvcache\Preferences", "DefaultType");
        if (defType is int dt)
            Add(new AuditItem(T("Audit_N_VCacheDefault", "V-Cache driver default"), AuditStatus.Info,
                T("Audit_VCacheDefault", "DefaultType = {0} (community-documented: 0 = prefer frequency CCD for non-games, 1 = prefer cache CCD). Detected games are still steered to the cache CCD.", dt)));

        // 5. Power plan
        var pc = ProcessRunner.Run(ProcessRunner.System32("powercfg.exe"), "/getactivescheme");
        string plan = pc.Output.Trim();
        if (plan.Contains("381b4222-f694-41f0-9685-ff5bb260df2e", StringComparison.OrdinalIgnoreCase))
            Add(new AuditItem(T("Audit_N_PowerPlan", "Power plan"), AuditStatus.Ok, T("Audit_PowerPlan_Ok", "Balanced - required for the V-Cache driver to park the frequency CCD.")));
        else
            Add(new AuditItem(T("Audit_N_PowerPlan", "Power plan"), topo.IsDualCcdX3D ? AuditStatus.Warn : AuditStatus.Info, plan.Length > 0 ? plan : T("Word_Unknown_Cap", "Unknown"),
                topo.IsDualCcdX3D ? T("Audit_PowerPlan_Fix", "Switch to Balanced. High/Ultimate Performance stop AMD's driver from parking cores.") : ""));

        // 6. Game Mode
        object? gm = RegValue(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled");
        Add(gm is int g && g == 0
            ? new AuditItem(T("Audit_N_GameMode", "Game Mode"), AuditStatus.Warn, T("Audit_Off", "Off."), T("Audit_GameMode_Fix", "Settings > Gaming > Game Mode > On (helps the V-Cache driver detect games)."))
            : new AuditItem(T("Audit_N_GameMode", "Game Mode"), AuditStatus.Ok, T("Audit_On", "On.")));

        // 7. Background capture
        object? cap = RegValue(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled");
        Add(cap is int c && c == 1
            ? new AuditItem(T("Audit_N_BgCapture", "Game Bar background capture"), AuditStatus.Warn, T("Audit_BgCapture_On", "Enabled - records while you play."), T("Audit_BgCapture_Fix", "Turn off background recording (or set AppCaptureEnabled = 0)."))
            : new AuditItem(T("Audit_N_BgCapture", "Game Bar background capture"), AuditStatus.Ok, T("Audit_Off", "Off.")));

        // 8. HAGS
        object? hags = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
        Add(new AuditItem(T("Audit_N_Hags", "Hardware-accelerated GPU scheduling"), AuditStatus.Info,
            hags is int h ? (h == 2 ? T("Audit_On", "On.") : T("Audit_Off", "Off.")) : T("Audit_Hags_Default", "Driver default.")));

        // 9. MPO
        object? mpo = RegValue(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode");
        Add(mpo is int m && m == 5
            ? new AuditItem(T("Audit_N_Mpo", "Multiplane overlay (MPO)"), AuditStatus.Warn, T("Audit_Mpo_Off", "Disabled (OverlayTestMode = 5)."), T("Audit_Mpo_Fix", "Borderless games cannot use hardware Independent Flip without MPO. Delete the OverlayTestMode value and reboot."))
            : new AuditItem(T("Audit_N_Mpo", "Multiplane overlay (MPO)"), AuditStatus.Ok, T("Audit_Enabled", "Enabled.")));

        // 10. Windowed game optimizations
        string? dx = RegValue(Registry.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings") as string;
        if (dx != null && dx.Contains("SwapEffectUpgradeEnable=1"))
            Add(new AuditItem(T("Audit_N_Windowed", "Optimizations for windowed games"), AuditStatus.Ok, T("Audit_On", "On.")));
        else if (dx != null && dx.Contains("SwapEffectUpgradeEnable=0"))
            Add(new AuditItem(T("Audit_N_Windowed", "Optimizations for windowed games"), AuditStatus.Warn, T("Audit_Off", "Off."), T("Audit_Windowed_Fix", "Settings > System > Display > Graphics > Advanced graphics settings > On.")));
        else
            Add(new AuditItem(T("Audit_N_Windowed", "Optimizations for windowed games"), AuditStatus.Info, T("Audit_Windows_Default", "Windows default.")));

        // 11. Overlays: running is only information; a capture that shows DWM composition makes it a warning (#12)
        var running = OverlayProcesses
            .Where(n => { var p = Process.GetProcessesByName(n); bool any = p.Length > 0; foreach (var x in p) x.Dispose(); return any; })
            .ToList();
        Add(OverlayItem(running, lastCapture));

        // 12. VBS / Memory Integrity (#12)
        Add(VbsItem());

        // 13. Windows build (#12)
        Add(new AuditItem(T("Audit_N_Windows", "Windows version"), AuditStatus.Info, WindowsVersion()));

        return items;
    }

    /// <summary>Overlay row: Info when overlays merely run, Warn when the latest capture was composed by DWM.</summary>
    public static AuditItem OverlayItem(IReadOnlyList<string> running, FrameResult? lastCapture)
    {
        if (running.Count == 0)
            return new AuditItem(T("Audit_N_Overlays", "Overlay / capture apps"), AuditStatus.Ok, T("Audit_Overlays_None", "None of the known overlays are running."));
        // A deserialized capture can lack the present mode: treat it as unknown, never throw.
        string mode = lastCapture?.MainPresentMode ?? "";
        if (lastCapture != null && string.IsNullOrWhiteSpace(mode)) lastCapture = null;
        bool composed = lastCapture != null && mode.Contains("Composed", StringComparison.OrdinalIgnoreCase);
        string list = T("Audit_Overlays_Running", "Running: {0}", string.Join(", ", running));
        if (composed)
            return new AuditItem(T("Audit_N_Overlays", "Overlay / capture apps"), AuditStatus.Warn,
                T("Audit_Overlays_Composed", "{0}. Your last frame capture ({1}, {2:yyyy-MM-dd HH:mm}) was composed by DWM ({3}).", list, lastCapture!.Game, lastCapture.CapturedAt, lastCapture.MainPresentMode),
                T("Audit_Overlays_Composed_Fix", "An overlay drawn on a borderless game can force DWM composition. Disable the in-game overlays you do not need, then capture again."));
        return new AuditItem(T("Audit_N_Overlays", "Overlay / capture apps"), AuditStatus.Info,
            (lastCapture != null ? T("Audit_Overlays_Info_Last", "{0}. Only a problem if a frame capture shows DWM composition - your last capture used {1}.", list, lastCapture.MainPresentMode)
                                  : T("Audit_Overlays_Info_None", "{0}. Only a problem if a frame capture shows DWM composition - run Frame analysis to check.", list)));
    }

    private static AuditItem VbsItem()
    {
        object? hvci = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled");
        object? vbs = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity");
        bool hvciOn = hvci is int h && h == 1;
        string vbsText = vbs is int v ? (v == 1 ? T("Audit_Vbs_On", "VBS enabled") : T("Audit_Vbs_Off", "VBS disabled")) : T("Audit_Vbs_Default", "VBS: Windows default");
        return new AuditItem(T("Audit_N_Vbs", "VBS / Memory Integrity"), AuditStatus.Info,
            (hvciOn ? T("Audit_Hvci_On", "Memory Integrity on; {0}.", vbsText) : T("Audit_Hvci_Off", "Memory Integrity off; {0}.", vbsText)),
            hvciOn ? T("Audit_Vbs_Fix", "Security feature; it can cost a few percent in some games. Leave it on unless you have measured a difference (Windows Security > Device security > Core isolation).") : "");
    }

    private static string WindowsVersion()
    {
        const string nt = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        string build = RegValue(Registry.LocalMachine, nt, "CurrentBuild") as string ?? "?";
        string display = RegValue(Registry.LocalMachine, nt, "DisplayVersion") as string ?? "";
        string edition = RegValue(Registry.LocalMachine, nt, "EditionID") as string ?? "";
        string ubr = RegValue(Registry.LocalMachine, nt, "UBR") is int u ? $".{u}" : "";
        // ProductName still says "Windows 10" on Windows 11; the build number tells them apart.
        string product = int.TryParse(build, out int b) && b >= 22000 ? "Windows 11" : "Windows 10";
        return $"{product} {edition} {display} (build {build}{ubr})".Replace("  ", " ").Trim();
    }

    private static string? VCacheDriverVersion()
    {
        try
        {
            string? image = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\amd3dvcache", "ImagePath") as string;
            string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string path = string.IsNullOrWhiteSpace(image)
                ? Path.Combine(sysRoot, @"System32\drivers\amd3dvcache.sys")
                : image.Replace(@"\SystemRoot", sysRoot, StringComparison.OrdinalIgnoreCase)
                       .Replace(@"\??\", "")
                       .TrimStart('\\');
            if (!Path.IsPathRooted(path)) path = Path.Combine(sysRoot, path);
            if (!File.Exists(path)) return null;
            var v = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(v.FileVersion) ? null : v.FileVersion.Trim();
        }
        catch { return null; }
    }

    private static string? ChipsetPackageVersion()
    {
        foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(root);
                if (k == null) continue;
                foreach (var sub in k.GetSubKeyNames())
                {
                    using var s = k.OpenSubKey(sub);
                    if (s?.GetValue("DisplayName") is string name && name.Contains("AMD Chipset Software", StringComparison.OrdinalIgnoreCase)
                        && s.GetValue("DisplayVersion") is string ver)
                        return ver;
                }
            }
            catch { }
        }
        return null;
    }

    private static string? GameBarVersion()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            var pkg = k?.GetSubKeyNames().Where(n => n.StartsWith("Microsoft.XboxGamingOverlay_", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(n => n).FirstOrDefault();
            if (pkg == null) return null;
            var parts = pkg.Split('_');
            return parts.Length > 1 ? parts[1] : "installed";
        }
        catch { return null; }
    }

    private static object? RegValue(RegistryKey root, string path, string name)
    {
        try
        {
            using var k = root.OpenSubKey(path);
            return k?.GetValue(name);
        }
        catch { return null; }
    }
}
