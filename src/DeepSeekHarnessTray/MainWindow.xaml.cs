using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeepSeekHarnessTray
{
    public partial class MainWindow : Window
    {
        private readonly DshSupervisor _supervisor;
        private readonly FileLog _fileLog;
        private readonly AppSettings _settings;
        private readonly Action _saveSettings;
        private readonly string _exePath;
        private readonly DispatcherTimer _clockTimer;
        private bool _logReplayed;

        public MainWindow(DshSupervisor supervisor, FileLog fileLog, AppSettings settings, Action saveSettings, string exePath)
        {
            InitializeComponent();
            _supervisor = supervisor;
            _fileLog = fileLog;
            _settings = settings;
            _saveSettings = saveSettings;
            _exePath = exePath;

            PortBox.Text = _settings.Port.ToString();
            AutoStartCheck.IsChecked = _settings.StartServiceOnAppLaunch;
            AutoLaunchCheck.IsChecked = _settings.AutoLaunch;
            AddressText.Text = _supervisor.Snapshot.Address;

            _fileLog.LineAppended += OnLogLine;
            Loaded += (s, e) =>
            {
                if (_logReplayed) return;
                _logReplayed = true;
                foreach (string line in _fileLog.RingSnapshot())
                {
                    AppendLog(line);
                }
            };

            _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _clockTimer.Tick += (s, e) => UpdateClock();
            _clockTimer.Start();

            OnStateChanged(_supervisor.Snapshot);
        }

        public void OnStateChanged(Snapshot s)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke((Action)(() => OnStateChanged(s)));
                return;
            }
            StateDot.Fill = StateBrush(s.State);
            StateText.Text = s.StateText;
            PidText.Text = s.Pid.HasValue ? s.Pid.Value.ToString() : "—";
            AddressText.Text = s.Address ?? "—";
            VersionText.Text = string.IsNullOrEmpty(s.Version) ? "—" : s.Version;
            StartBtn.IsEnabled = (s.State == SvcState.Idle || s.State == SvcState.Crashed);
            StopBtn.IsEnabled = (s.State == SvcState.Starting || s.State == SvcState.Running);
            RestartBtn.IsEnabled = (s.State == SvcState.Running);
            OpenWebBtn.IsEnabled = (s.State == SvcState.Running);
            UpdateClock();
        }

        private void UpdateClock()
        {
            Snapshot s = _supervisor.Snapshot;
            if (s.State == SvcState.Running && s.StartedAt.HasValue)
            {
                TimeSpan up = DateTime.UtcNow - s.StartedAt.Value;
                UptimeText.Text = string.Format("{0:d2}:{1:d2}:{2:d2}", (int)up.TotalHours, up.Minutes, up.Seconds);
            }
            else
            {
                UptimeText.Text = "—";
            }
            if (s.Recovering && s.NextRestartAt.HasValue)
            {
                TimeSpan left = s.NextRestartAt.Value - DateTime.UtcNow;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                RestartText.Text = string.Format("恢复中，约 {0} 秒后重试（第 {1}/3 次）", Math.Ceiling(left.TotalSeconds), s.Restarts);
            }
            else
            {
                RestartText.Text = "重启计数：" + s.Restarts + " / 3";
            }
        }

        private static Brush StateBrush(SvcState s)
        {
            switch (s)
            {
                case SvcState.Running: return new SolidColorBrush(Color.FromRgb(74, 222, 128));
                case SvcState.Starting: return new SolidColorBrush(Color.FromRgb(250, 204, 21));
                case SvcState.Crashed: return new SolidColorBrush(Color.FromRgb(248, 113, 113));
                default: return new SolidColorBrush(Color.FromRgb(138, 148, 166));
            }
        }

        private void OnLogLine(string entry)
        {
            Dispatcher.BeginInvoke((Action)(() => AppendLog(entry)));
        }

        private void AppendLog(string entry)
        {
            LogBox.AppendText(entry + Environment.NewLine);
            while (LogBox.LineCount > 1500)
            {
                int idx = LogBox.Text.IndexOf('\n');
                if (idx < 0) break;
                LogBox.Select(0, idx + 1);
                LogBox.SelectedText = "";
            }
            if (AutoScrollCheck.IsChecked == true) LogBox.ScrollToEnd();
        }

        private void StartBtn_Click(object sender, RoutedEventArgs e) { _supervisor.Start(); }
        private void StopBtn_Click(object sender, RoutedEventArgs e) { _supervisor.Stop(); }
        private void RestartBtn_Click(object sender, RoutedEventArgs e) { _supervisor.Restart(); }

        private void OpenWebBtn_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start(_supervisor.Snapshot.Address); }
            catch { }
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            int port;
            if (!int.TryParse(PortBox.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                SettingsNote.Text = "端口必须是 1–65535 的整数";
                return;
            }
            if (_settings.Port != port)
            {
                _settings.Port = port;
                _saveSettings();
                _supervisor.SetPort(port);
                bool active = (_supervisor.Snapshot.State == SvcState.Running ||
                               _supervisor.Snapshot.State == SvcState.Starting);
                SettingsNote.Text = active ? "端口已保存（服务运行中，下次启动生效）" : "端口已保存";
            }
            else
            {
                SettingsNote.Text = "端口未变化";
            }
        }

        private void AutoStartCheck_Click(object sender, RoutedEventArgs e)
        {
            _settings.StartServiceOnAppLaunch = AutoStartCheck.IsChecked == true;
            _saveSettings();
        }

        private void AutoLaunchCheck_Click(object sender, RoutedEventArgs e)
        {
            bool v = AutoLaunchCheck.IsChecked == true;
            _settings.AutoLaunch = v;
            _saveSettings();
            AutoLaunch.Set(v, _exePath);
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            e.Cancel = true;
            Hide();
        }
    }
}
