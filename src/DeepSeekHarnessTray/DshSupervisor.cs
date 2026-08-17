using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

namespace DeepSeekHarnessTray
{
    /// <summary>日志抽象：App=应用事件；Runtime= dsh 输出；RuntimeSection=周期分隔头。</summary>
    public interface ILog
    {
        void App(string message);
        void Runtime(string line, bool isError);
        void RuntimeSection();
    }

    public enum SvcState { Idle, Starting, Running, Crashed }

    /// <summary>状态快照（手写 INotifyPropertyChanged；WPF 绑定跨线程自动封送）。</summary>
    public sealed class Snapshot : INotifyPropertyChanged
    {
        private SvcState _state = SvcState.Idle;
        private bool _recovering;
        private DateTime? _nextRestartAt;
        private int? _pid;
        private string _address;
        private string _version;
        private DateTime? _startedAt;
        private int _restarts;

        public event PropertyChangedEventHandler PropertyChanged;

        public SvcState State
        {
            get { return _state; }
            internal set { if (_state != value) { _state = value; Raise("State"); Raise("StateText"); } }
        }

        public bool Recovering
        {
            get { return _recovering; }
            internal set { if (_recovering != value) { _recovering = value; Raise("Recovering"); } }
        }

        public DateTime? NextRestartAt
        {
            get { return _nextRestartAt; }
            internal set { if (_nextRestartAt != value) { _nextRestartAt = value; Raise("NextRestartAt"); } }
        }

        public int? Pid
        {
            get { return _pid; }
            internal set { if (_pid != value) { _pid = value; Raise("Pid"); } }
        }

        public string Address
        {
            get { return _address; }
            internal set { if (_address != value) { _address = value; Raise("Address"); } }
        }

        public string Version
        {
            get { return _version; }
            internal set { if (_version != value) { _version = value; Raise("Version"); } }
        }

        public DateTime? StartedAt
        {
            get { return _startedAt; }
            internal set { if (_startedAt != value) { _startedAt = value; Raise("StartedAt"); } }
        }

        public int Restarts
        {
            get { return _restarts; }
            internal set { if (_restarts != value) { _restarts = value; Raise("Restarts"); } }
        }

        public string StateText
        {
            get
            {
                switch (_state)
                {
                    case SvcState.Idle: return "空闲";
                    case SvcState.Starting: return _recovering ? "恢复中" : "启动中";
                    case SvcState.Running: return "运行中";
                    case SvcState.Crashed: return "已崩溃";
                    default: return "未知";
                }
            }
        }

        private void Raise(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// 状态机 + 监督重启。进程/探测/调度/时钟全部构造注入，可测试。
    /// 状态流：idle --start--> starting --连续2次探测200--> running
    ///   unexpected exit / 静默300s / running连续5次探测失败 --> 退避5/10/20s 自动重启（上限3次）--> crashed
    ///   用户 stop 永不重启；runId 周期令牌：start/stop 递增，所有异步回调携带 runId，失配静默放弃。
    /// 并发约定：锁内只做字段/状态变更与快速操作；进程 kill（taskkill 最长 5s）一律在锁外执行——
    ///   锁内先 DetachProcessLocked 摘除引用，锁外 KillOuter；被摘除进程的 Exited 事件经身份守卫忽略，
    ///   杜绝"自杀式杀进程"引发的重复计数与退避定时器重复（审计 H1/H2/H3 修复）。
    /// </summary>
    public sealed class DshSupervisor : IDisposable
    {
        private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(3);
        // 静默阈值 300s：npm 11 重定向后安装期可全程静默（实测首装下载 718MB、数分钟无 stderr 输出），
        // 60s 会误杀健康首装；300s 在防挂死与防误杀间取平衡。
        private static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(300);
        private const int RequiredConsecutiveOk = 2;
        private const int MaxConsecutiveProbeFail = 5;
        private const int MaxRestarts = 3;
        private static readonly TimeSpan PreflightTimeout = TimeSpan.FromSeconds(3);

        private readonly IProcessFactory _processFactory;
        private readonly IServiceProbe _probe;
        private readonly IScheduler _scheduler;
        private readonly IClock _clock;
        private readonly Func<string> _npxResolver;
        private readonly ILog _log;

        private readonly object _gate = new object();
        private readonly Snapshot _snapshot = new Snapshot();
        private int _runId;
        private int _consecutiveOk;
        private int _consecutiveFail;
        private int _restarts;
        private bool _handlingFailure;
        private DateTime _lastOutputUtc;
        private IDisposable _watchdog;
        private IDisposable _probeTimer;
        private IProcessHandle _process;
        private IProcessHandle _versionProc;
        private int _port;

        public event EventHandler StateChanged;

        public Snapshot Snapshot { get { return _snapshot; } }

        public DshSupervisor(
            IProcessFactory processFactory,
            IServiceProbe probe,
            IScheduler scheduler,
            IClock clock,
            Func<string> npxResolver,
            ILog log,
            int port)
        {
            _processFactory = processFactory;
            _probe = probe;
            _scheduler = scheduler;
            _clock = clock;
            _npxResolver = npxResolver;
            _log = log;
            _port = port;
            _snapshot.Address = "http://127.0.0.1:" + port.ToString();
            _lastOutputUtc = clock.UtcNow;
        }

        public void SetPort(int port)
        {
            if (port < 1 || port > 65535) return; // 防御：非法端口直接忽略
            bool changed = false;
            lock (_gate)
            {
                if (_snapshot.State == SvcState.Running || _snapshot.State == SvcState.Starting) return;
                if (_port != port)
                {
                    _port = port;
                    _snapshot.Address = "http://127.0.0.1:" + port.ToString();
                    changed = true;
                }
            }
            if (changed) RaiseStateChanged();
        }

        public void Start()
        {
            int runId;
            lock (_gate)
            {
                if (_snapshot.State == SvcState.Starting || _snapshot.State == SvcState.Running) return;
                runId = ++_runId;
                _handlingFailure = false;
                _restarts = 0; // 用户手动启动重置计数
                _snapshot.Restarts = 0;
                _consecutiveOk = 0;
                _consecutiveFail = 0;
                _snapshot.Recovering = false;
                _snapshot.NextRestartAt = null;
                _log.App("用户请求启动（端口 " + _port + "）");
            }
            RaiseStateChanged();
            int rid = runId;
            ThreadPool.QueueUserWorkItem(_ => RunStartSequence(rid));
        }

        public void Stop()
        {
            bool changed = false;
            IProcessHandle dead;
            IProcessHandle versionDead;
            lock (_gate)
            {
                if (_snapshot.State == SvcState.Idle) return;
                _runId++;
                _handlingFailure = false;
                _log.App("用户请求停止");
                CancelWatchdogLocked();
                CancelProbeLocked();
                dead = DetachProcessLocked();
                versionDead = DetachVersionLocked();
                _consecutiveOk = 0;
                _consecutiveFail = 0;
                _restarts = 0;
                _snapshot.Restarts = 0;
                _snapshot.Recovering = false;
                _snapshot.NextRestartAt = null;
                _snapshot.Pid = null;
                _snapshot.StartedAt = null;
                if (_snapshot.State != SvcState.Idle)
                {
                    _snapshot.State = SvcState.Idle;
                    changed = true;
                }
            }
            KillOuter(dead);
            KillOuter(versionDead);
            if (changed) RaiseStateChanged();
        }

        public void Restart()
        {
            bool directStart;
            lock (_gate)
            {
                directStart = (_snapshot.State == SvcState.Idle || _snapshot.State == SvcState.Crashed);
            }
            if (directStart)
            {
                Start();
                return;
            }
            Stop();
            Start();
        }

        // ---------- 启动序列 ----------

        private void RunStartSequence(int runId)
        {
            try
            {
                // 尽早置 Starting：preflight 期间重复 Start() 应被忽略
                lock (_gate)
                {
                    if (runId != _runId) return;
                    _snapshot.State = SvcState.Starting;
                    _snapshot.Recovering = false;
                    _snapshot.NextRestartAt = null;
                }
                RaiseStateChanged();
                string npx = _npxResolver();
                _log.App("npx 解析: " + (npx ?? "(null)"));
                if (npx == null)
                {
                    Fail(runId, "未找到 npx.cmd —— 请安装 Node.js（npx 随附）后重试");
                    return;
                }
                if (!PreflightNpx(npx, runId))
                {
                    Fail(runId, "npx 探测失败（3s 内未返回版本号）—— 请安装 Node.js 或检查 PATH");
                    return;
                }

                int? owner = _probe.PortOwnerPid(_port);
                if (owner != null)
                {
                    string hint = owner.Value > 0
                        ? "（PID " + owner.Value + " 占用，可能已有 dsh 在运行）"
                        : "（端口被占用，无法确认占用进程）";
                    Fail(runId, "端口 " + _port + " 已被占用" + hint);
                    return;
                }

                IProcessHandle proc;
                try
                {
                    IDictionary<string, string> env = CreateChildEnv();
                    _log.App("spawn: cmd.exe " + DshContract.BuildCmdLine(npx, _port));
                    _log.RuntimeSection();
                    proc = _processFactory.Start("cmd.exe", DshContract.BuildCmdLine(npx, _port), AppSettings.ConfigDir, env);
                }
                catch (Exception ex)
                {
                    Fail(runId, "进程启动失败: " + ex.Message);
                    return;
                }

                lock (_gate)
                {
                    if (runId != _runId)
                    {
                        // 竞态：spawn 后、登记前被 Stop 中断 → 先杀再弃，防孤儿进程（审计 H1 修复）
                        KillOuter(proc);
                        return;
                    }
                    _process = proc;
                    _lastOutputUtc = _clock.UtcNow;
                    _consecutiveOk = 0;
                    _consecutiveFail = 0;
                    _snapshot.Pid = proc.Id;
                    _snapshot.StartedAt = _clock.UtcNow;
                    _snapshot.Recovering = false;
                    _snapshot.NextRestartAt = null;
                    _snapshot.State = SvcState.Starting;
                    _log.App("dsh 进程已启动 (PID " + proc.Id + ")");

                    proc.Exited += (s, e) => OnProcessExited(runId, proc);
                    proc.OutputLine += line => OnOutput(runId, line, false);
                    proc.ErrorLine += line => OnOutput(runId, line, true);

                    ResetWatchdogLocked(runId);
                }
                RaiseStateChanged();
                ScheduleProbe(runId, TimeSpan.FromSeconds(3));
            }
            catch (Exception ex)
            {
                Fail(runId, "启动流程异常: " + ex.Message);
            }
        }

        private bool PreflightNpx(string npx, int runId)
        {
            IProcessHandle p = null;
            try
            {
                p = _processFactory.Start("cmd.exe", DshContract.BuildPreflightCmdLine(npx), AppSettings.ConfigDir, null);
                p.OutputLine += _ => { };
                p.ErrorLine += _ => { };
            }
            catch (Exception ex)
            {
                _log.App("preflight 启动失败: " + ex.Message);
                return false;
            }
            bool exited = p.WaitForExit(PreflightTimeout);
            if (!exited)
            {
                _log.App("preflight 超时（" + PreflightTimeout.TotalSeconds + "s）");
                p.KillTree();
                TryDispose(p);
                return false;
            }
            int? code = p.ExitCode;
            TryDispose(p);
            if (code != 0)
            {
                _log.App("preflight 退出码 " + (code.HasValue ? code.Value.ToString() : "未知"));
                return false;
            }
            return true;
        }

        // ---------- 运行期回调 ----------

        private void OnOutput(int runId, string line, bool isError)
        {
            bool relevant;
            lock (_gate)
            {
                if (runId != _runId) return;
                relevant = (_snapshot.State == SvcState.Starting || _snapshot.State == SvcState.Running);
                _lastOutputUtc = _clock.UtcNow;
                if (relevant) ResetWatchdogLocked(runId); // 有输出 → 静默顺延
            }
            _log.Runtime(line, isError);
            if (!isError)
            {
                int port;
                if (DshContract.TryParseBanner(line, out port))
                {
                    _log.App("捕获 banner: " + line.Trim());
                }
            }
        }

        private void OnProcessExited(int runId, IProcessHandle proc)
        {
            lock (_gate)
            {
                if (runId != _runId) return;
                // 身份守卫：被 supervisor 主动摘除/替换的进程（自杀式杀进程）的 Exited 一律忽略，
                // 防止重复计数与重复退避（审计 H2 修复）
                if (!ReferenceEquals(proc, _process)) return;
                if (_snapshot.State != SvcState.Starting && _snapshot.State != SvcState.Running) return;
                _log.App("dsh 进程意外退出");
                CancelWatchdogLocked();
                CancelProbeLocked();
                _snapshot.Pid = null;
                _snapshot.StartedAt = null;
                _process = null; // 进程已死，摘除引用
                TryDispose(proc);
            }
            UnexpectedFailure(runId, "进程意外退出");
        }

        private void ScheduleProbe(int runId, TimeSpan delay)
        {
            lock (_gate)
            {
                IDisposable t = _probeTimer;
                _probeTimer = null;
                if (t != null) { try { t.Dispose(); } catch { } }
                _probeTimer = _scheduler.After(delay, () =>
                {
                    lock (_gate) { if (runId != _runId) return; }
                    ProbeTick(runId);
                });
            }
        }

        private void CancelProbeLocked()
        {
            IDisposable t = _probeTimer;
            _probeTimer = null;
            if (t != null) { try { t.Dispose(); } catch { } }
        }

        private void ProbeTick(int runId)
        {
            bool ok = _probe.HttpOk(_snapshot.Address);
            bool restartNow = false;
            bool enteredRunning = false;
            lock (_gate)
            {
                if (runId != _runId) return;
                SvcState st = _snapshot.State;
                if (st != SvcState.Starting && st != SvcState.Running) return;
                if (ok)
                {
                    _consecutiveFail = 0;
                    _consecutiveOk++;
                    if (st == SvcState.Starting && _consecutiveOk >= RequiredConsecutiveOk)
                    {
                        _snapshot.State = SvcState.Running;
                        _snapshot.Recovering = false;
                        _snapshot.NextRestartAt = null;
                        _log.App("服务就绪: " + _snapshot.Address);
                        enteredRunning = true;
                    }
                }
                else
                {
                    _consecutiveOk = 0;
                    _consecutiveFail++;
                    if (st == SvcState.Running && _consecutiveFail >= MaxConsecutiveProbeFail)
                    {
                        restartNow = true;
                    }
                }
            }
            RaiseStateChanged();
            if (enteredRunning) RefreshVersion(runId);
            if (restartNow)
            {
                UnexpectedFailure(runId, "连续 " + MaxConsecutiveProbeFail + " 次探测失败");
                return;
            }
            ScheduleProbe(runId, ProbeInterval);
        }

        private void UnexpectedFailure(int runId, string reason)
        {
            int restartNo;
            bool limitHit;
            IProcessHandle dead;
            lock (_gate)
            {
                if (runId != _runId) return;
                if (_snapshot.State != SvcState.Starting && _snapshot.State != SvcState.Running) return;
                if (_handlingFailure) return; // 已有失败处理在途，防并发源重复计数
                _handlingFailure = true;
                _log.App("意外失败: " + reason + " → 计入重启");
                _restarts++;
                restartNo = _restarts;
                limitHit = _restarts >= MaxRestarts;
                _snapshot.Restarts = _restarts;
                _snapshot.Pid = null;
                _snapshot.StartedAt = null;
                CancelWatchdogLocked();
                CancelProbeLocked();
                dead = DetachProcessLocked(); // 摘除后才杀 → Exited 被身份守卫忽略
            }
            KillOuter(dead);
            RaiseStateChanged();
            if (limitHit)
            {
                EnterCrashed(runId, "连续重启超过 " + MaxRestarts + " 次，停止自动恢复");
                return;
            }
            TimeSpan delay = BackoffDelay(restartNo);
            DateTime when = _clock.UtcNow.Add(delay);
            lock (_gate)
            {
                if (runId != _runId) return;
                _handlingFailure = false;
                _snapshot.State = SvcState.Starting;
                _snapshot.Recovering = true;
                _snapshot.NextRestartAt = when;
                _log.App("退避 " + delay.TotalSeconds + "s 后自动重启（第 " + restartNo + "/" + MaxRestarts + " 次）");
            }
            RaiseStateChanged();
            int rid = runId;
            _scheduler.After(delay, () =>
            {
                lock (_gate) { if (rid != _runId) return; }
                RunStartSequence(rid);
            });
        }

        private static TimeSpan BackoffDelay(int restartNo)
        {
            int seconds = Math.Min(20, 5 * (1 << (restartNo - 1))); // 5/10/20
            return TimeSpan.FromSeconds(seconds);
        }

        private void Fail(int runId, string reason)
        {
            IProcessHandle dead;
            lock (_gate)
            {
                if (runId != _runId) return;
                dead = DetachProcessLocked();
            }
            KillOuter(dead);
            EnterCrashed(runId, reason);
        }

        private void EnterCrashed(int runId, string reason)
        {
            IProcessHandle versionDead;
            lock (_gate)
            {
                if (runId != _runId) return;
                _handlingFailure = false;
                _log.App("进入 crashed: " + reason);
                CancelWatchdogLocked();
                CancelProbeLocked();
                versionDead = DetachVersionLocked();
                _snapshot.Recovering = false;
                _snapshot.NextRestartAt = null;
                _snapshot.Pid = null;
                _snapshot.StartedAt = null;
                _snapshot.State = SvcState.Crashed;
            }
            KillOuter(versionDead);
            RaiseStateChanged();
        }

        /// <summary>子进程环境：关遥测 + 官方 npm 源（规避镜像缺包 ETARGET）。</summary>
        private static IDictionary<string, string> CreateChildEnv()
        {
            var env = new Dictionary<string, string>();
            env["DSH_TELEMETRY_DISABLED"] = "1";
            env["npm_config_registry"] = "https://registry.npmjs.org/";
            return env;
        }

        // ---------- 版本探测（异步，失败 null） ----------

        private void RefreshVersion(int runId)
        {
            string npx = _npxResolver();
            if (npx == null) return;
            IProcessHandle p = null;
            try
            {
                IDictionary<string, string> env = CreateChildEnv();
                p = _processFactory.Start("cmd.exe", DshContract.BuildVersionCmdLine(npx), AppSettings.ConfigDir, env);
            }
            catch (Exception ex)
            {
                _log.App("版本探测启动失败: " + ex.Message);
                return;
            }
            IProcessHandle proc = p;
            int rid = runId;
            bool stale;
            lock (_gate)
            {
                if (rid != _runId) stale = true;
                else { _versionProc = proc; stale = false; }
            }
            if (stale)
            {
                KillOuter(proc); // runId 已过期：杀掉，防泄漏（审计 M1）
                return;
            }
            proc.OutputLine += line =>
            {
                lock (_gate) { if (rid != _runId) return; }
                string v = DshContract.ParseVersion(line);
                if (v == null) return;
                lock (_gate)
                {
                    if (rid == _runId) _snapshot.Version = v;
                }
                RaiseStateChanged();
            };
            proc.ErrorLine += _ => { };
            _scheduler.After(TimeSpan.FromSeconds(20), () =>
            {
                try { proc.KillTree(); } catch { }
            });
            proc.Exited += (s, e) =>
            {
                lock (_gate) { if (ReferenceEquals(_versionProc, proc)) _versionProc = null; }
                TryDispose(proc);
            };
        }

        // ---------- 收尾 ----------

        /// <summary>杀树并返回是否成功（退出时失败 → 记 PROCESS_KILL_FAILED + 气泡）。</summary>
        public bool TryKillAll()
        {
            bool ok = true;
            IProcessHandle dead;
            IProcessHandle versionDead;
            lock (_gate)
            {
                CancelWatchdogLocked();
                CancelProbeLocked();
                dead = DetachProcessLocked();
                versionDead = DetachVersionLocked();
            }
            if (dead != null)
            {
                try { if (!dead.KillTree()) ok = false; }
                catch { ok = false; }
                TryDispose(dead);
            }
            if (versionDead != null)
            {
                try { versionDead.KillTree(); } catch { }
                TryDispose(versionDead);
            }
            if (!ok) _log.App("PROCESS_KILL_FAILED: taskkill 未能终止 dsh 进程");
            return ok;
        }

        public void Dispose()
        {
            IProcessHandle dead;
            IProcessHandle versionDead;
            lock (_gate)
            {
                _runId++;
                _handlingFailure = false;
                CancelWatchdogLocked();
                CancelProbeLocked();
                dead = DetachProcessLocked();
                versionDead = DetachVersionLocked();
                _snapshot.State = SvcState.Idle;
                _snapshot.Recovering = false;
                _snapshot.NextRestartAt = null;
            }
            KillOuter(dead);
            KillOuter(versionDead);
            RaiseStateChanged();
        }

        // ---------- 内部工具 ----------

        private void ResetWatchdogLocked(int runId)
        {
            CancelWatchdogLocked();
            _lastOutputUtc = _clock.UtcNow;
            int rid = runId;
            _watchdog = _scheduler.After(SilenceTimeout, () =>
            {
                bool silent = false;
                lock (_gate)
                {
                    if (rid != _runId) return;
                    if (_snapshot.State != SvcState.Starting) return;
                    if ((_clock.UtcNow - _lastOutputUtc) >= SilenceTimeout)
                    {
                        silent = true;
                    }
                    else
                    {
                        ResetWatchdogLocked(rid); // 定时器抖动提前触发 → 重新武装，避免看门狗失活
                    }
                }
                if (silent)
                {
                    UnexpectedFailure(rid, "启动静默超时（300s 无任何输出，疑似 npx 卡死）");
                }
            });
        }

        private void CancelWatchdogLocked()
        {
            IDisposable w = _watchdog;
            _watchdog = null;
            if (w != null)
            {
                try { w.Dispose(); } catch { }
            }
        }

        /// <summary>锁内摘除主进程引用（不杀）；调用方须在锁外 KillOuter。</summary>
        private IProcessHandle DetachProcessLocked()
        {
            IProcessHandle p = _process;
            _process = null;
            return p;
        }

        /// <summary>锁内摘除版本探测进程引用。</summary>
        private IProcessHandle DetachVersionLocked()
        {
            IProcessHandle p = _versionProc;
            _versionProc = null;
            return p;
        }

        /// <summary>锁外杀树 + 释放（taskkill 最长 5s，不得在锁内执行）。</summary>
        private static void KillOuter(IProcessHandle p)
        {
            if (p == null) return;
            try { p.KillTree(); } catch { }
            TryDispose(p);
        }

        private static void TryDispose(IProcessHandle p)
        {
            if (p == null) return;
            try { p.Dispose(); } catch { }
        }

        private void RaiseStateChanged()
        {
            EventHandler h = StateChanged;
            if (h != null) h(this, EventArgs.Empty);
        }
    }
}
