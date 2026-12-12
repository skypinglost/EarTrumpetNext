# EarTrumpetNext

[![CI](https://github.com/skypinglost/EarTrumpetNext/actions/workflows/ci.yml/badge.svg)](https://github.com/skypinglost/EarTrumpetNext/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Windows 11 x64](https://img.shields.io/badge/Windows-11%20x64-0078D6?style=flat-square)](https://github.com/skypinglost/EarTrumpetNext/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-2EA44F?style=flat-square)](LICENSE)
[![Built with Google Antigravity](https://img.shields.io/badge/Built%20with-Google%20Antigravity-4285F4?style=flat-square&logo=googlegemini&logoColor=white)](https://antigravity.google)

基于 **.NET 10 + 现代 WPF（Windows 11 原生视觉）** 从零独立重写的轻量、高稳定 Windows 音量混音器与按应用音频路由工具。

| 浅色模式（Light） | 深色模式（Dark） |
| :---: | :---: |
| <img src="docs/screenshots/flyout-light.jpg" alt="EarTrumpetNext Light Theme" width="320" /> | <img src="docs/screenshots/flyout-dark.jpg" alt="EarTrumpetNext Dark Theme" width="320" /> |

## 核心特性

- **线程隔离 Core Audio 引擎**：所有 Windows Core Audio COM 对象严格隔离在专用 MTA 后台线程队列中执行，UI 线程仅消费不可变快照，彻底避免界面卡顿；支持设备热插拔恢复、端点/会话管理器局部自愈、单调序号移除证据防竞态与指数退避重连。
- **顺手的设备切换与蓝牙同步**：一键切换默认播放设备（可选同步切换默认通信设备），支持右键隐藏闲置虚拟设备或蓝牙 Hands-Free 通道。
- **按应用音频路由**：每个应用行支持将音频流定向至指定输出设备（内置 PID 复用创建时间校验与多进程会话隔离保护）。
- **Win11 原生 Fluent 质感**：常驻预热窗口实现毫秒级弹出，支持 DWM 圆角与原生 Acrylic 材质、自动跟随系统深浅色主题与强调色、多显示器 Per-Monitor V2 高 DPI 及极小工作区自适应定位。
- **0% 后台 CPU 峰值条**：实时音频电平条（Peak Meter）仅在弹窗可见时以 ~30fps 采样，隐藏后完全暂停。
- **配置与托盘健壮性**：配置文件采用原子写入与 `.bak` 双重损坏保护；开机自启支持注册表真实回读校验；托盘图标与消息结构严格对齐 Windows SDK ABI。

## 下载与运行

1. 前往 [Releases](https://github.com/skypinglost/EarTrumpetNext/releases) 页面下载最新版本的 `EarTrumpetNext-v*-win-x64.zip`（框架依赖版）。
2. 确保系统已安装 **[.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)**（Windows 10 1803+ / Windows 11 x64）。
3. 解压后运行 `EarTrumpetNext.exe` 即可在系统托盘使用：
   - **左键托盘图标**：打开 / 收起音量混音器弹窗
   - **中键托盘图标**：快速静音 / 取消静音默认播放设备
   - **右键托盘图标**：打开快捷菜单（刷新引擎、Windows 声音设置、偏好设置、退出）
   - **滚轮悬停滑块**：微调设备或单应用音量

## 项目结构

```text
src/
├── EarTrumpetNext.Audio/   # 独立 Core Audio MTA 引擎、COM 互操作、会话分组与路由
└── EarTrumpetNext.App/     # Win11 WPF 托盘、Acrylic 弹窗、ViewModel 与设置服务
tests/
└── EarTrumpetNext.Tests/   # 40 项自动化回归与 Fake COM 集成测试
```

## 开发、构建与测试

需要安装 **.NET 10 SDK（Windows x64）**：

```powershell
# 构建 Release|x64
dotnet build EarTrumpetNext.sln -c Release -p:Platform=x64

# 运行全部自动化回归与集成测试（40 项）
.\tests\EarTrumpetNext.Tests\bin\x64\Release\net10.0-windows\EarTrumpetNext.Tests.exe

# 本地运行应用
dotnet run --project src/EarTrumpetNext.App -p:Platform=x64

# 发布便携框架依赖版（win-x64）
dotnet publish src/EarTrumpetNext.App/EarTrumpetNext.App.csproj `
  -c Release -p:Platform=x64 -r win-x64 --self-contained false `
  -p:DebugType=none -p:DebugSymbols=false -o out
```

## 说明与免责声明

- **独立项目**：EarTrumpetNext 是受经典工具启发而从零独立重写的项目，与原版 [EarTrumpet](https://github.com/File-New-Project/EarTrumpet) 无官方隶属或关联关系。
- **系统接口说明**：按应用音频路由功能依赖 Windows 内部接口 `Windows.Media.Internal.AudioPolicyConfig` 及 `IPolicyConfig`；若未来 Windows 更新调整了该接口，应用会自动降级隐藏路由入口而不影响基础音量混音功能。

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
