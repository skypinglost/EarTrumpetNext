# AGENTS.md — EarTrumpetNext

仓库级 Agent 与贡献协作规范。完整通用规则继承自账号级默认规范：
[skypinglost/.github/CONTRIBUTING.md](https://github.com/skypinglost/.github/blob/main/.github/CONTRIBUTING.md)。

## Project Overview

**EarTrumpetNext** 是基于 **.NET 10 + 现代 WPF（Windows 11 原生视觉）** 的轻量 Windows 音量混音器与按应用音频路由工具（MIT License）。

```text
src/
├── EarTrumpetNext.Audio/   # Core Audio MTA engine, COM interop, session grouping/routing
└── EarTrumpetNext.App/     # Win11 WPF tray, Acrylic flyout, ViewModels, settings
tests/
└── EarTrumpetNext.Tests/   # Automated regression & Fake-COM integration tests
```

- `src/EarTrumpetNext.Audio/`：独立 Core Audio MTA 后台引擎、COM 互操作、设备/会话分组与按应用路由。
- `src/EarTrumpetNext.App/`：Win11 WPF 系统托盘、Acrylic 弹窗（flyout）、ViewModels 与配置服务。
- `tests/EarTrumpetNext.Tests/`：自动化回归测试与 Fake-COM 集成测试。

## Build & Test

构建与测试需要 **Windows x64 + .NET 10 SDK**，请使用以下精确命令验证：

```powershell
dotnet restore EarTrumpetNext.sln
dotnet build EarTrumpetNext.sln -c Debug -p:Platform=x64 --no-restore
dotnet build EarTrumpetNext.sln -c Release -p:Platform=x64 --no-restore
.\tests\EarTrumpetNext.Tests\bin\x64\Release\net10.0-windows\EarTrumpetNext.Tests.exe
```

- 本项目面向 `net10.0-windows`（WPF + Win32/COM），**无法在 Linux/macOS 上构建或运行**。
- 若当前环境无法在 Windows 上执行构建或测试，必须在 PR 的 `**Not tested**` 中如实写明，禁止省略或含糊带过。

## Architecture & Verification Red Lines

### Core Audio & Win11 Runtime Invariants

- **MTA Thread Isolation**：所有 Windows Core Audio COM 对象必须严格隔离在专用 MTA 后台工作线程中；UI 线程只能消费不可变快照（immutable snapshots），严禁在 UI 线程直接调用或持有 COM 对象。
- **Undocumented API Graceful Degradation**：未公开 Windows 接口（`Windows.Media.Internal.AudioPolicyConfig`、`IPolicyConfig`）必须具备安全降级路径——接口不可用或变更时可降级隐藏路由能力，绝不能影响核心音量混音。
- **Atomic Config Writes**：保持配置文件原子写入与 `.bak` 损坏回退（fallback）机制，禁止改为非原子覆盖写。
- **Windows x64 Tray / Win32 ABI Alignment**：严格保持托盘图标、消息与 Win32 互操作结构体的 x64 ABI 对齐。
- **0% Background Peak Meter CPU**：弹窗隐藏后峰值条（Peak Meter）采样必须完全停止，确保后台 0% CPU 占用。

### Real-Environment Honesty（真实环境诚实原则）

- 自动化 Fake-COM 测试全部通过，**并不等于**验证了真实 Win11 桌面行为：
  - DWM Acrylic 材质与圆角渲染、深浅色主题切换；
  - 多显示器 Per-Monitor V2 高 DPI 缩放与弹窗定位；
  - 真实 USB / 蓝牙音频设备热插拔与恢复；
  - 系统托盘左/中/右键及滚轮交互。
- 所有未在真实 Win11 机器上手动验证的项目，必须如实列在 `**Not tested**` 中。
- 除非你实际执行了构建与测试命令并亲眼看到输出，否则严禁宣称通过；报告时必须给出实际通过/失败数量（exact counts）。

## Scope & Splitting

- **One logical change per PR**：每个 PR 只做一件清晰的逻辑改动，目标规模 **`≤ ~400` 变更行**（不含 lock 文件与自动生成文件）。
- 改动超过 **`800` 行** 必须提供明确的 `**Why not split**` / `**拆分说明**` 理由（或由维护者审核后加 `large-pr-ok` 标签放行）。
- 预估改动可能超过 ~400 行前，先梳理方案并主动提议拆分边界。
- 禁止顺手大面积格式化无关代码（no drive-by reformatting）、无关重命名或引入非必要 NuGet 依赖。

## Commits & Git

- 沿用仓库现有 Conventional Commits 风格：`fix:`、`feat(ui):`、`docs:`、`test:`、`refactor:`、`chore:`。
- Subject 保持简洁、控制在 **`≤ ~72` 字符**以内；Body 说明 *why*（动机、根因与取舍），而非逐行复述 diff。
- **Git / GitHub 操作红线**：除非用户在**当前会话**中明确指令，否则严禁自行执行 `git commit`、`git push`、创建 PR，或在 GitHub 上发布 issue 或评论。

## PR Description & AI Use

请按账号级 PR 模板简明填写以下段落，保证审阅者在 **1 分钟内**读完核心事实：

```markdown
**What is in it**
- 简述改动内容、根因与关键取舍。

**Tested**
- 列出实际执行的命令、环境与精确测试通过数（exact counts）。

**Not tested**
- 如实列出未测项（真机 Win11 桌面/DPI/热插拔/托盘，或非 Windows 无法构建等）。

**AI use**
- 披露工具名、精确模型名与 AI 实际完成的工作；未使用则写 None。
```

- 超大 PR（`>800` 行）额外补充 `**Why not split**` / `**拆分说明**`。
- **AI 协作原则**：欢迎使用 AI 工具（不限制模型），但必须在 `**AI use**` 中如实写明**具体工具、精确模型名称（exact model name）及 AI 做了什么**。
- 人类贡献者对每一行提交代码负最终责任——必须亲自阅读、理解并核验所有改动。
