# DeepSeek Harness Tray

替代 bash 窗口托管 dsh 的系统托盘监督者：托盘一键 \`npx @deepseek-ai/dsh web\` 拉起服务，监督存活、崩溃自动重启、防误关。

- **技术栈**：C# WPF + .NET Framework 4.8（Win10 1903+/Win11 系统自带，零安装），零 NuGet 运行时依赖
- **产物**：\`DeepSeekHarnessTray.exe\`（约 58 KB + 174 B 配置），双击即用
- **版本**：0.1.0

## 用法

双击 \`DeepSeekHarnessTray.exe\` 启动（默认：开机设置自动拉起服务 → 托盘绿色圆点 = 运行中）。
- 托盘菜单：状态展示 / 启动服务 / 停止服务 / 重启服务 / 打开 Web UI / 显示主窗口 / 开机自启 / 退出
- 关闭主窗口 = 隐藏到托盘（进程与监督继续）
- 命令行参数：
  - \`--hidden\`：启动时不显示主窗口（开机自启使用）
  - \`--stop\`：通知正在运行的实例停止服务后退出（脚本化停服）

## 依赖

- **Node.js（含 npx）**：必需。npx 首次运行会下载 \`@deepseek-ai/dsh\`（依赖树较大，可能数分钟且 npm 安装期静默无输出——托盘静默窗口为 300s）。
- **加速建议**：\`npm i -g @deepseek-ai/dsh --registry=https://registry.npmjs.org/\`，之后 npx 秒级命中全局安装。
- **registry**：托盘启动的子进程强制使用官方 npm 源（\`npm_config_registry=https://registry.npmjs.org/\`）——镜像（如腾讯）常缺 \`@deepseek-ai/*\` 新版传递依赖（ETARGET）。

## 设置

\`%APPDATA%\DeepSeekHarnessTray\config.json\`（主窗口"设置"区即时保存，损坏自动回退默认值）：

\`\`\`json
{ "Port": 3080, "StartServiceOnAppLaunch": true, "AutoLaunch": false }
\`\`\`

日志：\`%APPDATA%\DeepSeekHarnessTray\logs\`\`
- \`app\yyyy-MM-dd.log\`：应用事件（状态迁移/启停/错误）
- \`runtime\stdout.log\`、\`stderr.log\`：dsh 输出（>10MB 轮转 \`.old\`）

## 监督行为

| 事件 | 行为 |
|---|---|
| 服务就绪 | GET / 连续 2 次 200 → Running（绿色） |
| 进程意外退出 | 退避 5/10/20s 自动重启（恢复中，黄色），上限 3 次 → Crashed（红色） |
| 启动静默 300s 无输出 | 杀树重启（防 npx 卡死） |
| Running 连续 5 次探测失败（≈15s） | 触发一次重启 |
| 端口已被占用 | 直接 Crashed 并提示占用 PID（不杀第三方进程） |
| 用户停止 | 永不自动重启 |

## 构建

\`\`\`powershell
dotnet build DeepSeekHarnessGui.sln -c Release        # 零错误零警告
dotnet test tests/DeepSeekHarnessTray.Tests -c Release  # xunit 26 例
dotnet publish src/DeepSeekHarnessTray -c Release /p:DebugType=None
# → src\DeepSeekHarnessTray\bin\Release\net48\publish\DeepSeekHarnessTray.exe
\`\`\`

## dsh 契约（DshContract.cs 为唯一变更点）

- 启动：\`cmd /d /s /c ""<npx.cmd>" --yes --prefer-offline @deepseek-ai/dsh web --host 127.0.0.1 --port <p>"\`
- banner（stdout）：\`dsh web: http://127.0.0.1:<port>\`，正则锚定前缀防劫持
- 健康：\`GET /\` = 200
- 版本：\`npx @deepseek-ai/dsh --version\`（异步，失败显示"—"）

## 已知限制

- 托盘崩溃时 dsh 进程可能残留 → 下次启动端口预检会提示残留 PID
- net48 无法直接 \`Process.Start\` 执行 \`.cmd\`，统一经 \`cmd.exe /d /s /c\` 包装（见 DshContract）
