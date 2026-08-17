using System;
using System.Diagnostics;
using System.Threading;
using Xunit;

namespace DeepSeekHarnessTray.Tests
{
    public class DshSupervisorTests
    {
        private sealed class Rig
        {
            public readonly FakeClock Clock = new FakeClock();
            public readonly FakeScheduler Scheduler;
            public readonly FakeProcessFactory Factory = new FakeProcessFactory();
            public readonly FakeProbe Probe = new FakeProbe();
            public readonly FakeLog Log = new FakeLog();
            public DshSupervisor Supervisor;

            public Rig()
            {
                Scheduler = new FakeScheduler(Clock);
            }
        }

        private static DshSupervisor Create(Rig rig, string npx = @"C:\fake\npx.cmd", int port = 3080)
        {
            rig.Supervisor = new DshSupervisor(rig.Factory, rig.Probe, rig.Scheduler, rig.Clock, () => npx, rig.Log, port);
            return rig.Supervisor;
        }

        private static FakeProcessHandle Queue(Rig rig, int id)
        {
            var h = new FakeProcessHandle(id);
            rig.Factory.Queue.Enqueue(h);
            return h;
        }

        /// <summary>跑通完整启动：Start → preflight/port/spawn → 2 次探测 OK → Running。</summary>
        private static FakeProcessHandle StartToRunning(Rig rig, int baseId = 1)
        {
            Create(rig);
            FakeProcessHandle preflight = Queue(rig, baseId);
            FakeProcessHandle main = Queue(rig, baseId + 1);
            Queue(rig, baseId + 2); // version 探测进程
            rig.Probe.HttpResults.Enqueue(false); // 首个探测：服务未就绪
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Supervisor.Start();
            Assert.True(WaitUntil(() => rig.Supervisor.Snapshot.State == SvcState.Starting));
            // 等待 RunStartSequence 完成 spawn（preflight+main 均已启动），避免假时钟跑在武装之前
            Assert.True(WaitUntil(() => rig.Factory.Arguments.Count >= 2));
            Assert.True(preflight != null);
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, rig.Supervisor.Snapshot.State);
            return main;
        }

        private static bool WaitUntil(Func<bool> cond, int ms = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (cond()) return true;
                Thread.Sleep(10);
            }
            return cond();
        }

        [Fact]
        public void HappyPath_Start_ReachesRunning()
        {
            var rig = new Rig();
            FakeProcessHandle preflight = Queue(rig, 1);
            FakeProcessHandle main = Queue(rig, 2);
            Queue(rig, 3);
            rig.Probe.HttpResults.Enqueue(false);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            var svc = Create(rig);

            svc.Start();

            Assert.True(WaitUntil(() => svc.Snapshot.State == SvcState.Starting));
            Assert.True(WaitUntil(() => rig.Factory.Arguments.Count >= 2));
            Assert.Equal(2, rig.Factory.Arguments.Count); // preflight + main
            Assert.Equal("cmd.exe", rig.Factory.FileNames[1]);
            Assert.Contains("--port 3080", rig.Factory.Arguments[1]);
            Assert.Contains("--host 127.0.0.1", rig.Factory.Arguments[1]);
            Assert.True(rig.Factory.Environments[1].ContainsKey("DSH_TELEMETRY_DISABLED"));
            Assert.Equal(main.Id, svc.Snapshot.Pid);

            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Starting, svc.Snapshot.State); // 1 次失败仍 Starting
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State);
            Assert.Equal(3, rig.Factory.Arguments.Count); // + version 探测
            Assert.Contains("--version", rig.Factory.Arguments[2]);
            Assert.True(svc.Snapshot.StartedAt.HasValue);
            Assert.Equal("http://127.0.0.1:3080", svc.Snapshot.Address);
            Assert.Equal(0, svc.Snapshot.Restarts);
            svc.Dispose();
        }

        [Fact]
        public void UserStop_DoesNotRestart()
        {
            var rig = new Rig();
            FakeProcessHandle main = StartToRunning(rig);
            var svc = rig.Supervisor;

            svc.Stop();

            Assert.Equal(SvcState.Idle, svc.Snapshot.State);
            Assert.True(main.Killed);
            Assert.Null(svc.Snapshot.Pid);
            int spawns = rig.Factory.Arguments.Count;
            rig.Scheduler.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(spawns, rig.Factory.Arguments.Count);
            Assert.Equal(SvcState.Idle, svc.Snapshot.State);
            svc.Dispose();
        }

        [Fact]
        public void UnexpectedExit_BacksOff_ThenRecovers()
        {
            var rig = new Rig();
            FakeProcessHandle main1 = StartToRunning(rig);
            var svc = rig.Supervisor;

            main1.FireExit();

            Assert.Equal(SvcState.Starting, svc.Snapshot.State);
            Assert.True(svc.Snapshot.Recovering);
            Assert.Equal(1, svc.Snapshot.Restarts);
            Assert.True(svc.Snapshot.NextRestartAt.HasValue);
            Assert.Equal(5, (int)(svc.Snapshot.NextRestartAt.Value - rig.Clock.Now).TotalSeconds);
            Assert.Null(svc.Snapshot.Pid);

            // 第二次启动
            FakeProcessHandle preflight2 = Queue(rig, 4);
            FakeProcessHandle main2 = Queue(rig, 5);
            Queue(rig, 6);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Scheduler.Advance(TimeSpan.FromSeconds(5)); // 退避到期
            Assert.True(WaitUntil(() => svc.Snapshot.Pid == main2.Id));
            Assert.Equal(5, rig.Factory.Arguments.Count); // 3(首轮) + preflight2 + main2
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State);
            Assert.Equal(6, rig.Factory.Arguments.Count); // + version 探测
            Assert.Equal(1, svc.Snapshot.Restarts);
            svc.Dispose();
        }

        [Fact]
        public void RestartLimit_Exceeded_GoesCrashed()
        {
            var rig = new Rig();
            FakeProcessHandle main1 = StartToRunning(rig, 1);
            var svc = rig.Supervisor;

            main1.FireExit();
            Assert.Equal(1, svc.Snapshot.Restarts);
            FakeProcessHandle preflight2 = Queue(rig, 4);
            FakeProcessHandle main2 = Queue(rig, 5);
            Queue(rig, 6);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Scheduler.Advance(TimeSpan.FromSeconds(5));
            Assert.True(WaitUntil(() => svc.Snapshot.Pid == main2.Id));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State);

            main2.FireExit();
            Assert.Equal(2, svc.Snapshot.Restarts);
            FakeProcessHandle preflight3 = Queue(rig, 7);
            FakeProcessHandle main3 = Queue(rig, 8);
            Queue(rig, 9);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Scheduler.Advance(TimeSpan.FromSeconds(10)); // 第二次退避 10s
            Assert.True(WaitUntil(() => svc.Snapshot.Pid == main3.Id));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State);

            main3.FireExit(); // 第三次 → 超限
            Assert.Equal(3, svc.Snapshot.Restarts);
            Assert.Equal(SvcState.Crashed, svc.Snapshot.State);
            Assert.False(svc.Snapshot.Recovering);
            Assert.False(svc.Snapshot.NextRestartAt.HasValue);
            Assert.Null(svc.Snapshot.Pid);

            int spawns = rig.Factory.Arguments.Count;
            rig.Scheduler.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(spawns, rig.Factory.Arguments.Count); // 不再自动重启
            Assert.Equal(SvcState.Crashed, svc.Snapshot.State);
            svc.Dispose();
        }

        [Fact]
        public void StartWhileStarting_IsIgnored()
        {
            var rig = new Rig();
            FakeProcessHandle preflight = Queue(rig, 1);
            FakeProcessHandle main = Queue(rig, 2);
            Queue(rig, 3);
            var svc = Create(rig);
            svc.Start();
            Assert.True(WaitUntil(() => svc.Snapshot.State == SvcState.Starting));
            Assert.True(WaitUntil(() => rig.Factory.Arguments.Count >= 2));

            int spawns = rig.Factory.Arguments.Count;
            svc.Start(); // 启动中再 start → 忽略
            Thread.Sleep(200);
            Assert.Equal(spawns, rig.Factory.Arguments.Count);
            Assert.Equal(main.Id, svc.Snapshot.Pid);
            svc.Dispose();
        }

        [Fact]
        public void ExitAfterUserStop_IsIgnored()
        {
            var rig = new Rig();
            FakeProcessHandle main = StartToRunning(rig);
            var svc = rig.Supervisor;

            svc.Stop();
            main.FireExit(); // 自杀式杀进程后的 Exited：应被身份守卫忽略

            Assert.Equal(SvcState.Idle, svc.Snapshot.State);
            Assert.Equal(0, svc.Snapshot.Restarts);
            int spawns = rig.Factory.Arguments.Count;
            rig.Scheduler.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(spawns, rig.Factory.Arguments.Count);
            svc.Dispose();
        }

        [Fact]
        public void ManualStart_ResetsRestartCounter()
        {
            var rig = new Rig();
            FakeProcessHandle main1 = StartToRunning(rig, 1);
            var svc = rig.Supervisor;

            main1.FireExit();
            Assert.Equal(1, svc.Snapshot.Restarts);
            FakeProcessHandle preflight2 = Queue(rig, 4);
            FakeProcessHandle main2 = Queue(rig, 5);
            Queue(rig, 6);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Scheduler.Advance(TimeSpan.FromSeconds(5));
            Assert.True(WaitUntil(() => svc.Snapshot.Pid == main2.Id));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State);

            main2.FireExit();
            Assert.Equal(2, svc.Snapshot.Restarts);
            FakeProcessHandle preflight3 = Queue(rig, 7);
            FakeProcessHandle main3 = Queue(rig, 8);
            Queue(rig, 9);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Scheduler.Advance(TimeSpan.FromSeconds(10));
            Assert.True(WaitUntil(() => svc.Snapshot.Pid == main3.Id));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State);

            main3.FireExit(); // 第三次 → Crashed，计数 3
            Assert.Equal(SvcState.Crashed, svc.Snapshot.State);
            Assert.Equal(3, svc.Snapshot.Restarts);

            // 手动 Start → 计数复位
            FakeProcessHandle preflight4 = Queue(rig, 10);
            FakeProcessHandle main4 = Queue(rig, 11);
            Queue(rig, 12);
            rig.Probe.HttpResults.Enqueue(true);
            rig.Probe.HttpResults.Enqueue(true);
            svc.Start();
            Assert.True(WaitUntil(() => svc.Snapshot.State == SvcState.Starting));
            Assert.Equal(0, svc.Snapshot.Restarts);
            Assert.True(WaitUntil(() => svc.Snapshot.Pid == main4.Id));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State);
            svc.Dispose();
        }

        [Fact]
        public void StopDuringBackoff_CancelsRetry()
        {
            var rig = new Rig();
            FakeProcessHandle main1 = StartToRunning(rig);
            var svc = rig.Supervisor;
            main1.FireExit();
            Assert.True(svc.Snapshot.Recovering);

            svc.Stop();

            Assert.Equal(SvcState.Idle, svc.Snapshot.State);
            int spawns = rig.Factory.Arguments.Count;
            rig.Scheduler.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(spawns, rig.Factory.Arguments.Count);
            Assert.Equal(SvcState.Idle, svc.Snapshot.State);
            svc.Dispose();
        }

        [Fact]
        public void SilenceTimeout_InStarting_KillsAndCountsRestart()
        {
            var rig = new Rig();
            FakeProcessHandle preflight = Queue(rig, 1);
            FakeProcessHandle main = Queue(rig, 2);
            Queue(rig, 3);
            var svc = Create(rig);
            svc.Start();
            Assert.True(WaitUntil(() => svc.Snapshot.State == SvcState.Starting));
            Assert.True(WaitUntil(() => rig.Factory.Arguments.Count >= 2)); // 等看门狗/探测武装

            rig.Scheduler.Advance(TimeSpan.FromSeconds(299));
            Assert.Equal(SvcState.Starting, svc.Snapshot.State);
            rig.Scheduler.Advance(TimeSpan.FromSeconds(2)); // 超过 300s 无输出
            Assert.Equal(1, svc.Snapshot.Restarts);
            Assert.True(svc.Snapshot.Recovering);
            Assert.True(main.Killed);
            svc.Dispose();
        }

        [Fact]
        public void RunningFiveProbeFailures_TriggerRestart()
        {
            var rig = new Rig();
            FakeProcessHandle main = StartToRunning(rig);
            var svc = rig.Supervisor;

            for (int i = 0; i < 4; i++) rig.Scheduler.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(SvcState.Running, svc.Snapshot.State); // 第 4 次失败仍未触发
            rig.Scheduler.Advance(TimeSpan.FromSeconds(3)); // 第 5 次失败
            Assert.Equal(SvcState.Starting, svc.Snapshot.State);
            Assert.Equal(1, svc.Snapshot.Restarts);
            Assert.True(svc.Snapshot.Recovering);
            Assert.True(main.Killed);
            svc.Dispose();
        }

        [Fact]
        public void PortPrecheck_Occupied_GoesCrashedWithHint()
        {
            var rig = new Rig();
            rig.Probe.PortOwner = 1234;
            Queue(rig, 1); // 仅 preflight
            var svc = Create(rig);
            svc.Start();
            Assert.True(WaitUntil(() => svc.Snapshot.State == SvcState.Crashed));
            Assert.Single(rig.Factory.Arguments); // 仅 preflight，未 spawn 主进程
            Assert.Null(svc.Snapshot.Pid);
            Assert.Contains("已被占用", string.Join("|", rig.Log.AppLines));
            Assert.Contains("1234", string.Join("|", rig.Log.AppLines));
            svc.Dispose();
        }

        [Fact]
        public void NpxMissing_GoesCrashed()
        {
            var rig = new Rig();
            var svc = Create(rig, npx: null);
            svc.Start();
            Assert.True(WaitUntil(() => svc.Snapshot.State == SvcState.Crashed));
            Assert.Empty(rig.Factory.Arguments);
            Assert.Contains("未找到 npx", string.Join("|", rig.Log.AppLines));
            svc.Dispose();
        }

        [Fact]
        public void BannerLine_IsLogged()
        {
            var rig = new Rig();
            FakeProcessHandle preflight = Queue(rig, 1);
            FakeProcessHandle main = Queue(rig, 2);
            Queue(rig, 3);
            var svc = Create(rig);
            svc.Start();
            Assert.True(WaitUntil(() => svc.Snapshot.State == SvcState.Starting));
            Assert.True(WaitUntil(() => rig.Factory.Arguments.Count >= 2)); // 等事件订阅完成

            main.EmitOutput("dsh web: http://127.0.0.1:3080");

            Assert.Contains("dsh web: http://127.0.0.1:3080", rig.Log.RuntimeLines);
            Assert.Contains("捕获 banner", string.Join("|", rig.Log.AppLines));
            svc.Dispose();
        }
    }
}
