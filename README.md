# EarTrumpetNext

基于 **.NET 10 + 现代 WPF（Win11 原生视觉）** 从零重写的轻量、高稳定 Windows 音量混音器与音频设备切换工具。

## 核心特性

- **零卡顿独立音频引擎**：所有 Windows Core Audio COM 调用隔离在专用后台线程队列中执行，UI 线程零阻塞；事件防抖合并 + 不可变快照推送 + 音频服务异常自动重连自愈。
- **顺手的设备切换与蓝牙同步**：顶部一键切换默认播放设备（可选同步切换通信设备），支持右键隐藏闲置虚拟设备或蓝牙 Hands-Free 通道；完整监听热插拔与默认设备变更。
- **单应用一键切设备**：每个应用旁直接支持将音频路由到指定输出设备（封装 Win10/11 原生 `IAudioPolicyConfigFactory` + `IPolicyConfig`）。
- **Win11 原生质感**：常驻预热窗口实现毫秒级弹出，支持 DWM 圆角与 Acrylic/Mica 背景、自动跟随系统深浅色主题与强调色、多显示器 Per-Monitor V2 高 DPI 定位。
- **0% 后台 CPU 峰值条**：实时音频电平条（Peak Meter）仅在弹窗可见时以 30fps 采样，隐藏后完全暂停。

## 开发与构建

需要安装 **.NET 10 SDK**（Windows x64）：

```powershell
dotnet build EarTrumpetNext.sln
dotnet run --project src/EarTrumpetNext.App
```
