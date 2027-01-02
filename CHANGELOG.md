# 更新日志

本文件记录 RemoteFlow 的版本变更。格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，
版本号遵循 [Semantic Versioning](https://semver.org/lang/zh-CN/)。

自 **Windows `v0.53.3` / macOS `v0.11.0`** 起作为全新开源仓库基线发布。

---

## [0.55.3] — 2027-01-02

本次发布为 Windows x64 紧急修复版本，修复 `v0.55.2` 中从 Windows 端「开启 Mac P2P」一键部署 Mac 高速画面轻代理时，因内嵌 `RemoteFlowMacAgent.swift` 缺失闭合大括号导致的 Swift 编译失败问题，并同步内嵌最新 **Mac 轻代理正式版 `v0.2.12`**。macOS 桌面端 DMG 同期单独发布在 `macos-v0.12.3`。

### Fixed

- **修复 Windows 端一键部署 Mac 轻代理 / 开启 Mac P2P 失败**：修复内嵌 `RemoteFlowMacAgent.swift` 中 `startCaptureAndReplyHello` 异常分支缺失闭合大括号 `}` 导致的 `swiftc` 编译错误（`attribute 'private' can only be used in a non-local scope`）。
- **同步内嵌 Mac 轻代理 `v0.2.12`**（`MacStreamProtocol.CurrentAgentBuild = "0.2.12"`）：包含 `RemoteFlowMacP2pHost.swift` P2P 打洞 FD 竞态修复、右键 `handleFastRawControl` 自锁死锁修复、管道死锁与 `FileHandle` 异常安全读写修复，以及 `RemoteFlowMacAgent.swift` `H264Encoder` 失效前回调排空与 UDP 控制回调串行化修复。

### Known Issues

- Windows 可执行文件未签名。
- macOS 桌面端 DMG 沿用独立版本线，请前往 `macos-v0.12.3` 下载。

### 安装、升级与回退

- Windows 首次使用可直接运行 EXE，或解压 ZIP 后运行；升级前建议结束活动远控会话并退出旧版本，启动新版后即可正常一键部署 Mac 轻代理 `v0.2.12`。
- 若需回退，退出新版并启动保留的 v0.55.2 程序即可。

### 验证

- Windows Release 全量构建（`dotnet build RemoteFlow.slnx -c Release`）：0 警告、0 错误。
- 单元测试与集成测试：`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,084 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Windows` 474 通过 / 7 跳过 / 0 失败；`tests/RemoteFlow.IntegrationTests.Mac/decoder-worker.test.cjs` 6 通过 / 0 失败。
- 正式包隔离实机走查（`RemoteFlow-v0.55.3-win-x64.exe`，`REMOTEFLOW_DATA_DIR`）：`FileVersion=0.55.3`、主窗口正常渲染（首帧画出 1,471 ms，可交互合计 1,524 ms）、UIA 验证进入「设置」并确认显示 `版本 0.55.3`、正常退出（`ExitCode=0`）、无 `remoteflow.db-wal/-shm` 残留、运行日志 0 警告 0 错误。
- 内嵌 Mac 轻代理 `v0.2.12` 已在 Mac Mini 上通过 `sh -n` 语法检查与 `swiftc -O` 0 错误 0 警告原生编译。

### Artifacts

| 文件 | 字节 | SHA-256 |
| --- | ---: | --- |
| RemoteFlow-v0.55.3-win-x64.exe | 222493145 | 1279364918B07FFE5957BE305600D1FAE1A0B0C6EB86B2E63FC10D271FCE4DA1 |
| RemoteFlow-v0.55.3-win-x64.zip | 97002762 | 8BF28D8EDA75137E20AB2CB93221E80A8C6405616E3B36918C8BD445B7825255 |
| RemoteFlow-MacAgent-v0.2.12.command | 702117 | 81840BFA4F05F80F7250E1766187A66F9EBE67D13953A39B7494C7633519D9FA |

---

## [0.55.2] — 2027-01-02

本次发布为 Windows x64 稳定性、编解码传输效率与冷启动专项优化版本。未含 macOS 桌面端 DMG 与 Mac 轻代理 `.command` 产物（macOS 产物需 macOS 构建环境）。

### Changed

- **Windows 冷启动性能大幅优化**：
  - 将常驻 P2P 服务信令租约接管（原主线程 5.5 秒同步阻塞）、`CloudSyncAutoRunner` 启动、SCM 服务状态查询、`NeedsInstallOrUpdate` 大文件版本探测、旧开机启动项升级与命令行代理残留恢复全部移入有序后台管线，严格保持“租约接管完成 → 再启动云同步”的刷新令牌安全顺序，首帧绘制与可交互耗时由约 8.1s–11.5s 降至 ~1.5s。
  - 优化 `ResolvePaths()` 轻量读取自定义数据目录（避免创建临时 `LoggerFactory` 与重复反序列化 `settings.json`），首次应用浅色主题直接复用 `App.xaml` 预合并字典。
  - 设置页构造期不再提前触发后台 SSH 探测与中继密钥读取，改为切入「网络代理 / P2P」选项卡按需加载，并将后台管理员在线人数轮询首次启动延后至冷启动完成之后。
  - 后台常驻服务 `PauseSignalingKeepSessionsAsync` 改为并行等待心跳与 SSE 停止，加速主界面启动接管。
- **跨平台热路径性能与效率优化**：
  - 优化 P2P 加密/FEC/多路复用与 `WinStream` / `MacStream` 编解码与转发链路：`ArrayPool` 复用零拷贝缓冲、消除 `P2pPacketCipher` / `WinStreamWireCodec` / `LosslessPatchEncoder` / `MacStreamLoopbackBridge` 热路径多余分配与装箱、减少 `P2pHolePuncher` 与 `WinStreamHostEngine` 锁竞争与帧拷贝。
  - 优化 WebCodecs + WebGL2 播放器（`decoder-worker.js`、`player.js`）：复用 WebGL2 纹理与光标临时画布、优化离屏队列与 rAF 恢复调度，降低高刷与静屏期间的 GC 与 GPU 上传开销。
  - 优化 macOS 原生 Swift 轻代理（`RemoteFlowMacAgent.swift`、`RemoteFlowMacP2pHost.swift`）内存缓冲复用、并发锁粒度与帧发送热路径（源码已同步入库，待 macOS 环境编译发布轻代理）。

### Fixed

- 修复 `MainViewModel.NavigateTo` 每次切换页面重复订阅 `_settingsPage.PropertyChanged` 导致的事件泄漏。
- 修复 `WinStream` / `MacStream` / `RdpSession` / `TransferItemViewModel` 与 `FileTransferViewModel` 中的多处生命周期、并发竞态、句柄/资源释放与边界异常问题。
- 修复 `MediaFoundationH264Encoder`、`WinStreamConsoleWorker` 与 `WinStreamVirtualDisplayManager` 中的资源清理与分辨率协商边界问题。
- 修复 macOS 端 `ClipboardReader`、`RdpScreenView`、`SessionStatusOverlay` 及 `SettingsPaneView` 标签同步等稳定性问题。

### Known Issues

- Windows 可执行文件未签名。
- 本次未含 macOS 桌面端 DMG 与 Mac 轻代理 `.command` 产物；macOS 侧优化需在 macOS 环境中重新打包发布。

### 安装、升级与回退

- Windows 首次使用可直接运行 EXE，或解压 ZIP 后运行；升级前建议结束活动远控会话并退出旧版本，启动新版即可按需自动更新后台常驻服务。
- 若需回退，退出新版并启动保留的 v0.55.1 程序即可。

### 验证

- Windows Release 全量构建（`dotnet build RemoteFlow.slnx -c Release`）：0 警告、0 错误。
- 单元测试与集成测试：`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,084 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Windows` 474 通过 / 7 跳过 / 0 失败；`tests/RemoteFlow.IntegrationTests.Mac/decoder-worker.test.cjs` 6 通过 / 0 失败。
- 正式包隔离实机走查（`RemoteFlow-v0.55.2-win-x64.exe`，`REMOTEFLOW_DATA_DIR`）：`FileVersion=0.55.2`、主窗口正常渲染（首帧画出 1,497 ms，可交互合计 1,542 ms）、UIA 验证成功进入「设置」并在「关于」页显示 `v0.55.2`、正常退出（`ExitCode=0`）、无 `remoteflow.db-wal/-shm` 残留、运行日志 0 警告 0 错误；ZIP 压缩包仅含 `RemoteFlow-v0.55.2-win-x64.exe`。

### Artifacts

| 文件 | 字节 | SHA-256 |
| --- | ---: | --- |
| RemoteFlow-v0.55.2-win-x64.exe | 222489049 | 3F8A035C74943B371529ECA3827E0558F4BE5056A44F9268657837527047C476 |
| RemoteFlow-v0.55.2-win-x64.zip | 97003918 | A1CE9E6BFAB64167ECFE8FB68412B56D9A1693D5C1A5B5F5B935625C72E7EE90 |

---

## [0.55.1] — 2027-01-01

本次发布包含 Windows x64 客户端和 macOS 高速画面轻代理 v0.2.11。macOS 桌面客户端沿用独立版本线，本次未随 Windows 发布 DMG。

### Added

- Windows 高速画面工具栏支持指定分辨率和系统缩放比例，可按连接记住设置。

### Changed

- 自动适配在登录和安全桌面期间先调整视频尺寸，解锁后再申请桌面分辨率。比例差异在 8% 以内时铺满画面，超过时保留完整画面。
- 减少切换显示器时的编码器重建，缩短 GPU 编码输出等待。软件缩放改用定点双线性采样。
- 更新 Mac 轻代理和 Windows 虚拟显示驱动，改善旧版 Windows 上的虚拟屏兼容性。

### Fixed

- 修复安全桌面暂缓请求后可能不再重试、窗口小幅调整丢失目标尺寸、虚拟屏未附加到桌面的问题。
- 修复传输任务结束时，界面可能短暂保留旧进度或未显示失败原因的问题。

### Known Issues

- Windows 10 登录后切换至虚拟屏仍可能需要数秒。登录画面可能轻微拉伸，比例差异较大时仍会留边。
- Windows 可执行文件未签名。轻代理脚本需要 Mac 上的 Swift 工具链和相应系统权限。

### 安装、升级与回退

- Windows 首次使用可直接运行 EXE，或解压 ZIP 后运行。升级前结束远控会话并退出旧版本，保留原程序和本地数据备份。正常启动新版，按需允许后台服务更新；Windows 10 可能同时更换虚拟显示驱动。
- 若需回退，退出新版并启动保留的 v0.55.0，确认后台服务版本。回退程序不会自动还原驱动，必要时通过设备管理器回退驱动。仅在兼容性问题出现时恢复相应的数据备份。
- Mac 被控端可运行随附的 .command 更新轻代理，出现问题时可用上版脚本重新部署。无需替换 Mac 桌面客户端。

### 验证

- Windows Release 构建 0 警告、0 错误。核心测试 217 项、集成测试 1084 项、Windows 测试 474 项通过。5 项云端测试与 7 项 PowerShell 回环测试按环境条件跳过。
- Intel Mac 钥匙串测试 10 项通过，播放器测试 4 项通过。Windows 正式包已验证工作台、设置页版本及正常退出，未残留数据库 WAL/SHM。轻代理已通过脚本语法检查和 Swift 编译。未执行轻代理现场升级和正式包双机锁屏全流程复测。

### Artifacts

| 文件 | 字节 | SHA-256 |
| --- | ---: | --- |
| RemoteFlow-MacAgent-v0.2.11.command | 680942 | 188F2955DA9FB4EDFA9CB4D2D3BA701BD62B4CE0BE881714D129167AABFE21B5 |
| RemoteFlow-v0.55.1-source.zip | 9750951 | 53863451699E85E67F5C6D838A9B3353E36F9160E315D23AE159019CEA1A3B60 |
| RemoteFlow-v0.55.1-win-x64.exe | 222337497 | 01DF751020E2C71A2579F6C7A574245B959E481580BE3A8FDA1F34B23B645BEC |
| RemoteFlow-v0.55.1-win-x64.zip | 96951513 | BF764C5AEEC6CF68C7AF9171FBE81D9CC45C78D7517BFDD1244DA6D19C0FCD24 |

---

## [0.55.0] — 2026-12-31

面向 **高速画面双端实时麦克风重定向（Windows → macOS 与 Windows → Windows，含 Mac 轻代理正式版 `v0.2.8`）** 的新功能正式版：在不引入企业驱动代码签名证书与第三方闭源依赖的前提下，实现 48 kHz 单声道低延迟音频上行（`0x54` 原始 UDP 直传 + TCP/SSH 隧道回落）、远程虚拟音频回环注入、默认音频输入设备自动切换与退出还原、零回声物理隔离，以及面向 macOS（`BlackHole 2ch`）与 Windows（`VB-CABLE`）完全一致的居中对话框一键下载校验与提权安装引导。本次发布为 Windows 正式版与 Mac 轻代理脚本（未含 macOS 桌面端 DMG 产物，DMG 需 macOS 构建环境）。

### Added
- **高速画面双端实时本地麦克风重定向（Windows → macOS & Windows → Windows）**：
  - 新增 `WaveInMicCapturer`（纯 Win32 `winmm` 零依赖 48 kHz 单声道 20 ms 采集 + 轻量级 VAD 静音抑制）与 `WinStreamAudioCodec` 单声道 IMA-ADPCM 编解码（单包 491 字节，包头自包含预测值与步长索引，任意丢包 20 ms 自愈）。
  - 新增 `P2pPacketType.MediaMicAudioChunk (0x54)` 原始加密 UDP 直传通道，绕过有序流队头阻塞，并支持局域网 / SSH 隧道（`MacStream` `0x09`、`WinStreamTcpChannel` 原始数据报）自动回落。
  - **macOS 被控端（Mac 轻代理 `v0.2.8`）**：新增 `MacVirtualMicSink`，通过 CoreAudio `HALOutput` 直接渲染至 `BlackHole 2ch`（亦兼容 `BlackHole 16ch` / `VB-Cable` / `Loopback` / `Soundflower`）输出端，配合 ScreenCaptureKit `excludesCurrentProcessAudio=true` 实现零回声；启用时自动将 macOS 默认输入设备切换至虚拟设备，关闭、断开或代理退出时自动还原原默认输入设备。
  - **Windows 被控端（`WinStream`）**：新增 `WasapiVirtualMicSink`，纯 WASAPI COM + `IPolicyConfig` 实现，自动识别 `VB-CABLE` / `Hi-Fi Cable` / `VoiceMeeter` / `Virtual Audio Cable`；仅渲染至虚拟回环播放端，与桌面系统声音采集物理隔离零回声；启用时自动切换系统默认录音设备（常规与通信），关闭、断连或进程退出时自动还原。
- **三入口虚拟音频驱动一键安装与双端统一 UI/UX**：
  - 统一 `MacStream` 与 `WinStream` 会话工具栏及全屏悬浮条的麦克风重定向按钮：引入四态状态机（`关闭` → `连接中…` → `安装中…` → `红点 + 麦克风（已启用）`），消除未就绪时的图标误闪，启用态带 5 px 隐私红点提示。
  - 单击麦克风时若远程尚未安装虚拟音频驱动，立即弹出居中确认对话框（`安装远程虚拟音频驱动` + `立即安装` / `取消`）；确认后下载官方签名发行包（macOS `BlackHole2ch-0.7.1.pkg` / Windows `VBCABLE_Driver_Pack45.zip`）并执行 SHA-256 完整性校验，再通过系统原生管理员身份验证（macOS `osascript` + SIP 兼容 `killall coreaudiod` 热重载，Windows UAC / 后台服务静默安装并自动保护原默认扬声器）一键部署，完成后自动启用麦克风重定向。
  - Mac 轻代理顶部菜单栏新增虚拟音频驱动状态项与同款 `NSAlert` 确认安装入口；交互式 `.command` 脱机安装脚本同步引导顺带安装；新增 4 秒握手超时检测与旧版远端居中升级提示；全部文案统一遵循微软中文专业规范术语。

### Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；Mac Mini 真机 `swiftc -typecheck` & `swiftc -O` 编译 `RemoteFlowAgent` `v0.2.8`（0 警告、0 错误）。
- Tests：`RemoteFlow.Core.Tests` 201 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,083 通过 / 5 跳过 / 0 失败（含新增 `WinStreamAudioCodec_mono_mic_frame_roundtrips_491_bytes_accurately` 与 `WinStreamSession_forwards_mic_control_status_and_0x54_audio_datagram`）；`RemoteFlow.IntegrationTests.Windows` 466 通过 / 7 跳过 / 1 项与本次改动无关的 v0.54.0 遗留标记测试（`MainWindow_HostsFileTransferAsWorkspaceTab`）。
- Smoke Check：`RemoteFlow-v0.55.0-win-x64.exe` 在隔离数据目录（`REMOTEFLOW_DATA_DIR`）实机拉起主窗口（`FileVersion=0.55.0`，首帧可交互 1483 ms）、干净退出（exit code 0）、无 `remoteflow.db-wal/-shm` 残留；并在 Windows → Mac Mini（`BlackHole 2ch`）实机验证通过。
- 未包含：macOS 桌面端 DMG 产物（需 macOS 构建环境）。

### Artifacts
- `RemoteFlow-v0.55.0-win-x64.exe`
  - Size：222,271,961 bytes
  - SHA-256：`E63CDE90AAACF793899396DE790F71621EDD81DD6B4F7542145CD5D87751B7BE`
- `RemoteFlow-v0.55.0-win-x64.zip`（内含同一份 EXE）
  - Size：96,949,089 bytes
  - SHA-256：`05AE672E57DB703265781A84A58DE39FF1EA8036C1877FC97FE5A6FB847A934F`
- `RemoteFlow-MacAgent-v0.2.8.command`（Mac 轻代理脱机安装 / 原地升级脚本）
  - Size：672,380 bytes
  - SHA-256：`6806D5FCACAD9E648473E2EE706D7730B732D9B43D87FA097B195C68ED1073BF`
- `RemoteFlow-v0.55.0-source.zip`（白名单源码快照，见 GitHub Release `v0.55.0`）

---

## [0.54.0] — 2026-12-31

面向 **跨平台独立加密文件传输与桌面双栏体验、剪贴板二进制流隔离、多显卡编码兼容及高速画面细节打磨（含 Mac 轻代理正式版 `v0.2.4`）** 的重磅功能正式版：新增独立 P2P 端到端加密文件传输通道（`p2p-file`，支持任意大小文件与文件夹递归、真断点续传与实时速率/ETA）；全面重构 Windows 独立文件传输 Tab 为专业双栏文件管理器（原生系统外壳图标、双向拖拽、快捷目录、即时筛选与排序、按设备记住最后本地与远端传输位置）；将剪贴板文件拆离至独立二进制流防阻塞并补齐多显卡（NVIDIA / Intel QSV / AMD AMF）编码兼容与解码自愈；彻底根治高速连接静屏偶现 256×256 方块，并补齐云同步登录与解锁表单回车提交。同时同步发布 **macOS 桌面端正式版 `macos-v0.12.0`**（Build `38`，Apple Silicon `arm64` DMG）。

### Added
- **独立 P2P 加密文件传输通道（`p2p-file`，Windows / Mac 双向互传 + Mac 轻代理 `v0.2.4`）**：
  - 新增 `P2pFileProtocol`、`P2pFileHostHandler`、`P2pFileSystem`、`P2pFileSystemFactory` 及 Mac 端 `MacP2pFileStreamHandler`，通过独立加密多路复用流提供跨网/局域网高速直连文件管理与传输，默认开放于 P2P 服务白名单，与远程画面和剪贴板完全解耦。
  - 新增 `IResumableRemoteFileSystem` 真断点续传协议（`probe_partial` 偏移探测与 `.rfpart` 续传写入）、实时传输速率 / 剩余时间（ETA）计算及队列项一键「重试（断点续传）」。
  - 打通全应用文件传输入口：托管设备列表行图标、右键菜单、右侧详情主操作区、独立连接下拉以及会话顶部工具栏与全屏胶囊条均支持直达独立文件传输。
- **Windows 双栏专业文件传输界面与最后传输位置记忆**：
  - 新增 `DualPaneFileTransferView` 与 `LocalFileBrowserViewModel`：左侧「本机电脑」（支持磁盘根目录/此电脑、面包屑、快捷目录、搜索、排序、新建/重命名/删除）与右侧「远端主机」并排对称展示，支持面板间双向拖拽与资源管理器拖入上传。
  - 升级 `ShellIconProvider` 通过 Win32 `SHGetFileInfo` / `SHGetStockIconInfo` 全量呈现 100% 原生 Windows 外壳图标（盘符、系统目录、`.exe`/`.lnk`/`.ico`、扩展名与传输队列条目）。
  - 传输队列抽屉支持折叠展开、单条目进度条、速率/ETA 显示、断点续传重试、取消与「在资源管理器中定位文件（`explorer /select`）」。
  - 新增按设备持久记忆文件传输最后本地目录与远端目录（仅存本机 `settings.json`，不污染云同步；目录失效时自动静默回落默认位置），覆盖双栏 Tab、SSH 会话侧栏与 macOS 文件传输 Tab。
- **独立剪贴板二进制文件流与多显卡编码兼容 / 解码兼容模式**：
  - 剪贴板复制文件由控制通道拆离至独立二进制流（`winstream-file` / `macstream-file`），配齐 `ClipboardFileTransfer` 帧校验与跨会话防回环基线。
  - `MediaFoundationH264Encoder` 增强 NVIDIA / Intel QSV / AMD AMF 多厂商硬编枚举排序与 `MFT_MESSAGE_SET_D3D_MANAGER` 初始化时序，并新增设置项「高速画面解码兼容模式」（自动优先硬解 / 兼容模式 / 强制软解）与 WebGL2 上下文丢失自动恢复。

### Fixed
- **根治高速连接静屏偶现 256×256 方块与 2px 暗黑框线（Mac 轻代理 `v0.2.4` + Windows 被控端 + 双端 `player.js`）**：
  - 修复 `MacLosslessPatchEncoder` 与 `LosslessPatchEncoder` 将纯色/极平坦 UI 背景留白（如终端、IDE、侧边栏空白区）误判跳过挖洞的问题：对平坦度 `≥ 85%` 的纯色瓦片改走 `8 KB` 极轻上限补齐，同时继续拦截大体积噪点壁纸。
  - 移除 `player.js` 无损补丁 WebGL2 Shader 的 6px 阶梯暗化羽化（消除 8-bit 预乘向下舍入在深色背景产生的 2px 暗槽框线），并将单波原子提交兜底超时由 `45ms` 放宽至 `180ms` 防止半波未解码完成提前亮屏。
- **修复「设置 → 云同步」账号密码登录与保管库解锁表单回车无响应（Windows & macOS）**：
  - 邮箱框按回车时若密码为空自动跳焦密码框、已填则直接登录；密码框、主密码框及恢复密钥框按回车均直接提交并防重复触发。

### Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；`dotnet build src/RemoteFlow.App.Mac -c Release -r osx-arm64`（0 错误）；`swiftc -O` 编译 `RemoteFlowAgent` `v0.2.4`（0 错误）；`node --check player.js` & `decoder-worker.js` 通过。
- Tests：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1,081 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Mac` 10 通过。
- 未执行：`RemoteFlow.IntegrationTests.Windows`、Windows 本机启动冒烟（本次构建机为 macOS arm64；Windows 端完整业务路径已在 `rc.1`–`rc.9` 实机验收确认）。

### Artifacts
- `RemoteFlow-v0.54.0-win-x64.exe`
  - Size：222,049,708 bytes
  - SHA-256：`934D11AE35ACE1EB5C25289EDBC7270F50696D932F2FD21F179162E7C8AC7E8C`
- `RemoteFlow-v0.54.0-win-x64.zip`（内含同一份 EXE）
  - Size：93,859,088 bytes
  - SHA-256：`232F8FAE73891A3A280539E4F86E80DC43DA98912CD2D2521ABA967EE76C872C`
- `RemoteFlow-MacAgent-v0.2.4.command`（Mac 轻代理脱机安装 / 原地升级脚本）
  - Size：640,309 bytes
  - SHA-256：`E6C667365F304D33334B6C68D9BFA7B46EDE73585AA6207C1EF52FE6C9F25EA0`
- `RemoteFlow-v0.54.0-source.zip`（白名单源码快照，见 GitHub Release `v0.54.0`）

---

## [macOS 0.12.0] — 2026-12-31

macOS 桌面端（Apple Silicon `arm64`，Build `38`）同步接入独立 P2P 加密文件传输通道（`p2p-file`）、真断点续传与全界面文件传输入口，新增文件传输按设备记住最后传输位置、独立剪贴板二进制文件流与防回环机制、云同步登录/解锁表单回车提交，消除高速连接静屏无损补丁方块，并随版附带 **Mac 轻代理正式版 `v0.2.4`**。完整说明见 [releases/macos-v0.12.0/CHANGELOG.md](releases/macos-v0.12.0/CHANGELOG.md)。

### Artifacts
- `RemoteFlow-v0.12.0-macos-arm64.dmg`
  - Size：78,110,459 bytes
  - SHA-256：`FA4107A08DFE74807CC35DFCBAAE62C5CF65D273AEE59F40F612ADCDEAB5FC55`
- `RemoteFlow-MacAgent-v0.2.4.command`
  - Size：640,309 bytes
  - SHA-256：`E6C667365F304D33334B6C68D9BFA7B46EDE73585AA6207C1EF52FE6C9F25EA0`
- `RemoteFlow-macos-v0.12.0-source.zip`（白名单源码快照，见 GitHub Release `macos-v0.12.0`）

---

## [0.53.4] — 2026-12-30

面向 **Windows / Mac 双端高速画面传输与跨平台剪贴板文件同步（含 Mac 轻代理正式版 `v0.2.3`）** 的核心体验与稳定性正式版：默认开启「匹配本地显示分辨率」并与「原始像素 1:1」自动联动实现零滚动条点对点清晰显示；彻底修复 Mac 虚拟显示器（`CGVirtualDisplay`）Obj-C/Swift ARC 引用计数泄漏支持无限次热切换；全链路重构 Windows ↔ macOS 双向剪贴板复制文件（支持 200 MB+ 大文件高速稳定传输、实时接收进度提示与第三方远控占位文件隔离），并修复 Windows 虚拟屏重复切换、特权服务命名管道抢占与 WASAPI 音频异常刷屏。同时同步发布 **macOS 桌面端正式版 `macos-v0.11.1`**（Build `33`，含 Apple Silicon `arm64` DMG）。

### Added
- **「匹配本地显示分辨率」默认启用并与「原始像素 1:1」自动联动（双端 + Mac 轻代理 `v0.2.3`）**：
  - `WinStreamAdaptResolution` / `MacStream.AdaptResolution` 默认开启并按设备持久化记忆，开启时自动切换至 **原始像素 1:1** 零重采样渲染，关闭时恢复 **等比适应窗口**；统一采用微软规范中文术语文案。
  - 双端视口严格向下取偶（`Floor & ~1`），Mac 轻代理采用 2px 偶像素对齐与分 DPI HiDPI 策略（仅 `scale >= 1.75` 启用 2× HiDPI），`player.js` 增加亚像素容错彻底消除 1:1 模式偶发滚动条。
- **剪贴板大文件双向实时进度提示**：
  - `ClipboardFileBatchReceiver` 新增 `ProgressChanged` 事件并转发至 `FileTransferNoticeReceived`，传输或接收 ≥2 MB 文件时每推进 10% 通过 Toast 实时展示进度与已传/总大小（MB）。

### Fixed
- **全链路修复 Windows ↔ macOS 双向剪贴板复制文件与大文件（200 MB+）传输稳定性**：
  - 修复 Mac 轻代理 `MacP2pMuxStream.send` 并发交织撕裂 JSON 字节流与 120ms 假流控打爆窗口断连的根因：新增整条消息串行锁 `sendLock` 与 `NSCondition` 严格阻塞式滑动窗口；双端 P2P 滑动窗口同步提升至 `192`（乱序窗口 `512`、单 tick 重传上限 `32`），分块调整为 64 KB 并为 Mac 端收发循环套用 `autoreleasepool`，实测 200 MB+ 文件高速稳定传输不掉线。
  - 修复 `WinStreamSession` / `WinStreamHostEngine` / `MacStreamSession` 控制流 2 秒写超时中途截断撕裂 JSON 帧及静默丢块问题，改用无短超时原子行写入，控制流读取缓冲统一提升至 4 MB；双端接收器（`ClipboardFileBatchReceiver` / `MacClipboardFileBatchReceiver`）补齐 `ExpectedSize` 字节完整性校验与 60 秒陈旧批次自动淘汰。
  - 全链路屏蔽第三方远控软件周期写入剪贴板的 0 字节隐藏占位文件（如网易 UU 远程 `.uuremote_aeaww*`、ToDesk / 向日葵 / RustDesk / Parsec 等），彻底杜绝传输大文件中途被误取消及剪贴板被覆盖。
  - Windows 客户端 `StreamClipboardSyncTracker.ApplyRemoteFiles` 改用原生 Win32 `CF_HDROP` + `Preferred DropEffect (DROPEFFECT_COPY)` 带 10 次重试直接写入（文本/图片 5 次重试），告别 WPF OLE 偶发被占静默失败贴出旧文件；同步修复多标签页切换后后台收完大文件被静默丢弃的问题，并引入基于文件头尾 4KB 哈希的稳定内容摘要与跨会话来源标记彻底防双高速会话乒乓反射。
- **修复 Mac 虚拟显示器（`CGVirtualDisplay`）ARC 引用计数泄漏与单模式精确激活（Mac 轻代理 `v0.2.3`）**：
  - 改用 `Unmanaged<AnyObject>` + `.takeRetainedValue()` 配平 Obj-C `alloc`/`init*` 所有权，彻底解决断连后虚拟显示器滞留不销毁导致二次适配失败的问题；仅传递唯一目标分辨率模式并安全兼容无头 Mac 拓扑。
- **修复公网超清无损补丁死循环与 Windows 被控端稳定性**：
  - 修复 Mac 轻代理公网 `220KB` 预算下将未收敛续传块误判为切窗导致的无限 `wipe` 死循环；修复 `WinStreamVirtualDisplayManager` 刷新率不匹配时每秒重复调用 `ChangeDisplaySettingsExW` 引起的画面抖动；修复 Windows 特权服务命名管道抢占异常刷屏与 WASAPI 无设备每秒报错，并统一桌面模式双端远端指针形状同步。

### Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；`swiftc -O` 编译 `RemoteFlowAgent` `v0.2.3`（0 警告、0 错误）；`node --check player.js` 通过。
- Tests：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1,074 通过 / 5 跳过；`RemoteFlow.IntegrationTests.Mac` 10 通过。
- 未执行：`RemoteFlow.IntegrationTests.Windows`、Windows 本机启动冒烟（本次构建机为 macOS arm64）。

### Artifacts
- `RemoteFlow-v0.53.4-win-x64.exe`
  - Size：221,423,020 bytes
  - SHA-256：`BF9D79DD4624198FFA80A1C7BB26525DF392114FF5E48E0593E32781E36CF4A1`
- `RemoteFlow-v0.53.4-win-x64.zip`（内含同一份 EXE）
  - Size：93,318,069 bytes
  - SHA-256：`579BEFF11EA98C2A3D87B091138CE72D20068E74120B4FFBD23F7EE90B5F35D7`
- `RemoteFlow-MacAgent-v0.2.3.command`（Mac 轻代理脱机安装 / 原地升级脚本）
  - Size：616,272 bytes
  - SHA-256：`BA2CEBCF0320E1F343B2F3ABA068DD2BA57270E7344630E5C5269F4171C32A80`
- `RemoteFlow-v0.53.4-source.zip`（白名单源码快照，见 GitHub Release `v0.53.4`）

---

## [macOS 0.11.1] — 2026-12-30

macOS 桌面端（Apple Silicon `arm64`，Build `33`）补齐双端高速画面双向剪贴板文件/图片同步、Finder 原生拖拽传文件与同步进度浮层，默认启用「匹配本地显示分辨率」并与「原始像素 1:1」自动联动，同时全面升级 P2P 滑动窗口吞吐（提速约 4 倍）、全链路屏蔽第三方远控剪贴板占位文件并附带 **Mac 轻代理正式版 `v0.2.3`**。完整说明见 [releases/macos-v0.11.1/CHANGELOG.md](releases/macos-v0.11.1/CHANGELOG.md)。

### Artifacts
- `RemoteFlow-v0.11.1-macos-arm64.dmg`
  - Size：78,006,566 bytes
  - SHA-256：`6F5E241D79A7ECE5F7E11B7E3C6DB75C65F3DFC3D7171C90221A6013EA5F29F9`
- `RemoteFlow-MacAgent-v0.2.3.command`
  - Size：616,272 bytes
  - SHA-256：`BA2CEBCF0320E1F343B2F3ABA068DD2BA57270E7344630E5C5269F4171C32A80`
- `RemoteFlow-macos-v0.11.1-source.zip`（白名单源码快照，见 GitHub Release `macos-v0.11.1`）

---

## [0.53.3] — 2026-12-30

面向 **Windows / Mac 双端高速画面传输（含 Windows 内建高速被控服务与 Mac 轻代理 `v0.2.2`）** 的刷新稳定性与无损补丁一致性专项正式版：彻底根治跨窗口切换时 256×256 旧窗口残影贴片钉死在屏幕中央的问题、修复 Mac 轻代理内外网补丁预算倒挂导致的百波截屏风暴、补齐双端 6 波熔断退避与客户端离屏缓存强一致协议，并解决 macOS 双进程抢答 P2P Offer 冲突。同时同步发布 **macOS 桌面端正式版 `macos-v0.11.0`**（独立版本线，含 Apple Silicon `arm64` DMG）。

### Fixed
- **根治高速画面无损补丁层跨窗口“幽灵旧窗口贴片”残影（Mac 轻代理 `v0.2.2` + 双端播放器 `player.js` + Windows 被控端）**：
  - 移除 Mac 轻代理 `RemoteFlowMacP2pHost.swift` 中 4 处 `patch_clear` 的 UDP 不可靠快通道发送，改为严格走有序可靠控制流 FIFO 顺序到达，彻底消除高 `seq` 抢跑丢弃有序流在途瓦片导致服务端 `prevHashes` 与客户端离屏画布永久脱钩的根因。
  - 双端共用播放器 `src/RemoteFlow.App/Assets/MacStream/player.js` 将缓存写入分界（`canvasWipeSeq`，仅 `wipe: true` 推进）与显示激活分界（`supersededPatchSeq`，软隐藏与实时视频帧推进）解耦：被视频帧超越的有序流瓦片仍静默落盘至离屏画布维持与服务端 100% 一致，但绝不翻开补丁层回闪。
  - Mac 轻代理在大面积切窗/关闭弹窗（脏块 `>= 12` 或占比 `>= 35%`）、在途多波或 2.5 秒内刚发补丁被打断、以及连续 6 波 `hasMore` 熔断退避时自动执行 `patch_clear(wipe: true)` + 全量重建；Windows 被控端 `WinStreamHostEngine.cs` 同步加入 6 波熔断清空与重建。
- **修复 Mac 轻代理内外网无损补丁预算倒挂引发的百波补丁风暴（`v0.2.2`）**：
  - 修正 `MacLosslessPatchEncoder` 预算（内网 `480KB` 超清 / `300KB` 均衡，公网 `220KB` 超清 / `150KB` 均衡，单瓦片上限 `128KB`）并按瓦片体积从小到大排序，配合 64KB 字节节流发送与 6 波 `hasMore` 2.5 秒退避熔断，公网 1080p 超清由连续百波卡死缩短至 2–4 波收敛。
  - 新增 250ms / 4 帧（`>= 2.4KB`）滑动窗口动效检测，及时识别局部滚动/终端输出/小窗视频，避免画面长期滞留在旧无损静态层。
- **修复 macOS 独立轻代理与桌面客户端双进程抢答 P2P Offer 冲突**：
  - `P2pCoordinatorService` 在 macOS 检测到独立 `RemoteFlowAgent` 进程运行且 `mac-p2p.json` 已启用时自动让出被控端信令流，避免双进程竞争同一 Offer 引发打洞失败。
- **修复 `SshMacStreamDeployer` 导出 `Info.plist` 硬编码旧版本号的问题**：
  - 同步更新 `CFBundleVersion` / `CFBundleShortVersionString` 至 `0.2.2`，与 `MacStreamProtocol.CurrentAgentBuild` 和脱机安装脚本保持一致。

### Changed
- **Windows 被控端高速流静屏防抖与广域网限幅（`WinStreamHostEngine`）**：
  - 键鼠活跃 2 秒内静屏门槛提高至 `550ms`（纯画面静置保持 `200ms`），减少输入停顿间隙的图层切换呼吸感；根据 `net_fb` 链路类型在公网自动应用 `220KB`（超清）/ `150KB`（均衡）单波预算。
- **Mac 轻代理日志与协商刷新率可观测性（`v0.2.2`）**：
  - `[MacP2p]` 日志统一增加 `[HH:mm:ss.SSS]` 毫秒时间戳，并将启动日志 `deviceCode=` 明确为 `configCode=`；`hello_ack` 与 `stat` 新增上报真实协商刷新率 `maxFps`，`MacStreamSession` 同步解析暴露 `NegotiatedMaxFps`。

### Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；`swiftc -O` 编译 `RemoteFlowAgent` `v0.2.2`（0 错误）。
- Tests：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1,072 通过 / 5 跳过；`RemoteFlow.IntegrationTests.Mac` 10 通过；`node --check player.js` 通过。

### Artifacts
- `RemoteFlow-v0.53.3-win-x64.exe`
  - Size：221,226,412 bytes
  - SHA-256：`D66B44DAA336F5E54A162F0EF73A4F87832EB1C50859D408B41B5AD17B9BF0C7`
- `RemoteFlow-v0.53.3-win-x64.zip`（内含同一份 EXE）
  - Size：93,243,574 bytes
  - SHA-256：`C13125AE76B93D1D44BE16679793BB7B18995FD6643EFA9A7E1CD437C1FEC477`
- `RemoteFlow-MacAgent-v0.2.2.command`（Mac 轻代理脱机安装 / 原地升级脚本）
  - Size：571,159 bytes
  - SHA-256：`D8CE685BA71AACB79F469EA80466A4AAA64C7B9F6507C81678332C9AC25DF4C2`
- `RemoteFlow-v0.53.3-source.zip`（白名单源码快照，见 GitHub Release `v0.53.3`）

---

## [macOS 0.11.0] — 2026-12-30

macOS 桌面端（Apple Silicon `arm64`）全面对齐 Windows 旗舰级工作台与高速连接体验：重构全应用视觉风格、统一顶栏与设置页，完整实装 Windows / Mac 高速画面（WebCodecs + WebGL2 + P2P UDP + XOR FEC）会话视图、内嵌 FreeRDP 连接、本地加密保险库免钥匙串弹窗与云端端到端同步，并同步附带 **Mac 轻代理正式版 `v0.2.2`**。完整说明见 [releases/macos-v0.11.0/CHANGELOG.md](releases/macos-v0.11.0/CHANGELOG.md)。

### Artifacts
- `RemoteFlow-v0.11.0-macos-arm64.dmg`
  - Size：78,157,667 bytes
  - SHA-256：`09DF8BB1D8FDA6EB6AC3223953EC77004AEE81E609EE6B83CAAB93C4DD53C4EF`
- `RemoteFlow-MacAgent-v0.2.2.command`
  - Size：571,159 bytes
  - SHA-256：`D8CE685BA71AACB79F469EA80466A4AAA64C7B9F6507C81678332C9AC25DF4C2`
- `RemoteFlow-macos-v0.11.0-source.zip`（白名单源码快照，见 GitHub Release `macos-v0.11.0`）
