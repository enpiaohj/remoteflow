# 更新日志

本文件记录 RemoteFlow 的版本变更。格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，
版本号遵循 [Semantic Versioning](https://semver.org/lang/zh-CN/)。

自 **Windows `v0.53.3` / macOS `v0.11.0`** 起作为全新开源仓库基线发布。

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
