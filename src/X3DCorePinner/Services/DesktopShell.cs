// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using X3DCorePinner.Core;

namespace X3DCorePinner.Services
{
    /// <summary>
    /// Asks the RUNNING desktop shell (Explorer's own process, with the user's normal rights) to
    /// open a file or address, so an elevated app does not hand its admin rights to the browser.
    /// Starting "explorer.exe &lt;url&gt;" from an elevated process is not enough: the new Explorer
    /// process opens the address itself, elevated (seen on a real PC in the v1.5.1 test).
    /// Method: ShellWindows -> desktop window -> IShellBrowser -> active IShellView -> background
    /// folder view -> Application (IShellDispatch2) -> ShellExecute (documented shell automation).
    /// Returns false if any step fails (no desktop shell, e.g. a service session); callers must
    /// then NOT fall back to launching the address themselves.
    /// </summary>
    internal static class DesktopShell
    {
        private const int CSIDL_DESKTOP = 0;
        private const int SWC_DESKTOP = 8;
        private const int SWFO_NEEDDISPATCH = 1;
        private const uint SVGIO_BACKGROUND = 0;
        private const int SW_SHOWNORMAL = 1;

        private static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
        private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
        private static readonly Guid IID_IShellBrowser = new("000214E2-0000-0000-C000-000000000046");
        private static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");

        public static bool ShellExecuteAsDesktopUser(string file)
        {
            object? windows = null, desktop = null, browser = null, view = null, background = null, app = null;
            try
            {
                var type = Type.GetTypeFromCLSID(CLSID_ShellWindows, throwOnError: false);
                if (type is null) return Fail("ShellWindows is not registered");
                windows = Activator.CreateInstance(type);
                if (windows is not IShellWindows shellWindows) return Fail("ShellWindows has no IShellWindows");

                object loc = CSIDL_DESKTOP;
                object? root = null;
                int hr = shellWindows.FindWindowSW(ref loc, ref root, SWC_DESKTOP, out _, SWFO_NEEDDISPATCH, out desktop);
                if (hr != 0 || desktop is not IServiceProvider sp) return Fail($"no desktop shell window (hr 0x{hr:X8})");

                Guid sid = SID_STopLevelBrowser, iid = IID_IShellBrowser;
                hr = sp.QueryService(ref sid, ref iid, out browser);
                if (hr != 0 || browser is not IShellBrowser shellBrowser) return Fail($"no shell browser (hr 0x{hr:X8})");

                hr = shellBrowser.QueryActiveShellView(out view);
                if (hr != 0 || view is not IShellView shellView) return Fail($"no active shell view (hr 0x{hr:X8})");

                Guid iidDispatch = IID_IDispatch;
                hr = shellView.GetItemObject(SVGIO_BACKGROUND, ref iidDispatch, out background);
                if (hr != 0 || background is null) return Fail($"no folder view (hr 0x{hr:X8})");

                app = background.GetType().InvokeMember("Application", BindingFlags.GetProperty, null, background, null);
                if (app is null) return Fail("no shell Application object");
                // IShellDispatch2.ShellExecute(File, vArgs, vDir, vOperation, vShow) runs inside Explorer.
                app.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, app,
                    new object[] { file, "", "", "open", SW_SHOWNORMAL });
                return true;
            }
            catch (Exception ex)
            {
                return Fail(ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                foreach (var o in new[] { app, background, view, browser, desktop, windows })
                    if (o is not null && Marshal.IsComObject(o))
                        try { Marshal.ReleaseComObject(o); } catch { }
            }
        }

        private static bool Fail(string why)
        {
            Log.Warn($"Desktop shell could not open the link as the signed-in user: {why}");
            return false;
        }

        // ---- COM declarations (only the slots used; earlier slots keep the vtable order) ----

        [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IShellWindows
        {
            void _Count(); void _Item(); void _NewEnum(); void _Register();
            void _RegisterPending(); void _Revoke(); void _OnNavigate(); void _OnActivated();
            [PreserveSig]
            int FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object pvarLoc,
                             [In, MarshalAs(UnmanagedType.Struct)] ref object? pvarLocRoot,
                             int swClass, out int phwnd, int swfwOptions,
                             [MarshalAs(UnmanagedType.IDispatch)] out object? ppdispOut);
        }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProvider
        {
            [PreserveSig]
            int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppvObject);
        }

        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            void _GetWindow(); void _ContextSensitiveHelp(); void _InsertMenusSB(); void _SetMenuSB();
            void _RemoveMenusSB(); void _SetStatusTextSB(); void _EnableModelessSB(); void _TranslateAcceleratorSB();
            void _BrowseObject(); void _GetViewStateStream(); void _GetControlWindow(); void _SendControlMsg();
            [PreserveSig]
            int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object? ppshv);
        }

        [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellView
        {
            void _GetWindow(); void _ContextSensitiveHelp(); void _TranslateAccelerator(); void _EnableModeless();
            void _UIActivate(); void _Refresh(); void _CreateViewWindow(); void _DestroyViewWindow();
            void _GetCurrentInfo(); void _AddPropertySheetPages(); void _SaveViewState(); void _SelectItem();
            [PreserveSig]
            int GetItemObject(uint uItem, ref Guid riid, [MarshalAs(UnmanagedType.IDispatch)] out object? ppv);
        }
    }
}
