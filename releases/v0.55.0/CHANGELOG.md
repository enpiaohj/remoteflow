# RemoteFlow v0.55.0

发布日期：2026-12-31

面向 **高速画面双端实时麦克风重定向（Windows → macOS 与 Windows → Windows，含 Mac 轻代理正式版 `v0.2.8`）** 的新功能正式版：在不引入企业驱动代码签名证书与第三方闭源依赖的前提下，实现 48 kHz 单声道低延迟音频上行（`0x54` 原始 UDP 直传 + TCP/SSH 隧道回落）、远程虚拟音频回环注入、默认音频输入设备自动切换与退出还原、零回声物理隔离，以及面向 macOS（`BlackHole 2ch`）与 Windows（`VB-CABLE`）完全一致的居中对话框一键下载校验与提权安装引导。本次发布为 Windows 正式版与 Mac 轻代理脚本（未含 macOS 桌面端 DMG 产物，DMG 需 macOS 构建环境）。

## Added
- **高速画面双端实时本地麦克风重定向（Windows → macOS & Windows → Windows）**：
  - 新增 `WaveInMicCapturer`（纯 Win32 `winmm` 零依赖 48 kHz 单声道 20 ms 采集 + 轻量级 VAD 静音抑制）与 `WinStreamAudioCodec` 单声道 IMA-ADPCM 编解码（单包 491 字节，包头自包含预测值与步长索引，任意丢包 20 ms 自愈）。
  - 新增 `P2pPacketType.MediaMicAudioChunk (0x54)` 原始加密 UDP 直传通道，绕过有序流队头阻塞，并支持局域网 / SSH 隧道（`MacStream` `0x09`、`WinStreamTcpChannel` 原始数据报）自动回落。
  - **macOS 被控端（Mac 轻代理 `v0.2.8`）**：新增 `MacVirtualMicSink`，通过 CoreAudio `HALOutput` 直接渲染至 `BlackHole 2ch`（亦兼容 `BlackHole 16ch` / `VB-Cable` / `Loopback` / `Soundflower`）输出端，配合 ScreenCaptureKit `excludesCurrentProcessAudio=true` 实现零回声；启用时自动将 macOS 默认输入设备切换至虚拟设备，关闭、断开或代理退出时自动还原原默认输入设备。
  - **Windows 被控端（`WinStream`）**：新增 `WasapiVirtualMicSink`，纯 WASAPI COM + `IPolicyConfig` 实现，自动识别 `VB-CABLE` / `Hi-Fi Cable` / `VoiceMeeter` / `Virtual Audio Cable`；仅渲染至虚拟回环播放端，与桌面系统声音采集物理隔离零回声；启用时自动切换系统默认录音设备（常规与通信），关闭、断连或进程退出时自动还原。
- **三入口虚拟音频驱动一键安装与双端统一 UI/UX**：
  - 统一 `MacStream` 与 `WinStream` 会话工具栏及全屏悬浮条的麦克风重定向按钮：引入四态状态机（`关闭` → `连接中…` → `安装中…` → `红点 + 麦克风（已启用）`），消除未就绪时的图标误闪，启用态带 5 px 隐私红点提示。
  - 单击麦克风时若远程尚未安装虚拟音频驱动，立即弹出居中确认对话框（`安装远程虚拟音频驱动` + `立即安装` / `取消`）；确认后下载官方签名发行包（macOS `BlackHole2ch-0.7.1.pkg` / Windows `VBCABLE_Driver_Pack45.zip`）并执行 SHA-256 完整性校验，再通过系统原生管理员身份验证（macOS `osascript` + SIP 兼容 `killall coreaudiod` 热重载，Windows UAC / 后台服务静默安装并自动保护原默认扬声器）一键部署，完成后自动启用麦克风重定向。
  - Mac 轻代理顶部菜单栏新增虚拟音频驱动状态项与同款 `NSAlert` 确认安装入口；交互式 `.command` 脱机安装脚本同步引导顺带安装；新增 4 秒握手超时检测与旧版远端居中升级提示；全部文案统一遵循微软中文专业规范术语。

## Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；Mac Mini 真机 `swiftc -typecheck` & `swiftc -O` 编译 `RemoteFlowAgent` `v0.2.8`（0 警告、0 错误）。
- Tests：`RemoteFlow.Core.Tests` 201 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,083 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Windows` 466 通过 / 7 跳过 / 1 项与本次改动无关的 v0.54.0 遗留标记测试（`MainWindow_HostsFileTransferAsWorkspaceTab`）。
- Smoke Check：`RemoteFlow-v0.55.0-win-x64.exe` 在隔离数据目录（`REMOTEFLOW_DATA_DIR`）实机拉起主窗口（`FileVersion=0.55.0`，首帧可交互 1483 ms）、干净退出（exit code 0）、无 `remoteflow.db-wal/-shm` 残留；并在 Windows → Mac Mini（`BlackHole 2ch`）实机验证通过。
- 未包含：macOS 桌面端 DMG 产物（需 macOS 构建环境）。

## Artifacts
- `RemoteFlow-v0.55.0-win-x64.exe`
  - Size：222,271,961 bytes
  - SHA-256：`E63CDE90AAACF793899396DE790F71621EDD81DD6B4F7542145CD5D87751B7BE`
- `RemoteFlow-v0.55.0-win-x64.zip`（内含同一份 EXE）
  - Size：96,949,089 bytes
  - SHA-256：`05AE672E57DB703265781A84A58DE39FF1EA8036C1877FC97FE5A6FB847A934F`
- `RemoteFlow-MacAgent-v0.2.8.command`（Mac 轻代理脱机安装 / 原地升级脚本）
  - Size：672,380 bytes
  - SHA-256：`6806D5FCACAD9E648473E2EE706D7730B732D9B43D87FA097B195C68ED1073BF`
- `RemoteFlow-v0.55.0-source.zip`（白名单源码快照）
