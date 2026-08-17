using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DeepSeekHarnessTray
{
    /// <summary>NotifyIcon 封装：GDI+ 四态图标 + 菜单 + 气泡。NotifyIcon 内建响应 TaskbarCreated。</summary>
    public sealed class TrayHost : IDisposable
    {
        private readonly NotifyIcon _notify;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _startItem;
        private readonly ToolStripMenuItem _stopItem;
        private readonly ToolStripMenuItem _restartItem;
        private readonly ToolStripMenuItem _webItem;
        private Icon _currentIcon;
        private IntPtr _currentHIcon = IntPtr.Zero;

        public TrayHost(
            Func<bool> autoLaunchGetter,
            Action<bool> autoLaunchSetter,
            Action start,
            Action stop,
            Action restart,
            Action showWindow,
            Action openWeb,
            Action exitApp)
        {
            _menu = new ContextMenuStrip();

            _statusItem = new ToolStripMenuItem("状态：空闲") { Enabled = false };
            _startItem = new ToolStripMenuItem("启动服务", null, (s, e) => start());
            _stopItem = new ToolStripMenuItem("停止服务", null, (s, e) => stop());
            _restartItem = new ToolStripMenuItem("重启服务", null, (s, e) => restart());
            _webItem = new ToolStripMenuItem("打开 Web UI", null, (s, e) => openWeb());
            ToolStripMenuItem showItem = new ToolStripMenuItem("显示主窗口", null, (s, e) => showWindow());
            _autoLaunchItem = new ToolStripMenuItem("开机自启", null, (s, e) =>
            {
                bool v = !_autoLaunchItem.Checked;
                _autoLaunchItem.Checked = v;
                autoLaunchSetter(v);
            });
            _autoLaunchItem.Checked = autoLaunchGetter();
            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出", null, (s, e) => exitApp());

            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_startItem);
            _menu.Items.Add(_stopItem);
            _menu.Items.Add(_restartItem);
            _menu.Items.Add(_webItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(showItem);
            _menu.Items.Add(_autoLaunchItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(exitItem);

            _notify = new NotifyIcon
            {
                ContextMenuStrip = _menu,
                Text = "DeepSeek Harness Tray",
                Visible = true,
            };
            _notify.DoubleClick += (s, e) => showWindow();

            SetIcon(SvcState.Idle);
        }

        private readonly ToolStripMenuItem _autoLaunchItem;

        public void ApplyState(Snapshot snap, string statusText)
        {
            SetIcon(snap.State);
            string text = string.IsNullOrEmpty(statusText) ? snap.StateText : statusText;
            if (text.Length > 60) text = text.Substring(0, 60);
            _statusItem.Text = "状态：" + text;
            _notify.Text = "DeepSeek Harness Tray — " + text;
            SvcState st = snap.State;
            _startItem.Enabled = (st == SvcState.Idle || st == SvcState.Crashed);
            _stopItem.Enabled = (st == SvcState.Starting || st == SvcState.Running);
            _restartItem.Enabled = (st == SvcState.Running);
            _webItem.Enabled = (st == SvcState.Running);
        }

        public void Balloon(string title, string text, ToolTipIcon icon)
        {
            try { _notify.ShowBalloonTip(3000, title, text, icon); } catch { }
        }

        private void SetIcon(SvcState state)
        {
            Color color;
            switch (state)
            {
                case SvcState.Running: color = Color.FromArgb(74, 222, 128); break;
                case SvcState.Starting: color = Color.FromArgb(250, 204, 21); break;
                case SvcState.Crashed: color = Color.FromArgb(248, 113, 113); break;
                default: color = Color.FromArgb(138, 148, 166); break;
            }
            try
            {
                using (var bmp = new Bitmap(32, 32))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);
                        using (var brush = new SolidBrush(color))
                        {
                            g.FillEllipse(brush, 2, 2, 28, 28);
                        }
                        using (var white = new SolidBrush(Color.White))
                        {
                            g.FillEllipse(white, 11, 11, 10, 10);
                        }
                    }
                    IntPtr hIcon = bmp.GetHicon();
                    Icon newIcon = Icon.FromHandle(hIcon);
                    Icon oldIcon = _currentIcon;
                    IntPtr oldH = _currentHIcon;
                    _currentIcon = newIcon;
                    _currentHIcon = hIcon;
                    _notify.Icon = newIcon;
                    if (oldIcon != null)
                    {
                        oldIcon.Dispose();
                        if (oldH != IntPtr.Zero) DestroyIcon(oldH);
                    }
                }
            }
            catch
            {
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public void Dispose()
        {
            try
            {
                _notify.Visible = false;
                _notify.Dispose();
            }
            catch { }
            if (_currentIcon != null)
            {
                try { _currentIcon.Dispose(); } catch { }
                _currentIcon = null;
            }
            if (_currentHIcon != IntPtr.Zero)
            {
                try { DestroyIcon(_currentHIcon); } catch { }
                _currentHIcon = IntPtr.Zero;
            }
            try { _menu.Dispose(); } catch { }
        }
    }
}
