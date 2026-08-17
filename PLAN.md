# DeepSeek Harness Tray — 实施计划（v4.1 定稿 + 审核修正）

> 2026-08-18 定稿。Leader 审核通过并批复"启动"；本文件记录审核修正与执行结果。

## 0. 项目定义

- 使命：替代 bash 窗口托管 dsh —— 托盘一键 \`npx @deepseek-ai/dsh web\` 拉起服务，监督存活、崩溃自动重启、防误关
- 体系：C# WPF + .NET Framework 4.8（Win10 1903+/Win11 自带），零 NuGet 运行时依赖，单 exe 直出
- 决策链：全功能 WPF 全家桶（已删）→ Electron+Vue（否决：体积）→ **WPF net48 极简托盘监督者（当前定案）**

## 1. dsh 外部契约（已从源码与真机实测核对）

| 项 | 契约 | 核对 |
|---|---|---|
| 包名/版本 | \`@deepseek-ai/dsh\`，latest 0.1.0-rc.7 | ✅ npm registry |
| 启动 | \`npx.cmd --yes --prefer-offline @deepseek-ai/dsh web --host 127.0.0.1 --port <p>\`（经 cmd /c 包装） | ✅ |
| banner | stdout：\`dsh web: http://127.0.0.1:<port>\`（可选 \` (LAN: …)\` 后缀） | ✅ 源码 index.ts:168 |
| 健康 | \`GET /\` = 200（frontend-static 回退席） | ✅ |
| 版本 | \`--version\` 输出如 \`0.1.0-rc.7\` | ✅ commander -V |
| 默认端口 | 3080 | ✅ |
| 安全护栏 | \`--host 0.0.0.0\` 被 dsh 显式拒绝 | ✅ |
| registry | 子进程注入 \`npm_config_registry=https://registry.npmjs.org/\`（实测腾讯镜像缺 @deepseek-ai/* rc.7 传递依赖 → ETARGET） | ✅ |

## 2. 审核修正（相对 v4.1 原文）

1. **进程拉起**：net48 无法直接 Process.Start 执行 .cmd（真机实测报"找不到文件"）→ 统一 \`cmd.exe /d /s /c ""…"…"\` 包装；**引号必须单对**（\`/d /s /c ""\` 前缀 + 路径自带引号 = 2 引号；写 3 引号会致 "The system cannot find the path specified."，真机抓到的实际 bug）
2. **npx 解析**：GUI 会话 PATH 不可靠 → NpxResolver 三级解析（where → PATH 扫描 → 常见位置）
3. **子进程环境**：DSH_TELEMETRY_DISABLED=1 + npm_config_registry（官方源）
4. **静默阈值 300s**：npm 11 重定向后安装期全程静默（实测首装 718MB、数分钟无 stderr 输出），60s 会误杀健康首装
5. **新增 \`--stop\` CLI**：脚本化停服（T2 自动化冒烟必需）
6. **publish 口径**：net48 无"单文件"概念，产出 exe(+.exe.config)，零依赖成立

## 3. 状态机（DshSupervisor）

\`\`\`
idle ──start──► starting ──连续2次探测200──► running
 ▲                 │                            │
用户stop           preflight失败/端口占用/        │意外退出→退避5/10/20s(回starting, recovering=true)
 │                 静默300s(杀树,计意外,同退避)     │running连续5次探测失败(≈15s)→触发一次重启
 └─用户stop────────┤                             │重启超限(3次)
                   ▼                             ▼
                  crashed ◄────────────────────crashed
\`\`\`

- runId 周期令牌：start/stop 递增，异步回调全部携带 runId
- **并发安全（T6 审计修复）**：锁内不做 kill/日志阻塞；进程摘除后才杀（Exited 身份守卫防重复计数）；_handlingFailure 防并发失败源双计；退避定时器经 runId 失效；spawn 登记竞态先杀防孤儿
- 端口预检：spawn 前探测占用 → crashed + PID 提示；用户停止永不重启

## 4. 目录结构

\`\`\`
DeepSeekHarnessGui.sln
├─ src/DeepSeekHarnessTray/
│  ├─ DeepSeekHarnessTray.csproj   # net48 / UseWPF / UseWindowsForms / 零 PackageReference
│  ├─ App.xaml(.cs)                # Mutex 单实例、--hidden/--stop、三层异常兜底、自启校准、退出序
│  ├─ MainWindow.xaml(.cs)         # 720×520 暗色；OnClosing → Cancel+Hide
│  ├─ DshSupervisor.cs             # 状态机+监督重启（注入 IProcessFactory/IServiceProbe/IScheduler/IClock/ILog）
│  ├─ DshContract.cs               # 命令拼装 / banner 正则（纯函数）
│  ├─ ProcessHost.cs               # 进程句柄/工厂、TimerScheduler、SystemClock、NpxResolver
│  ├─ ServiceProbe.cs              # HttpClient 探测(2s) / 端口占用(PID)
│  ├─ AppSettings.cs               # DataContractJsonSerializer，File.Replace 原子写；AutoLaunch(HKCU)
│  ├─ FileLog.cs                   # 日志分流 + 500 行环形缓冲 + 写入时轮转
│  ├─ TrayHost.cs                  # NotifyIcon：GDI+ 四态图标+菜单+气泡（DestroyIcon 防泄漏）
│  └─ Properties/AssemblyInfo.cs   # InternalsVisibleTo(tests)
└─ tests/DeepSeekHarnessTray.Tests/  # xunit 26 例（dev 依赖）
   ├─ DshContractTests / DshSupervisorTests（FakeProcess/Probe/Clock/Scheduler）/ AppSettingsTests
\`\`\`

## 5. 里程碑执行结果（2026-08-18）

| # | 内容 | 结果 |
|---|---|---|
| T1 | 骨架 + 核心逻辑 | ✅ dotnet build 零错误零警告 |
| T2 | 真机链路冒烟 | ✅ 启动→banner→200→--stop 端口释放+零残留→重启→200→停止（两轮复验） |
| T3 | 主窗口 UI/设置/日志 | ✅ 窗口构造/日志流转/设置读写验证（视觉细节待人工） |
| T4 | xunit 全绿 | ✅ 26/26 |
| T5 | publish 单 exe + 复验 | ✅ 58KB 产物 + 冒烟复验 |
| T6 | 独立只读子代理自审 | ✅ HIGH 3 / MED 7 / LOW 16；HIGH 全部修复（H1/H2/H3）+ M1/M2/M4/M7/L1/L15 |
| T7 | 文档 + 记忆归档 | ✅ README/PLAN + memory 归档 + progress.md |

## 6. 风险与预案（实测更新）

| 风险 | 预案 | 实测 |
|---|---|---|
| npx 首次下载慢/静默 | 静默 300s 顺延 + 日志；退避 3 次 → Crashed | ✅ 718MB/数分钟 |
| 镜像缺包 | 子进程强制官方源 | ✅ ETARGET 复现并修复 |
| npx 缓存损坏挂起 | 静默看门狗杀树重试；建议清 \`%LOCALAPPDATA%\npm-cache\_npx\` 或全局安装 | ✅ 复现并定位 |
| taskkill 失败/进程已不存在 | 记 PROCESS_KILL_FAILED+气泡；128 视为成功 | ✅ |
| GUI 崩溃 dsh 残留 | 下次端口预检提示 PID | ✅ |
| exe 移动致自启失效 | 启动时路径校准重写 HKCU Run | ✅ |
