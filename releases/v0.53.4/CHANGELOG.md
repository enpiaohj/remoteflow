# RemoteFlow v0.53.4

发布日期：2026-12-30

面向 **Windows / Mac 双端高速画面传输与跨平台剪贴板文件同步（含 Mac 轻代理正式版 `v0.2.3`）** 的核心体验与稳定性正式版：默认开启「匹配本地显示分辨率」并与「原始像素 1:1」自动联动实现零滚动条点对点清晰显示；彻底修复 Mac 虚拟显示器（`CGVirtualDisplay`）Obj-C/Swift ARC 引用计数泄漏支持无限次热切换；全链路重构 Windows ↔ macOS 双向剪贴板复制文件（支持 200 MB+ 大文件高速稳定传输、实时接收进度提示与第三方远控占位文件隔离），并修复 Windows 虚拟屏重复切换、特权服务命名管道抢占与 WASAPI 音频异常刷屏。同时同步发布 **macOS 桌面端正式版 `macos-v0.11.1`**（独立版本线，含 Apple Silicon `arm64` DMG）。

## Added
- **「匹配本地显示分辨率」默认启用并与「原始像素 1:1」自动联动（双端 + Mac 轻代理 `v0.2.3`）**：
  - `WinStreamAdaptResolution` 与 `MacStream.AdaptResolution` 默认开启并按设备持久化记忆；开启时自动切至 **原始像素 1:1** 零重采样渲染，关闭时恢复 **等比适应窗口**；统一微软中文规范术语。
  - 双端视口严格向下取偶（`Floor & ~1`），Mac 轻代理采用 2px 偶像素对齐与分 DPI HiDPI 策略（仅 `scale >= 1.75` 启用 2× HiDPI），`player.js` 增加亚像素容错彻底消除 1:1 模式下偶发滚动条。
- **大文件双向剪贴板接收与发送实时进度 Toast**：
  - `ClipboardFileBatchReceiver` 新增 `ProgressChanged` 事件（由 `MacStreamSession` / `WinStreamSession` 转发至 `FileTransferNoticeReceived`），≥2 MB 文件每推进 10% 实时展示百分比与已传/总大小（MB）。

## Fixed
- **全链路修复 Windows ↔ macOS 双向剪贴板复制文件与大文件（200 MB+）传输稳定性**：
  - 修复 Mac 轻代理 `MacP2pMuxStream.send` 并发交织撕裂 JSON 与 120ms 假流控打爆对端窗口断连的问题：新增整条消息串行锁 `sendLock` 与 `NSCondition` 严格阻塞式滑动窗口；双端 P2P 滑动窗口同步提升至 `192`（乱序窗口 `512`、单 tick 重传上限 `32`），分块调整为 64 KB 并为 Mac 端收发循环补齐 `autoreleasepool`，200 MB+ 文件高速稳定传输不掉线。
  - 修复 `WinStreamSession` / `WinStreamHostEngine` / `MacStreamSession` 控制流 2 秒写超时中途截断撕裂 JSON 帧及静默丢块问题，改用无短超时原子行写入，控制流读取缓冲统一提升至 4 MB；接收端（`ClipboardFileBatchReceiver` / `MacClipboardFileBatchReceiver`）新增 `ExpectedSize` 字节完整性校验与 60 秒陈旧批次自动淘汰。
  - 全链路屏蔽第三方远控软件周期写入剪贴板的 0 字节隐藏占位文件（如网易 UU 远程 `.uuremote_aeaww*`、ToDesk / 向日葵 / RustDesk / Parsec 等），彻底杜绝大文件传输中途被误取消或传完后剪贴板被覆盖。
  - Windows 客户端 `StreamClipboardSyncTracker.ApplyRemoteFiles` 改用原生 Win32 `CF_HDROP` + `Preferred DropEffect (DROPEFFECT_COPY)` 带 10 次重试直接写入（文本/图片 5 次重试），避免 WPF OLE 偶发被占用静默失败贴出旧文件；修复多标签页切换后后台收完大文件被静默丢弃的问题，并基于头尾 4KB 内容哈希与跨会话来源标记彻底防双高速会话乒乓反射。
- **修复 Mac 虚拟显示器（`CGVirtualDisplay`）ARC 引用计数泄漏与单模式精确激活（Mac 轻代理 `v0.2.3`）**：
  - 改用 `Unmanaged<AnyObject>` + `.takeRetainedValue()` 配平 Obj-C `alloc`/`init*` 所有权，彻底解决断连后虚拟显示器滞留不销毁导致后续会话无法重建的问题；`CGVirtualDisplaySettings.modes` 仅传递唯一目标分辨率模式并安全兼容无头 Mac 拓扑。
- **修复公网超清无损补丁死循环与 Windows 被控端稳定性**：
  - 修复 Mac 轻代理公网 `220KB` 预算下将未收敛续传块误判为切窗导致的无限 `wipe` 死循环；修复 `WinStreamVirtualDisplayManager` 刷新率不匹配时每秒重复调用 `ChangeDisplaySettingsExW` 引起的画面抖动；修复 Windows 特权服务命名管道抢占异常刷屏与 WASAPI 无设备每秒报错，并统一桌面模式双端远端指针形状同步。

## Known Issues
- 剪贴板文件同步当前支持单批次最多 50 个常规文件、总计 ≤2 GB，暂不支持直接通过剪贴板复制整个文件夹。

## Upgrade / Rollback
- **升级**：正常退出旧版后运行本版 `RemoteFlow-v0.53.4-win-x64.exe` 或通过应用内更新升级；Mac 被控端可通过右键「维护 → 更新或重新部署代理…」、菜单栏「检查更新…」或运行 `RemoteFlow-MacAgent-v0.2.3.command` 原地升级至 `v0.2.3`（自动保留系统权限与 P2P 绑定）。
- **回退**：正常退出本版后运行保留的 `v0.53.3` EXE；macOS 桌面端对应正式版见独立 Release `macos-v0.11.1`。

## Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；`swiftc -O` 编译 `RemoteFlowAgent` `v0.2.3`（0 警告、0 错误）；`node --check player.js` 通过。
- Tests：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1,074 通过 / 5 跳过；`RemoteFlow.IntegrationTests.Mac` 10 通过。
- Artifacts：`RemoteFlow-v0.53.4-win-x64.exe`（PE32+ GUI x86-64）；`RemoteFlow-v0.53.4-win-x64.zip`（根目录仅含单一 EXE）；`RemoteFlow-MacAgent-v0.2.3.command`（内置 `v0.2.3`，已在本机实机原地升级验证通过）。
- 未执行：`RemoteFlow.IntegrationTests.Windows`、Windows 本机启动冒烟走查（本次构建机为 macOS arm64；双端业务路径已由用户在 `rc.10` 实机验收确认）。

## Artifacts
- `RemoteFlow-v0.53.4-win-x64.exe` —— 221,423,020 bytes · SHA-256：`BF9D79DD4624198FFA80A1C7BB26525DF392114FF5E48E0593E32781E36CF4A1`
- `RemoteFlow-v0.53.4-win-x64.zip` —— 93,318,069 bytes · SHA-256：`579BEFF11EA98C2A3D87B091138CE72D20068E74120B4FFBD23F7EE90B5F35D7`
- `RemoteFlow-MacAgent-v0.2.3.command` —— 616,272 bytes · SHA-256：`BA2CEBCF0320E1F343B2F3ABA068DD2BA57270E7344630E5C5269F4171C32A80`
- `RemoteFlow-v0.53.4-source.zip`（由 Tag `v0.53.4` 生成的白名单源码压缩包，上传至 GitHub Release）

## Git
- Tag：`v0.53.4`
