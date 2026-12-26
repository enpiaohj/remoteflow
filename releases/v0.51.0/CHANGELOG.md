## [0.51.0] — 2026-12-26

重磅发布 **Windows 高速画面（WinStream）与游戏模式**、**Mac 高速画面跨公网 P2P 直连（轻代理 `0.2.0-r15`）**、**24/7 后台常驻被控与锁屏解锁支持服务**、**硬件级虚拟显示器与虚拟 HID 键鼠驱动**、**实时音频/剪贴板/文件拖拽**，以及全面对齐微软规范的**「托管设备」工作台与全屏 HUD 胶囊条**。
本版本提供 Windows x64 产物。未含 macOS 产物（本机无 macOS 构建环境）。

### Added
- **Windows 高速画面引擎（WinStream：DXGI 1.5 + NVENC/QSV/AMF HEVC/H.264 + WebGL2 无损补丁）**：
  - 零拷贝 `IDXGIOutput5::DuplicateOutput1`（GPU 显存直通 Media Foundation 异步硬编 HEVC/H.264）→ 加密 UDP 原始数据报 + 自适应动态 XOR FEC + GCC/AIMD 拥塞控制 → WebView2 WebCodecs 硬件解码 + WebGL2 渲染。
  - 静止 150ms 自动补发 256×256 无损 RGB PNG 脏块并配合 WebGL2 预乘 Alpha 边缘羽化与轻度 CAS 锐化，兼顾 60 FPS 低延迟与媲美原生的文字清晰度；同时支持经 SSH 跳转主机建立 Windows 高速 TCP 隧道（端口 15910）。
- **游戏模式与硬件级虚拟 HID 键鼠驱动（`FakerInput v0.1.1`）**：
  - 主控端支持 Win32 Raw Input 相对鼠标模式（`Ctrl+Alt+G` 自由切换，完整消费 `Ctrl+Esc` 防止误唤开始菜单，`Alt+Tab`/`Win` 安全逃生）及硬件光标同步（DXGI `GetFramePointerShape` + Win32 `GetCursorInfo`/`DrawIconEx` 兜底，游戏内自定义指针精准呈现）。
  - 被控端随 `RemoteFlowHostService` 内嵌并自动静默安装经 EV 代码签名的 MIT 开源 UMDF2 虚拟 HID 键鼠驱动 `FakerInput v0.1.1`（34 KB），键鼠事件经 `hidclass.sys → kbdclass.sys / mouclass.sys` 硬件层注入（无 `LLKHF_INJECTED` 标记），彻底兼容 DirectInput 与各类网游反作弊；未安装时自动回退至符合 MSDN 规范（`wVk=0` + `KEYEVENTF_SCANCODE`）的特权 `SendInput`。
- **24/7 后台常驻被控、锁屏解锁与按需虚拟显示器（`MttVDD`）**：
  - 新增 `RemoteFlowHostService`（LocalSystem 系统服务 + 物理控制台 Worker），关闭主界面后仍可保持本机 P2P 后台在线，并支持在 RDP 断开锁屏、普通锁屏（`Win+L`）与 UAC 安全桌面下无缝抓屏、输密解锁与发送 `Ctrl+Alt+Del`（`SendSAS`）。
  - 内嵌 SignPath 签名的 MIT 开源 IddCx UMDF2 虚拟显示驱动 `MttVDD`：合盖笔记本或无头主机无物理显示输出（含全屏游戏切换触发 `EnumOutputs 0x887A0002`）时按需秒级启用并动态匹配主控端窗口/全屏分辨率（零黑边），物理开盖后自动安全休眠（零幽灵副屏，根治 Windows LSM 会话切换阻塞）。
- **Mac 高速画面全面对齐 Windows（轻代理 `0.2.0-r15` + 跨公网 P2P）**：
  - 远端 Mac 轻代理同步升级至 `0.2.0-r15`：新增跨公网 P2P NAT 穿透（`RemoteFlowMacP2pHost.swift`）、ScreenCaptureKit 桌面音频采集、双向剪贴板同步（文本与 PNG 图片）、拖拽传文件（≤ 200 MB）与 WebGL2 边缘羽化无损补丁。
  - 重构 Mac 高速画面右键菜单与启用向导（`EnableMacStreamDialog`），统一微软专业规范文案（`启用高速画面…` / `启用/停用对等直连 (P2P)` / `维护 ▸`）。
- **双向桌面音频、剪贴板与会话内拖拽传文件**：
  - Windows（WASAPI Loopback）与 Mac（ScreenCaptureKit）统一采用 48 kHz 立体声 IMA-ADPCM + 静音 DTX 实时音频流，主控端经 `WaveOutAudioPlayer` 低延迟播放并支持一键静音切换。
  - 支持双向文本与 PNG 截图剪贴板同步，以及直接将本地文件拖拽到高速画面窗口发送至远端桌面（防路径穿越校验，单文件上限 200 MB）。
- **P2P NAT 穿透与唯一设备身份强化**：
  - 升级全端口穿透能力：新增 UPnP / NAT-PMP 自动端口映射（`UpnpNatPmpMapper`）、并行多 STUN 探测（保序防竞态）及双对称 NAT 生日碰撞/步长预测穿透。
  - 基于硬件特征生成全球唯一且持久不变的 9 位设备识别码（`HardwareDeviceIdentity`），彻底消除同设备重复上线与识别码漂移。
- **「托管设备」工作台、默认画质记忆与全屏 HUD 胶囊条**：
  - 统一「托管设备」分组展示所有高速直连/轻代理设备，状态栏支持上下线实时非打扰提醒与点击直达遥测详情卡。
  - Windows 与 Mac 高速设备均支持**按设备自动记住画质**与「**设为新设备默认画质**」。
  - 标题栏与全屏悬浮胶囊条全面矢量图标化（新增 `Ui.Speaker`、`Ui.SpeakerMute`、`Ui.GameMouse`、`Ui.Quality`、`Ui.Telemetry`），全屏胶囊条新增可一键显示/隐藏的实时性能 HUD（动态三色延迟 / FPS / 码率 / 编码）与完整画质/缩放/声音/游戏鼠标调节。

### Fixed
- 修复主控端在中文输入法（微软拼音 / 百度 / 搜狗）下无法输入标点符号与 `WebView2` `HwndHost` 焦点切换导致的键盘黑洞问题（新增 `WH_KEYBOARD_LL` 底层硬件扫描码直通钩子）。
- 修复 `Ctrl+Alt+G` 经 `WH_KEYBOARD_LL` 与 `WM_INPUT` 双路竞态导致退出游戏模式瞬间反弹重进的问题。
- 修复客户端版本号超 50 字符导致上报系统信息 400、直连设备重复连接、在线统计漏计本机、未分组计数异常与诊断弹窗刷新消失等细节问题。

### Upgrade / Rollback
- 升级：正常退出旧版后运行本版 EXE，或使用应用内更新；首次以管理员授权启动时会自动安装/更新 `RemoteFlowHostService`、`MttVDD` 虚拟屏与 `FakerInput` 虚拟 HID 键鼠驱动（可在「设置 → P2P 直连」随时一键卸载）。
- 回退：正常退出本版后运行保留的 v0.50.1 EXE。

### Verification
- `dotnet build RemoteFlow.slnx -c Release`：0 警告、0 错误。
- 自动化测试：Core 182 项、Integration 1,060 项（5 项外部云服务测试跳过）、Windows 463 项（连续两轮运行全绿，7 项需本机 WinRM 测试跳过），全部通过，0 失败。
- 正式 EXE 冒烟与走查（隔离数据）：版本 `0.51.0+9c7c970`，首帧画出 1480 ms、可交互合计 1529 ms，退出码 0，无 `-wal` / `-shm` 残留，日志 0 警告 0 错误；更新压缩包已验证仅含单一 `RemoteFlow-v0.51.0-win-x64.exe`。
- 未执行：macOS 构建（本机无 macOS 环境）。

### Artifacts
- `RemoteFlow-v0.51.0-win-x64.exe`
  - Size：220,318,169 bytes
  - SHA-256：`57A94833FD324B7F3D0783E9D9AD538F478B0B7DFCAB3112D225BA638CDB7D83`
- `RemoteFlow-v0.51.0-win-x64.zip`（内含同一份 EXE）
  - Size：96,179,438 bytes
  - SHA-256：`70AE57D1E5F3E0550D81F1DEE716C71E05B5007937F639E5DAF44D19D7483136`
- `RemoteFlow-v0.51.0-source.zip`（由标签 `v0.51.0` 导出，不含 `releases/`）
  - Size：9,264,414 bytes
  - SHA-256：`48746EEC2576718DFADE5C1F019D7CD41FD735D3A06F18D5BE3813A91DB26396`
