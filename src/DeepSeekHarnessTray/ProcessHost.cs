using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace DeepSeekHarnessTray
{
    public interface IProcessHandle : IDisposable
    {
        int Id { get; }
        int? ExitCode { get; }
        bool HasExited { get; }
        bool WaitForExit(TimeSpan timeout);
        bool KillTree();
        event EventHandler Exited;
        event Action<string> OutputLine;
        event Action<string> ErrorLine;
    }

    public interface IProcessFactory
    {
        IProcessHandle Start(string fileName, string arguments, string workingDirectory, IDictionary<string, string> environment);
    }

    public sealed class RealProcessFactory : IProcessFactory
    {
        public IProcessHandle Start(string fileName, string arguments, string workingDirectory, IDictionary<string, string> environment)
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (!string.IsNullOrEmpty(workingDirectory)) psi.WorkingDirectory = workingDirectory;
            if (environment != null)
            {
                foreach (KeyValuePair<string, string> kv in environment)
                {
                    psi.EnvironmentVariables[kv.Key] = kv.Value;
                }
            }
            Process p = Process.Start(psi);
            if (p == null) throw new InvalidOperationException("Process.Start returned null");
            var handle = new RealProcessHandle(p);
            handle.Begin();
            return handle;
        }
    }

    public sealed class RealProcessHandle : IProcessHandle
    {
        private readonly Process _process;

        public RealProcessHandle(Process process)
        {
            _process = process;
        }

        public int Id { get { return _process.Id; } }

        public int? ExitCode
        {
            get { try { return _process.ExitCode; } catch { return null; } }
        }

        public bool HasExited
        {
            get { try { return _process.HasExited; } catch { return true; } }
        }

        public event EventHandler Exited;
        public event Action<string> OutputLine;
        public event Action<string> ErrorLine;

        public void Begin()
        {
            _process.EnableRaisingEvents = true;
            _process.Exited += (s, e) =>
            {
                EventHandler h = Exited;
                if (h != null) h(this, EventArgs.Empty);
            };
            _process.OutputDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                Action<string> h = OutputLine;
                if (h != null) h(e.Data);
            };
            _process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                Action<string> h = ErrorLine;
                if (h != null) h(e.Data);
            };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public bool WaitForExit(TimeSpan timeout)
        {
            try
            {
                return _process.WaitForExit((int)timeout.TotalMilliseconds);
            }
            catch
            {
                return true; // 已退出/不可达，视为结束
            }
        }

        public bool KillTree()
        {
            Process p = null;
            try
            {
                var psi = new ProcessStartInfo("taskkill.exe", "/PID " + _process.Id + " /T /F")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                p = Process.Start(psi);
                if (p == null) return false;
                if (!p.WaitForExit(5000))
                {
                    try { p.Kill(); } catch { }
                }
                int code = p.ExitCode;
                // taskkill 对已退出的进程返回 128：进程已不存在，等同成功
                return code == 0 || code == 128;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (p != null)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            try { _process.Dispose(); } catch { }
        }
    }

    public interface IScheduler : IDisposable
    {
        IDisposable After(TimeSpan delay, Action action);
    }

    public sealed class TimerScheduler : IScheduler
    {
        public IDisposable After(TimeSpan delay, Action action)
        {
            var token = new TimerToken();
            var timer = new System.Threading.Timer(_ => token.Run(action), null, delay, Timeout.InfiniteTimeSpan);
            token.Attach(timer);
            return token;
        }

        public void Dispose() { }

        private sealed class TimerToken : IDisposable
        {
            private Timer _timer;
            private readonly object _sync = new object();

            public void Attach(Timer timer)
            {
                lock (_sync) _timer = timer;
            }

            public void Run(Action action)
            {
                Timer t;
                lock (_sync) { t = _timer; _timer = null; }
                try { action(); } catch { }
                if (t != null) { try { t.Dispose(); } catch { } }
            }

            public void Dispose()
            {
                Timer t;
                lock (_sync) { t = _timer; _timer = null; }
                if (t != null) { try { t.Dispose(); } catch { } }
            }
        }
    }

    public interface IClock
    {
        DateTime UtcNow { get; }
    }

    public sealed class SystemClock : IClock
    {
        public DateTime UtcNow { get { return DateTime.UtcNow; } }
    }

    /// <summary>npx.cmd 定位：where → PATH 扫描 → 常见位置。GUI 会话 PATH 未必含 npm 目录。</summary>
    public static class NpxResolver
    {
        public static string Resolve()
        {
            try
            {
                var psi = new ProcessStartInfo("where.exe", "npx.cmd")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                };
                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        string line = p.StandardOutput.ReadLine();
                        p.WaitForExit(3000);
                        if (!string.IsNullOrWhiteSpace(line)) return line.Trim();
                    }
                }
            }
            catch
            {
            }
            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH");
                if (!string.IsNullOrEmpty(pathEnv))
                {
                    foreach (string dir in pathEnv.Split(';'))
                    {
                        if (string.IsNullOrWhiteSpace(dir)) continue;
                        string candidate = Path.Combine(dir.Trim('"'), "npx.cmd");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
            catch
            {
            }
            string[] fallbacks =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "npx.cmd"),
                @"C:\Program Files\nodejs\npx.cmd",
                @"C:\Program Files (x86)\nodejs\npx.cmd",
            };
            foreach (string c in fallbacks)
            {
                try { if (File.Exists(c)) return c; } catch { }
            }
            return null;
        }
    }
}
