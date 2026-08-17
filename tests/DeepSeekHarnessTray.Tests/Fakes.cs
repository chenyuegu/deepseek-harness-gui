using System;
using System.Collections.Generic;
using System.Threading;

namespace DeepSeekHarnessTray.Tests
{
    public sealed class FakeClock : IClock
    {
        public DateTime Now;

        public FakeClock()
        {
            Now = new DateTime(2026, 8, 18, 0, 0, 0, DateTimeKind.Utc);
        }

        public DateTime UtcNow { get { return Now; } }

        public void Advance(TimeSpan t) { Now = Now.Add(t); }
    }

    public sealed class FakeScheduler : IScheduler
    {
        private readonly FakeClock _clock;
        private readonly List<FakeTimer> _timers = new List<FakeTimer>();
        private readonly object _sync = new object();

        public FakeScheduler(FakeClock clock) { _clock = clock; }

        public IDisposable After(TimeSpan delay, Action action)
        {
            var t = new FakeTimer(_clock.Now.Add(delay), action);
            lock (_sync) _timers.Add(t);
            return t;
        }

        public void Advance(TimeSpan amount)
        {
            _clock.Advance(amount);
            RunDue();
        }

        private void RunDue()
        {
            while (true)
            {
                FakeTimer due = null;
                lock (_sync)
                {
                    foreach (FakeTimer t in _timers)
                    {
                        if (!t.Cancelled && t.DueAt <= _clock.Now)
                        {
                            due = t;
                            break;
                        }
                    }
                    if (due != null) _timers.Remove(due);
                }
                if (due == null) return;
                due.Run();
            }
        }

        public void Dispose() { }

        private sealed class FakeTimer : IDisposable
        {
            public readonly DateTime DueAt;
            private readonly Action _action;
            public bool Cancelled;

            public FakeTimer(DateTime dueAt, Action action)
            {
                DueAt = dueAt;
                _action = action;
            }

            public void Run()
            {
                if (!Cancelled) _action();
            }

            public void Dispose() { Cancelled = true; }
        }
    }

    public sealed class FakeProcessHandle : IProcessHandle
    {
        private readonly int _id;
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }
        public bool ExitedFlag { get; private set; }
        public int ExitCodeValue { get; set; }

        public FakeProcessHandle(int id) { _id = id; }

        public int Id { get { return _id; } }
        public int? ExitCode { get { return ExitedFlag ? (int?)ExitCodeValue : null; } }
        public bool HasExited { get { return ExitedFlag; } }

        public bool WaitForExit(TimeSpan timeout)
        {
            ExitedFlag = true; // 预检等一次性进程：视为已结束
            return true;
        }

        public bool KillTree() { Killed = true; return true; }

        public event EventHandler Exited;
        public event Action<string> OutputLine;
        public event Action<string> ErrorLine;

        public void EmitOutput(string line)
        {
            Action<string> h = OutputLine;
            if (h != null) h(line);
        }

        public void EmitError(string line)
        {
            Action<string> h = ErrorLine;
            if (h != null) h(line);
        }

        public void FireExit()
        {
            ExitedFlag = true;
            EventHandler h = Exited;
            if (h != null) h(this, EventArgs.Empty);
        }

        public void Dispose() { Disposed = true; }
    }

    public sealed class FakeProcessFactory : IProcessFactory
    {
        public readonly Queue<IProcessHandle> Queue = new Queue<IProcessHandle>();
        public readonly List<string> FileNames = new List<string>();
        public readonly List<string> Arguments = new List<string>();
        public readonly List<IDictionary<string, string>> Environments = new List<IDictionary<string, string>>();

        public IProcessHandle Start(string fileName, string arguments, string workingDirectory, IDictionary<string, string> environment)
        {
            FileNames.Add(fileName);
            Arguments.Add(arguments);
            Environments.Add(environment);
            if (Queue.Count == 0) throw new InvalidOperationException("FakeProcessFactory: no process queued");
            return Queue.Dequeue();
        }
    }

    public sealed class FakeProbe : IServiceProbe
    {
        public readonly Queue<bool> HttpResults = new Queue<bool>();
        public int? PortOwner { get; set; }

        public bool HttpOk(string url)
        {
            return HttpResults.Count > 0 ? HttpResults.Dequeue() : false;
        }

        public int? PortOwnerPid(int port) { return PortOwner; }
    }

    public sealed class FakeLog : ILog
    {
        public readonly List<string> AppLines = new List<string>();
        public readonly List<string> RuntimeLines = new List<string>();
        public int Sections;

        public void App(string m) { AppLines.Add(m); }
        public void Runtime(string line, bool isError) { RuntimeLines.Add(line); }
        public void RuntimeSection() { Sections++; }
    }
}
