using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace DeepSeekHarnessTray
{
    public partial class App : Application
    {
        private const string MutexName = @"Global\DeepSeekHarnessTray.SingleInstance";
        private const string ActivateEventName = @"Global\DeepSeekHarnessTray.Activate";
        private const string StopEventName = @"Global\DeepSeekHarnessTray.Stop";

        private Mutex _mutex;
        private EventWaitHandle _activateEvent;
        private EventWaitHandle _stopEvent;
        private Thread _activateWaiter;
        private FileLog _fileLog;
        private DshSupervisor _supervisor;
        private TrayHost _tray;
        private MainWindow _window;
        private AppSettings _settings;
        private SvcState _lastState = SvcState.Idle;
        private bool _exiting;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            bool hidden = false;
            bool stopRequest = false;
            if (e.Args != null)
            {
                foreach (string arg in e.Args)
                {
                    if (string.Equals(arg, "--hidden", StringComparison.OrdinalIgnoreCase)) hidden = true;
                    else if (string.Equals(arg, "--stop", StringComparison.OrdinalIgnoreCase)) stopRequest = true;
                }
            }

            if (stopRequest)
            {
                SignalStop();
                Shutdown();
                return;
            }

            bool createdNew;
            _mutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                SignalExistingInstance();
                Shutdown();
                return;
            }

            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _stopEvent = new EventWaitHandle(false, EventResetMode.AutoReset, StopEventName);
            _activateWaiter = new Thread(WaitForSignals) { IsBackground = true };
            _activateWaiter.Start();

            RegisterGlobalExceptionHandlers();

            try
            {
                Compose(hidden);
            }
            catch (Exception ex)
            {
                try { if (_fileLog != null) _fileLog.App("启动装配失败: " + ex); } catch { }
                System.Windows.Forms.MessageBox.Show("启动失败：" + ex.Message, "DeepSeek Harness Tray",
                    System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
                Shutdown();
            }
        }

        private void Compose(bool hidden)
        {
            _settings = AppSettings.Load();
            string dataDir = AppSettings.ConfigDir;
            _fileLog = new FileLog(dataDir);
            _fileLog.App("===== DeepSeek Harness Tray 启动 =====");

            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            AutoLaunch.Calibrate(exePath);

            _supervisor = new DshSupervisor(
                new RealProcessFactory(),
                new ServiceProbe(),
                new TimerScheduler(),
                new SystemClock(),
                NpxResolver.Resolve,
                _fileLog,
                _settings.Port);

            _tray = new TrayHost(
                () => _settings.AutoLaunch,
                enabled =>
                {
                    _settings.AutoLaunch = enabled;
                    _settings.Save();
                    AutoLaunch.Set(enabled, exePath);
                },
                () => _supervisor.Start(),
                () => _supervisor.Stop(),
                () => _supervisor.Restart(),
                ShowMainWindow,
                () =>
                {
                    try { Process.Start(_supervisor.Snapshot.Address); }
                    catch { }
                },
                ExitApp);

            _supervisor.StateChanged += OnSupervisorStateChanged;

            _window = new MainWindow(_supervisor, _fileLog, _settings, () => _settings.Save(), exePath);

            _tray.ApplyState(_supervisor.Snapshot, null);
            OnSupervisorStateChanged(this, EventArgs.Empty);

            if (!hidden) ShowMainWindow();

            if (_settings.StartServiceOnAppLaunch) _supervisor.Start();
        }

        private void OnSupervisorStateChanged(object sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke((Action)(() => OnSupervisorStateChanged(this, EventArgs.Empty)));
                return;
            }
            Snapshot s = _supervisor.Snapshot;
            _tray.ApplyState(s, s.StateText + (s.Pid.HasValue ? " (PID " + s.Pid.Value + ")" : ""));
            if (_window != null) _window.OnStateChanged(s);
            SvcState st = s.State;
            if (st != _lastState)
            {
                _lastState = st;
                if (st == SvcState.Running)
                {
                    _tray.Balloon("服务已就绪", s.Address, System.Windows.Forms.ToolTipIcon.Info);
                }
                else if (st == SvcState.Crashed)
                {
                    _tray.Balloon("服务异常", "已停止自动恢复，请手动启动", System.Windows.Forms.ToolTipIcon.Error);
                }
                else if (st == SvcState.Starting && s.Recovering)
                {
                    _tray.Balloon("正在自动重启", "第 " + s.Restarts + "/3 次，倒计时后重试", System.Windows.Forms.ToolTipIcon.Warning);
                }
            }
        }

        private void ShowMainWindow()
        {
            if (_window == null) return;
            if (!_window.IsVisible) _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
            _window.Topmost = true;
            _window.Topmost = false;
        }

        private void WaitForSignals()
        {
            WaitHandle[] handles = new WaitHandle[] { _activateEvent, _stopEvent };
            while (true)
            {
                int idx;
                try { idx = WaitHandle.WaitAny(handles); }
                catch { return; }
                if (idx == 1)
                {
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (_supervisor != null) _supervisor.Stop();
                    }));
                }
                else
                {
                    Dispatcher.BeginInvoke((Action)ShowMainWindow);
                }
            }
        }

        private static void SignalStop()
        {
            try
            {
                using (EventWaitHandle h = EventWaitHandle.OpenExisting(StopEventName))
                {
                    h.Set();
                }
            }
            catch
            {
            }
        }

        private static void SignalExistingInstance()
        {
            try
            {
                using (EventWaitHandle h = EventWaitHandle.OpenExisting(ActivateEventName))
                {
                    h.Set();
                }
            }
            catch
            {
            }
        }

        private void RegisterGlobalExceptionHandlers()
        {
            DispatcherUnhandledException += (s, args) =>
            {
                LogUnhandled("Dispatcher", args.Exception);
                args.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                LogUnhandled("AppDomain", args.ExceptionObject as Exception);
            };
            TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                LogUnhandled("Task", args.Exception);
                args.SetObserved();
            };
        }

        private static void LogUnhandled(string source, Exception ex)
        {
            try
            {
                if (FileLog.Instance != null)
                {
                    FileLog.Instance.App("UNHANDLED[" + source + "]: " + (ex == null ? "(null)" : ex.ToString()));
                }
            }
            catch
            {
            }
        }

        private void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            try { _fileLog.App("用户从托盘选择退出"); } catch { }
            bool killed = _supervisor.TryKillAll();
            if (!killed)
            {
                _tray.Balloon("退出", "未能终止 dsh 进程（可能有残留，请手动检查）", System.Windows.Forms.ToolTipIcon.Warning);
            }
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                if (_supervisor != null)
                {
                    _supervisor.StateChanged -= OnSupervisorStateChanged;
                    _supervisor.Dispose();
                }
            }
            catch { }
            try { if (_tray != null) _tray.Dispose(); } catch { }
            try { if (_fileLog != null) _fileLog.Dispose(); } catch { }
            try { if (_activateWaiter != null && _activateWaiter.IsAlive) _activateWaiter.Abort(); } catch { }
            try { if (_stopEvent != null) _stopEvent.Dispose(); } catch { }
            try { if (_activateEvent != null) _activateEvent.Dispose(); } catch { }
            try
            {
                if (_mutex != null)
                {
                    _mutex.ReleaseMutex();
                    _mutex.Dispose();
                }
            }
            catch { }
            base.OnExit(e);
        }
    }
}
