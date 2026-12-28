// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;
using System.Drawing;
using Forms = System.Windows.Forms;
using X3DCorePinner.Core;

namespace X3DCorePinner.Services
{
    /// <summary>
    /// Notification-area icon with a context menu. Balloon tips are shown by Windows 10/11
    /// as standard toast notifications (and land in the Notification Center).
    /// </summary>
    public sealed class TrayService : IDisposable
    {
        private readonly Forms.NotifyIcon _icon;
        private readonly Forms.ToolStripMenuItem _toggle;
        private readonly Forms.ToolStripMenuItem _restore;
        private readonly Forms.ContextMenuStrip _menu;   // owned here, disposed with the cup image
        private readonly Image? _cup;

        public event Action? OpenRequested;
        public event Action? ToggleRequested;
        public event Action? RestoreRequested;
        /// <summary>#11: "Add the current foreground app as a game".</summary>
        public event Action? AddForegroundGameRequested;
        public event Action? ExitRequested;

        public TrayService()
        {
            var menu = new Forms.ContextMenuStrip();
            var open = new Forms.ToolStripMenuItem(Ui.L("Tray_Open"), null, (_, _) => OpenRequested?.Invoke())
            {
                Font = new Font(Forms.Control.DefaultFont, FontStyle.Bold)
            };
            _toggle = new Forms.ToolStripMenuItem(Ui.L("Pause_protection"), null, (_, _) => ToggleRequested?.Invoke());
            _restore = new Forms.ToolStripMenuItem(Ui.L("Tray_Restore_All"), null, (_, _) => RestoreRequested?.Invoke());
            var addFg = new Forms.ToolStripMenuItem(Ui.L("Tray_Add_Foreground"), null, (_, _) => AddForegroundGameRequested?.Invoke())
            {
                ToolTipText = Ui.L("Tray_Add_Foreground_Tip")
            };
            _cup = LoadCup();
            var donate = new Forms.ToolStripMenuItem(Ui.L("Donate_Menu"), _cup, (_, _) => Browser.OpenDonatePage())
            {
                ToolTipText = Ui.L("Donate_Hint")
            };
            var exit = new Forms.ToolStripMenuItem(Ui.L("Tray_Exit"), null, (_, _) => ExitRequested?.Invoke());

            menu.Items.Add(open);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(_toggle);
            menu.Items.Add(_restore);
            menu.Items.Add(addFg);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(donate);
            menu.Items.Add(exit);
            _menu = menu;

            _icon = new Forms.NotifyIcon
            {
                Icon = LoadIcon(),
                Text = AppInfo.ProductName,
                ContextMenuStrip = menu,
                Visible = true
            };
            _icon.MouseClick += (_, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke();
            };
            _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();
        }

        /// <summary>Buy Me a Coffee cup for the tray menu; null (text-only item) if the resource can't be read.</summary>
        private static Image? LoadCup()
        {
            try
            {
                var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/bmc-cup.png"));
                if (res is null) return null;
                using var s = res.Stream;
                using var full = Image.FromStream(s);
                return new Bitmap(full, new Size(16, 16));   // menu-sized copy; the stream can close
            }
            catch (Exception ex)
            {
                Log.Warn($"Tray: could not load the coffee cup image: {ex.Message}");
                return null;
            }
        }

        private static Icon LoadIcon()
        {
            try
            {
                return Icon.ExtractAssociatedIcon(AppInfo.ExePath) ?? SystemIcons.Application;
            }
            catch
            {
                return SystemIcons.Application;
            }
        }

        public void SetStatus(string text, bool paused, bool supported)
        {
            // NotifyIcon.Text is limited to 127 chars (63 on older Windows).
            _icon.Text = text.Length > 63 ? text.Substring(0, 63) : text;
            _toggle.Text = paused ? Ui.L("Tray_Resume") : Ui.L("Pause_protection");
            _toggle.Enabled = supported;
            _restore.Enabled = supported;
        }

        public void Notify(string title, string body)
        {
            try
            {
                _icon.ShowBalloonTip(5000, title, body, Forms.ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                Log.Warn($"Notification failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            _cup?.Dispose();
        }
    }
}
