# M0 — dsh 技术探查报告

> 探查日期：2026-08-16。探查环境：Windows 10 (26200)、Node v24.12.0 (nvm)、npm 11.6.2。
> 探查样本：dsh 源码 checkout `D:\Git\deepseek-harness`（版本 0.1.0-rc.5）+ 本机既有 `~/.dsh` 真实数据。
> 本报告是 M1–M4 设计假设的依据；结论均带证据。

## 1. 包与发布元数据

| 项 | 值 | 备注 |
|---|---|---|
| npm 包名 | `@deepseek-ai/dsh` | bin: `dsh` → `lib/bin.js` |
| 最新版本 | `0.1.0-rc.6`（dist-tags: latest=next=rc.6） | 2026-08-13 发布 |
| 发布节奏 | **3 天 6 版**（08-10 首发 0.0.1-rc.1 → 08-13 rc.6） | 破坏性变更风险实证，适配层设计必要 |
| 许可证 | MIT（源码 LICENSE，npm 元数据未声明） | GUI 引用/分发无障碍 |
| engines | 未声明 | GUI 的 Node 版本下限策略需自定（建议 ≥20 LTS，随官方声明修正） |
| 依赖形态 | 61 个直接依赖，几乎全部为 `@deepseek-ai/dsh-*` + cordis 插件包 | 版本与主包 rc 号同步 |

## 2. CLI 命令面（`dsh --help` 实测）

```
dsh [options] [command] [args...]
  -V, --version             版本号
  --profile <name>          启动 $DSH_HOME/profiles 下的 profile
  --patch <path>            追加 patch 层（可重复）
  --dump-config / --dump-default-config   打印组合后的配置树
Commands:
  web [options]             启动 web profile（= --profile web）
  plugin [options]          插件管理（转发 pnpm，在 profile 目录执行）
```

`dsh web` 专属参数：

| 参数 | 说明 | GUI 用途 |
|---|---|---|
| `--host <host>` | 绑定地址 | 固定 127.0.0.1 |
| `--port <port>` | 监听端口；**传 0 由 OS 自动分配空闲端口** | 端口占用兜底方案直接可用 |
| `--trusted-host` | /api 信任域 | 一般不需要 |

关键环境变量：`DSH_HOME`——数据根目录（默认 `~/.dsh`）。GUI 可用于多实例/隔离，但首版不动。

其他 profile：`headless`（单任务执行后退出）、`tui`（终端 UI）——GUI 首版只管 `web`。

## 3. 运行形态（实测）

- **单 node 进程**。实测 `node lib/bin.js web --host 127.0.0.1 --port 13080`：单进程监听，无子进程树。
- 启动输出极简：stdout 仅一行 `dsh web: http://127.0.0.1:13080`。**无独立日志文件，日志走 stdout** → GUI 捕获子进程 stdout 即得日志流（M4 日志查看器方案）。
- **停止方式**：kill 进程即干净退出，端口立即释放（实测验证）。
- 健康检查：`GET /` 返回 200（HTML）。`/api/health` 不存在。
- API 网关：`POST /api/respond`，requestId+method 分发式协议（实测空请求返回 `{"accepted":false,"reason":"bad-response"}`）。协议细节在 client 插件 JS 与 `packages/api/gateway` TS 源码中，M4 实时刷新需求时再解析。

## 4. 落盘结构（`~/.dsh` 全量，实测）

```
~/.dsh/
├─ .anonymous-user-id            # 匿名遥测 ID
├─ .credentials.yaml             # ★ 凭证：单键 DEEPSEEK_API_KEY（YAML）
├─ settings.yaml                 # 全局设置：ui-onboarding / permission.defaultPreset / ui-theme
├─ profiles/
│  ├─ node_modules/              # profile 级依赖（rc.5 实测）
│  └─ web/
│     ├─ package.json            # dsh.profile.bundles: dsh-base + dsh-web-app
│     ├─ cordis.yml              # 组合结果（注释明示：勿手改）
│     ├─ cordis.patch.yml        # ★ 用户覆盖层（GUI 可控 dsh 配置的挂接点）
│     └─ pnpm-workspace.yaml
├─ sessions/
│  └─ <工作目录编码>/<会话UUID>/session.jsonl.zstd
└─ storages/
   ├─ session_projcache.json
   └─ workspace.json
```

**路径编码规则**：工作目录 `D:\Git\Center\CenterService` → `--D-Git-Center-CenterService--`（按 `:`、`\`、`/` 切段后用 `-` 连接，首尾各包 `--`；实测样本验证 + 单测回归锚定）。

## 5. 会话事件流格式（M4 核心依据）

`session.jsonl.zstd` = **多帧 zstd 追加流**：每条事件单独压缩为一个 zstd 帧后追加（实测样本 1936 帧 / 解压后 2605 行 / 1.9MB）。

> ⚠ Node 内置 `zlib.zstdDecompressSync` 与流式 API 均只解首帧（实测 268 字节即停）。解析必须用支持多帧拼接流的库：Node 侧 `fzstd`（纯 JS，实测可用）；**C# 侧需 ZstdSharp / ZstdNet 等 NuGet 库逐帧流式解压**（M1 技术风险点，需在适配层早期验证）。

事件类型（22 种，按量排序）：`reasoning-chunks` / `assistant/chunk` / `tool-call-chunks` / `text-chunks`（流式分片）、`tool/call`、`tool/result`、`step/start`、`assistant/message`、`step/end`、`user/message`、`session`（首行元数据）、`turn/start`、`turn/end`、`request/header`、`request/context` 等。每行含 `seq`（序号）与 `time`（毫秒时间戳）。

**token 用量字段（M4 数据源，实证）**：

```jsonc
// type: "assistant/message" → data:
{
  "message": { "role": "assistant", "content": [...], "source": { "provider": "deepseek-official", "model": "deepseek-v4-flash" } },
  "usage": {
    "inputTokens": 10621,      // 输入
    "outputTokens": 578,       // 输出
    "cacheReadTokens": 0,      // 缓存读（计费打折项）
    "reasoningTokens": 242     // 推理（含在输出内，需与官方口径核对）
  }
}
// type: "request/context" → data: { provider, model, contextWindow }
```

**原型演练（全盘扫描实测）**：2 个会话 / 80 条消息 → 输入 121,080 / 输出 83,949 / 缓存读 4,119,808 / 推理 45,939，按会话×模型×日期全部可提取。**M4 采用方案 A：本地解析，无需网络接口，离线可用**。

## 6. 安装与更新实测（M2/M3 依据）

- **国内镜像滞后坑（重大）**：本机 npm registry 为腾讯云镜像，`npm i @deepseek-ai/dsh` 报 `ETARGET @smithy/core@^3.33.1`——该版本在官方源**实际存在**（2026-08-12 发布），镜像未同步。rc.5/rc.6 同样报错。
  → GUI 安装/升级 dsh 的策略：**默认用户 registry，notarget 错误自动回退 `--registry=https://registry.npmjs.org` 重试**；安装失败要有明确诊断文案。
- **官方源直连实测通过**：`npm i @deepseek-ai/dsh@latest --registry=https://registry.npmjs.org` 成功装 rc.6（530 包 / 约 3 分钟），`dsh --version` 输出 `0.1.0-rc.6`。国内直连耗时可接受。
- dsh 版本升级 = `npm i -g @deepseek-ai/dsh@<ver>`（或 npx 缓存更新）；回滚 = 指定旧版本号安装。profile 级依赖（~/.dsh/profiles/node_modules）由 dsh 首次启动自装（实测 web 启动时自动补齐）。
- `dsh plugin` 命令转发 **pnpm**——插件管理依赖 pnpm，GUI 首版不做插件管理，规避该依赖。

## 7. 对 GUI 各模块的结论汇总

| 模块 | 结论 |
|---|---|
| 进程管控 (M1) | `node <bin.js> web --host 127.0.0.1 --port <p>`；单进程；kill 即停；stdout 即日志；端口冲突时 `--port 0` 自动挑空闲端口（启动后从 stdout banner 解析实际地址） |
| 健康探测 (M1) | `GET /` == 200 判活；无专用 health 端点 |
| API Key 配置 (M2) | 写 `~/.dsh/.credentials.yaml` 单键 `DEEPSEEK_API_KEY`（YAML，注意保留既有键） |
| 安装 (M2) | npm 装 dsh；registry 回退策略必做（§6）；Node 版本下限自定 ≥20 |
| 更新 (M3) | npm view 版本检查 + 指定版本安装；回滚路径明确；升级后首次启动 profile 依赖自愈 |
| 费用面板 (M4) | **方案 A 敲定：解析 sessions 下 session.jsonl.zstd 的 assistant/message.usage**；C# 需 zstd 多帧解压库（早期验证）；峰谷计价另配价格表 |
| 适配层 | 版本锚点 0.1.0-rc.5/rc.6；事件流格式、路径编码、credentials 格式均以此为准，变更检测点已列入 |

## 8. 遗留待验证项（非阻塞）

1. `reasoningTokens` 与 `outputTokens` 的包含关系（DeepSeek 官方计费口径）——M4 定价格表时核对官方文档。
2. `/api/respond` 协议细节——仅 M4 需要"实时刷新"时解析。
3. 官方源直连安装耗时（国内网络）——M2 实测并决定是否默认走官方源。
4. dsh 对 Node 的实际最低版本——目前未声明，M2 按 ≥20 设计并留配置。
