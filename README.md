# WaitingForYou

> **轻量级 Windows PC 桌面悬浮看板** —— 实时汇总多个 AI Coding Agent（**Antigravity** & **Codex**）的当前任务状态，让你离开去做别的事、回来一眼扫清待收尾任务。
>
> *A lightweight native Windows WPF floating dashboard & tray monitor that aggregates live AI coding agent tasks across **Antigravity** and **Codex**, sorted strictly by attention priority.*

---

## 核心设计原则 / Core Design

任务严格按优先级分为四栏汇总，**已查看后的任务自动消失、不记录于看板中**：

1. **待回复 (`WaitingForReply`)** — **最高优先级**（亮紫色）：Agent 弹出了选项卡 / 提问卡片 / 方案审批（Antigravity `ask_question`、`RequestFeedback`；Codex `request_user_input` / `request_user_input_async` / `PermissionRequest`），正阻塞等待你选择或回复。
2. **任务发起失败 (`Failed`)** — 次高优先级（红色）：模型/工具/网络/配额报错、达到轮次/Token 上限、进程异常中断或未完成即退出的任务。
3. **已完成待查看 (`CompletedUnviewed`)** — 第三优先级（琥珀色）：Agent 已跑完当前轮次，但你尚未在客户端查看或确认的任务。
4. **工作中 (`Working`)** — 实时运行态（天蓝色）：Agent 正在思考、执行工具或等待后台子代理完成的任务。
5. **已查看自动隐藏 (`Viewed → Excluded`)**：
   - **Antigravity**：自动监听 `~/.gemini/antigravity/annotations/*.pbtxt` 中的原生 `last_user_view_time`，你在 Antigravity 中点开会话查看后，看板自动将其移除。
   - **Codex**：自动读取 `~/.codex/state_5.sqlite` 的原生 `thread_read_receipts.first_unread_turn`，你在 Codex 桌面端查看线程后自动消失。
   - **一键划掉**：也可在卡片右侧点击 `✓`（或顶部「全部标为已查看」）立刻清除；若同一会话后续发起新一轮任务，将自动重新进入监控。

---

## 功能特性 / Features

- **默认常驻展开 + 自动伸缩 + 一键折叠胶囊**：默认以暗色毛玻璃悬浮看板常驻屏幕一角，并默认开启「根据任务数量自动伸缩」（按当前显示器工作区自适应增减高度，不截断也不溢出任务栏）；支持点击顶部 `—`（或双击标题栏）一键折叠为极简状态胶囊（`回 N · 失 N · 待 N · 工 N`），并分别记住展开态与胶囊态位置。
- **双模式采集（免配置直连 + Hook 零延迟增强）**：
  - **开箱即用只读直连**：不修改任何 Agent 安装文件，只读查询本地状态库与日志尾部（带文件变更缓存和 `Pooling=False`，绝不锁库）。
  - **原生 Hook 实时增强**：内置 `WaitingForYou.Hook.exe` 与图形化一键安装，可安全合并写入 `~/.gemini/config/hooks.json`（及可选 `~/.codex/hooks.json`），精确捕获 Antigravity `Stop` 终止原因与错误详情。
- **多 Agent 过滤与点击直达任务**：支持 `全部 / Antigravity / Codex` 过滤；单击任务卡片（或点击 `↗`）即可直达对应任务：
  - **Codex**：通过原生 `codex://threads/<threadId>` 深度链接直接打开对应线程并置前窗口。
  - **Antigravity**：若已有对应标题窗口则直接置前，否则置前 Antigravity 窗口并通过官方 `Ctrl+K` 会话搜索自动定位目标会话（全程不污染剪贴板，可在设置中开关）。
- **原生系统托盘**：托盘图标自带实时状态色点（红 > 琥珀 > 蓝 > 绿），支持隐藏到托盘、置顶切换、开机自启动、透明度与回溯窗口调节。
- **隐私与安全**：100% 本地运行、零遥测、绝不修改 `~/.codex/config.toml`。

---

## 技术架构 / Architecture

```text
WaitingForYou.sln
├── src/
│   ├── WaitingForYou.Core/      # 纯 .NET 9 核心引擎（模型、Providers、聚合器、Hook 安装器）
│   │   ├── Providers/
│   │   │   ├── IAgentTaskProvider.cs       # 可扩展适配器接口（便于后续接入 Claude Code 等）
│   │   │   ├── AntigravityTaskProvider.cs  # SQLite + annotations/*.pbtxt + transcript.jsonl + Hook
│   │   │   └── CodexTaskProvider.cs        # state_5.sqlite + thread_read_receipts + rollout JSONL + Hook
│   │   ├── Services/
│   │   │   ├── TaskAggregatorService.cs    # 定时轮询 + FileSystemWatcher 防抖 + 三级分类排序
│   │   │   └── HookInstallerService.cs     # 安全合并/卸载 hooks.json
│   │   └── Storage/                        # 原子持久化 Hook 事件、已查看水位线与用户配置
│   ├── WaitingForYou.Hook/      # 极轻命令行 Hook 接收器（<50ms，严格遵守 protojson stdout 契约）
│   └── WaitingForYou.App/       # Windows 原生 WPF 浮窗 + 状态胶囊 + 系统托盘
├── scripts/
│   ├── build-release.ps1        # 一键打包发布 Release 目录
│   └── install-hooks.ps1        # 命令行配置 / 卸载 Antigravity & Codex Hook
└── tests/
    └── WaitingForYou.Tests/     # xUnit 单元测试（覆盖双 Provider、已查看隐藏、Hook 合并与优先级排序）
```

---

## 快速开始 / Quick Start

### 环境要求
- Windows 10 / 11 (x64)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)（或运行 `scripts/build-release.ps1 -SelfContained` 打包免运行时单目录版本）

### 1. 构建并运行
```powershell
git clone https://github.com/dawnli/waitingforyou.git
cd waitingforyou

# 运行单元测试
dotnet test WaitingForYou.sln

# 打包 Release 版本到 ./publish/WaitingForYou
.\scripts\build-release.ps1

# 启动桌面悬浮看板
Start-Process .\publish\WaitingForYou\WaitingForYou.App.exe
```

### 2. 接入 Antigravity 全局 Hook（推荐）
打开浮窗右上角 `⚙` 设置面板，点击 **Antigravity 全局 Hook →「一键接入」**，或运行：
```powershell
.\scripts\install-hooks.ps1
```
这会在 `~/.gemini/config/hooks.json` 中安全合并一个名为 `waitingforyou` 的 Hook 项（监听 `PreInvocation` 与 `Stop`），不会影响你已有的其他 Hook。

> **关于 Codex**：WaitingForYou 默认通过只读监听 `~/.codex/state_5.sqlite`（含 `thread_read_receipts`）与 `~/.codex/sessions/**/*.jsonl` 自动覆盖 Codex Desktop 与 Codex CLI，**无需修改 `~/.codex/config.toml`**。如需额外开启 Codex `hooks.json`，可在设置面板点击「接入 Hook」或运行 `.\scripts\install-hooks.ps1 -IncludeCodex`（随后在 Codex 内通过 `/hooks` 信任）。

---

## 扩展新 Agent / Adding New Agents

实现 `IAgentTaskProvider` 接口并在 `TaskAggregatorService` 注册即可接入更多 AI Agent（如 Claude Code、Cursor Agent、OpenCode 等）。

---

## License

[MIT](./LICENSE)
